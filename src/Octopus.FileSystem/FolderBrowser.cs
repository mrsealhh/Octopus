using System.IO.Enumeration;
using System.Security;

namespace Octopus.FileSystem;

/// <summary>What kind of row a folder browser shows.</summary>
public enum FolderEntryKind
{
    Folder,
    Drive,
    Home,
}

/// <summary>One folder (or drive root) shown in the folder browser.</summary>
public sealed record FolderBrowseEntry(
    string Name,
    string Path,
    bool IsHidden,
    bool IsExistingProject = false,
    FolderEntryKind Kind = FolderEntryKind.Folder);

/// <summary>An existing project on the same machine, offered as a quick jump in the folder browser.</summary>
public sealed record FolderBrowseProject(string Name, string Path);

/// <summary>One directory listing returned by an <see cref="IFolderBrowser"/>.</summary>
/// <param name="CurrentPath">Normalized absolute path of the shown folder; empty string stands for a virtual root (Windows drive list).</param>
/// <param name="ParentPath">Parent folder path, empty string to step up to the Windows drive list, or null when already at the top.</param>
/// <param name="Separator">The host's path separator (<c>"/"</c> or <c>"\\"</c>).</param>
/// <param name="HomePath">The host's home folder path.</param>
/// <param name="Entries">Subfolders (or drives at the virtual root), sorted naturally.</param>
/// <param name="Roots">Root entries for the quick-access rail (drives on Windows, <c>"/"</c> on Unix).</param>
/// <param name="ExistingProjects">Projects already known on the host, when available.</param>
public sealed record FolderBrowsePage(
    string CurrentPath,
    string? ParentPath,
    string Separator,
    string HomePath,
    IReadOnlyList<FolderBrowseEntry> Entries,
    IReadOnlyList<FolderBrowseEntry> Roots,
    IReadOnlyList<FolderBrowseProject>? ExistingProjects = null);

/// <summary>
/// Browses folders on a machine (this computer, a paired Octopus host, or an SSH host) for picking a project folder.
/// Failures throw <see cref="IOException"/> with a message suitable for showing to the user.
/// </summary>
public interface IFolderBrowser
{
    /// <summary>Human-readable name of the machine being browsed (for the dialog title).</summary>
    string HostDisplayName { get; }

    /// <summary>True when creating a new folder inside a browsed directory is supported.</summary>
    bool CanCreateFolder { get; }

    /// <summary>
    /// Lists the subfolders of <paramref name="path"/>. Null or empty starts at the machine's home folder unless
    /// <paramref name="listRoots"/> is true (which shows the drive list on Windows or <c>/</c> on Unix).
    /// When <paramref name="fallbackToParent"/> is true and <paramref name="path"/> does not exist, walks up to the
    /// nearest existing ancestor (or home).
    /// </summary>
    Task<FolderBrowsePage> BrowseAsync(string? path = null, bool listRoots = false, bool fallbackToParent = false, CancellationToken cancellationToken = default);

    /// <summary>Creates a new subfolder named <paramref name="name"/> inside <paramref name="parentPath"/> and returns its full path.</summary>
    Task<string> CreateFolderAsync(string parentPath, string name, CancellationToken cancellationToken = default);
}

/// <summary>Cross-OS path helpers for the folder browser UI and implementations.</summary>
public static class FolderBrowserPaths
{
    /// <summary>One clickable segment of a breadcrumb bar.</summary>
    public sealed record BreadcrumbSegment(string Label, string FullPath);

