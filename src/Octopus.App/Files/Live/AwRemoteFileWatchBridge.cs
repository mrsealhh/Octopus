using Octopus.App.Platform;
using Octopus.Remote.Client;

namespace Octopus.App.Files.Live;

/// <summary>Event payload emitted whenever a 500ms coalesced watch batch flushes (#390).</summary>
public sealed record AwRemoteWatchBatchEventArgs(
    string WatchedRoot,
    IReadOnlyList<string>? CoalescedPaths,
    int MatchedTabs);

/// <summary>Event payload emitted when a watched remote file tab finishes an auto-refresh pass (#390).</summary>
public sealed record AwRemoteFileRefreshEventArgs(
    string RemotePath,
    AwFileTabState TabState,
    bool HadConflict,
    bool SkippedUnchanged);

/// <summary>
/// Remote file-watch bridge implementing #390 semantics:
/// <list type="bullet">
/// <item>500ms path-coalescing debounce across rapid bursts (degrading to a wildcard <see langword="null"/> flush when unique paths exceed <see cref="MaxCoalescedPaths"/>).</item>
/// <item>Automatic background refresh of clean open remote <see cref="AwFileTabState"/> buffers (skipping unchanged synced content).</item>
/// <item>Strict unsaved-edit conflict protection: when a watched tab has local unsaved edits and remote content differs, surfaces the conflict banner on <see cref="AwFileTabState"/> without overwriting the editor buffer.</item>
/// </list>
/// </summary>
public sealed class AwRemoteFileWatchBridge : IDisposable
{
    public static readonly TimeSpan DefaultDebounceWindow = TimeSpan.FromMilliseconds(500);
    public const int DefaultMaxCoalescedPaths = 64;

    private readonly AwUiDispatcher? _dispatcher;
    private readonly TimeSpan _debounceWindow;
    private readonly int _maxCoalescedPaths;
    private readonly Lock _gate = new();
    private readonly List<WatchedTabEntry> _watchedTabs = [];
    private readonly Dictionary<string, RootDebounceBucket> _buckets = new(StringComparer.Ordinal);
    private readonly List<(RemoteHostClient Client, Action<string, IReadOnlyList<string>?> Handler)> _clientSubscriptions = [];
    private bool _disposed;

    public AwRemoteFileWatchBridge(
        AwUiDispatcher? dispatcher = null,
        TimeSpan? debounceWindow = null,
        int maxCoalescedPaths = DefaultMaxCoalescedPaths)
    {
        _dispatcher = dispatcher;
        _debounceWindow = debounceWindow ?? DefaultDebounceWindow;
        _maxCoalescedPaths = Math.Max(1, maxCoalescedPaths);
    }

    public TimeSpan DebounceWindow => _debounceWindow;

    public int MaxCoalescedPaths => _maxCoalescedPaths;

    public int WatchedFileCount
    {
        get
        {
            lock (_gate)
            {
                return _watchedTabs.Count;
            }
        }
    }

    public int PendingBatchCount
    {
        get
        {
            lock (_gate)
            {
                return _buckets.Values.Count(static b => b.HasPending);
            }
        }
    }

    /// <summary>Raised each time a 500ms debounced root batch flushes.</summary>
    public event EventHandler<AwRemoteWatchBatchEventArgs>? BatchFlushed;

    /// <summary>Raised when a watched remote file tab finishes an auto-refresh pass.</summary>
    public event EventHandler<AwRemoteFileRefreshEventArgs>? FileRefreshed;

    /// <summary>Raised when remote changes collide with local unsaved edits and trigger the conflict banner (#390).</summary>
    public event EventHandler<AwRemoteFileRefreshEventArgs>? ConflictDetected;

    /// <summary>
    /// Subscribes to <see cref="RemoteHostClient.FolderPathsChanged"/> so host FS-watch pushes automatically
    /// feed this bridge's 500ms coalescing debouncer.
    /// </summary>
    public IDisposable AttachClient(RemoteHostClient client, string? rootFilter = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ThrowIfDisposed();

        var normalizedFilter = string.IsNullOrWhiteSpace(rootFilter) ? null : NormalizePath(rootFilter);
        Action<string, IReadOnlyList<string>?> handler = (watchedRoot, changedPaths) =>
        {
            if (normalizedFilter is not null && !IsPathUnder(normalizedFilter, NormalizePath(watchedRoot)))
            {
                return;
            }

            NotifyHostPathsChanged(watchedRoot, changedPaths);
        };

        client.FolderPathsChanged += handler;
        lock (_gate)
        {
            _clientSubscriptions.Add((client, handler));
        }

        return new CallbackDisposable(() =>
        {
            client.FolderPathsChanged -= handler;
            lock (_gate)
            {
                _clientSubscriptions.RemoveAll(s => ReferenceEquals(s.Client, client) && ReferenceEquals(s.Handler, handler));
            }
        });
    }

