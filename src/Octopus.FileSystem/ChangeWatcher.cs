using System.Collections.Frozen;

namespace Octopus.FileSystem;

/// <summary>
/// One <see cref="FileSystemWatcher"/> over a tree that reports that "something changed" once after a quiet period:
/// files created, deleted, renamed or written. Everything inside <c>.git</c> is ignored except the files that say the
/// repository moved: <c>index</c> (git add, commit), <c>HEAD</c> (checkout), <c>packed-refs</c> and <c>refs/</c>.
/// </summary>
internal sealed class ChangeWatcher : IDisposable
{
    /// <summary>A steady stream of writes (a build) still reports after this long.</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);
    private const int MaxTrackedChangedPaths = 64;

    private readonly string _root;
    private readonly Action _onChange;
    private readonly Action<bool>? _onTypedChange;
    private readonly Action<IReadOnlyList<string>, bool>? _onPathChanges;
    private readonly TimeSpan _debounce;
    private readonly IDisposable? _watcher;
    private readonly Func<string, bool>? _filter;
    private readonly Timer _timer;
    private readonly Lock _gate = new();
    private DateTime _firstPending;
    private bool _pending;
    private bool _gitMetadataChanged;
    private HashSet<string>? _changedPaths;
    private bool _changedPathsOverflowed;
    private bool _disposed;