    /// <summary>
    /// Checks a new folder name before sending it to any machine (local, Windows, Unix, SSH).
    /// Returns the trimmed name or throws <see cref="ArgumentException"/> when invalid.
    /// </summary>
    public static string ValidateFolderName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0) throw new ArgumentException("Folder name cannot be empty.", nameof(name));
        if (trimmed is "." or "..") throw new ArgumentException("Folder name cannot be '.' or '..'.", nameof(name));
        if (trimmed.IndexOfAny(['/', '\\', '\0']) >= 0) throw new ArgumentException("Folder name cannot contain path separators.", nameof(name));
        return trimmed;
    }

    /// <summary>Splits an absolute path (Windows, UNC, or Unix) into clickable breadcrumb segments.</summary>
    public static IReadOnlyList<BreadcrumbSegment> SplitBreadcrumb(string path, string separator)
    {
        if (string.IsNullOrEmpty(path)) return [];

        // Windows drive path: C:\ or C:\Users\token
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            var sep = separator.Length > 0 ? separator : "\\";
            var drive = path[..2];
            var driveRoot = drive + sep;
            var segments = new List<BreadcrumbSegment> { new(drive, driveRoot) };
            var rest = path.Length > 2 ? path[2..].TrimStart('\\', '/') : "";
            var current = driveRoot;
            foreach (var part in rest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                current = current.EndsWith(sep, StringComparison.Ordinal) ? current + part : current + sep + part;
                segments.Add(new BreadcrumbSegment(part, current));
            }
            return segments;
        }

        // UNC path: \\server\share\dir
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = path[2..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return [new(path, path)];
            if (parts.Length == 1) return [new(@"\\" + parts[0], @"\\" + parts[0])];
            var root = @"\\" + parts[0] + @"\" + parts[1];
            var segments = new List<BreadcrumbSegment> { new(root, root) };
            var current = root;
            for (var i = 2; i < parts.Length; i++)
            {
                current = current + @"\" + parts[i];
                segments.Add(new BreadcrumbSegment(parts[i], current));
            }
            return segments;
        }

        // POSIX path: / or /Users/token/code
        if (path.StartsWith('/'))
        {
            var segments = new List<BreadcrumbSegment> { new("/", "/") };
            var current = "";
            foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                current = current + "/" + part;
                segments.Add(new BreadcrumbSegment(part, current));
            }
            return segments;
        }

        return [new(path, path)];
    }

    /// <summary>Expands a leading <c>~</c>, <c>~/</c> or <c>~\</c> against <paramref name="home"/>.</summary>
    public static string ExpandHome(string path, string home) =>
        path == "~" ? home
        : path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(home, path[2..])
            : path;
}

