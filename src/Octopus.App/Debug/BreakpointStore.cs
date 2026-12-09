using System.Text.Json;
using Octopus.App.Files;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.App.Debug;

/// <summary>Verification status of a source breakpoint as reported by the active debug adapter.</summary>
public enum BreakpointVerificationState
{
    /// <summary>Breakpoint has not yet been bound by an active debug adapter.</summary>
    Pending,
    /// <summary>Breakpoint was verified and bound by the active debug adapter.</summary>
    Verified,
    /// <summary>Breakpoint was explicitly rejected or could not be bound by the debug adapter.</summary>
    Unverified,
}

/// <summary>One source breakpoint line and its live adapter verification metadata.</summary>
public sealed record BreakpointEntry(
    int Line,
    BreakpointVerificationState State = BreakpointVerificationState.Pending,
    string? Message = null,
    int? AdapterId = null);

/// <summary>Notification raised whenever breakpoints or their verification state change.</summary>
public sealed class BreakpointsChangedEventArgs(
    string projectRoot,
    string? filePath,
    IReadOnlyList<BreakpointEntry> fileBreakpoints,
    bool isVerificationUpdate) : EventArgs
{
    public string ProjectRoot { get; } = projectRoot;
    public string? FilePath { get; } = filePath;
    public IReadOnlyList<BreakpointEntry> FileBreakpoints { get; } = fileBreakpoints;
    public bool IsVerificationUpdate { get; } = isVerificationUpdate;
}

/// <summary>Per-project source breakpoint store shared between code editors and the debug session manager.</summary>
public interface IBreakpointStore : IDisposable
{
    event EventHandler<BreakpointsChangedEventArgs>? Changed;

    bool Toggle(string projectRoot, string filePath, int line);
    void Set(string projectRoot, string filePath, int line);
    bool Remove(string projectRoot, string filePath, int line);
    void ClearFile(string projectRoot, string filePath);
    void ClearProject(string projectRoot);
    IReadOnlyList<BreakpointEntry> GetForFile(string projectRoot, string filePath);
    IReadOnlyDictionary<string, IReadOnlyList<BreakpointEntry>> GetForProject(string projectRoot);
    void UpdateVerification(string projectRoot, string filePath, IReadOnlyList<DapBreakpoint> adapterBreakpoints);
    void UpdateSingleBreakpoint(string projectRoot, DapBreakpoint adapterBreakpoint);
    void ResetVerification(string projectRoot);
    void AdjustLinesForEdit(string projectRoot, string filePath, int editStartLine, int lineDelta);
    void Flush();
}

/// <summary>
/// Thread-safe per-project breakpoint store persisted atomically to <c>&lt;DataDirectory&gt;/debug-breakpoints.json</c>
/// using source-generated <see cref="OctopusJsonContext"/> (NativeAOT-safe).
/// </summary>
public sealed class BreakpointStore : IBreakpointStore
{
    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private readonly Lock _gate = new();
    private readonly string? _persistPath;
    private readonly Dictionary<string, Dictionary<string, List<BreakpointEntry>>> _projects = new(PathKeyComparer);
    private bool _disposed;

    public BreakpointStore(IAppPaths? paths = null)
    {
        if (paths is not null && !string.IsNullOrWhiteSpace(paths.DataDirectory))
        {
            _persistPath = Path.Combine(paths.DataDirectory, "debug-breakpoints.json");
            LoadFromDisk();
        }
    }

    public event EventHandler<BreakpointsChangedEventArgs>? Changed;

