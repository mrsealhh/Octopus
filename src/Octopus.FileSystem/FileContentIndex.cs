namespace Octopus.FileSystem;

internal sealed class FileContentIndex(TimeProvider timeProvider) : IDisposable
{
    private static readonly StringComparison PathComparison =
        PathGlob.PlatformIgnoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly StringComparer PathComparer =
        PathGlob.PlatformIgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Lock _gate = new();
    private Workspace? _workspace;
    private bool _disposed;

    public bool IsReady(string root) => GetWorkspace(root)?.IsReady == true;

    public List<string>? FindCandidates(string root, string query, CancellationToken cancellationToken) =>
        GetWorkspace(root)?.FindCandidates(query, cancellationToken);

    private Workspace? GetWorkspace(string root) =>
        RepoFileWatcher.NormalizeRoot(root) is { } normalized
        && Volatile.Read(ref _workspace) is { } workspace
        && string.Equals(workspace.Root, normalized, PathComparison)
            ? workspace
            : null;

    public void Warm(string root)
    {
        if (RepoFileWatcher.NormalizeRoot(root) is not { } normalized) return;
        lock (_gate)
        {
            if (_disposed) return;
            if (_workspace is null || !string.Equals(_workspace.Root, normalized, PathComparison))
            {
                _workspace?.Dispose();
                _workspace = new Workspace(normalized, timeProvider);
            }
            _workspace.Warm();
        }
    }