/// <summary>
/// Browses folders on this computer (folders only, naturally sorted, with Windows drive roots and optional existing
/// project markers). Also reused on the host side of Octopus remote browsing so local and remote behave identically.
/// </summary>
public sealed class LocalFolderBrowser : IFolderBrowser
{
    private static readonly EnumerationOptions ListOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
    };

    private readonly Func<IReadOnlyList<FolderBrowseProject>>? _existingProjects;
    private readonly IEqualityComparer<string> _pathComparer;
    private readonly WindowsDriveRootEnumerator _windowsRoots;

    public LocalFolderBrowser(
        string hostDisplayName,
        Func<IReadOnlyList<FolderBrowseProject>>? existingProjects = null,
        IEqualityComparer<string>? pathComparer = null)
        : this(hostDisplayName, existingProjects, pathComparer, WindowsDriveRootEnumerator.Default)
    {
    }

    internal LocalFolderBrowser(
        string hostDisplayName,
        Func<IReadOnlyList<FolderBrowseProject>>? existingProjects,
        IEqualityComparer<string>? pathComparer,
        WindowsDriveRootEnumerator windowsRoots)
    {
        HostDisplayName = hostDisplayName;
        _existingProjects = existingProjects;
        _pathComparer = pathComparer ?? (OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        _windowsRoots = windowsRoots;
    }

    public string HostDisplayName { get; }
    public bool CanCreateFolder => true;

    public async Task<FolderBrowsePage> BrowseAsync(string? path = null, bool listRoots = false, bool fallbackToParent = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Snapshot existing projects on the caller's thread before offloading disk I/O so UI-owned lists are not iterated concurrently.
        var projects = _existingProjects?.Invoke();
        var rootsTask = EnumerateRootsAsync(cancellationToken);

        if (listRoots && OperatingSystem.IsWindows())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var roots = await rootsTask.ConfigureAwait(false);
            return new FolderBrowsePage(
                CurrentPath: "",
                ParentPath: null,
                Separator: Path.DirectorySeparatorChar.ToString(),
                HomePath: home,
                Entries: roots,
                Roots: roots,
                ExistingProjects: projects);
        }

        var listing = await Task.Run(() => BrowseDirectoryCore(path, listRoots, fallbackToParent, projects, cancellationToken), cancellationToken).ConfigureAwait(false);
        var resolvedRoots = await rootsTask.ConfigureAwait(false);
        if (listing is null)
        {
            return new FolderBrowsePage(
                CurrentPath: "",
                ParentPath: null,
                Separator: Path.DirectorySeparatorChar.ToString(),
                HomePath: "",
                Entries: resolvedRoots,
                Roots: resolvedRoots,
                ExistingProjects: projects);
        }

        return listing with { Roots = resolvedRoots };
    }

    public Task<string> CreateFolderAsync(string parentPath, string name, CancellationToken cancellationToken = default) =>
        Task.Run(() => CreateFolderCore(parentPath, name), cancellationToken);

    private FolderBrowsePage? BrowseDirectoryCore(
        string? path,
        bool listRoots,
        bool fallbackToParent,
        IReadOnlyList<FolderBrowseProject>? projects,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var separator = Path.DirectorySeparatorChar.ToString();
        var projectSet = projects is null
            ? null
            : new HashSet<string>(projects.Select(p => NormalizeForCompare(p.Path)), _pathComparer);

        string target;
        if (listRoots)
        {
            target = "/";
        }
        else if (string.IsNullOrWhiteSpace(path))
        {
            if (string.IsNullOrWhiteSpace(home) || !Directory.Exists(home))
            {
                if (OperatingSystem.IsWindows()) return null;
                target = "/";
            }
            else
            {
                target = home;
            }
        }
        else
        {
            var expanded = FolderBrowserPaths.ExpandHome(path.Trim(), home);
            try
            {
                target = Path.GetFullPath(expanded);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
            {
                if (!fallbackToParent) throw new IOException(e.Message, e);
                target = home;
            }
        }

        if (!Directory.Exists(target))
        {
            if (!fallbackToParent)
            {
                throw new DirectoryNotFoundException($"The folder '{target}' does not exist.");
            }
            target = FindExistingAncestor(target, home);
            if (string.IsNullOrWhiteSpace(target) || !Directory.Exists(target))
            {
                if (OperatingSystem.IsWindows()) return null;
                target = "/";
            }
        }

        target = NormalizeDisplayPath(target);
        var entries = EnumerateFolders(target, projectSet, cancellationToken);
        var parent = ParentOf(target);

        return new FolderBrowsePage(
            CurrentPath: target,
            ParentPath: parent,
            Separator: separator,
            HomePath: home,
            Entries: entries,
            Roots: [],
            ExistingProjects: projects);
    }

    private string CreateFolderCore(string parentPath, string name)
    {
        var cleanName = FolderBrowserPaths.ValidateFolderName(name);
        if (cleanName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Folder name contains invalid characters.", nameof(name));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var trimmedParent = (parentPath ?? "").Trim();
        if (trimmedParent.Length == 0)
        {
            throw new IOException("Cannot create a folder here.");
        }

        string parentFull;
        try
        {
            parentFull = Path.GetFullPath(FolderBrowserPaths.ExpandHome(trimmedParent, home));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new IOException(e.Message, e);
        }

        if (!Directory.Exists(parentFull))
        {
            throw new DirectoryNotFoundException($"The folder '{parentFull}' does not exist.");
        }

        var target = Path.Combine(parentFull, cleanName);
        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new IOException($"A folder or file named '{cleanName}' already exists.");
        }

        try
        {
            Directory.CreateDirectory(target);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException)
        {
            throw new IOException(e.Message, e);
        }
        return NormalizeDisplayPath(target);
    }

    private static IReadOnlyList<FolderBrowseEntry> EnumerateFolders(string directory, HashSet<string>? projectSet, CancellationToken cancellationToken)
    {
        try
        {
            var entries = new List<FolderBrowseEntry>();
            var enumerable = new FileSystemEnumerable<FolderBrowseEntry?>(directory, (ref FileSystemEntry e) =>
            {
                if (!e.IsDirectory) return null;
                var name = e.FileName.ToString();
                var full = NormalizeDisplayPath(e.ToFullPath());
                var isHidden = name.StartsWith('.') || e.IsHidden;
                var isProject = projectSet is not null && projectSet.Contains(NormalizeForCompare(full));
                return new FolderBrowseEntry(name, full, isHidden, isProject, FolderEntryKind.Folder);
            }, ListOptions);

            foreach (var entry in enumerable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry is not null) entries.Add(entry);
            }

            entries.Sort(static (a, b) => NaturalStringComparer.Instance.Compare(a.Name, b.Name));
            return entries;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException)
        {
            throw new IOException(e.Message, e);
        }
    }

    private Task<IReadOnlyList<FolderBrowseEntry>> EnumerateRootsAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return Task.FromResult<IReadOnlyList<FolderBrowseEntry>>(
                [new FolderBrowseEntry("/", "/", IsHidden: false, Kind: FolderEntryKind.Drive)]);
        }

        return _windowsRoots.EnumerateAsync(cancellationToken);
    }

    private static string FindExistingAncestor(string path, string fallback)
    {
        var current = path;
        while (!string.IsNullOrEmpty(current))
        {
            if (Directory.Exists(current)) return current;
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal)) break;
            current = parent;
        }
        return fallback;
    }

    private static string? ParentOf(string fullPath)
    {
        if (OperatingSystem.IsWindows())
        {
            var trimmed = Path.TrimEndingDirectorySeparator(fullPath);
            // Drive root like "C:\" -> parent is "" (virtual drive list).
            var parent = Path.GetDirectoryName(trimmed);
            return parent is null ? "" : NormalizeDisplayPath(parent);
        }
        if (fullPath == "/") return null;
        var unixParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullPath));
        return string.IsNullOrEmpty(unixParent) ? "/" : NormalizeDisplayPath(unixParent);
    }

    private static string NormalizeDisplayPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
        {
            return root;
        }
        return Path.TrimEndingDirectorySeparator(path);
    }

    private static string NormalizeForCompare(string path) =>
        Path.TrimEndingDirectorySeparator(path);
}

