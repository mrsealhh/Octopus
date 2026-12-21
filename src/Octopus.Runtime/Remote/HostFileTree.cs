using System.Collections.Concurrent;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

/// <summary>
/// The folders of a host's projects, as the right panel's tree reads them (design/12-远程操作.md §6.2): every listing,
/// read and write is the host's doing. The host says when something under a watched folder changed; the tree is then
/// read again.
/// </summary>
public sealed class HostFileTree : IRemoteFileTree, IDisposable
{
    /// <summary>An answer this recent is not asked for again: the tree asks for the same folder several times in a row.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CallLimit = TimeSpan.FromSeconds(20);

    private readonly RemoteClientRuntime _runtime;
    private readonly string _hostId;
    private readonly Action<string> _onStateChanged;
    private readonly ConcurrentDictionary<string, (long At, IReadOnlyList<FileEntry> Entries)> _listed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<IReadOnlyList<FileEntry>>> _reading = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    // Told when the host says something under the folder changed (source control reads again).
    private readonly List<(string Root, Action Changed)> _watchers = [];
    // Told when a folder under the root was read again and is not what it was (the tree shows it again).
    private readonly List<(string Root, Action<string> Changed)> _treeWatchers = [];
    // Told when a specific open file changed on the host (debounced per file).
    private readonly List<(string Path, string ParentRoot, Action Changed)> _fileWatchers = [];
    private RemoteHostClient? _listening;
    private string? _status;
    private int _running;
    private int _disposed;

    public HostFileTree(RemoteClientRuntime runtime, string hostId)
    {
        _runtime = runtime;
        _hostId = hostId;
        _onStateChanged = OnRuntimeStateChanged;
        // After a reconnect the host has forgotten what this device watched; on disconnect drop the dead client reference.
        runtime.StateChanged += _onStateChanged;
    }

    private void OnRuntimeStateChanged(string id)
    {
        if (id != _hostId || Volatile.Read(ref _disposed) != 0) return;
        var state = _runtime.StateOf(_hostId);
        if (state == RemoteHostState.Connected)
        {
            _ = RewatchAsync();
        }
        else if (state == RemoteHostState.Disconnected)
        {
            Unlisten();
        }
    }

    public string? Status
    {
        get => _status;
        private set
        {
            if (_status == value) return;
            _status = value;
            StatusChanged?.Invoke(this, value);
        }
    }

    public event EventHandler<string?>? StatusChanged;
    public bool IsBusy => Volatile.Read(ref _running) > 0;
    public event EventHandler<bool>? BusyChanged;

    /// <summary>
    /// What is known of the folder, at once (the tree calls this on the UI thread): nothing the first time. When that is
    /// missing or no longer fresh the host is asked in the background, and whoever watches the folder (<see cref="Watch"/>)
    /// is told once the answer is there and differs.
    /// </summary>
    public IReadOnlyList<FileEntry> List(string directory)
    {
        var known = _listed.TryGetValue(directory, out var listing);
        if (!known || Environment.TickCount64 - listing.At > Fresh.TotalMilliseconds) _ = ReadFolderAsync(directory);
        return known ? listing.Entries : [];
    }

    /// <summary>Asks the host for the folder now and returns its answer; a folder that cannot be read is empty, and <see cref="Status"/> says why.</summary>
    public Task<IReadOnlyList<FileEntry>> ReadFolderAsync(string directory) =>
        _reading.GetOrAdd(directory, d => Task.Run(() => ReadFolderCoreAsync(d)));

    private async Task<IReadOnlyList<FileEntry>> ReadFolderCoreAsync(string directory)
    {
        var previous = _listed.TryGetValue(directory, out var known) ? known.Entries : null;
        IReadOnlyList<FileEntry> entries;
        try
        {
            entries = await Run(async client =>
                (IReadOnlyList<FileEntry>)[.. (await client.ListFolderAsync(directory).ConfigureAwait(false)).Select(e => new FileEntry(e.Name, e.Path, e.IsDirectory, e.IsHidden))]).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // What was on screen stays: a failed read must not empty the folder.
            entries = previous ?? [];
        }
        finally
        {
            _reading.TryRemove(directory, out _);
        }
        _listed[directory] = (Environment.TickCount64, entries);
        if (previous is null || !previous.SequenceEqual(entries)) NotifyTree(directory);
        return entries;
    }

    /// <summary>Tells <paramref name="onChanged"/> when a folder under <paramref name="root"/> has been read again and is not what it was.</summary>
    public IDisposable Watch(string root, Action<string> onChanged)
    {
        var watcher = (root, onChanged);
        lock (_gate) _treeWatchers.Add(watcher);
        _ = WatchOnHostAsync(root);
        return new Removal(this, root, () =>
        {
            lock (_gate) _treeWatchers.Remove(watcher);
        });
    }