    public bool Toggle(string projectRoot, string filePath, int line)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(filePath) || line < 1)
        {
            return false;
        }
        var rootKey = NormalizePath(projectRoot);
        var fileKey = NormalizePath(filePath);
        bool added;
        IReadOnlyList<BreakpointEntry> snapshot;
        lock (_gate)
        {
            var list = GetOrCreateFileListLocked(rootKey, fileKey);
            var idx = list.FindIndex(b => b.Line == line);
            if (idx >= 0)
            {
                list.RemoveAt(idx);
                added = false;
                if (list.Count == 0) RemoveEmptyFileLocked(rootKey, fileKey);
            }
            else
            {
                list.Add(new BreakpointEntry(line));
                list.Sort(static (a, b) => a.Line.CompareTo(b.Line));
                added = true;
            }
            snapshot = list.ToArray();
            SaveToDiskLocked();
        }
        RaiseChanged(rootKey, fileKey, snapshot, isVerificationUpdate: false);
        return added;
    }

    public void Set(string projectRoot, string filePath, int line)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(filePath) || line < 1) return;
        var rootKey = NormalizePath(projectRoot);
        var fileKey = NormalizePath(filePath);
        IReadOnlyList<BreakpointEntry>? snapshot = null;
        lock (_gate)
        {
            var list = GetOrCreateFileListLocked(rootKey, fileKey);
            if (list.Any(b => b.Line == line)) return;
            list.Add(new BreakpointEntry(line));
            list.Sort(static (a, b) => a.Line.CompareTo(b.Line));
            snapshot = list.ToArray();
            SaveToDiskLocked();
        }
        RaiseChanged(rootKey, fileKey, snapshot, isVerificationUpdate: false);
    }

    public bool Remove(string projectRoot, string filePath, int line)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(filePath) || line < 1) return false;
        var rootKey = NormalizePath(projectRoot);
        var fileKey = NormalizePath(filePath);
        IReadOnlyList<BreakpointEntry> snapshot;
        lock (_gate)
        {
            if (!_projects.TryGetValue(rootKey, out var files) || !files.TryGetValue(fileKey, out var list))
            {
                return false;
            }
            var idx = list.FindIndex(b => b.Line == line);
            if (idx < 0) return false;
            list.RemoveAt(idx);
            snapshot = list.ToArray();
            if (list.Count == 0) RemoveEmptyFileLocked(rootKey, fileKey);
            SaveToDiskLocked();
        }
        RaiseChanged(rootKey, fileKey, snapshot, isVerificationUpdate: false);
        return true;
    }

    public void ClearFile(string projectRoot, string filePath)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(filePath)) return;
        var rootKey = NormalizePath(projectRoot);
        var fileKey = NormalizePath(filePath);
        var removed = false;
        lock (_gate)
        {
            if (_projects.TryGetValue(rootKey, out var files) && files.Remove(fileKey))
            {
                removed = true;
                if (files.Count == 0) _projects.Remove(rootKey);
                SaveToDiskLocked();
            }
        }
        if (removed)
        {
            RaiseChanged(rootKey, fileKey, [], isVerificationUpdate: false);
        }
    }

    public void ClearProject(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return;
        var rootKey = NormalizePath(projectRoot);
        string[] affectedFiles;
        lock (_gate)
        {
            if (!_projects.Remove(rootKey, out var files)) return;
            affectedFiles = [.. files.Keys];
            SaveToDiskLocked();
        }
        foreach (var file in affectedFiles)
        {
            RaiseChanged(rootKey, file, [], isVerificationUpdate: false);
        }
    }

    public IReadOnlyList<BreakpointEntry> GetForFile(string projectRoot, string filePath)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(filePath)) return [];
        var rootKey = NormalizePath(projectRoot);
        var fileKey = NormalizePath(filePath);
        lock (_gate)
        {
            return _projects.TryGetValue(rootKey, out var files) && files.TryGetValue(fileKey, out var list)
                ? list.ToArray()
                : [];
        }
    }

    public IReadOnlyDictionary<string, IReadOnlyList<BreakpointEntry>> GetForProject(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return new Dictionary<string, IReadOnlyList<BreakpointEntry>>(PathKeyComparer);
        var rootKey = NormalizePath(projectRoot);
        lock (_gate)
        {
            var result = new Dictionary<string, IReadOnlyList<BreakpointEntry>>(PathKeyComparer);
            if (_projects.TryGetValue(rootKey, out var files))
            {
                foreach (var (file, list) in files)
                {
                    if (list.Count > 0)
                    {
                        result[file] = list.ToArray();
                    }
                }
            }
            return result;
        }
    }

    public void UpdateVerification(string projectRoot, string filePath, IReadOnlyList<DapBreakpoint> adapterBreakpoints)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(filePath)) return;
        var rootKey = NormalizePath(projectRoot);
        var fileKey = NormalizePath(filePath);
        IReadOnlyList<BreakpointEntry>? snapshot = null;
        lock (_gate)
        {
            if (!_projects.TryGetValue(rootKey, out var files) || !files.TryGetValue(fileKey, out var list) || list.Count == 0)
            {
                return;
            }
            var updated = new List<BreakpointEntry>(list.Count);
            var seenLines = new HashSet<int>();
            for (var i = 0; i < list.Count; i++)
            {
                var current = list[i];
                var adapter = i < adapterBreakpoints.Count ? adapterBreakpoints[i] : null;
                if (adapter is null)
                {
                    if (seenLines.Add(current.Line)) updated.Add(current);
                    continue;
                }
                var effectiveLine = adapter.Line is >= 1 ? adapter.Line.Value : current.Line;
                if (!seenLines.Add(effectiveLine)) continue;
                var state = adapter.Verified ? BreakpointVerificationState.Verified : BreakpointVerificationState.Unverified;
                updated.Add(new BreakpointEntry(effectiveLine, state, adapter.Message, adapter.Id));
            }
            updated.Sort(static (a, b) => a.Line.CompareTo(b.Line));
            files[fileKey] = updated;
            snapshot = updated.ToArray();
        }
        RaiseChanged(rootKey, fileKey, snapshot, isVerificationUpdate: true);
    }

    public void UpdateSingleBreakpoint(string projectRoot, DapBreakpoint adapterBreakpoint)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return;
        var rootKey = NormalizePath(projectRoot);
        string? changedFile = null;
        IReadOnlyList<BreakpointEntry>? snapshot = null;
        lock (_gate)
        {
            if (!_projects.TryGetValue(rootKey, out var files)) return;

            var targetFile = !string.IsNullOrWhiteSpace(adapterBreakpoint.Source?.Path)
                ? NormalizePath(adapterBreakpoint.Source.Path)
                : null;

            foreach (var (file, list) in files)
            {
                if (targetFile is not null && !PathKeyComparer.Equals(file, targetFile)) continue;
                var idx = adapterBreakpoint.Id is { } id
                    ? list.FindIndex(b => b.AdapterId == id)
                    : -1;
                if (idx < 0 && adapterBreakpoint.Line is { } line)
                {
                    idx = list.FindIndex(b => b.Line == line);
                }
                if (idx < 0) continue;

                var existing = list[idx];
                var effectiveLine = adapterBreakpoint.Line is >= 1 ? adapterBreakpoint.Line.Value : existing.Line;
                var state = adapterBreakpoint.Verified
                    ? BreakpointVerificationState.Verified
                    : BreakpointVerificationState.Unverified;
                list[idx] = new BreakpointEntry(effectiveLine, state, adapterBreakpoint.Message, adapterBreakpoint.Id ?? existing.AdapterId);
                list.Sort(static (a, b) => a.Line.CompareTo(b.Line));
                changedFile = file;
                snapshot = list.ToArray();
                break;
            }
        }
        if (changedFile is not null && snapshot is not null)
        {
            RaiseChanged(rootKey, changedFile, snapshot, isVerificationUpdate: true);
        }
    }

    public void ResetVerification(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot)) return;
        var rootKey = NormalizePath(projectRoot);
        List<(string File, IReadOnlyList<BreakpointEntry> Entries)> updates = [];
        lock (_gate)
        {
            if (!_projects.TryGetValue(rootKey, out var files)) return;
            foreach (var (file, list) in files)
            {
                var changed = false;
                for (var i = 0; i < list.Count; i++)
                {
                    if (list[i].State != BreakpointVerificationState.Pending || list[i].Message is not null || list[i].AdapterId is not null)
                    {
                        list[i] = new BreakpointEntry(list[i].Line);
                        changed = true;
                    }
                }
                if (changed) updates.Add((file, list.ToArray()));
            }
        }
        foreach (var (file, entries) in updates)
        {
            RaiseChanged(rootKey, file, entries, isVerificationUpdate: true);
        }
    }

    public void AdjustLinesForEdit(string projectRoot, string filePath, int editStartLine, int lineDelta)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(filePath) || editStartLine < 1 || lineDelta == 0)
        {
            return;
        }
        var rootKey = NormalizePath(projectRoot);
        var fileKey = NormalizePath(filePath);
        IReadOnlyList<BreakpointEntry>? snapshot = null;
        lock (_gate)
        {
            if (!_projects.TryGetValue(rootKey, out var files) || !files.TryGetValue(fileKey, out var list) || list.Count == 0)
            {
                return;
            }
            var adjusted = new List<BreakpointEntry>(list.Count);
            var seen = new HashSet<int>();
            var changed = false;
            var deleteEndExclusive = lineDelta < 0 ? editStartLine - lineDelta : editStartLine;

            foreach (var bp in list)
            {
                int nextLine;
                if (lineDelta > 0)
                {
                    nextLine = bp.Line >= editStartLine ? bp.Line + lineDelta : bp.Line;
                }
                else
                {
                    if (bp.Line >= editStartLine && bp.Line < deleteEndExclusive)
                    {
                        changed = true;
                        continue;
                    }
                    nextLine = bp.Line >= deleteEndExclusive ? Math.Max(1, bp.Line + lineDelta) : bp.Line;
                }
                if (nextLine != bp.Line) changed = true;
                if (seen.Add(nextLine))
                {
                    adjusted.Add(bp with { Line = nextLine });
                }
                else
                {
                    changed = true;
                }
            }
            if (!changed) return;
            adjusted.Sort(static (a, b) => a.Line.CompareTo(b.Line));
            if (adjusted.Count == 0)
            {
                RemoveEmptyFileLocked(rootKey, fileKey);
            }
            else
            {
                files[fileKey] = adjusted;
            }
            snapshot = adjusted.ToArray();
            SaveToDiskLocked();
        }
        RaiseChanged(rootKey, fileKey, snapshot, isVerificationUpdate: false);
    }

    public void Flush()
    {
        lock (_gate)
        {
            SaveToDiskLocked();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Flush();
    }

    private List<BreakpointEntry> GetOrCreateFileListLocked(string rootKey, string fileKey)
    {
        if (!_projects.TryGetValue(rootKey, out var files))
        {
            files = new Dictionary<string, List<BreakpointEntry>>(PathKeyComparer);
            _projects[rootKey] = files;
        }
        if (!files.TryGetValue(fileKey, out var list))
        {
            list = [];
            files[fileKey] = list;
        }
        return list;
    }

    private void RemoveEmptyFileLocked(string rootKey, string fileKey)
    {
        if (!_projects.TryGetValue(rootKey, out var files)) return;
        files.Remove(fileKey);
        if (files.Count == 0) _projects.Remove(rootKey);
    }

    private void LoadFromDisk()
    {
        if (string.IsNullOrWhiteSpace(_persistPath) || !File.Exists(_persistPath)) return;
        try
        {
            var bytes = File.ReadAllBytes(_persistPath);
            var doc = JsonSerializer.Deserialize(bytes, OctopusJsonContext.FileTypeInfo<DebugBreakpointsDocument>());
            if (doc?.Projects is null) return;
            lock (_gate)
            {
                foreach (var (rawProject, files) in doc.Projects)
                {
                    if (string.IsNullOrWhiteSpace(rawProject) || files is null) continue;
                    var projectKey = NormalizePath(rawProject);
                    var fileMap = new Dictionary<string, List<BreakpointEntry>>(PathKeyComparer);
                    foreach (var (rawFile, lines) in files)
                    {
                        if (string.IsNullOrWhiteSpace(rawFile) || lines is null || lines.Count == 0) continue;
                        var fileKey = NormalizePath(rawFile);
                        var unique = lines.Where(l => l >= 1).Distinct().OrderBy(l => l).Select(l => new BreakpointEntry(l)).ToList();
                        if (unique.Count > 0) fileMap[fileKey] = unique;
                    }
                    if (fileMap.Count > 0) _projects[projectKey] = fileMap;
                }
            }
        }
        catch (Exception)
        {
            // Ignore malformed breakpoint store files so startup never fails.
        }
    }

    private void SaveToDiskLocked()
    {
        if (string.IsNullOrWhiteSpace(_persistPath)) return;
        try
        {
            var doc = new DebugBreakpointsDocument();
            foreach (var (project, files) in _projects)
            {
                var fileDict = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                foreach (var (file, entries) in files)
                {
                    if (entries.Count > 0)
                    {
                        fileDict[file] = entries.Select(e => e.Line).OrderBy(l => l).ToList();
                    }
                }
                if (fileDict.Count > 0)
                {
                    doc.Projects[project] = fileDict;
                }
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(doc, OctopusJsonContext.FileTypeInfo<DebugBreakpointsDocument>());
            AtomicFileWriter.WriteAllBytes(_persistPath, bytes);
        }
        catch (Exception)
        {
            // Best-effort persistence: disk errors must not crash breakpoint toggling.
        }
    }

    private void RaiseChanged(string rootKey, string fileKey, IReadOnlyList<BreakpointEntry> entries, bool isVerificationUpdate)
    {
        Changed?.Invoke(this, new BreakpointsChangedEventArgs(rootKey, fileKey, entries, isVerificationUpdate));
    }

    internal static string NormalizePath(string path)
    {
        try
        {
            var full = Path.GetFullPath(path.Trim());
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return full;
            }
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception)
        {
            return path.Trim();
        }
    }
}