    public void PathReplaced(string path) => Volatile.Read(ref _workspace)?.PathReplaced(path);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _workspace?.Dispose();
            _workspace = null;
        }
    }

    private sealed class Workspace : IDisposable
    {
        private const int MinimumFiles = 256;
        private const int MaximumFiles = 80_000;
        private const int MaxIncrementalAdditions = 2048;
        private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(5);
        private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly HashSet<IndexedFile> _dirty = [];
        private readonly HashSet<IndexedFile> _mutatedDuringQuery = [];
        private readonly TimeProvider _timeProvider;
        private readonly IDisposable? _watcher;
        private Snapshot? _snapshot;
        private int _generation;
        private int _activeQueries;
        private bool _building;
        private bool _refreshing;
        private bool _outsideSizeLimit;
        private bool _unreliable;
        private bool _disposed;

        public Workspace(string normalizedRoot, TimeProvider timeProvider)
        {
            Root = normalizedRoot;
            _timeProvider = timeProvider;
            _watcher = RepoFileWatcher.TrySubscribe(normalizedRoot, OnRepoEvent, OnRepoError, includeChanged: true);
        }

        public string Root { get; }

        public bool IsReady
        {
            get
            {
                lock (_gate) return CurrentSnapshot is not null;
            }
        }

        private Snapshot? CurrentSnapshot => _snapshot is { } snapshot && _timeProvider.GetElapsedTime(snapshot.CreatedAt) < SnapshotLifetime
            ? snapshot : null;

        private void OnRepoEvent(RepoFileEvent fileEvent)
        {
            switch (fileEvent.Kind)
            {
                case RepoFileChangeKind.Changed:
                    OnFileChanged(fileEvent.FullPath);
                    break;
                case RepoFileChangeKind.Created:
                    OnFileCreated(fileEvent.FullPath);
                    break;
                case RepoFileChangeKind.Deleted:
                    OnFileDeleted(fileEvent.FullPath);
                    break;
                case RepoFileChangeKind.Renamed:
                    OnFileRenamed(fileEvent.OldFullPath, fileEvent.FullPath);
                    break;
            }
        }

        private void OnRepoError(Exception? exception) =>
            Invalidate(exception is not InternalBufferOverflowException);

        public List<string>? FindCandidates(string query, CancellationToken cancellationToken)
        {
            Snapshot? snapshot;
            IndexedFile[]? addedSnapshot;
            int generation;
            lock (_gate)
            {
                snapshot = CurrentSnapshot;
                if (snapshot is null) return null;
                generation = _generation;
                addedSnapshot = snapshot.AddedFiles.Count > 0 ? [.. snapshot.AddedFiles] : null;
                _activeQueries++;
            }

            try
            {
                var bits = ContentTrigrams.QueryBits(query);
                var candidates = new List<string>();
                foreach (var file in snapshot.BaseFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!file.IsDeleted && ContentTrigrams.MightContain(file.Filter, bits))
                    {
                        candidates.Add(file.Path);
                    }
                }
                if (addedSnapshot is not null)
                {
                    foreach (var file in addedSnapshot)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!file.IsDeleted && ContentTrigrams.MightContain(file.Filter, bits))
                        {
                            candidates.Add(file.Path);
                        }
                    }
                }

                IndexedFile[]? mutated;
                lock (_gate)
                {
                    if (generation != _generation || !ReferenceEquals(snapshot, _snapshot)) return null;
                    mutated = _mutatedDuringQuery.Count > 0 ? [.. _mutatedDuringQuery] : null;
                }

                if (mutated is not null)
                {
                    var seen = new HashSet<string>(candidates, PathComparer);
                    foreach (var file in mutated)
                    {
                        if (!file.IsDeleted && seen.Add(file.Path))
                        {
                            candidates.Add(file.Path);
                        }
                    }
                }

                return candidates;
            }
            finally
            {
                lock (_gate)
                {
                    _activeQueries--;
                    if (_activeQueries == 0) _mutatedDuringQuery.Clear();
                }
            }
        }

        public void Warm()
        {
            lock (_gate)
            {
                if (_disposed || _unreliable || _watcher is null || _outsideSizeLimit || _building) return;
                if (CurrentSnapshot is not null) return;
                if (_snapshot is not null)
                {
                    _snapshot = null;
                    _dirty.Clear();
                }
                _building = true;
                var generation = _generation;
                var cancellationToken = _stop.Token;
                _ = Task.Run(() => Build(generation, cancellationToken));
            }
        }

        private void Build(int generation, CancellationToken cancellationToken)
        {
            try
            {
                var files = FileSearchService.EnumerateContentFiles(Root, cancellationToken).Take(MaximumFiles + 1).ToArray();
                if (files.Length is < MinimumFiles or > MaximumFiles)
                {
                    lock (_gate) _outsideSizeLimit = _generation == generation;
                    return;
                }

                var ordered = new IndexedFile[files.Length];
                var byPath = new Dictionary<string, IndexedFile?>(files.Length, PathComparer);
                var directories = new HashSet<string>(PathComparer);
                for (var i = 0; i < files.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != Volatile.Read(ref _generation)) return;
                    var (path, isLink) = files[i];
                    var entry = new IndexedFile(path, isLink ? null : ContentTrigrams.ReadFilter(path));
                    ordered[i] = entry;
                    if (!isLink && !byPath.TryAdd(path, entry))
                    {
                        // Two distinct files collided under case-insensitive comparison (e.g. a case-sensitive macOS
                        // volume): mark the key ambiguous so edits safely fall back to full invalidation.
                        byPath[path] = null;
                    }
                    RecordParentDirectories(directories, path);
                }
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        _snapshot = new Snapshot(_timeProvider.GetTimestamp(), ordered, byPath, directories);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_gate) _building = false;
            }
        }

        public void PathReplaced(string path)
        {
            if (_watcher is null || string.IsNullOrWhiteSpace(path)) return;
            if (IsIgnoredPath(path)) return;
            UpdateOrAddFile(path, allowDirectoryInvalidation: true);
        }

        private void OnFileCreated(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || IsIgnoredPath(path)) return;
            UpdateOrAddFile(path, allowDirectoryInvalidation: true);
        }

        private void OnFileChanged(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || IsIgnoredPath(path)) return;
            UpdateOrAddFile(path, allowDirectoryInvalidation: false);
        }

        private void OnFileDeleted(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || IsIgnoredPath(path)) return;
            RemoveTrackedPath(path);
        }

        private void OnFileRenamed(string? oldPath, string newPath)
        {
            if (!string.IsNullOrWhiteSpace(oldPath) && !IsIgnoredPath(oldPath))
            {
                RemoveTrackedPath(oldPath);
            }
            if (!string.IsNullOrWhiteSpace(newPath) && !IsIgnoredPath(newPath))
            {
                UpdateOrAddFile(newPath, allowDirectoryInvalidation: true);
            }
        }

        private void UpdateOrAddFile(string path, bool allowDirectoryInvalidation)
        {
            // Fast path: path is already tracked in the active snapshot (common for saves and atomic temp-file renames).
            var needsProbe = false;
            lock (_gate)
            {
                if (_disposed) return;
                if (_building)
                {
                    InvalidateLocked();
                    return;
                }
                var snapshot = CurrentSnapshot;
                if (snapshot is null)
                {
                    if (_snapshot is not null)
                    {
                        _snapshot = null;
                        _dirty.Clear();
                    }
                    if (_outsideSizeLimit) _outsideSizeLimit = false;
                    return;
                }

                if (snapshot.ByPath.TryGetValue(path, out var existing))
                {
                    if (existing is null)
                    {
                        InvalidateLocked();
                        return;
                    }
                    MarkDirtyLocked(existing);
                    return;
                }

                needsProbe = true;
            }

            if (!needsProbe) return;

            var kind = ProbePathKind(path);
            if (kind == PathKind.Missing)
            {
                // Transient atomic-save temp file already renamed or deleted before we inspected it.
                return;
            }
            if (kind == PathKind.Directory)
            {
                if (allowDirectoryInvalidation && IsNonEmptyDirectory(path))
                {
                    Invalidate();
                }
                return;
            }

            lock (_gate)
            {
                if (_disposed) return;
                if (_building)
                {
                    InvalidateLocked();
                    return;
                }
                var snapshot = CurrentSnapshot;
                if (snapshot is null) return;

                if (snapshot.ByPath.TryGetValue(path, out var existing))
                {
                    if (existing is null)
                    {
                        InvalidateLocked();
                        return;
                    }
                    MarkDirtyLocked(existing);
                    return;
                }

                if (snapshot.AddedFiles.Count >= MaxIncrementalAdditions
                    || snapshot.BaseFiles.Length + snapshot.AddedFiles.Count >= MaximumFiles)
                {
                    InvalidateLocked();
                    return;
                }

                var isLink = kind == PathKind.Symlink;
                var added = new IndexedFile(path, null);
                snapshot.AddedFiles.Add(added);
                if (!isLink)
                {
                    snapshot.ByPath[path] = added;
                }
                RecordParentDirectories(snapshot.Directories, path);
                if (!isLink)
                {
                    MarkDirtyLocked(added);
                }
                else if (_activeQueries > 0)
                {
                    _mutatedDuringQuery.Add(added);
                }
            }
        }

        private void RemoveTrackedPath(string path)
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (_building)
                {
                    InvalidateLocked();
                    return;
                }
                var snapshot = CurrentSnapshot;
                if (snapshot is null)
                {
                    if (_snapshot is not null)
                    {
                        _snapshot = null;
                        _dirty.Clear();
                    }
                    if (_outsideSizeLimit) _outsideSizeLimit = false;
                    return;
                }

                if (snapshot.ByPath.TryGetValue(path, out var existing))
                {
                    if (existing is null)
                    {
                        InvalidateLocked();
                        return;
                    }
                    existing.IsDeleted = true;
                    existing.Filter = null;
                    snapshot.ByPath.Remove(path);
                    _dirty.Remove(existing);
                    return;
                }

                if (snapshot.Directories.Contains(path))
                {
                    InvalidateLocked();
                }
            }
        }

        private void MarkDirtyLocked(IndexedFile entry)
        {
            entry.IsDeleted = false;
            entry.Filter = null;
            _dirty.Add(entry);
            if (_activeQueries > 0)
            {
                _mutatedDuringQuery.Add(entry);
            }
            if (!_refreshing)
            {
                _refreshing = true;
                var cancellationToken = _stop.Token;
                _ = Task.Run(() => RefreshChangedFiles(cancellationToken));
            }
        }

        private bool IsIgnoredPath(string path)
        {
            string relativePath;
            try
            {
                relativePath = Path.GetRelativePath(Root, path);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return true;
            }
            var relative = relativePath.AsSpan();
            if (relative is ".." or "." || Path.IsPathRooted(relative)) return true;
            var split = relative.IndexOfAny(Separators);
            while (split >= 0)
            {
                var directory = relative[..split];
                if (directory is ".." || FileSearchService.IsSkippedDirectory(directory)) return true;
                relative = relative[(split + 1)..];
                split = relative.IndexOfAny(Separators);
            }
            return FileSearchService.IsSkippedDirectory(relative) && Directory.Exists(path);
        }

        private void RecordParentDirectories(HashSet<string> directories, string filePath)
        {
            var current = Path.GetDirectoryName(filePath);
            while (!string.IsNullOrEmpty(current) && !string.Equals(current, Root, PathComparison))
            {
                if (!directories.Add(current)) break;
                var parent = Path.GetDirectoryName(current);
                if (string.Equals(parent, current, PathComparison)) break;
                current = parent;
            }
        }

        private enum PathKind : byte
        {
            Missing,
            RegularFile,
            Symlink,
            Directory,
        }

        private static PathKind ProbePathKind(string path)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0) return PathKind.Directory;
                if ((attributes & FileAttributes.ReparsePoint) != 0) return PathKind.Symlink;
                return PathKind.RegularFile;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return PathKind.Missing;
            }
        }

        private static bool IsNonEmptyDirectory(string path)
        {
            try
            {
                return Directory.EnumerateFileSystemEntries(path).Any();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        private void RefreshChangedFiles(CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    IndexedFile[] dirty;
                    Snapshot snapshot;
                    lock (_gate)
                    {
                        if (_disposed || _snapshot is not { } current || _dirty.Count == 0)
                        {
                            _refreshing = false;
                            return;
                        }
                        snapshot = current;
                        dirty = [.. _dirty];
                        _dirty.Clear();
                    }
                    foreach (var file in dirty)
                    {
                        if (cancellationToken.IsCancellationRequested) break;
                        if (file.IsDeleted) continue;

                        var kind = ProbePathKind(file.Path);
                        if (kind == PathKind.Missing)
                        {
                            lock (_gate)
                            {
                                if (_disposed || !ReferenceEquals(snapshot, _snapshot)) break;
                                if (!_dirty.Contains(file))
                                {
                                    file.IsDeleted = true;
                                    file.Filter = null;
                                    if (snapshot.ByPath.TryGetValue(file.Path, out var mapped) && ReferenceEquals(mapped, file))
                                    {
                                        snapshot.ByPath.Remove(file.Path);
                                    }
                                }
                            }
                            continue;
                        }
                        if (kind == PathKind.Directory)
                        {
                            Invalidate();
                            break;
                        }

                        var filter = kind == PathKind.Symlink ? null : ContentTrigrams.ReadFilter(file.Path);
                        lock (_gate)
                        {
                            if (_disposed || !ReferenceEquals(snapshot, _snapshot)) break;
                            if (!_dirty.Contains(file) && !file.IsDeleted) file.Filter = filter;
                        }
                    }
                }
                lock (_gate) _refreshing = false;
            }
            catch (Exception)
            {
                lock (_gate)
                {
                    _refreshing = false;
                    InvalidateLocked();
                }
            }
        }

        private void Invalidate(bool unreliable = false)
        {
            lock (_gate)
            {
                InvalidateLocked(unreliable);
            }
        }

        private void InvalidateLocked(bool unreliable = false)
        {
            _snapshot = null;
            _outsideSizeLimit = false;
            _unreliable |= unreliable;
            _dirty.Clear();
            _mutatedDuringQuery.Clear();
            _generation++;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                InvalidateLocked();
                _stop.Cancel();
                _stop.Dispose();
            }
            _watcher?.Dispose();
        }

        private sealed class Snapshot(
            long createdAt,
            IndexedFile[] baseFiles,
            Dictionary<string, IndexedFile?> byPath,
            HashSet<string> directories)
        {
            public long CreatedAt { get; } = createdAt;
            public IndexedFile[] BaseFiles { get; } = baseFiles;
            public List<IndexedFile> AddedFiles { get; } = [];
            public Dictionary<string, IndexedFile?> ByPath { get; } = byPath;
            public HashSet<string> Directories { get; } = directories;
        }

        private sealed class IndexedFile(string path, ulong[]? filter)
        {
            private volatile ulong[]? _filter = filter;
            private volatile bool _isDeleted;
            public string Path { get; } = path;
            public ulong[]? Filter { get => _filter; set => _filter = value; }
            public bool IsDeleted { get => _isDeleted; set => _isDeleted = value; }
        }
    }
}
