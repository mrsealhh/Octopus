namespace Octopus.FileSystem;

internal enum RepoFileChangeKind : byte
{
    Created,
    Changed,
    Deleted,
    Renamed,
}

internal readonly record struct RepoFileEvent(RepoFileChangeKind Kind, string FullPath, string? OldFullPath = null);

/// <summary>
/// Shared per-root ref-counted <see cref="FileSystemWatcher"/> hub so multiple recursive local watchers on the same
/// project root (file tree, git change detector, workspace file index, and content search index) multiplex onto a
/// single OS watcher instead of opening duplicate FSEvents / inotify / ReadDirectoryChangesW handles.
/// </summary>
internal static class RepoFileWatcher
{
    private static readonly StringComparer RootComparer =
        PathGlob.PlatformIgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly Lock HubGate = new();
    private static readonly Dictionary<string, SharedEntry> Entries = new(RootComparer);

    internal static string? NormalizeRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return null;
        try
        {
            var full = Path.GetFullPath(root);
            var rootLength = Path.GetPathRoot(full)?.Length ?? 0;
            while (full.Length > rootLength && Path.EndsInDirectorySeparator(full))
            {
                full = Path.TrimEndingDirectorySeparator(full);
            }
            return full;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public static Subscription? TrySubscribe(
        string root,
        Action<RepoFileEvent> onEvent,
        Action<Exception?>? onError = null,
        bool includeChanged = true)
    {
        var normalized = NormalizeRoot(root);
        if (normalized is null) return null;

        lock (HubGate)
        {
            if (!Entries.TryGetValue(normalized, out var entry))
            {
                entry = SharedEntry.TryCreate(normalized);
                if (entry is null) return null;
                Entries[normalized] = entry;
            }
            return entry.AddSubscriber(onEvent, onError, includeChanged);
        }
    }

    private static FileSystemWatcher? ReleaseEntry(SharedEntry entry, Subscription subscription)
    {
        entry.RemoveSubscriber(subscription);
        lock (HubGate)
        {
            if (entry.DecrementRefCount() > 0) return null;
            if (Entries.TryGetValue(entry.Root, out var current) && ReferenceEquals(current, entry))
            {
                Entries.Remove(entry.Root);
            }
            return entry.DetachWatcher();
        }
    }

    internal sealed class Subscription : IDisposable
    {
        private readonly SharedEntry _entry;
        private int _disposed;

        public Subscription(SharedEntry entry, Action<RepoFileEvent> onEvent, Action<Exception?>? onError, bool includeChanged)
        {
            _entry = entry;
            OnEvent = onEvent;
            OnError = onError;
            IncludeChanged = includeChanged;
        }

        public Action<RepoFileEvent> OnEvent { get; }
        public Action<Exception?>? OnError { get; }
        public bool IncludeChanged { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            var watcherToDispose = ReleaseEntry(_entry, this);
            if (watcherToDispose is null) return;
            try
            {
                watcherToDispose.EnableRaisingEvents = false;
                watcherToDispose.Dispose();
            }
            catch (Exception)
            {
                // Ignore disposal errors from an already torn down OS watcher.
            }
        }
    }

    internal sealed class SharedEntry
    {
        private readonly Lock _subGate = new();
        private FileSystemWatcher? _watcher;
        private volatile Subscription[] _subscribers = [];
        private int _refCount;

        private SharedEntry(string root, FileSystemWatcher watcher)
        {
            Root = root;
            _watcher = watcher;
        }

        public string Root { get; }

        public static SharedEntry? TryCreate(string normalizedRoot)
        {
            FileSystemWatcher? watcher = null;
            try
            {
                watcher = new FileSystemWatcher(normalizedRoot)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                var entry = new SharedEntry(normalizedRoot, watcher);
                watcher.Created += (_, e) => entry.Dispatch(new RepoFileEvent(RepoFileChangeKind.Created, e.FullPath));
                watcher.Changed += (_, e) => entry.Dispatch(new RepoFileEvent(RepoFileChangeKind.Changed, e.FullPath));
                watcher.Deleted += (_, e) => entry.Dispatch(new RepoFileEvent(RepoFileChangeKind.Deleted, e.FullPath));
                watcher.Renamed += (_, e) => entry.Dispatch(new RepoFileEvent(RepoFileChangeKind.Renamed, e.FullPath, e.OldFullPath));
                watcher.Error += (_, e) => entry.DispatchError(e.GetException());
                watcher.EnableRaisingEvents = true;
                return entry;
            }
            catch (Exception)
            {
                watcher?.Dispose();
                return null;
            }
        }

        public Subscription AddSubscriber(Action<RepoFileEvent> onEvent, Action<Exception?>? onError, bool includeChanged)
        {
            var subscription = new Subscription(this, onEvent, onError, includeChanged);
            lock (_subGate)
            {
                var current = _subscribers;
                var next = new Subscription[current.Length + 1];
                Array.Copy(current, next, current.Length);
                next[current.Length] = subscription;
                _subscribers = next;
            }
            _refCount++;
            return subscription;
        }

        public void RemoveSubscriber(Subscription subscription)
        {
            lock (_subGate)
            {
                var current = _subscribers;
                var index = Array.IndexOf(current, subscription);
                if (index < 0) return;
                if (current.Length == 1)
                {
                    _subscribers = [];
                    return;
                }
                var next = new Subscription[current.Length - 1];
                if (index > 0) Array.Copy(current, 0, next, 0, index);
                if (index < current.Length - 1) Array.Copy(current, index + 1, next, index, current.Length - index - 1);
                _subscribers = next;
            }
        }

        public int DecrementRefCount() => --_refCount;

        public FileSystemWatcher? DetachWatcher()
        {
            var watcher = _watcher;
            _watcher = null;
            return watcher;
        }

        private void Dispatch(RepoFileEvent fileEvent)
        {
            var subs = _subscribers;
            var isChanged = fileEvent.Kind == RepoFileChangeKind.Changed;
            for (var i = 0; i < subs.Length; i++)
            {
                var sub = subs[i];
                if (sub.IsDisposed || (isChanged && !sub.IncludeChanged)) continue;
                try
                {
                    sub.OnEvent(fileEvent);
                }
                catch (Exception)
                {
                    // A faulty subscriber must not stop other listeners sharing the watcher.
                }
            }
        }

        private void DispatchError(Exception? exception)
        {
            var subs = _subscribers;
            for (var i = 0; i < subs.Length; i++)
            {
                var sub = subs[i];
                if (sub.IsDisposed || sub.OnError is not { } onError) continue;
                try
                {
                    onError(exception);
                }
                catch (Exception)
                {
                    // A faulty subscriber must not stop other listeners sharing the watcher.
                }
            }
        }
    }
}
