using Octopus.App.Services;
using Octopus.FileSystem;
using Octopus.Remote.Protocol;

namespace Octopus.App.Explorer.Files;

/// <summary>Snapshot of an in-flight upload or local copy batch, suitable for direct UI progress display.</summary>
public sealed record FileUploadProgress(
    string CurrentFileName,
    int CompletedFiles,
    int TotalFiles,
    long CurrentFileBytes,
    long CurrentFileTotalBytes,
    long TotalTransferredBytes,
    long TotalBytes,
    bool IsScanning = false)
{
    public double Fraction =>
        TotalBytes > 0 ? Math.Clamp((double)TotalTransferredBytes / TotalBytes, 0, 1)
        : TotalFiles > 0 ? Math.Clamp((double)CompletedFiles / TotalFiles, 0, 1)
        : 0;
}

/// <summary>One file that failed to transfer during an upload batch.</summary>
public sealed record FileUploadFailure(string LocalPath, string TargetPath, string Message);

/// <summary>Outcome of <see cref="FileUploadService.UploadAsync"/>.</summary>
public sealed record FileUploadResult(
    int UploadedCount,
    int CreatedDirectoryCount,
    int SkippedCount,
    int TotalFiles,
    IReadOnlyList<FileUploadFailure> Failures,
    IReadOnlyList<string> AffectedDirectories,
    IReadOnlyList<string> TopLevelTargetPaths,
    bool WasCancelled);

/// <summary>
/// Recursively plans and streams local files and folders into an <see cref="IFileTreeService"/> (local disk,
/// Octopus Cloud / remote host, or SSH host) with conflict resolution, throttled progress, and cancellation.
/// </summary>
public sealed class FileUploadService
{
    private const long ProgressThrottleMs = 60;
    private const int MaxAutoRenameAttempts = 1000;
    private const int MaxRecursionDepth = 64;
    private const int MaxPlannedEntries = 100_000;

    internal sealed record PlannedDirectory(string Path, int TopLevelIndex);

    internal sealed record PlannedFile(
        string LocalPath,
        string TargetPath,
        string TargetDirectory,
        string DisplayName,
        long Size,
        int TopLevelIndex,
        bool IsTopLevelFile);

    internal sealed record UploadPlan(
        IReadOnlyList<PlannedDirectory> Directories,
        IReadOnlyList<PlannedFile> Files,
        IReadOnlyList<string> InitialTopLevelTargets,
        IReadOnlyList<FileUploadFailure> ScanFailures,
        long TotalBytes);

