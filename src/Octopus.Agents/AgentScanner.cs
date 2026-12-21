using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Agents;

/// <summary>
/// Finds installed agents by running every candidate's version command. The candidates come from the login shell's
/// PATH, then from the directories agent installers usually write to (<see cref="AgentSearchPaths"/>) and from the
/// definition's own <c>detect.extraDirs</c>. See design/05 section 5.
/// </summary>
public sealed partial class AgentScanner : IAgentScanner
{
    private const string CacheFileName = "agent-scan.json";
    private const int MaxConcurrency = 8;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    private readonly IAgentCatalog _catalog;
    private readonly IExecutableLocator _locator;
    private readonly IProcessRunner _runner;
    private readonly ILoginEnvironment _loginEnvironment;
    private readonly IAppPaths _paths;
    private readonly Func<IReadOnlyDictionary<string, string>?, IReadOnlyList<string>> _searchDirectories;
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly Lock _gate = new();
    private AgentScanResult _current = new();
    private int _scanning;
    private int _completedScans;

    public AgentScanner(
        IAgentCatalog catalog,
        IExecutableLocator locator,
        IProcessRunner runner,
        ILoginEnvironment loginEnvironment,
        IAppPaths paths,
        Func<IReadOnlyList<string>>? searchDirectories = null)
    {
        _searchDirectories = searchDirectories is not null
            ? _ => searchDirectories()
            : AgentSearchPaths.ForThisMachine;
        _catalog = catalog;
        _locator = locator;
        _runner = runner;
        _loginEnvironment = loginEnvironment;
        _paths = paths;
    }

    public AgentScanResult Current
    {
        get { lock (_gate) { return _current; } }
    }

    public bool IsScanning => Volatile.Read(ref _scanning) > 0;

    public event EventHandler? Changed;