    public ChangeWatcher(
        string root,
        Action onChange,
        TimeSpan debounce,
        bool recursive = true,
        Func<string, bool>? filter = null,
        Action<bool>? onTypedChange = null,
        Action<IReadOnlyList<string>, bool>? onPathChanges = null)
    {
        _filter = filter;
        _root = RepoFileWatcher.NormalizeRoot(root) ?? root;
        _onChange = onChange;
        _onTypedChange = onTypedChange;
        _onPathChanges = onPathChanges;
        _debounce = debounce;
        _timer = new Timer(static s => ((ChangeWatcher)s!).Flush(), this, Timeout.Infinite, Timeout.Infinite);
        if (recursive)
        {
            _watcher = RepoFileWatcher.TrySubscribe(_root, OnRepoEvent, _ => Schedule(gitMeta: true), includeChanged: true);
        }
        else
        {
            FileSystemWatcher? localWatcher = null;
            try
            {
                localWatcher = new FileSystemWatcher(_root)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 8 * 1024,
                };
                localWatcher.Created += (_, e) => Add(e.FullPath);
                localWatcher.Deleted += (_, e) => Add(e.FullPath);
                // Windows reports a folder as changed whenever something inside it is written; for .git itself that is noise
                // (its creation and deletion still count, through Created/Deleted).
                localWatcher.Changed += (_, e) =>
                {
                    if (!e.FullPath.AsSpan().TrimEnd(Separators).EndsWith(".git", StringComparison.Ordinal)) Add(e.FullPath);
                };
                localWatcher.Renamed += (_, e) =>
                {
                    Add(e.OldFullPath);
                    Add(e.FullPath);
                };
                localWatcher.Error += (_, _) => Schedule(gitMeta: true);
                localWatcher.EnableRaisingEvents = true;
                _watcher = localWatcher;
            }
            catch (Exception)
            {
                // A folder that cannot be watched simply never reports.
                localWatcher?.Dispose();
                _watcher = null;
            }
        }
    }

    private void OnRepoEvent(RepoFileEvent fileEvent)
    {
        switch (fileEvent.Kind)
        {
            case RepoFileChangeKind.Created:
            case RepoFileChangeKind.Deleted:
                Add(fileEvent.FullPath);
                break;
            case RepoFileChangeKind.Changed:
                // Windows reports a folder as changed whenever something inside it is written; for .git itself that is noise
                // (its creation and deletion still count, through Created/Deleted).
                if (!fileEvent.FullPath.AsSpan().TrimEnd(Separators).EndsWith(".git", StringComparison.Ordinal)) Add(fileEvent.FullPath);
                break;
            case RepoFileChangeKind.Renamed:
                if (fileEvent.OldFullPath is not null) Add(fileEvent.OldFullPath);
                Add(fileEvent.FullPath);
                break;
        }
    }

    private void Add(string path)
    {
        if (Classify(path, out var gitMeta)) Schedule(gitMeta, path);
    }

    private void Schedule(bool gitMeta = false, string? changedPath = null)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = DateTime.UtcNow;
            if (!_pending)
            {
                _pending = true;
                _firstPending = now;
            }
            _gitMetadataChanged |= gitMeta;
            if (_onPathChanges is not null && !_changedPathsOverflowed)
            {
                if (string.IsNullOrEmpty(changedPath))
                {
                    _changedPathsOverflowed = true;
                    _changedPaths = null;
                }
                else
                {
                    _changedPaths ??= new HashSet<string>(StringComparer.Ordinal);
                    if (_changedPaths.Count >= MaxTrackedChangedPaths && !_changedPaths.Contains(changedPath))
                    {
                        _changedPathsOverflowed = true;
                        _changedPaths = null;
                    }
                    else
                    {
                        _changedPaths.Add(changedPath);
                    }
                }
            }
            var wait = _debounce;
            var left = _firstPending + MaxWait - now;
            if (left < wait) wait = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            _timer.Change(wait, Timeout.InfiniteTimeSpan);
        }
    }

    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    // Runs for every event: thousands a second during a build or an install, so it looks at the path without copying it.
    private bool Classify(string path, out bool gitMeta)
    {
        gitMeta = false;
        if (_filter is not null) return _filter(path);
        if (path.Length <= _root.Length) return true;
        var rest = path.AsSpan(_root.Length).TrimStart(Separators);
        while (true)
        {
            var cut = rest.IndexOfAny(Separators);
            var segment = cut < 0 ? rest : rest[..cut];
            if (segment is ".git")
            {
                // Inside .git only the few files that tell the repository changed are worth a refresh.
                if (cut < 0)
                {
                    gitMeta = true;
                    return true;
                }
                var inner = rest[(cut + 1)..];
                var next = inner.IndexOfAny(Separators);
                var name = next < 0 ? inner : inner[..next];
                if (name is "index") return next < 0;
                if (name is "HEAD" or "packed-refs")
                {
                    gitMeta = next < 0;
                    return gitMeta;
                }
                if (name is "refs")
                {
                    gitMeta = true;
                    return true;
                }
                return false;
            }
            if (cut >= 0 && IsNoisyDirectory(segment)) return false;
            if (cut < 0) return true;
            rest = rest[(cut + 1)..];
        }
    }

    private static readonly FrozenSet<string> NoisyDirectories = FrozenSet.ToFrozenSet(
        [
            "node_modules", "obj", "bin", "dist", "build", "__pycache__",
            ".vs", ".gradle", ".cache", ".next", ".nuxt", ".venv",
            "vendor", "Pods", "target",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string>.AlternateLookup<ReadOnlySpan<char>> NoisyDirectoryLookup =
        NoisyDirectories.GetAlternateLookup<ReadOnlySpan<char>>();

    private static bool IsNoisyDirectory(ReadOnlySpan<char> segment) => NoisyDirectoryLookup.Contains(segment);

    private void Flush()
    {
        bool gitMeta;
        IReadOnlyList<string> changedPaths = [];
        lock (_gate)
        {
            if (_disposed || !_pending) return;
            _pending = false;
            gitMeta = _gitMetadataChanged;
            _gitMetadataChanged = false;
            if (_onPathChanges is not null && !_changedPathsOverflowed && _changedPaths is { Count: > 0 })
            {
                changedPaths = [.. _changedPaths];
            }
            _changedPaths = null;
            _changedPathsOverflowed = false;
        }
        try
        {
            if (_onPathChanges is not null) _onPathChanges(changedPaths, gitMeta);
            else if (_onTypedChange is not null) _onTypedChange(gitMeta);
            else _onChange();
        }
        catch (Exception)
        {
            // A faulty callback must not take the timer down.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _watcher?.Dispose();
        _timer.Dispose();
    }
}