internal sealed record WindowsDriveCandidate(string RootPath, DriveType DriveType);

internal readonly record struct WindowsDriveProbeResult(bool IsReady, string? VolumeLabel);

/// <summary>
/// Probes Windows logical drives in parallel with a short timeout and brief cache so disconnected network drives,
/// cloud/WebDAV virtual mounts, or sleeping devices cannot stall folder browsing indefinitely.
/// </summary>
internal sealed class WindowsDriveRootEnumerator
{
    public static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromMilliseconds(400);
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(15);

    private sealed class ProbeEntry
    {
        private long _completedTicks;
        private int _timedOut;

        public Task<WindowsDriveProbeResult> Task { get; private set; } = System.Threading.Tasks.Task.FromResult(default(WindowsDriveProbeResult));
        public long CompletedTicks => Volatile.Read(ref _completedTicks);
        public bool HasTimedOut => Volatile.Read(ref _timedOut) != 0;

        public void Start(Func<WindowsDriveProbeResult> probe, TimeProvider timeProvider)
        {
            Task = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    return probe();
                }
                catch (Exception)
                {
                    // Isolate individual broken/inaccessible drives (IOException, UnauthorizedAccessException,
                    // SecurityException, COMException, etc.) so healthy drives and the active folder still load.
                    return new WindowsDriveProbeResult(false, null);
                }
                finally
                {
                    Volatile.Write(ref _completedTicks, timeProvider.GetTimestamp());
                }
            });
        }

        public void MarkTimedOut() => Volatile.Write(ref _timedOut, 1);
    }

    public static WindowsDriveRootEnumerator Default { get; } = new(
        GetSystemDriveCandidates,
        ProbeSystemDrive,
        DefaultProbeTimeout,
        DefaultCacheTtl,
        TimeProvider.System);

    private readonly Func<IReadOnlyList<WindowsDriveCandidate>> _getCandidates;
    private readonly Func<WindowsDriveCandidate, WindowsDriveProbeResult> _probe;
    private readonly TimeSpan _probeTimeout;
    private readonly TimeSpan _cacheTtl;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, ProbeEntry> _probes = new(StringComparer.OrdinalIgnoreCase);

    public WindowsDriveRootEnumerator(
        Func<IReadOnlyList<WindowsDriveCandidate>> getCandidates,
        Func<WindowsDriveCandidate, WindowsDriveProbeResult> probe,
        TimeSpan probeTimeout,
        TimeSpan cacheTtl,
        TimeProvider? timeProvider = null)
    {
        _getCandidates = getCandidates;
        _probe = probe;
        _probeTimeout = probeTimeout;
        _cacheTtl = cacheTtl;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<FolderBrowseEntry>> EnumerateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        IReadOnlyList<WindowsDriveCandidate> candidates;
        try
        {
            candidates = _getCandidates();
        }
        catch (Exception)
        {
            // Drive enumeration is a quick-access convenience; never fail directory browsing if the OS rejects it.
            return [];
        }

        if (candidates.Count == 0) return [];

        var resolved = new (WindowsDriveCandidate Candidate, ProbeEntry Entry)[candidates.Count];
        List<Task>? pendingToWait = null;

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            var entry = GetOrStartProbe(candidate);
            resolved[i] = (candidate, entry);
            if (!entry.Task.IsCompleted && !entry.HasTimedOut)
            {
                pendingToWait ??= [];
                pendingToWait.Add(entry.Task);
            }
        }

        if (pendingToWait is { Count: > 0 })
        {
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var allDone = Task.WhenAll(pendingToWait);
            var delay = Task.Delay(_probeTimeout, _timeProvider, delayCts.Token);
            var winner = await Task.WhenAny(allDone, delay).ConfigureAwait(false);
            delayCts.Cancel();
            if (winner == delay)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        var list = new List<FolderBrowseEntry>(candidates.Count);
        foreach (var (candidate, entry) in resolved)
        {
            var root = candidate.RootPath;
            if (entry.Task.IsCompletedSuccessfully)
            {
                var result = entry.Task.Result;
                if (!result.IsReady) continue;
                var label = string.IsNullOrWhiteSpace(result.VolumeLabel)
                    ? root.TrimEnd('\\')
                    : $"{root.TrimEnd('\\')} ({result.VolumeLabel})";
                list.Add(new FolderBrowseEntry(label, root, IsHidden: false, Kind: FolderEntryKind.Drive));
            }
            else if (!entry.Task.IsCompleted)
            {
                // A disconnected network/cloud drive or sleeping device can stall Win32 volume queries for tens of
                // seconds; mark it timed out so subsequent navigations neither stall nor spawn duplicate stuck probes.
                entry.MarkTimedOut();
                if (candidate.DriveType is DriveType.Fixed or DriveType.Network)
                {
                    list.Add(new FolderBrowseEntry(root.TrimEnd('\\'), root, IsHidden: false, Kind: FolderEntryKind.Drive));
                }
            }
        }

        return list;
    }

    private ProbeEntry GetOrStartProbe(WindowsDriveCandidate candidate)
    {
        lock (_gate)
        {
            if (_probes.TryGetValue(candidate.RootPath, out var existing))
            {
                if (!existing.Task.IsCompleted)
                {
                    return existing;
                }
                var completedTicks = existing.CompletedTicks;
                if (completedTicks != 0 && _timeProvider.GetElapsedTime(completedTicks) < _cacheTtl)
                {
                    return existing;
                }
            }

            var created = new ProbeEntry();
            created.Start(() => _probe(candidate), _timeProvider);
            _probes[candidate.RootPath] = created;
            return created;
        }
    }

    private static IReadOnlyList<WindowsDriveCandidate> GetSystemDriveCandidates()
    {
        var candidates = new List<WindowsDriveCandidate>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                var driveType = drive.DriveType;
                if (driveType == DriveType.NoRootDirectory) continue;
                candidates.Add(new WindowsDriveCandidate(drive.RootDirectory.FullName, driveType));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }
        return candidates;
    }

    private static WindowsDriveProbeResult ProbeSystemDrive(WindowsDriveCandidate candidate)
    {
        var drive = new DriveInfo(candidate.RootPath);
        if (!drive.IsReady) return new WindowsDriveProbeResult(false, null);
        string? label = null;
        try
        {
            label = drive.VolumeLabel;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
        }
        return new WindowsDriveProbeResult(true, label);
    }
}