    /// <summary>
    /// Registers an open remote <see cref="AwFileTabState"/> for debounced remote auto-refresh (#390).
    /// Dispose the returned handle when the tab closes.
    /// </summary>
    public IDisposable WatchFile(
        AwFileTabState tabState,
        string? remotePath = null,
        Func<CancellationToken, Task<string>>? fetchRemoteContent = null,
        string? watchedRoot = null)
    {
        ArgumentNullException.ThrowIfNull(tabState);
        ThrowIfDisposed();

        var resolvedRemotePath = !string.IsNullOrWhiteSpace(remotePath)
            ? remotePath
            : tabState.Location.RemotePath ?? tabState.Location.FilePath;
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedRemotePath);

        var normalizedPath = NormalizePath(resolvedRemotePath);
        var normalizedRoot = !string.IsNullOrWhiteSpace(watchedRoot)
            ? NormalizePath(watchedRoot)
            : ParentDirectoryOf(normalizedPath);

        var entry = new WatchedTabEntry(tabState, normalizedPath, normalizedRoot, fetchRemoteContent);
        lock (_gate)
        {
            _watchedTabs.Add(entry);
        }

        return new CallbackDisposable(() =>
        {
            entry.MarkDisposed();
            lock (_gate)
            {
                _watchedTabs.Remove(entry);
            }
        });
    }

    /// <summary>
    /// Feeds raw remote FS-watch path notifications into the 500ms coalescing debounce window (#390).
    /// Passing <see langword="null"/> for <paramref name="changedPaths"/> signals a wildcard root change.
    /// </summary>
    public void NotifyHostPathsChanged(string watchedRoot, IReadOnlyList<string>? changedPaths)
    {
        if (string.IsNullOrWhiteSpace(watchedRoot))
        {
            return;
        }

        var normalizedRoot = NormalizePath(watchedRoot);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            if (!_buckets.TryGetValue(normalizedRoot, out var bucket))
            {
                bucket = new RootDebounceBucket(normalizedRoot, _debounceWindow, _maxCoalescedPaths, FlushBucket);
                _buckets[normalizedRoot] = bucket;
            }

            bucket.Enqueue(changedPaths);
        }
    }

    /// <summary>Immediately flushes all pending coalesced batches and awaits resulting tab refreshes.</summary>
    public async Task FlushNowAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        List<(string Root, IReadOnlyList<string>? Paths)> pending = [];
        lock (_gate)
        {
            foreach (var bucket in _buckets.Values)
            {
                if (bucket.TryTakePending(out var paths))
                {
                    pending.Add((bucket.Root, paths));
                }
            }
        }

        foreach (var (root, paths) in pending)
        {
            await DispatchCoalescedBatchAsync(root, paths, cancellationToken).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        List<RootDebounceBucket> buckets;
        List<(RemoteHostClient Client, Action<string, IReadOnlyList<string>?> Handler)> subscriptions;
        List<WatchedTabEntry> tabs;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            buckets = [.. _buckets.Values];
            _buckets.Clear();
            subscriptions = [.. _clientSubscriptions];
            _clientSubscriptions.Clear();
            tabs = [.. _watchedTabs];
            _watchedTabs.Clear();
        }

        foreach (var bucket in buckets)
        {
            bucket.Dispose();
        }

        foreach (var (client, handler) in subscriptions)
        {
            client.FolderPathsChanged -= handler;
        }

        foreach (var tab in tabs)
        {
            tab.MarkDisposed();
        }
    }

    private void FlushBucket(string normalizedRoot, IReadOnlyList<string>? coalescedPaths) =>
        _ = DispatchCoalescedBatchAsync(normalizedRoot, coalescedPaths, CancellationToken.None);

    private async Task DispatchCoalescedBatchAsync(
        string normalizedRoot,
        IReadOnlyList<string>? coalescedPaths,
        CancellationToken cancellationToken)
    {
        List<WatchedTabEntry> matching;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            matching = _watchedTabs
                .Where(entry => !entry.IsDisposed && MatchesBatch(entry, normalizedRoot, coalescedPaths))
                .ToList();
        }

        RaiseBatchFlushed(new AwRemoteWatchBatchEventArgs(normalizedRoot, coalescedPaths, matching.Count));

        if (matching.Count == 0)
        {
            return;
        }

        var tasks = matching.Select(entry => RefreshEntryAsync(entry, cancellationToken));
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task RefreshEntryAsync(WatchedTabEntry entry, CancellationToken cancellationToken)
    {
        if (!entry.TryBeginRefresh())
        {
            return;
        }

        try
        {
            while (true)
            {
                if (entry.IsDisposed || cancellationToken.IsCancellationRequested)
                {
                    return;
                }

                var fetcher = entry.FetchOverride ?? entry.TabState.RemoteRefreshHandler;
                if (fetcher is null)
                {
                    return;
                }

                string latest;
                try
                {
                    latest = await fetcher(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException)
                {
                    // Silent background auto-refresh never interrupts editing on transient network errors (#390).
                    return;
                }

                if (entry.IsDisposed)
                {
                    return;
                }

                var outcome = await ApplyFetchedContentAsync(entry, latest, cancellationToken).ConfigureAwait(false);
                RaiseFileRefreshed(outcome);
                if (outcome.HadConflict)
                {
                    RaiseConflictDetected(outcome);
                }

                if (!entry.ConsumeQueuedFollowUp())
                {
                    return;
                }
            }
        }
        finally
        {
            entry.EndRefresh();
        }
    }

    private async Task<AwRemoteFileRefreshEventArgs> ApplyFetchedContentAsync(
        WatchedTabEntry entry,
        string latest,
        CancellationToken cancellationToken)
    {
        AwRemoteFileRefreshEventArgs ApplyOnCurrentThread()
        {
            var tab = entry.TabState;
            var unchanged = !tab.HasUnsavedChanges
                && string.Equals(tab.SavedText, latest, StringComparison.Ordinal)
                && string.Equals(tab.Text, latest, StringComparison.Ordinal);

            if (!unchanged)
            {
                tab.ApplyIncomingRemoteContent(latest);
            }

            return new AwRemoteFileRefreshEventArgs(
                entry.RemotePath,
                tab,
                HadConflict: tab.HasRemoteConflict,
                SkippedUnchanged: unchanged);
        }

        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            return ApplyOnCurrentThread();
        }

        return await _dispatcher.InvokeAsync(() => Task.FromResult(ApplyOnCurrentThread()), cancellationToken).ConfigureAwait(false);
    }

    private void RaiseBatchFlushed(AwRemoteWatchBatchEventArgs args)
    {
        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() => BatchFlushed?.Invoke(this, args));
            return;
        }

        BatchFlushed?.Invoke(this, args);
    }

    private void RaiseFileRefreshed(AwRemoteFileRefreshEventArgs args)
    {
        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() => FileRefreshed?.Invoke(this, args));
            return;
        }

        FileRefreshed?.Invoke(this, args);
    }

    private void RaiseConflictDetected(AwRemoteFileRefreshEventArgs args)
    {
        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() => ConflictDetected?.Invoke(this, args));
            return;
        }

        ConflictDetected?.Invoke(this, args);
    }

    private static bool MatchesBatch(WatchedTabEntry entry, string normalizedRoot, IReadOnlyList<string>? coalescedPaths)
    {
        if (!IsPathUnder(normalizedRoot, entry.RemotePath) && !IsPathUnder(entry.WatchedRoot, normalizedRoot))
        {
            return false;
        }

        if (coalescedPaths is null)
        {
            return true;
        }

        foreach (var changed in coalescedPaths)
        {
            var normalizedChanged = NormalizePath(changed);
            if (string.Equals(normalizedChanged, entry.RemotePath, StringComparison.Ordinal)
                || IsPathUnder(normalizedChanged, entry.RemotePath))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizePath(string path)
    {
        var replaced = path.Replace('\\', '/');
        return replaced.Length > 1 ? replaced.TrimEnd('/') : replaced;
    }

    private static string ParentDirectoryOf(string normalizedPath)
    {
        var cut = normalizedPath.LastIndexOf('/');
        return cut > 0 ? normalizedPath[..cut] : "/";
    }

    private static bool IsPathUnder(string root, string candidate)
    {
        if (string.Equals(root, candidate, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(root, "/", StringComparison.Ordinal))
        {
            return candidate.StartsWith('/');
        }

        return candidate.Length > root.Length
            && candidate.StartsWith(root, StringComparison.Ordinal)
            && candidate[root.Length] == '/';
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
    }

    private sealed class WatchedTabEntry
    {
        private readonly Lock _gate = new();
        private bool _refreshing;
        private bool _queued;
        private int _disposed;

        public WatchedTabEntry(
            AwFileTabState tabState,
            string remotePath,
            string watchedRoot,
            Func<CancellationToken, Task<string>>? fetchOverride)
        {
            TabState = tabState;
            RemotePath = remotePath;
            WatchedRoot = watchedRoot;
            FetchOverride = fetchOverride;
        }

        public AwFileTabState TabState { get; }

        public string RemotePath { get; }

        public string WatchedRoot { get; }

        public Func<CancellationToken, Task<string>>? FetchOverride { get; }

        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void MarkDisposed() => Interlocked.Exchange(ref _disposed, 1);

        public bool TryBeginRefresh()
        {
            lock (_gate)
            {
                if (IsDisposed)
                {
                    return false;
                }

                if (_refreshing)
                {
                    _queued = true;
                    return false;
                }

                _refreshing = true;
                _queued = false;
                return true;
            }
        }

        public bool ConsumeQueuedFollowUp()
        {
            lock (_gate)
            {
                if (IsDisposed || !_queued)
                {
                    return false;
                }

                _queued = false;
                return true;
            }
        }

        public void EndRefresh()
        {
            lock (_gate)
            {
                _refreshing = false;
            }
        }
    }

    private sealed class RootDebounceBucket : IDisposable
    {
        private readonly TimeSpan _window;
        private readonly int _maxPaths;
        private readonly Action<string, IReadOnlyList<string>?> _onFlush;
        private readonly Lock _gate = new();
        private readonly Timer _timer;
        private HashSet<string>? _paths;
        private bool _overflowed;
        private bool _hasPending;
        private bool _disposed;

        public RootDebounceBucket(
            string root,
            TimeSpan window,
            int maxPaths,
            Action<string, IReadOnlyList<string>?> onFlush)
        {
            Root = root;
            _window = window;
            _maxPaths = maxPaths;
            _onFlush = onFlush;
            _timer = new Timer(static state => ((RootDebounceBucket)state!).OnTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public string Root { get; }

        public bool HasPending
        {
            get
            {
                lock (_gate)
                {
                    return _hasPending;
                }
            }
        }

        public void Enqueue(IReadOnlyList<string>? changedPaths)
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _hasPending = true;
                if (changedPaths is null)
                {
                    _overflowed = true;
                    _paths?.Clear();
                }
                else if (!_overflowed)
                {
                    _paths ??= new HashSet<string>(StringComparer.Ordinal);
                    foreach (var p in changedPaths)
                    {
                        if (string.IsNullOrWhiteSpace(p))
                        {
                            continue;
                        }

                        _paths.Add(NormalizePath(p));
                        if (_paths.Count > _maxPaths)
                        {
                            _overflowed = true;
                            _paths.Clear();
                            break;
                        }
                    }
                }

                _timer.Change(_window, Timeout.InfiniteTimeSpan);
            }
        }

        public bool TryTakePending(out IReadOnlyList<string>? paths)
        {
            lock (_gate)
            {
                if (_disposed || !_hasPending)
                {
                    paths = null;
                    return false;
                }

                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _hasPending = false;
                if (_overflowed)
                {
                    _overflowed = false;
                    _paths?.Clear();
                    paths = null;
                }
                else
                {
                    paths = _paths is { Count: > 0 } ? [.. _paths] : null;
                    _paths?.Clear();
                }

                return true;
            }
        }

        private void OnTimer()
        {
            if (TryTakePending(out var paths))
            {
                _onFlush(Root, paths);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _hasPending = false;
                _paths?.Clear();
            }

            _timer.Dispose();
        }
    }

    private sealed class CallbackDisposable(Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                onDispose();
            }
        }
    }
}