    public AgentInstallation? Find(string agentId) =>
        Current.Installations.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));

    public async Task LoadCacheAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var path = Path.Combine(_paths.CacheDirectory, CacheFileName);
            if (!File.Exists(path))
            {
                return;
            }
            var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            var result = JsonSerializer.Deserialize(text, AgentJsonContext.Default.AgentScanResult);
            if (result is null)
            {
                return;
            }
            // An agent that was uninstalled since the last run must not show as installed until the scan finishes.
            result.Installations = result.Installations.Where(i => File.Exists(i.Path)).ToList();
            lock (_gate)
            {
                // A scan that finished meanwhile is newer than the cache.
                if (_current.ScannedAt != default)
                {
                    return;
                }
                _current = result;
            }
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // A broken cache is simply ignored.
        }
    }

    public async Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Interlocked.Increment(ref _scanning);
            Changed?.Invoke(this, EventArgs.Empty);
            try
            {
                var env = Volatile.Read(ref _completedScans) > 0
                    ? await _loginEnvironment.RefreshAsync(cancellationToken).ConfigureAwait(false)
                    : await _loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
                var path = WithSearchDirectories(GetPath(env), _searchDirectories(env));
                var directoryIndex = CanUseDirectoryIndex() ? DirectoryIndex.Build(path) : null;
                var definitions = _catalog.Definitions.ToList();
                var found = new AgentInstallation?[definitions.Count];
                Dictionary<string, AgentInstallation> cachedById;
                lock (_gate)
                {
                    cachedById = new Dictionary<string, AgentInstallation>(_current.Installations.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (var item in _current.Installations)
                    {
                        cachedById[item.AgentId] = item;
                    }
                }

                await Parallel.ForEachAsync(
                    Enumerable.Range(0, definitions.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrency, CancellationToken = cancellationToken },
                    async (i, ct) =>
                    {
                        cachedById.TryGetValue(definitions[i].Id, out var cached);
                        found[i] = await ProbeAsync(definitions[i], env, path, directoryIndex, cached, ct).ConfigureAwait(false);
                    })
                    .ConfigureAwait(false);

                var result = new AgentScanResult
                {
                    ScannedAt = DateTimeOffset.UtcNow,
                    Installations = found.Where(f => f is not null).Select(f => f!).ToList()
                };
                lock (_gate)
                {
                    _current = result;
                }
                Interlocked.Increment(ref _completedScans);
                await WriteCacheAsync(result).ConfigureAwait(false);
                return result;
            }
            finally
            {
                Interlocked.Decrement(ref _scanning);
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private static string? GetPath(IReadOnlyDictionary<string, string> env)
    {
        foreach (var (k, v) in env)
        {
            if (string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase))
            {
                return v;
            }
        }
        return null;
    }

    /// <summary>PATH followed by the directories that are not on it yet.</summary>
    private static string? WithSearchDirectories(string? path, IReadOnlyList<string> directories)
    {
        if (directories.Count == 0)
        {
            return path;
        }
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var known = new HashSet<string>(
            (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(d => d.TrimEnd('/', '\\')),
            comparer);
        var extra = directories.Where(d => known.Add(d.TrimEnd('/', '\\'))).ToList();
        return extra.Count == 0 ? path : string.Join(Path.PathSeparator, new[] { path ?? "" }.Concat(extra).Where(p => p.Length > 0));
    }

    private bool CanUseDirectoryIndex() =>
        _locator is UnixExecutableLocator
        || string.Equals(_locator.GetType().FullName, "Octopus.Platform.Windows.WindowsExecutableLocator", StringComparison.Ordinal);

    private IReadOnlyList<string> FindCandidates(
        string name,
        DirectoryIndex? directoryIndex,
        List<string>? ownDirectories,
        string? searchPath)
    {
        if (directoryIndex is null || string.IsNullOrEmpty(name) || name.AsSpan().IndexOfAny('/', '\\') >= 0)
        {
            return _locator.FindAll(name, searchPath);
        }

        List<string>? matches = null;
        HashSet<string>? seen = null;
        directoryIndex.Find(name, ref matches, ref seen);

        if (ownDirectories is { Count: > 0 })
        {
            List<string>? unindexedDirs = null;
            for (var i = 0; i < ownDirectories.Count; i++)
            {
                var dir = ownDirectories[i];
                if (!directoryIndex.ContainsDirectory(dir))
                {
                    unindexedDirs ??= [];
                    unindexedDirs.Add(dir);
                }
            }
            if (unindexedDirs is not null)
            {
                var extraPath = string.Join(Path.PathSeparator, unindexedDirs);
                var extraMatches = _locator.FindAll(name, extraPath);
                if (extraMatches.Count > 0)
                {
                    var isWindows = OperatingSystem.IsWindows();
                    seen ??= new HashSet<string>(isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                    matches ??= [];
                    for (var i = 0; i < extraMatches.Count; i++)
                    {
                        var candidate = extraMatches[i];
                        var key = isWindows ? Path.GetFullPath(candidate) : UnixFile.ResolveRealPath(candidate);
                        if (seen.Add(key))
                        {
                            matches.Add(candidate);
                        }
                    }
                }
            }
        }

        if (matches is null) return [];
        return matches;
    }

    private async Task<AgentInstallation?> ProbeAsync(
        AgentDefinition def,
        IReadOnlyDictionary<string, string> loginEnv,
        string? path,
        DirectoryIndex? directoryIndex,
        AgentInstallation? cached,
        CancellationToken ct)
    {
        // A malformed user file can carry a null detect block; it simply has nothing to probe.
        if (def.Detect is not { } detect)
        {
            return null;
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        IReadOnlyDictionary<string, string> env;
        if (detect.ProbeEnv.Count > 0)
        {
            var merged = new Dictionary<string, string>(loginEnv, pathComparer);
            foreach (var (k, v) in detect.ProbeEnv)
            {
                merged[k] = v;
            }
            env = merged;
        }
        else
        {
            env = loginEnv;
        }

        List<string>? ownDirectories = null;
        if (detect.ExtraDirs.Count > 0)
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (var d in detect.ExtraDirs)
            {
                var expanded = AgentSearchPaths.Expand(
                    d,
                    home,
                    key => env.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val : Environment.GetEnvironmentVariable(key));
                if (expanded.Length > 0 && Directory.Exists(expanded))
                {
                    ownDirectories ??= [];
                    ownDirectories.Add(expanded);
                }
            }
        }
        var searchPath = ownDirectories is { Count: > 0 } ? WithSearchDirectories(path, ownDirectories) : path;
        var tried = new HashSet<string>(pathComparer);

        foreach (var name in detect.Executables)
        {
            IReadOnlyList<string> candidates;
            try
            {
                candidates = FindCandidates(name, directoryIndex, ownDirectories, searchPath);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                ct.ThrowIfCancellationRequested();
                // Two names of one program (qoder and qodercli, kilo and kilocode) are started once.
                var realPath = RealPath(candidate);
                if (!tried.Add(realPath))
                {
                    continue;
                }
                var hasStamp = TryReadFileStamp(realPath, out var fileLength, out var lastWriteUtcTicks);
                if (hasStamp
                    && cached is { FileLength: { } cachedLen, LastWriteUtcTicks: { } cachedTicks }
                    && pathComparer.Equals(cached.Path, candidate)
                    && pathComparer.Equals(cached.RealPath, realPath)
                    && cachedLen == fileLength
                    && cachedTicks == lastWriteUtcTicks)
                {
                    return new AgentInstallation
                    {
                        AgentId = def.Id,
                        Path = candidate,
                        Version = cached.Version,
                        RealPath = realPath,
                        FileLength = fileLength,
                        LastWriteUtcTicks = lastWriteUtcTicks,
                    };
                }
                ProcessResult result;
                try
                {
                    var probeEnv = WithRuntimeNextToIt(env, pathComparer, candidate, searchPath);
                    result = await _runner.RunAsync(candidate, detect.VersionArgs, probeEnv, null, ProbeTimeout, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    continue;
                }
                if (!result.Succeeded)
                {
                    continue;
                }
                var output = StripAnsi(result.StandardOutput + "\n" + result.StandardError);
                if (!MatchesFingerprint(detect.Fingerprint, output))
                {
                    continue;
                }
                return new AgentInstallation
                {
                    AgentId = def.Id,
                    Path = candidate,
                    Version = ExtractVersion(def, output),
                    RealPath = hasStamp ? realPath : null,
                    FileLength = hasStamp ? fileLength : null,
                    LastWriteUtcTicks = hasStamp ? lastWriteUtcTicks : null,
                };
            }
        }
        return null;
    }

    private static bool TryReadFileStamp(string path, out long length, out long lastWriteUtcTicks)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists)
            {
                length = info.Length;
                lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
        length = 0;
        lastWriteUtcTicks = 0;
        return false;
    }

    /// <summary>
    /// The environment for one probe, with the full search path. A script that starts with <c>env node</c> finds the
    /// Node that sits in its own directory (nvm, fnm, volta), which the login shell's PATH may not list.
    /// </summary>
    private static Dictionary<string, string> WithRuntimeNextToIt(
        IReadOnlyDictionary<string, string> env,
        StringComparer comparer,
        string candidate,
        string? searchPath)
    {
        var copy = new Dictionary<string, string>(env, comparer);
        var directory = Path.GetDirectoryName(candidate);
        var pathKey = copy.Keys.FirstOrDefault(k => string.Equals(k, "PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(searchPath)) parts.Add(searchPath);
        if (!string.IsNullOrEmpty(directory)
            && !(searchPath ?? "").Split(Path.PathSeparator).Contains(directory, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            parts.Add(directory);
        }
        if (parts.Count > 0)
        {
            copy[pathKey] = string.Join(Path.PathSeparator, parts);
        }
        return copy;
    }

    /// <summary>The file a link leads to, so that a name and its alias count once.</summary>
    private static string RealPath(string candidate)
    {
        try
        {
            return File.ResolveLinkTarget(candidate, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return candidate;
        }
    }

    /// <summary>True without a fingerprint; otherwise when the output contains any <c>|</c> separated alternative.</summary>
    internal static bool MatchesFingerprint(string? fingerprint, string output)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return true;
        }
        return fingerprint
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(f => output.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    internal static string StripAnsi(string text) => text.Contains('\u001b') ? AnsiRegex().Replace(text, "") : text;

    [GeneratedRegex(@"\u001b\[[0-9;?]*[ -/]*[@-~]|\u001b\][^\u0007\u001b]*(?:\u0007|\u001b\\)")]
    private static partial Regex AnsiRegex();

    /// <summary>The first version-looking number, for a CLI whose output the definition's regex does not fit.</summary>
    [GeneratedRegex(@"\bv?(\d+\.\d+\.\d+(?:[-+][0-9A-Za-z][0-9A-Za-z.\-]*)?)")]
    private static partial Regex AnyVersionRegex();

    internal static string? ExtractVersion(AgentDefinition def, string output)
    {
        var versionRegex = def.Detect?.VersionRegex;
        if (!string.IsNullOrEmpty(versionRegex))
        {
            try
            {
                var match = Regex.Match(output, versionRegex, RegexOptions.Multiline, TimeSpan.FromSeconds(1));
                if (match.Success)
                {
                    return match.Groups.Count > 1 && match.Groups[1].Success ? match.Groups[1].Value : match.Value;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
            {
                // A broken pattern in a user's definition falls through to the generic one.
            }
        }
        // A new release that words its output differently still shows a version.
        var any = AnyVersionRegex().Match(output);
        return any.Success ? any.Groups[1].Value : null;
    }

    private async Task WriteCacheAsync(AgentScanResult result)
    {
        try
        {
            Directory.CreateDirectory(_paths.CacheDirectory);
            var path = Path.Combine(_paths.CacheDirectory, CacheFileName);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(result, AgentJsonContext.Default.AgentScanResult))
                .ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The cache is an optimisation only.
        }
    }

    private readonly record struct IndexedFile(int DirOrder, string FullPath);

    /// <summary>
    /// Single-pass filename index built once per scan over every unique directory in PATH + search paths so probing
    /// dozens of agents avoids thousands of repeated per-directory <c>stat</c>/<c>File.Exists</c> syscalls.
    /// </summary>
    private sealed class DirectoryIndex
    {
        private const string DefaultWindowsPathExt = ".COM;.EXE;.BAT;.CMD";

        private readonly Dictionary<string, List<IndexedFile>> _byName;
        private readonly HashSet<string> _indexedDirs;
        private readonly string[] _windowsExtensions;
        private readonly bool _isWindows;

        private DirectoryIndex(
            Dictionary<string, List<IndexedFile>> byName,
            HashSet<string> indexedDirs,
            string[] windowsExtensions,
            bool isWindows)
        {
            _byName = byName;
            _indexedDirs = indexedDirs;
            _windowsExtensions = windowsExtensions;
            _isWindows = isWindows;
        }

        public static DirectoryIndex Build(string? pathVariable)
        {
            var isWindows = OperatingSystem.IsWindows();
            var comparer = isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var byName = new Dictionary<string, List<IndexedFile>>(comparer);
            var indexedDirs = new HashSet<string>(comparer);
            var windowsExtensions = isWindows ? ReadWindowsPathExt() : [];

            if (!string.IsNullOrEmpty(pathVariable))
            {
                var parts = pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
                var dirOrder = 0;
                for (var i = 0; i < parts.Length; i++)
                {
                    var dir = isWindows ? parts[i].Trim().Trim('"') : parts[i];
                    if (dir.Length == 0) continue;
                    var key = NormalizeDirKey(dir);
                    if (!indexedDirs.Add(key)) continue;

                    var currentOrder = dirOrder++;
                    if (!Directory.Exists(dir)) continue;

                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(dir))
                        {
                            var fileName = Path.GetFileName(file);
                            if (string.IsNullOrEmpty(fileName)) continue;
                            if (!byName.TryGetValue(fileName, out var list))
                            {
                                list = [];
                                byName[fileName] = list;
                            }
                            list.Add(new IndexedFile(currentOrder, file));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
                    {
                    }
                }
            }

            return new DirectoryIndex(byName, indexedDirs, windowsExtensions, isWindows);
        }

        public bool ContainsDirectory(string directory) => _indexedDirs.Contains(NormalizeDirKey(directory));

        public void Find(string name, ref List<string>? matches, ref HashSet<string>? seen)
        {
            if (!_isWindows)
            {
                if (!_byName.TryGetValue(name, out var entries)) return;
                for (var i = 0; i < entries.Count; i++)
                {
                    var candidate = entries[i].FullPath;
                    if (!UnixFile.IsExecutableFile(candidate)) continue;
                    seen ??= new HashSet<string>(StringComparer.Ordinal);
                    if (seen.Add(UnixFile.ResolveRealPath(candidate)))
                    {
                        matches ??= [];
                        matches.Add(candidate);
                    }
                }
                return;
            }

            var names = WindowsNamesToTry(name);
            List<(int DirOrder, int ExtOrder, string FullPath)>? hits = null;
            for (var extOrder = 0; extOrder < names.Length; extOrder++)
            {
                if (!_byName.TryGetValue(names[extOrder], out var entries)) continue;
                hits ??= [];
                for (var j = 0; j < entries.Count; j++)
                {
                    hits.Add((entries[j].DirOrder, extOrder, entries[j].FullPath));
                }
            }
            if (hits is null) return;
            if (hits.Count > 1)
            {
                hits.Sort(static (a, b) =>
                {
                    var cmp = a.DirOrder.CompareTo(b.DirOrder);
                    return cmp != 0 ? cmp : a.ExtOrder.CompareTo(b.ExtOrder);
                });
            }

            seen ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            matches ??= [];
            for (var i = 0; i < hits.Count; i++)
            {
                var candidate = hits[i].FullPath;
                if (seen.Add(Path.GetFullPath(candidate)))
                {
                    matches.Add(candidate);
                }
            }
        }

        private string[] WindowsNamesToTry(string name)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 0)
            {
                for (var i = 0; i < _windowsExtensions.Length; i++)
                {
                    if (string.Equals(_windowsExtensions[i], extension, StringComparison.OrdinalIgnoreCase))
                    {
                        return [name];
                    }
                }
            }
            var candidates = new string[_windowsExtensions.Length];
            for (var i = 0; i < _windowsExtensions.Length; i++)
            {
                candidates[i] = name + _windowsExtensions[i];
            }
            return candidates;
        }

        private static string[] ReadWindowsPathExt()
        {
            var pathExt = Environment.GetEnvironmentVariable("PATHEXT");
            if (string.IsNullOrWhiteSpace(pathExt)) pathExt = DefaultWindowsPathExt;
            return pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        private static string NormalizeDirKey(string dir)
        {
            var trimmed = dir.TrimEnd('/', '\\');
            return trimmed.Length > 0 ? trimmed : dir;
        }
    }
}