    public IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce)
    {
        var watcher = (root, onAnyChange);
        lock (_gate) _watchers.Add(watcher);
        _ = WatchOnHostAsync(root);
        return new Removal(this, root, () =>
        {
            lock (_gate) _watchers.Remove(watcher);
        });
    }

    private void NotifyTree(string directory)
    {
        List<Action<string>> callbacks;
        lock (_gate) callbacks = [.. _treeWatchers.Where(w => IsUnder(w.Root, directory)).Select(w => w.Changed)];
        foreach (var callback in callbacks) callback(directory);
    }

    // The host's separators are the host's own: either kind ends a folder name.
    private static bool IsUnder(string root, string path) =>
        path == root || (path.StartsWith(root, StringComparison.Ordinal) && path.Length > root.Length && (path[root.Length] is '/' or '\\' || root.EndsWith('/') || root.EndsWith('\\')));

    // The host's git folders are inside the watched project folder: its changes arrive with the folder's.
    public IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce) => Nothing.Instance;

    public IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(path))
        {
            return Nothing.Instance;
        }
        var parent = ParentOf(path);
        if (string.IsNullOrEmpty(parent))
        {
            return Nothing.Instance;
        }

        var debouncer = new FileChangeDebouncer(onChanged, debounce);
        var watcher = (Path: path, ParentRoot: parent, Changed: (Action)debouncer.Trigger);
        lock (_gate) _fileWatchers.Add(watcher);
        _ = WatchOnHostAsync(parent);
        var removal = new Removal(this, parent, () =>
        {
            lock (_gate) _fileWatchers.Remove(watcher);
        });
        return new FileWatchHandle(removal, debouncer);
    }

    public Task<string> ResolveAsync(string path, CancellationToken cancellationToken = default) => Run(client => client.ResolveAsync(path, cancellationToken));

    public Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken = default) => Run(async client =>
    {
        try { return await client.ReadFileAsync(path, maxBytes, cancellationToken).ConfigureAwait(false); }
        catch (InvalidDataException e) { throw new RemoteFileTooLargeException(e.Data["size"] is long size ? size : maxBytes + 1, maxBytes); }
    }, reportRemoteErrorStatus: false);

    public Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken = default) => Run(async client =>
    {
        await client.WriteFileAsync(path, bytes, cancellationToken).ConfigureAwait(false);
        return true;
    });

    public async Task WriteStreamAsync(
        string path,
        Stream content,
        long length,
        IProgress<long>? bytesWritten = null,
        CancellationToken cancellationToken = default)
    {
        await RunStreamingAsync(
            client => client.WriteFileAsync(path, content, length, bytesWritten, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var parent = ParentOf(path);
        if (!string.IsNullOrEmpty(parent)) _listed.TryRemove(parent, out _);
    }

    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) =>
        Run(client => client.ExistsAsync(path, cancellationToken), reportRemoteErrorStatus: false);

    public Task CreateFileAsync(string path, CancellationToken cancellationToken = default) => Change(client => client.CreateFileAsync(path, cancellationToken));

    public Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) => Change(client => client.CreateDirectoryAsync(path, cancellationToken));

    public async Task CreateDirectoryQuietAsync(string path, CancellationToken cancellationToken = default)
    {
        await Run(async client =>
        {
            await client.CreateDirectoryAsync(path, cancellationToken).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
        var parent = ParentOf(path);
        if (!string.IsNullOrEmpty(parent)) _listed.TryRemove(parent, out _);
    }

    public Task<IReadOnlyList<FileEntry>?> ListDirectoryAsync(string directory, CancellationToken cancellationToken = default) =>
        Run<IReadOnlyList<FileEntry>?>(async client =>
        {
            var entries = (IReadOnlyList<FileEntry>)[.. (await client.ListFolderAsync(directory, cancellationToken).ConfigureAwait(false))
                .Select(e => new FileEntry(e.Name, e.Path, e.IsDirectory, e.IsHidden))];
            _listed[directory] = (Environment.TickCount64, entries);
            return entries;
        });

    public Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) => Change(client => client.RenameAsync(path, newPath, cancellationToken));

    public Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) => Change(client => client.DeleteAsync(path, isDirectory, cancellationToken));

    private Task Change(Func<RemoteHostClient, Task> action) => Run(async client =>
    {
        await action(client).ConfigureAwait(false);
        Reread();
        return true;
    });

    // Everything read so far may be out of date: each folder is read again, and the tree told where it differs.
    private void Reread()
    {
        foreach (var directory in _listed.Keys) _ = ReadFolderAsync(directory);
    }

    // One request to the host: counted as busy, its failure kept as the status (unless scoped to a single-file read so
    // broken Markdown images never hijack the Explorer's folder banner), and always an IOException for the caller.
    private async Task<T> Run<T>(Func<RemoteHostClient, Task<T>> action, bool reportRemoteErrorStatus = true)
    {
        if (Interlocked.Increment(ref _running) == 1) BusyChanged?.Invoke(this, true);
        try
        {
            var client = await ConnectAsync().WaitAsync(CallLimit).ConfigureAwait(false);
            Listen(client);
            var result = await action(client).WaitAsync(CallLimit).ConfigureAwait(false);
            if (reportRemoteErrorStatus) Status = null;
            return result;
        }
        catch (RemoteException e)
        {
            if (reportRemoteErrorStatus) Status = e.Message;
            throw new IOException(e.Message, e);
        }
        catch (Exception e) when (e is TimeoutException or ObjectDisposedException || (e is IOException && e is not RemoteFileTooLargeException))
        {
            Status = e is TimeoutException ? "The host did not answer in time." : e.Message;
            if (e is IOException) throw;
            throw new IOException(Status, e);
        }
        finally
        {
            if (Interlocked.Decrement(ref _running) == 0) BusyChanged?.Invoke(this, false);
        }
    }

    // Streaming transfer: only connection establishment is bounded by CallLimit; the stream itself runs until completion, error, or cancellation.
    private async Task RunStreamingAsync(Func<RemoteHostClient, Task> action, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _running) == 1) BusyChanged?.Invoke(this, true);
        try
        {
            var client = await ConnectAsync().WaitAsync(CallLimit, cancellationToken).ConfigureAwait(false);
            Listen(client);
            await action(client).ConfigureAwait(false);
            Status = null;
        }
        catch (RemoteException e)
        {
            Status = e.Message;
            throw new IOException(Status, e);
        }
        catch (Exception e) when (e is TimeoutException or ObjectDisposedException || (e is IOException && e is not RemoteFileTooLargeException))
        {
            Status = e is TimeoutException ? "The host did not answer in time." : e.Message;
            if (e is IOException) throw;
            throw new IOException(Status, e);
        }
        finally
        {
            if (Interlocked.Decrement(ref _running) == 0) BusyChanged?.Invoke(this, false);
        }
    }

    private static string ParentOf(string path)
    {
        var idx = path.LastIndexOfAny(['/', '\\']);
        if (idx < 0) return "";
        if (idx == 0) return path[..1];
        return path[..idx];
    }

    private async Task WatchOnHostAsync(string root)
    {
        try
        {
            var client = await ConnectAsync().ConfigureAwait(false);
            Listen(client);
            await client.WatchFolderAsync(root).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException) { /* asked again when the host is back */ }
    }

    private Task<RemoteHostClient> ConnectAsync() =>
        _runtime.Hosts.Find(_hostId) is not null
            ? _runtime.ConnectAsync(_hostId)
            : _runtime.ConnectCloudAsync(_hostId);

    private async Task RewatchAsync()
    {
        List<string> roots;
        lock (_gate)
        {
            roots =
            [
                .. _watchers.Select(w => w.Root)
                    .Concat(_treeWatchers.Select(w => w.Root))
                    .Concat(_fileWatchers.Select(w => w.ParentRoot))
                    .Distinct(StringComparer.Ordinal),
            ];
        }
        foreach (var root in roots) await WatchOnHostAsync(root).ConfigureAwait(false);
        // What changed while the host was away was never reported: everything watched is read again.
        foreach (var root in roots) OnFolderPathsChanged(root, null);
    }

    private void Listen(RemoteHostClient client)
    {
        RemoteHostClient? previous;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (ReferenceEquals(_listening, client)) return;
            previous = _listening;
            _listening = client;
        }
        previous?.FolderPathsChanged -= OnFolderPathsChanged;
        client.FolderPathsChanged += OnFolderPathsChanged;
    }

    private void Unlisten()
    {
        RemoteHostClient? previous;
        lock (_gate)
        {
            previous = _listening;
            _listening = null;
        }
        previous?.FolderPathsChanged -= OnFolderPathsChanged;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _runtime.StateChanged -= _onStateChanged;
        Unlisten();
        lock (_gate)
        {
            _watchers.Clear();
            _treeWatchers.Clear();
            _fileWatchers.Clear();
        }
        _listed.Clear();
        _reading.Clear();
    }

    private long _lastFolderRefreshTick;

    // The host says something under the folder changed: coalesce bursts and cap concurrent fs/list fan-out.
    private void OnFolderPathsChanged(string folder, IReadOnlyList<string>? changedPaths)
    {
        var now = Environment.TickCount64;
        var shouldRefreshListed = now - Interlocked.Read(ref _lastFolderRefreshTick) >= 250;
        if (shouldRefreshListed)
        {
            Interlocked.Exchange(ref _lastFolderRefreshTick, now);
            var directories = _listed.Keys.Where(d => IsUnder(folder, d)).Take(24).ToList();
            foreach (var directory in directories) _ = ReadFolderAsync(directory);
        }
        List<Action> callbacks;
        List<Action> fileCallbacks;
        lock (_gate)
        {
            callbacks = [.. _watchers.Where(w => w.Root == folder).Select(w => w.Changed)];
            fileCallbacks =
            [
                .. _fileWatchers
                    .Where(w => MatchesWatchedFile(w.Path, w.ParentRoot, folder, changedPaths))
                    .Select(w => w.Changed),
            ];
        }
        foreach (var callback in callbacks) callback();
        foreach (var callback in fileCallbacks) callback();
    }

    private static bool MatchesWatchedFile(
        string filePath,
        string parentRoot,
        string changedFolder,
        IReadOnlyList<string>? changedPaths)
    {
        if (!string.Equals(parentRoot, changedFolder, StringComparison.Ordinal) && !IsUnder(changedFolder, filePath))
        {
            return false;
        }
        if (changedPaths is not { Count: > 0 })
        {
            return true;
        }
        for (var i = 0; i < changedPaths.Count; i++)
        {
            if (IsSameRemotePath(filePath, changedPaths[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSameRemotePath(string a, string b)
    {
        var na = a.Replace('\\', '/').TrimEnd('/');
        var nb = b.Replace('\\', '/').TrimEnd('/');
        return string.Equals(na, nb, StringComparison.Ordinal)
            || (na.IndexOf(':') == 1 && nb.IndexOf(':') == 1 && string.Equals(na, nb, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class Removal(HostFileTree tree, string root, Action remove) : IDisposable
    {
        public void Dispose()
        {
            remove();
            bool last;
            lock (tree._gate)
            {
                last = tree._watchers.All(w => w.Root != root)
                    && tree._treeWatchers.All(w => w.Root != root)
                    && tree._fileWatchers.All(w => w.ParentRoot != root);
            }
            if (last)
            {
                // Prune cached directory listings under unwatched roots so _listed never grows unbounded across projects.
                foreach (var dir in tree._listed.Keys)
                {
                    if (IsUnder(root, dir)) tree._listed.TryRemove(dir, out _);
                }
                if (tree._runtime.ClientOf(tree._hostId) is { } client)
                {
                    _ = client.UnwatchFolderAsync(root).ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
                }
            }
        }
    }

    private sealed class FileChangeDebouncer : IDisposable
    {
        private readonly Action _callback;
        private readonly int _delayMs;
        private readonly Timer _timer;
        private readonly object _gate = new();
        private bool _disposed;

        public FileChangeDebouncer(Action callback, TimeSpan debounce)
        {
            _callback = callback;
            _delayMs = Math.Clamp((int)debounce.TotalMilliseconds, 150, 10_000);
            _timer = new Timer(static s => ((FileChangeDebouncer)s!).Fire(), this, Timeout.Infinite, Timeout.Infinite);
        }

        public void Trigger()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _timer.Change(_delayMs, Timeout.Infinite);
            }
        }

        private void Fire()
        {
            lock (_gate)
            {
                if (_disposed) return;
            }
            _callback();
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            _timer.Dispose();
        }
    }

    private sealed class FileWatchHandle(IDisposable removal, IDisposable debouncer) : IDisposable
    {
        public void Dispose()
        {
            removal.Dispose();
            debouncer.Dispose();
        }
    }

    private sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();
        public void Dispose() { }
    }
}

/// <summary>
/// For a project that is not on this computer, what reads its files and runs its git: an SSH host's tree (no git), or a
/// host that runs Octopus (both). The one place that knows which.
/// </summary>
public sealed class RemoteProjectAccess(Services.RemoteFiles ssh, RemoteClientRuntime runtime) : IDisposable
{
    private readonly ConcurrentDictionary<string, HostFileTree> _trees = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RemoteGitService> _git = new(StringComparer.Ordinal);
    private readonly Lock _hostsGate = new();
    private HashSet<string>? _knownPairedHosts;
    private int _subscribedHosts;
    private int _disposed;

    /// <summary>The tree of the machine the project is on; null for a project of this computer.</summary>
    public IRemoteFileTree? TreeOf(Project? project) =>
        project is null ? null
        : project.RemoteHost is { } host ? TreeOfHost(host)
        : project.SshHost is { } alias ? ssh.TreeFor(alias)
        : null;

    /// <summary>The git service of the project's host; null where git runs on this computer or not at all (an SSH host).</summary>
    public IGitService? GitOf(Project? project) => project?.RemoteHost is { } host ? GitOfHost(host) : null;

    /// <summary>The one tree of a host that runs Octopus: what it has read and what it watches is shared by all who ask.</summary>
    public HostFileTree TreeOfHost(string hostId)
    {
        EnsureHostsSubscribed();
        return _trees.GetOrAdd(hostId, id => new HostFileTree(runtime, id));
    }

    public RemoteGitService GitOfHost(string hostId)
    {
        EnsureHostsSubscribed();
        return _git.GetOrAdd(hostId, id => new RemoteGitService(runtime, id));
    }

    /// <summary>Removes and disposes cached file tree and git state for <paramref name="hostId"/> when that host is removed.</summary>
    public void EvictHost(string hostId)
    {
        if (string.IsNullOrEmpty(hostId)) return;
        if (_trees.TryRemove(hostId, out var tree))
        {
            tree.Dispose();
        }
        _git.TryRemove(hostId, out _);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (Volatile.Read(ref _subscribedHosts) != 0)
        {
            runtime.Hosts.Changed -= OnPairedHostsChanged;
        }
        foreach (var hostId in _trees.Keys)
        {
            if (_trees.TryRemove(hostId, out var tree))
            {
                tree.Dispose();
            }
        }
        _git.Clear();
    }

    private void EnsureHostsSubscribed()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.Exchange(ref _subscribedHosts, 1) != 0) return;
        lock (_hostsGate)
        {
            _knownPairedHosts = new HashSet<string>(runtime.Hosts.Peers.Select(p => p.Id), StringComparer.Ordinal);
        }
        runtime.Hosts.Changed += OnPairedHostsChanged;
    }

    private void OnPairedHostsChanged()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var current = new HashSet<string>(runtime.Hosts.Peers.Select(p => p.Id), StringComparer.Ordinal);
        List<string>? removed = null;
        lock (_hostsGate)
        {
            if (_knownPairedHosts is not null)
            {
                foreach (var previous in _knownPairedHosts)
                {
                    if (!current.Contains(previous))
                    {
                        (removed ??= []).Add(previous);
                    }
                }
            }
            _knownPairedHosts = current;
        }
        if (removed is not null)
        {
            foreach (var hostId in removed)
            {
                EvictHost(hostId);
            }
        }
    }

    public string HostName(string hostId) => runtime.HostName(hostId);

    public bool IsCloudHost(string hostId) => runtime.IsCloudHost(hostId);

    /// <summary>What names the machine in the copies' cache folder: the ssh alias, or the host's device id.</summary>
    public static string? MachineOf(Project? project) => project?.RemoteHost ?? project?.SshHost;

    /// <summary>
    /// The machine a file of the project lives on, by its path: a branch workspace of a local project on another
    /// computer (design/27) claims the files under its folder there; otherwise the project's own machine.
    /// </summary>
    public static string? MachineOf(Project? project, string remotePath) =>
        DeviceWorkspaceOf(project, remotePath)?.Device?.HostId ?? MachineOf(project);

    /// <summary>The tree a file of the project is read from and written to (see <see cref="MachineOf(Project?, string)"/>).</summary>
    public IRemoteFileTree? TreeOf(Project? project, string remotePath) =>
        DeviceWorkspaceOf(project, remotePath)?.Device is { } device ? TreeOfHost(device.HostId) : TreeOf(project);

    private static ProjectWorkspace? DeviceWorkspaceOf(Project? project, string remotePath)
    {
        if (project is null || !ProjectLocation.IsOnThisComputer(project) || string.IsNullOrEmpty(remotePath)) return null;
        var trimmedRemote = remotePath.TrimEnd('/', '\\');
        foreach (var workspace in project.Workspaces)
        {
            if (!workspace.IsOnOtherDevice() || string.IsNullOrEmpty(workspace.Path)) continue;
            var root = workspace.Path.TrimEnd('/', '\\');
            if (root.Length == 0) continue;
            if (string.Equals(trimmedRemote, root, StringComparison.Ordinal)
                || (trimmedRemote.Length > root.Length
                    && trimmedRemote.StartsWith(root, StringComparison.Ordinal)
                    && trimmedRemote[root.Length] is '/' or '\\'))
            {
                return workspace;
            }
        }
        return null;
    }
}