    internal static bool IsWindowsPath(string path) =>
        (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        || path.StartsWith(@"\\", StringComparison.Ordinal)
        || (path.Contains('\\', StringComparison.Ordinal) && !path.Contains('/', StringComparison.Ordinal));

    /// <summary>
    /// Scans <paramref name="localPaths"/> and builds a transfer plan targeting <paramref name="targetDirectory"/>.
    /// Throws <see cref="InvalidOperationException"/> when a local copy would overwrite a file with itself or copy
    /// a folder into one of its own descendants.
    /// </summary>
    internal static UploadPlan BuildPlan(
        IReadOnlyList<string> localPaths,
        string targetDirectory,
        bool isRemote,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var isRemoteWindows = isRemote && IsWindowsPath(targetDirectory);
        var directories = new List<PlannedDirectory>();
        var seenDirs = new HashSet<string>(PathComparerFor(isRemote, isRemoteWindows));
        var files = new List<PlannedFile>();
        var topLevelTargets = new List<string>();
        var scanFailures = new List<FileUploadFailure>();
        long totalBytes = 0;
        var entryCount = 0;
        var entryCapReported = false;

        var normalizedTarget = isRemote ? NormalizeRemoteTarget(targetDirectory, isRemoteWindows) : Path.GetFullPath(targetDirectory);
        var seenInputs = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        foreach (var raw in localPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (entryCount >= MaxPlannedEntries)
            {
                if (!entryCapReported)
                {
                    entryCapReported = true;
                    scanFailures.Add(new FileUploadFailure(raw, targetDirectory, $"Upload exceeds maximum limit of {MaxPlannedEntries} entries."));
                }
                break;
            }
            string fullLocal;
            try { fullLocal = Path.GetFullPath(raw); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                scanFailures.Add(new FileUploadFailure(raw, targetDirectory, e.Message));
                continue;
            }
            if (!seenInputs.Add(fullLocal)) continue;

            if (File.Exists(fullLocal))
            {
                var name = Path.GetFileName(fullLocal);
                if (string.IsNullOrEmpty(name)) continue;
                var targetFile = Join(normalizedTarget, name, isRemote, isRemoteWindows);
                if (!isRemote && PathsEqualLocal(fullLocal, targetFile))
                {
                    throw new InvalidOperationException("SELF_COPY");
                }
                long size;
                try { size = new FileInfo(fullLocal).Length; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    scanFailures.Add(new FileUploadFailure(fullLocal, targetFile, e.Message));
                    continue;
                }
                var topIndex = topLevelTargets.Count;
                topLevelTargets.Add(targetFile);
                files.Add(new PlannedFile(fullLocal, targetFile, normalizedTarget, name, size, topIndex, IsTopLevelFile: true));
                totalBytes += size;
                entryCount++;
            }
            else if (Directory.Exists(fullLocal))
            {
                var trimmedLocal = Path.TrimEndingDirectorySeparator(fullLocal);
                var dirName = Path.GetFileName(trimmedLocal);
                if (string.IsNullOrEmpty(dirName)) continue;
                var targetRootDir = Join(normalizedTarget, dirName, isRemote, isRemoteWindows);
                if (!isRemote && (PathsEqualLocal(trimmedLocal, targetRootDir) || IsDescendantLocal(trimmedLocal, normalizedTarget)))
                {
                    throw new InvalidOperationException("SELF_COPY");
                }
                var topIndex = topLevelTargets.Count;
                topLevelTargets.Add(targetRootDir);
                if (seenDirs.Add(targetRootDir))
                {
                    directories.Add(new PlannedDirectory(targetRootDir, topIndex));
                    entryCount++;
                }
                ScanDirectoryRecursive(
                    trimmedLocal,
                    targetRootDir,
                    dirName,
                    topIndex,
                    isRemote,
                    isRemoteWindows,
                    depth: 0,
                    directories,
                    seenDirs,
                    files,
                    scanFailures,
                    ref totalBytes,
                    ref entryCount,
                    ref entryCapReported,
                    cancellationToken);
            }
            else
            {
                scanFailures.Add(new FileUploadFailure(fullLocal, targetDirectory, $"Source path not found: {fullLocal}"));
            }
        }

        return new UploadPlan(directories, files, topLevelTargets, scanFailures, totalBytes);
    }

    private static void ScanDirectoryRecursive(
        string localDir,
        string targetDir,
        string displayPrefix,
        int topLevelIndex,
        bool isRemote,
        bool isRemoteWindows,
        int depth,
        List<PlannedDirectory> directories,
        HashSet<string> seenDirs,
        List<PlannedFile> files,
        List<FileUploadFailure> scanFailures,
        ref long totalBytes,
        ref int entryCount,
        ref bool entryCapReported,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (depth >= MaxRecursionDepth)
        {
            scanFailures.Add(new FileUploadFailure(localDir, targetDir, $"Directory nesting exceeds maximum depth of {MaxRecursionDepth}."));
            return;
        }

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(localDir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            scanFailures.Add(new FileUploadFailure(localDir, targetDir, e.Message));
            return;
        }

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entryCount >= MaxPlannedEntries)
            {
                if (!entryCapReported)
                {
                    entryCapReported = true;
                    scanFailures.Add(new FileUploadFailure(localDir, targetDir, $"Upload exceeds maximum limit of {MaxPlannedEntries} entries."));
                }
                return;
            }

            var name = Path.GetFileName(entry);
            if (string.IsNullOrEmpty(name)) continue;

            FileAttributes attrs;
            try { attrs = File.GetAttributes(entry); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                scanFailures.Add(new FileUploadFailure(entry, Join(targetDir, name, isRemote, isRemoteWindows), e.Message));
                continue;
            }

            // Skip symlinks/junctions (both files and directories) and device nodes.
            if (attrs.HasFlag(FileAttributes.ReparsePoint) || attrs.HasFlag(FileAttributes.Device))
            {
                continue;
            }

            if (attrs.HasFlag(FileAttributes.Directory))
            {
                var childTargetDir = Join(targetDir, name, isRemote, isRemoteWindows);
                if (seenDirs.Add(childTargetDir))
                {
                    directories.Add(new PlannedDirectory(childTargetDir, topLevelIndex));
                    entryCount++;
                }
                ScanDirectoryRecursive(
                    entry,
                    childTargetDir,
                    displayPrefix + "/" + name,
                    topLevelIndex,
                    isRemote,
                    isRemoteWindows,
                    depth + 1,
                    directories,
                    seenDirs,
                    files,
                    scanFailures,
                    ref totalBytes,
                    ref entryCount,
                    ref entryCapReported,
                    cancellationToken);
            }
            else
            {
                var childTargetFile = Join(targetDir, name, isRemote, isRemoteWindows);
                long size;
                try
                {
                    var info = new FileInfo(entry);
                    if (info.LinkTarget is not null || !info.Exists || info.Attributes.HasFlag(FileAttributes.Device))
                    {
                        continue;
                    }
                    size = info.Length;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    scanFailures.Add(new FileUploadFailure(entry, childTargetFile, e.Message));
                    continue;
                }
                files.Add(new PlannedFile(entry, childTargetFile, targetDir, displayPrefix + "/" + name, size, topLevelIndex, IsTopLevelFile: false));
                totalBytes += size;
                entryCount++;
            }
        }
    }

    /// <summary>
    /// Streams all files and subdirectories from <paramref name="localPaths"/> into <paramref name="targetDirectory"/>.
    /// </summary>
    public async Task<FileUploadResult> UploadAsync(
        IReadOnlyList<string> localPaths,
        string targetDirectory,
        IFileTreeService targetTree,
        bool isRemote,
        Func<string, string, bool, Task<FileConflictDecision>> resolveConflict,
        IProgress<FileUploadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(localPaths);
        ArgumentNullException.ThrowIfNull(targetTree);
        ArgumentNullException.ThrowIfNull(resolveConflict);

        progress?.Report(new FileUploadProgress("", 0, 0, 0, 0, 0, 0, IsScanning: true));

        UploadPlan plan;
        try
        {
            plan = await Task.Run(() => BuildPlan(localPaths, targetDirectory, isRemote, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new FileUploadResult(0, 0, 0, 0, [], [], [], WasCancelled: true);
        }

        var isRemoteWindows = isRemote && IsWindowsPath(targetDirectory);
        var failures = new List<FileUploadFailure>(plan.ScanFailures);
        var dirComparer = PathComparerFor(isRemote, isRemoteWindows);
        var affectedDirs = new HashSet<string>(dirComparer);
        var newlyCreatedDirs = new HashSet<string>(dirComparer);
        var collidingDirs = new HashSet<string>(dirComparer);
        var existingEntriesByDir = new Dictionary<string, Dictionary<string, bool>?>(dirComparer);
        var topLevelTargets = new List<string>(plan.InitialTopLevelTargets);
        var topLevelSucceeded = new bool[topLevelTargets.Count];
        var createdDirs = 0;
        var uploadedCount = 0;
        var skippedCount = 0;
        var wasCancelled = false;

        List<string> BuildSucceededTopLevelTargets()
        {
            var succeeded = new List<string>();
            for (var idx = 0; idx < topLevelTargets.Count; idx++)
            {
                if (topLevelSucceeded[idx])
                {
                    succeeded.Add(topLevelTargets[idx]);
                }
            }
            return succeeded;
        }

        if (plan.Directories.Count == 0 && plan.Files.Count == 0)
        {
            return new FileUploadResult(0, 0, 0, 0, failures, [], [], WasCancelled: false);
        }

        // Create directories top-down first (preserving empty folders). Any child of a freshly created directory is
        // guaranteed not to exist yet, avoiding redundant ExistsAsync round-trips across nested trees.
        foreach (var plannedDir in plan.Directories)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                break;
            }
            var dir = plannedDir.Path;
            var parent = ParentOf(dir, isRemote, isRemoteWindows);
            if (collidingDirs.Contains(parent))
            {
                collidingDirs.Add(dir);
                continue;
            }
            var dirName = EffectiveFileName(dir, isRemote, isRemoteWindows);
            try
            {
                var knownMissing = newlyCreatedDirs.Contains(parent);
                if (knownMissing)
                {
                    await targetTree.CreateDirectoryQuietAsync(dir, cancellationToken).ConfigureAwait(false);
                    newlyCreatedDirs.Add(dir);
                    createdDirs++;
                    if (plannedDir.TopLevelIndex >= 0 && plannedDir.TopLevelIndex < topLevelSucceeded.Length)
                    {
                        topLevelSucceeded[plannedDir.TopLevelIndex] = true;
                    }
                    if (existingEntriesByDir.TryGetValue(parent, out var parentEntries) && parentEntries is not null)
                    {
                        parentEntries[dirName] = true;
                    }
                    affectedDirs.Add(parent);
                    affectedDirs.Add(dir);
                    continue;
                }

                if (existingEntriesByDir.TryGetValue(parent, out var cachedParentEntries) && cachedParentEntries is not null)
                {
                    if (cachedParentEntries.TryGetValue(dirName, out var existingIsDir))
                    {
                        if (!existingIsDir)
                        {
                            collidingDirs.Add(dir);
                            failures.Add(new FileUploadFailure(dir, dir, $"Cannot create folder '{dirName}': a file with the same name already exists."));
                            continue;
                        }
                    }
                    else
                    {
                        await targetTree.CreateDirectoryQuietAsync(dir, cancellationToken).ConfigureAwait(false);
                        newlyCreatedDirs.Add(dir);
                        cachedParentEntries[dirName] = true;
                        createdDirs++;
                        if (plannedDir.TopLevelIndex >= 0 && plannedDir.TopLevelIndex < topLevelSucceeded.Length)
                        {
                            topLevelSucceeded[plannedDir.TopLevelIndex] = true;
                        }
                    }
                    affectedDirs.Add(parent);
                    affectedDirs.Add(dir);
                    continue;
                }

                var dirExists = await targetTree.ExistsAsync(dir, cancellationToken).ConfigureAwait(false);
                if (!dirExists)
                {
                    await targetTree.CreateDirectoryQuietAsync(dir, cancellationToken).ConfigureAwait(false);
                    newlyCreatedDirs.Add(dir);
                    createdDirs++;
                    if (plannedDir.TopLevelIndex >= 0 && plannedDir.TopLevelIndex < topLevelSucceeded.Length)
                    {
                        topLevelSucceeded[plannedDir.TopLevelIndex] = true;
                    }
                }
                else
                {
                    var listedParent = await targetTree.ListDirectoryAsync(parent, cancellationToken).ConfigureAwait(false);
                    if (listedParent is not null)
                    {
                        var parentMap = ToEntryMap(listedParent, dirComparer);
                        existingEntriesByDir[parent] = parentMap;
                        if (parentMap.TryGetValue(dirName, out var existingIsDir) && !existingIsDir)
                        {
                            collidingDirs.Add(dir);
                            failures.Add(new FileUploadFailure(dir, dir, $"Cannot create folder '{dirName}': a file with the same name already exists."));
                            continue;
                        }
                    }
                    else
                    {
                        existingEntriesByDir[parent] = null;
                    }
                }
                affectedDirs.Add(parent);
                affectedDirs.Add(dir);
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                break;
            }
            catch (Exception e)
            {
                failures.Add(new FileUploadFailure(dir, dir, e.Message));
                collidingDirs.Add(dir);
                if (isRemote && IsTransportFailure(e))
                {
                    return new FileUploadResult(uploadedCount, createdDirs, skippedCount, plan.Files.Count, failures, [.. affectedDirs], BuildSucceededTopLevelTargets(), WasCancelled: false);
                }
            }
        }

        // Count files per target directory so existing multi-file directories can be listed once (1 RTT) instead of
        // issuing one ExistsAsync round-trip per file.
        var fileCountByDir = new Dictionary<string, int>(dirComparer);
        foreach (var f in plan.Files)
        {
            fileCountByDir[f.TargetDirectory] = fileCountByDir.TryGetValue(f.TargetDirectory, out var count) ? count + 1 : 1;
        }

        FileConflictAction? rememberedAction = null;
        long bytesCompleted = 0;
        var totalFiles = plan.Files.Count;
        var totalBytes = plan.TotalBytes;

        for (var i = 0; i < plan.Files.Count && !wasCancelled; i++)
        {
            var file = plan.Files[i];
            if (cancellationToken.IsCancellationRequested)
            {
                wasCancelled = true;
                break;
            }
            if (collidingDirs.Contains(file.TargetDirectory))
            {
                continue;
            }

            var effectiveTarget = file.TargetPath;
            var fileName = Path.GetFileName(file.LocalPath);
            try
            {
                Dictionary<string, bool>? dirEntries = null;
                bool exists;
                var existingIsDirectory = false;
                if (newlyCreatedDirs.Contains(file.TargetDirectory))
                {
                    // Directory was just created in this batch: track written names locally so 0 ExistsAsync RPCs are needed.
                    if (!existingEntriesByDir.TryGetValue(file.TargetDirectory, out dirEntries) || dirEntries is null)
                    {
                        dirEntries = new Dictionary<string, bool>(dirComparer);
                        existingEntriesByDir[file.TargetDirectory] = dirEntries;
                    }
                    exists = dirEntries.TryGetValue(fileName, out existingIsDirectory);
                }
                else
                {
                    if (!existingEntriesByDir.TryGetValue(file.TargetDirectory, out dirEntries)
                        && fileCountByDir.TryGetValue(file.TargetDirectory, out var dirFileCount)
                        && dirFileCount >= 2)
                    {
                        var listed = await targetTree.ListDirectoryAsync(file.TargetDirectory, cancellationToken).ConfigureAwait(false);
                        dirEntries = listed is not null ? ToEntryMap(listed, dirComparer) : null;
                        existingEntriesByDir[file.TargetDirectory] = dirEntries;
                    }
                    if (dirEntries is not null)
                    {
                        exists = dirEntries.TryGetValue(fileName, out existingIsDirectory);
                    }
                    else
                    {
                        exists = await targetTree.ExistsAsync(effectiveTarget, cancellationToken).ConfigureAwait(false);
                        if (exists && !existingEntriesByDir.ContainsKey(file.TargetDirectory))
                        {
                            var listed = await targetTree.ListDirectoryAsync(file.TargetDirectory, cancellationToken).ConfigureAwait(false);
                            dirEntries = listed is not null ? ToEntryMap(listed, dirComparer) : null;
                            existingEntriesByDir[file.TargetDirectory] = dirEntries;
                            existingIsDirectory = dirEntries is not null && dirEntries.TryGetValue(fileName, out var isDir) && isDir;
                        }
                    }
                }

                if (exists && existingIsDirectory)
                {
                    failures.Add(new FileUploadFailure(file.LocalPath, effectiveTarget, $"Cannot upload file '{fileName}': a folder with the same name already exists."));
                    continue;
                }

                if (exists)
                {
                    FileConflictAction action;
                    if (rememberedAction is { } cached)
                    {
                        action = cached;
                    }
                    else
                    {
                        var remainingFiles = plan.Files.Count - i - 1;
                        var decision = await resolveConflict(fileName, file.TargetDirectory, remainingFiles > 0).ConfigureAwait(false);
                        action = decision.Action;
                        if (decision.ApplyToAll && action is FileConflictAction.Overwrite or FileConflictAction.Skip or FileConflictAction.Rename)
                        {
                            rememberedAction = action;
                        }
                    }

                    if (action == FileConflictAction.Cancel)
                    {
                        wasCancelled = true;
                        break;
                    }
                    if (action == FileConflictAction.Skip)
                    {
                        skippedCount++;
                        bytesCompleted += file.Size;
                        progress?.Report(new FileUploadProgress(file.DisplayName, uploadedCount + skippedCount, totalFiles, file.Size, file.Size, bytesCompleted, totalBytes));
                        continue;
                    }
                    if (action == FileConflictAction.Rename)
                    {
                        effectiveTarget = await FindAvailablePathAsync(targetTree, file.TargetDirectory, fileName, isRemote, isRemoteWindows, dirEntries, cancellationToken).ConfigureAwait(false);
                        if (file.IsTopLevelFile && file.TopLevelIndex >= 0 && file.TopLevelIndex < topLevelTargets.Count)
                        {
                            topLevelTargets[file.TopLevelIndex] = effectiveTarget;
                        }
                    }
                }

                await using var source = new FileStream(
                    file.LocalPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    128 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                var streamLength = source.Length;
                if (streamLength != file.Size)
                {
                    totalBytes = Math.Max(0, totalBytes + (streamLength - file.Size));
                }

                var completedBefore = bytesCompleted;
                var fileIndexForProgress = uploadedCount + skippedCount;
                var lastReportTick = 0L;
                progress?.Report(new FileUploadProgress(file.DisplayName, fileIndexForProgress, totalFiles, 0, streamLength, completedBefore, totalBytes));

                var fileProgress = progress is null
                    ? null
                    : new SynchronousProgress<long>(written =>
                    {
                        var now = Environment.TickCount64;
                        if (written < streamLength && now - Volatile.Read(ref lastReportTick) < ProgressThrottleMs) return;
                        Volatile.Write(ref lastReportTick, now);
                        var clamped = Math.Min(written, streamLength);
                        progress.Report(new FileUploadProgress(file.DisplayName, fileIndexForProgress, totalFiles, clamped, streamLength, completedBefore + clamped, totalBytes));
                    });

                await targetTree.WriteStreamAsync(effectiveTarget, source, streamLength, fileProgress, cancellationToken).ConfigureAwait(false);

                dirEntries?[EffectiveFileName(effectiveTarget, isRemote, isRemoteWindows)] = false;
                uploadedCount++;
                bytesCompleted += streamLength;
                affectedDirs.Add(file.TargetDirectory);
                if (file.TopLevelIndex >= 0 && file.TopLevelIndex < topLevelSucceeded.Length)
                {
                    topLevelSucceeded[file.TopLevelIndex] = true;
                }
                progress?.Report(new FileUploadProgress(file.DisplayName, uploadedCount + skippedCount, totalFiles, streamLength, streamLength, bytesCompleted, totalBytes));
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
                break;
            }
            catch (Exception e)
            {
                failures.Add(new FileUploadFailure(file.LocalPath, effectiveTarget, e.Message));
                // For remote uploads, a transport/connection failure breaks the entire batch instead of spamming every remaining file.
                if (isRemote && IsTransportFailure(e))
                {
                    break;
                }
            }
        }

        if (affectedDirs.Count == 0 && (uploadedCount > 0 || createdDirs > 0))
        {
            affectedDirs.Add(targetDirectory);
        }

        return new FileUploadResult(
            uploadedCount,
            createdDirs,
            skippedCount,
            totalFiles,
            failures,
            [.. affectedDirs],
            BuildSucceededTopLevelTargets(),
            wasCancelled);
    }

    internal static async Task<string> FindAvailablePathAsync(
        IFileTreeService tree,
        string directory,
        string fileName,
        bool isRemote,
        bool isRemoteWindows,
        IReadOnlyDictionary<string, bool>? knownExistingEntries,
        CancellationToken cancellationToken)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        // Dotfiles like ".env" have empty stem in Path.GetFileNameWithoutExtension.
        if (string.IsNullOrEmpty(stem) && fileName.StartsWith('.'))
        {
            stem = fileName;
            ext = "";
        }
        for (var n = 1; n <= MaxAutoRenameAttempts; n++)
        {
            var candidateName = $"{stem} ({n}){ext}";
            var candidatePath = Join(directory, candidateName, isRemote, isRemoteWindows);
            var taken = knownExistingEntries is not null
                ? knownExistingEntries.ContainsKey(candidateName)
                : await tree.ExistsAsync(candidatePath, cancellationToken).ConfigureAwait(false);
            if (!taken)
            {
                return candidatePath;
            }
        }
        var fallback = $"{stem}-{Guid.NewGuid().ToString("N")[..6]}{ext}";
        return Join(directory, fallback, isRemote, isRemoteWindows);
    }

    private static bool IsTransportFailure(Exception e) =>
        e is IOException && e.InnerException is not RemoteException;

    private static StringComparer PathComparerFor(bool isRemote, bool isRemoteWindows) =>
        isRemote
            ? (isRemoteWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : (OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    private static Dictionary<string, bool> ToEntryMap(IReadOnlyList<FileEntry> entries, StringComparer comparer)
    {
        var map = new Dictionary<string, bool>(entries.Count, comparer);
        foreach (var entry in entries)
        {
            map[entry.Name] = entry.IsDirectory;
        }
        return map;
    }

    private static string NormalizeRemoteTarget(string targetDirectory, bool isRemoteWindows)
    {
        if (isRemoteWindows)
        {
            var normalized = targetDirectory.Replace('/', '\\');
            if (normalized.Length == 3 && char.IsLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\')
            {
                return normalized;
            }
            var trimmed = normalized.TrimEnd('\\');
            if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                return trimmed + "\\";
            }
            return trimmed.Length > 0 ? trimmed : "\\";
        }
        var unixTrimmed = targetDirectory.TrimEnd('/');
        return unixTrimmed.Length > 0 ? unixTrimmed : "/";
    }

    private static string EffectiveFileName(string path, bool isRemote, bool isRemoteWindows = false)
    {
        if (isRemote)
        {
            var sep = isRemoteWindows ? '\\' : '/';
            var idx = path.LastIndexOf(sep);
            return idx >= 0 ? path[(idx + 1)..] : path;
        }
        return Path.GetFileName(path);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        var value = bytes / 1024.0;
        if (value < 1024) return $"{value:0.#} KB";
        value /= 1024.0;
        if (value < 1024) return $"{value:0.#} MB";
        value /= 1024.0;
        return $"{value:0.##} GB";
    }

    internal static string Join(string folder, string name, bool isRemote, bool isRemoteWindows = false)
    {
        if (!isRemote) return Path.Combine(folder, name);
        if (isRemoteWindows)
        {
            return folder.EndsWith('\\') ? folder + name : folder + "\\" + name;
        }
        return folder.EndsWith('/') ? folder + name : folder + "/" + name;
    }

    internal static string ParentOf(string path, bool isRemote, bool isRemoteWindows = false)
    {
        if (!isRemote) return Path.GetDirectoryName(path) ?? path;
        if (isRemoteWindows)
        {
            var trimmed = path.Length > 3 ? path.TrimEnd('\\') : path;
            var index = trimmed.LastIndexOf('\\');
            if (index < 0) return trimmed;
            if (index == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            {
                return trimmed[..3];
            }
            if (index <= 1 && trimmed.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return trimmed;
            }
            return index == 0 ? "\\" : trimmed[..index];
        }
        var unixIndex = path.LastIndexOf('/');
        return unixIndex <= 0 ? "/" : path[..unixIndex];
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private static bool PathsEqualLocal(string a, string b)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            comparison);
    }

    private static bool IsDescendantLocal(string ancestorDir, string candidateDir)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ancestorDir));
        var c = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidateDir));
        if (string.Equals(a, c, comparison)) return true;
        return c.Length > a.Length
            && c.StartsWith(a, comparison)
            && (c[a.Length] == Path.DirectorySeparatorChar || c[a.Length] == Path.AltDirectorySeparatorChar);
    }
}
