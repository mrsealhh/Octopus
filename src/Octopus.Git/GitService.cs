using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Octopus.Platform;

namespace Octopus.Git;

/// <summary>
/// Reads a repository by running the user's own <c>git</c>. Every command reads, except staging, unstaging and
/// committing (see <see cref="IGitService"/>).
/// </summary>
public sealed partial class GitService(IProcessRunner runner, IExecutableLocator locator, ILoginEnvironment loginEnvironment) : IGitService
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>Listing every untracked file may be slow in a huge repository; past this the folders are listed instead.</summary>
    private static readonly TimeSpan AllUntrackedTimeout = TimeSpan.FromSeconds(2);

    private static readonly IReadOnlyDictionary<string, string> GitEnvironment = new Dictionary<string, string>
    {
        ["GIT_OPTIONAL_LOCKS"] = "0",
        ["LC_ALL"] = "C",
    };

    private readonly ConcurrentDictionary<string, bool> _slowRepositories = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, GitDirectories> _gitDirectoriesCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedRepoRoot> _repoRootCache = new(StringComparer.Ordinal);
    private readonly Lock _gitLookupGate = new();
    private Task<string?>? _findGitTask;
    private const int MaxCachedGitDirectories = 128;
    private const int MaxCachedRepoRoots = 128;
    private static readonly TimeSpan RepoRootCacheTtl = TimeSpan.FromSeconds(30);

    private readonly record struct CachedRepoRoot(string? Root, long CachedAtTimestamp);

    public async Task<string?> FindRepositoryRootAsync(string directory, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directory)) return null;
        var key = NormalizeDirectoryKey(directory);

        if (_repoRootCache.TryGetValue(key, out var cached)
            && Stopwatch.GetElapsedTime(cached.CachedAtTimestamp) < RepoRootCacheTtl)
        {
            if (cached.Root is not null)
            {
                if (Directory.Exists(cached.Root) && HasGitMarker(cached.Root))
                {
                    return cached.Root;
                }
            }
            else if (!HasGitMarkerInDirectoryOrAncestors(key))
            {
                return null;
            }
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_DIR"))
            && !HasGitMarkerInDirectoryOrAncestors(key))
        {
            CacheRepoRoot(key, null);
            return null;
        }

        var result = await RunAsync(["-C", directory, "rev-parse", "--show-toplevel"], null, cancellationToken).ConfigureAwait(false);
        if (result is not { Succeeded: true })
        {
            CacheRepoRoot(key, null);
            return null;
        }
        var rawRoot = result.StandardOutput.Trim();
        if (rawRoot.Length == 0)
        {
            CacheRepoRoot(key, null);
            return null;
        }
        var root = NormalizeDirectoryKey(rawRoot);
        CacheRepoRoot(key, root);
        if (!string.Equals(root, key, StringComparison.Ordinal))
        {
            CacheRepoRoot(root, root);
        }
        return root;
    }

    private void CacheRepoRoot(string key, string? root)
    {
        if (_repoRootCache.Count >= MaxCachedRepoRoots && !_repoRootCache.ContainsKey(key))
        {
            _repoRootCache.Clear();
        }
        _repoRootCache[key] = new CachedRepoRoot(root, Stopwatch.GetTimestamp());
    }

    private static string NormalizeDirectoryKey(string directory)
    {
        var full = Path.GetFullPath(directory);
        var rootLength = Path.GetPathRoot(full)?.Length ?? 0;
        while (full.Length > rootLength && Path.EndsInDirectorySeparator(full))
        {
            full = Path.TrimEndingDirectorySeparator(full);
        }
        return full;
    }

    private static bool HasGitMarker(string directory)
    {
        var dotGit = Path.Combine(directory, ".git");
        return Directory.Exists(dotGit) || File.Exists(dotGit);
    }

    private static bool HasGitMarkerInDirectoryOrAncestors(string directory)
    {
        var current = directory;
        while (!string.IsNullOrEmpty(current))
        {
            if (HasGitMarker(current)) return true;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
            {
                break;
            }
            current = parent;
        }
        return false;
    }

    public async Task<GitStatus?> GetStatusAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        string[] Command(string untracked) =>
            ["-C", repositoryRoot, "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=" + untracked];

        ProcessResult? result = null;
        if (!_slowRepositories.ContainsKey(repositoryRoot))
        {
            result = await RunAsync(Command("all"), null, cancellationToken, AllUntrackedTimeout).ConfigureAwait(false);
            if (result is { TimedOut: true }) _slowRepositories[repositoryRoot] = true;
        }
        if (result is null or { TimedOut: true })
        {
            result = await RunAsync(Command("normal"), null, cancellationToken).ConfigureAwait(false);
        }
        return result is { Succeeded: true } ? PorcelainV2Parser.Parse(result.StandardOutput, repositoryRoot) : null;
    }

    public Task<IReadOnlyList<GitCommit>> GetLogAsync(string repositoryRoot, int count = 50, CancellationToken cancellationToken = default) =>
        GetLogPageAsync(repositoryRoot, count, skip: 0, cancellationToken);

    public async Task<IReadOnlyList<GitCommit>> GetLogPageAsync(string repositoryRoot, int count, int skip, CancellationToken cancellationToken = default)
    {
        if (count <= 0) return [];
        List<string> args = [with(capacity: 8), "-C", repositoryRoot, "log"];
        if (skip > 0) args.Add("--skip=" + skip.ToString(CultureInfo.InvariantCulture));
        args.Add("-n");
        args.Add(count.ToString(CultureInfo.InvariantCulture));
        args.Add("--pretty=format:%H%x1f%h%x1f%s%x1f%an%x1f%aI%x1e");
        var result = await RunAsync([.. args], null, cancellationToken).ConfigureAwait(false);
        if (result is not { Succeeded: true }) return [];
        var commits = new List<GitCommit>();
        foreach (var record in result.StandardOutput.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Trim('\n', '\r').Split('\x1f');
            if (fields.Length < 5) continue;
            if (!DateTimeOffset.TryParse(fields[4], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            commits.Add(new GitCommit(fields[0], fields[1], fields[2], fields[3], date));
        }
        return commits;
    }

    public async Task<IReadOnlyList<GitGraphCommit>> GetBranchGraphAsync(string repositoryRoot, int count = 20, CancellationToken cancellationToken = default)
    {
        if (count <= 0) return [];
        var result = await RunAsync(
            ["-C", repositoryRoot, "log", "--branches", "HEAD", "--topo-order",
             "-n", count.ToString(CultureInfo.InvariantCulture),
             "--decorate=full", "--shortstat",
             "--pretty=format:%x1e%H%x1f%h%x1f%P%x1f%D%x1f%s%x1f%b%x1f%an%x1f%aI%x1f"],
            null, cancellationToken).ConfigureAwait(false);
        if (result is not { Succeeded: true }) return [];

        var commits = new List<GitGraphCommit>();
        foreach (var record in result.StandardOutput.Split('\x1e', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Split('\x1f');
            if (fields.Length < 8) continue;
            var hash = fields[0].Trim('\r', '\n');
            if (hash.Length == 0) continue;
            if (!DateTimeOffset.TryParse(fields[7].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;

            var parents = fields[2].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var (branches, tag) = ParseDecorations(fields[3]);
            var body = fields[5].Replace("\r\n", "\n").Trim();
            var (files, additions, deletions) = fields.Length > 8 ? ParseShortStat(fields[8]) : (null, null, null);
            commits.Add(new GitGraphCommit(
                hash,
                fields[1].Trim(),
                parents,
                branches,
                tag,
                fields[4].TrimEnd('\r', '\n'),
                body.Length > 0 ? body : null,
                fields[6].Trim(),
                date,
                additions,
                deletions,
                files));
        }
        return commits;
    }

    private static (IReadOnlyList<string> Branches, string? Tag) ParseDecorations(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ([], null);
        var branches = new List<string>();
        string? tag = null;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            const string headPrefix = "HEAD -> ";
            const string headsPrefix = "refs/heads/";
            const string tagPrefix = "tag: refs/tags/";

            if (part.StartsWith(headPrefix, StringComparison.Ordinal))
            {
                var target = part[headPrefix.Length..];
                var name = target.StartsWith(headsPrefix, StringComparison.Ordinal) ? target[headsPrefix.Length..] : target;
                if (name.Length > 0 && !branches.Contains(name, StringComparer.Ordinal)) branches.Insert(0, name);
            }
            else if (part.StartsWith(headsPrefix, StringComparison.Ordinal))
            {
                var name = part[headsPrefix.Length..];
                if (name.Length > 0 && !branches.Contains(name, StringComparer.Ordinal)) branches.Add(name);
            }
            else if (tag is null && part.StartsWith(tagPrefix, StringComparison.Ordinal))
            {
                var name = part[tagPrefix.Length..];
                if (name.Length > 0) tag = name;
            }
        }
        return (branches, tag);
    }

    private static (int? Files, int? Additions, int? Deletions) ParseShortStat(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, null, null);
        int? files = null;
        int? additions = null;
        int? deletions = null;
        foreach (var segment in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var space = segment.IndexOf(' ');
            if (space <= 0 || !int.TryParse(segment[..space], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) continue;
            if (segment.Contains("file", StringComparison.Ordinal)) files = value;
            else if (segment.Contains("insertion", StringComparison.Ordinal)) additions = value;
            else if (segment.Contains("deletion", StringComparison.Ordinal)) deletions = value;
        }
        if (files is null && additions is null && deletions is null) return (null, null, null);
        return (files, additions ?? 0, deletions ?? 0);
    }

    /// <summary>A file bigger than this is not read to be shown as "all added".</summary>
    public const long MaxFileBytes = 1024 * 1024;

    /// <summary>A diff with more changed lines than this is not even asked for.</summary>
    public const int MaxChangedLines = 100_000;

    private static readonly string[] DiffOptions = ["--no-color", "--no-ext-diff", "--no-textconv", "-U3"];

    public async Task<GitFileDiff?> GetFileDiffAsync(string repositoryRoot, string path, bool staged, string? originalPath = null, CancellationToken cancellationToken = default)
    {
        string[] paths = staged && originalPath is not null ? [originalPath, path] : [path];
        string[] scope = staged ? ["--cached", "-M", "--"] : ["--"];

        // Counting first tells binary files and huge diffs apart without reading them.
        var numstat = await RunAsync(["-C", repositoryRoot, "diff", .. scope.Take(scope.Length - 1), "--numstat", "--", .. paths], null, cancellationToken).ConfigureAwait(false);
        if (numstat is not { Succeeded: true }) return null;
        var counts = numstat.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (counts.Length == 0)
        {
            return staged ? GitFileDiff.Of(GitFileDiffKind.Empty) : await UntrackedDiffAsync(repositoryRoot, path, cancellationToken).ConfigureAwait(false);
        }
        long changed = 0;
        foreach (var line in counts)
        {
            var fields = line.Split('\t');
            if (fields.Length < 3) continue;
            if (fields[0] == "-" || fields[1] == "-") return GitFileDiff.Of(GitFileDiffKind.Binary);
            if (long.TryParse(fields[0], out var a) && long.TryParse(fields[1], out var r)) changed += a + r;
        }
        if (changed > MaxChangedLines) return GitFileDiff.Of(GitFileDiffKind.TooLarge);

        var diff = await RunAsync(["-C", repositoryRoot, "diff", .. DiffOptions, .. scope, .. paths], null, cancellationToken).ConfigureAwait(false);
        return diff is { Succeeded: true } ? GitDiffParser.Parse(diff.StandardOutput) : null;
    }

    public async Task<GitFileDiffPair?> GetFileDiffPairAsync(string repositoryRoot, string path, bool staged, string? originalPath = null, string? commit = null, CancellationToken cancellationToken = default)
    {
        var oldPath = originalPath ?? path;
        if (commit is not null)
        {
            if (!IsHash(commit)) return null;
            var origTask = ReadGitObjectTextAsync(repositoryRoot, $"{commit}^:{oldPath}", cancellationToken);
            var modTask = ReadGitObjectTextAsync(repositoryRoot, $"{commit}:{path}", cancellationToken);
            var orig = await origTask.ConfigureAwait(false);
            var mod = await modTask.ConfigureAwait(false);
            return orig is null || mod is null ? null : new GitFileDiffPair(orig, mod, CanEditModified: false);
        }
        if (staged)
        {
            var origTask = ReadGitObjectTextAsync(repositoryRoot, $"HEAD:{oldPath}", cancellationToken);
            var modTask = ReadGitObjectTextAsync(repositoryRoot, $":0:{path}", cancellationToken);
            var orig = await origTask.ConfigureAwait(false);
            var mod = await modTask.ConfigureAwait(false);
            return orig is null || mod is null ? null : new GitFileDiffPair(orig, mod, CanEditModified: false);
        }
        else
        {
            var origTask = ReadGitObjectTextAsync(repositoryRoot, $":0:{oldPath}", cancellationToken);
            var worktreeTask = ReadWorktreeTextAsync(repositoryRoot, path, cancellationToken);
            var orig = await origTask.ConfigureAwait(false);
            var worktree = await worktreeTask.ConfigureAwait(false);
            return orig is null || worktree is null ? null : new GitFileDiffPair(orig, worktree.Value.Text, worktree.Value.CanEdit);
        }
    }

    public async Task<GitObjectReadResult> ReadObjectTextAsync(
        string repositoryRoot,
        string gitRef,
        string relativePath,
        int maxBytes = 2 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (!TryBuildObjectSpec(gitRef, relativePath, out var objectSpec))
        {
            return GitObjectReadResult.InvalidSpec;
        }

        var boundedMax = Math.Clamp(maxBytes, 1024L, MaxFileBytes);
        var sizeResult = await RunAsync(["-C", repositoryRoot, "cat-file", "-s", objectSpec], null, cancellationToken).ConfigureAwait(false);
        if (sizeResult is not { Succeeded: true })
        {
            return GitObjectReadResult.NotFound;
        }
        if (long.TryParse(sizeResult.StandardOutput.Trim(), CultureInfo.InvariantCulture, out var bytes) && bytes > boundedMax)
        {
            return GitObjectReadResult.TooLarge;
        }

        var show = await RunAsync(["-C", repositoryRoot, "show", objectSpec], null, cancellationToken).ConfigureAwait(false);
        if (show is not { Succeeded: true })
        {
            return GitObjectReadResult.NotFound;
        }

        var text = show.StandardOutput;
        if (text.AsSpan(0, Math.Min(text.Length, 8192)).IndexOf('\0') >= 0)
        {
            return GitObjectReadResult.Binary;
        }
        return new GitObjectReadResult(GitObjectReadStatus.Found, text);
    }

    public async Task<GitCommandResult> StagePatchAsync(string repositoryRoot, string unifiedPatch, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(unifiedPatch))
        {
            return new GitCommandResult(false, "Empty patch.");
        }
        var git = await FindGitAsync(cancellationToken).ConfigureAwait(false);
        if (git is null) return new GitCommandResult(false, "git was not found.");
        try
        {
            var payload = System.Text.Encoding.UTF8.GetBytes(unifiedPatch);
            string[] arguments = ["-c", "core.quotepath=false", "-C", repositoryRoot, "apply", "--cached", "--unidiff-zero", "--whitespace=nowarn", "-"];
            var result = await runner.RunWithInputAsync(git, arguments, payload, Timeout, cancellationToken).ConfigureAwait(false);
            return Failure(result) ?? GitCommandResult.Ok;
        }
        catch (NotSupportedException e)
        {
            return new GitCommandResult(false, e.Message);
        }
    }

    private static bool TryBuildObjectSpec(string? gitRef, string? relativePath, out string objectSpec)
    {
        objectSpec = "";
        if (string.IsNullOrWhiteSpace(gitRef) || string.IsNullOrWhiteSpace(relativePath)) return false;

        var trimmedRef = gitRef.Trim();
        string refPrefix;
        if (string.Equals(trimmedRef, "INDEX", StringComparison.OrdinalIgnoreCase))
        {
            refPrefix = ":0";
        }
        else
        {
            if (trimmedRef.StartsWith('-') || trimmedRef.Contains("..", StringComparison.Ordinal)) return false;
            foreach (var c in trimmedRef)
            {
                var valid = char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '/' or '-' or '~' or '^' or '@' or '{' or '}';
                if (!valid) return false;
            }
            refPrefix = trimmedRef;
        }

        var normalizedPath = relativePath.Replace('\\', '/').Trim();
        if (normalizedPath.Length == 0 || normalizedPath.StartsWith('/') || normalizedPath.StartsWith(':')) return false;
        foreach (var c in normalizedPath)
        {
            if (c == '\0' || c == '\r' || c == '\n') return false;
        }
        foreach (var segment in normalizedPath.Split('/'))
        {
            if (segment is "" or "." or "..") return false;
        }

        objectSpec = $"{refPrefix}:{normalizedPath}";
        return true;
    }

    private async Task<string?> ReadGitObjectTextAsync(string repositoryRoot, string objectSpec, CancellationToken cancellationToken)
    {
        var sizeResult = await RunAsync(["-C", repositoryRoot, "cat-file", "-s", objectSpec], null, cancellationToken).ConfigureAwait(false);
        if (sizeResult is not { Succeeded: true }) return "";
        if (long.TryParse(sizeResult.StandardOutput.Trim(), CultureInfo.InvariantCulture, out var bytes) && bytes > MaxFileBytes) return null;
        var show = await RunAsync(["-C", repositoryRoot, "show", objectSpec], null, cancellationToken).ConfigureAwait(false);
        if (show is not { Succeeded: true }) return "";
        var text = show.StandardOutput;
        if (text.AsSpan(0, Math.Min(text.Length, 8192)).IndexOf('\0') >= 0) return null;
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    private static async Task<(string Text, bool CanEdit)?> ReadWorktreeTextAsync(string repositoryRoot, string path, CancellationToken cancellationToken)
    {
        try
        {
            var full = Path.Combine(repositoryRoot, path.Replace('/', Path.DirectorySeparatorChar));
            var info = new FileInfo(full);
            if (!info.Exists) return ("", false);
            if (info.Length > MaxFileBytes) return null;
            var bytes = await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false);
            if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8192)) >= 0) return null;
            var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var offset = hasBom ? 3 : 0;
            try
            {
                var strict = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                var text = strict.GetString(bytes, offset, bytes.Length - offset);
                return (text.Replace("\r\n", "\n").Replace('\r', '\n'), true);
            }
            catch (System.Text.DecoderFallbackException)
            {
                var fallback = System.Text.Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
                return (fallback.Replace("\r\n", "\n").Replace('\r', '\n'), false);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A file git does not track yet shows as all added, read here (git has no read-only way to diff it against nothing).</summary>
    private async Task<GitFileDiff?> UntrackedDiffAsync(string repositoryRoot, string path, CancellationToken cancellationToken)
    {
        var untracked = await RunAsync(
            ["-C", repositoryRoot, "ls-files", "--others", "--exclude-standard", "--", path], null, cancellationToken).ConfigureAwait(false);
        if (untracked is not { Succeeded: true }) return null;
        if (untracked.StandardOutput.Length == 0) return GitFileDiff.Of(GitFileDiffKind.Empty);
        try
        {
            var full = Path.Combine(repositoryRoot, path);
            var info = new FileInfo(full);
            if (!info.Exists) return GitFileDiff.Of(GitFileDiffKind.Empty);
            if (info.Length > MaxFileBytes) return GitFileDiff.Of(GitFileDiffKind.TooLarge);
            var bytes = await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false);
            if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8192)) >= 0) return GitFileDiff.Of(GitFileDiffKind.Binary);
            return GitDiffParser.AllAdded(System.Text.Encoding.UTF8.GetString(bytes));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public async Task<GitDirectories?> GetGitDirectoriesAsync(string directory, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directory)) return null;
        var key = NormalizeDirectoryKey(directory);
        if (_gitDirectoriesCache.TryGetValue(key, out var cached) && Directory.Exists(cached.GitDirectory))
        {
            return cached;
        }
        if (_repoRootCache.TryGetValue(key, out var rootEntry)
            && rootEntry.Root is { Length: > 0 } knownRoot
            && _gitDirectoriesCache.TryGetValue(knownRoot, out var cachedByRoot)
            && Directory.Exists(cachedByRoot.GitDirectory))
        {
            StoreGitDirectoriesCache(key, cachedByRoot);
            return cachedByRoot;
        }
        var resolved = await QueryGitDirectoriesAsync(directory, key, cancellationToken).ConfigureAwait(false);
        if (resolved is null) return null;
        StoreGitDirectoriesCache(key, resolved);
        if (_repoRootCache.TryGetValue(key, out var resolvedRootEntry)
            && resolvedRootEntry.Root is { Length: > 0 } cachedRoot
            && !string.Equals(cachedRoot, key, StringComparison.Ordinal))
        {
            StoreGitDirectoriesCache(cachedRoot, resolved);
        }
        if (string.Equals(Path.GetFileName(resolved.GitDirectory), ".git", StringComparison.OrdinalIgnoreCase)
            && Path.GetDirectoryName(resolved.GitDirectory) is { Length: > 0 } inferredRoot)
        {
            var normalizedInferred = NormalizeDirectoryKey(inferredRoot);
            if (!string.Equals(normalizedInferred, key, StringComparison.Ordinal))
            {
                StoreGitDirectoriesCache(normalizedInferred, resolved);
            }
        }
        return resolved;
    }

    private void StoreGitDirectoriesCache(string key, GitDirectories directories)
    {
        if (_gitDirectoriesCache.Count >= MaxCachedGitDirectories && !_gitDirectoriesCache.ContainsKey(key))
        {
            _gitDirectoriesCache.Clear();
        }
        _gitDirectoriesCache[key] = directories;
    }

    public Task<GitDirectories?> GetGitDirectoriesUncachedAsync(string directory, CancellationToken cancellationToken = default)
    {
        return !Directory.Exists(directory)
            ? Task.FromResult<GitDirectories?>(null)
            : QueryGitDirectoriesAsync(directory, Path.GetFullPath(directory), cancellationToken);
    }

    private async Task<GitDirectories?> QueryGitDirectoriesAsync(string directory, string key, CancellationToken cancellationToken)
    {
        // --path-format=absolute (git 2.31) makes both answers absolute; older git prints the common one relative to the directory.
        var result = await RunAsync(["-C", directory, "rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir"], null, cancellationToken).ConfigureAwait(false);
        if (result is not { Succeeded: true })
        {
            result = await RunAsync(["-C", directory, "rev-parse", "--absolute-git-dir", "--git-common-dir"], null, cancellationToken).ConfigureAwait(false);
        }
        if (result is not { Succeeded: true }) return null;
        var lines = result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 1) return null;
        var gitDir = Path.GetFullPath(lines[0]);
        // --git-common-dir may be relative to the directory the command ran in.
        var common = lines.Length > 1 ? Path.GetFullPath(lines[1], key) : gitDir;
        return new GitDirectories(gitDir, common);
    }

    /// <summary>Hooks (a formatter, a test run) may take long; past this the commit is given up.</summary>
    private static readonly TimeSpan CommitTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Paths are given to git in batches, so a long list never exceeds the command line limit.</summary>
    private const int PathBatch = 200;

    public async Task<GitCommandResult> WriteWorktreePatchAsync(string repositoryRoot, string outputPath, bool staged, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return new GitCommandResult(false, "An output path is required.");
        var args = staged
            ? new[] { "-C", repositoryRoot, "diff", "--cached", "--binary", "--full-index", "--output=" + outputPath, "HEAD", "--" }
            : new[] { "-C", repositoryRoot, "diff", "--binary", "--full-index", "--output=" + outputPath, "--" };
        var result = await RunAsync(args, null, cancellationToken).ConfigureAwait(false);
        if (Failure(result) is { } failure) return failure;
        try
        {
            // git creates an empty output file for an empty diff, but keep that contract explicit for older versions.
            if (!File.Exists(outputPath)) await File.WriteAllBytesAsync(outputPath, [], cancellationToken).ConfigureAwait(false);
            return GitCommandResult.Ok;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new GitCommandResult(false, e.Message);
        }
    }

    public async Task<string?> ListUntrackedFilesNulAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(["-C", repositoryRoot, "ls-files", "--others", "--exclude-standard", "-z"], null, cancellationToken).ConfigureAwait(false);
        return result is { Succeeded: true } ? result.StandardOutput : null;
    }

    public async Task<string?> ListIndexEntriesNulAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(["-C", repositoryRoot, "ls-files", "--stage", "-z"], null, cancellationToken).ConfigureAwait(false);
        return result is { Succeeded: true } ? result.StandardOutput : null;
    }

    public async Task<long?> GetBlobSizeAsync(string repositoryRoot, string objectId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(objectId)) return null;
        var sizes = await GetBlobSizesAsync(repositoryRoot, [objectId], cancellationToken).ConfigureAwait(false);
        return sizes is not null && sizes.TryGetValue(objectId, out var size) ? size : null;
    }

    public async Task<IReadOnlyDictionary<string, long>?> GetBlobSizesAsync(string repositoryRoot, IReadOnlyList<string> objectIds, CancellationToken cancellationToken = default)
    {
        var ids = objectIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) return new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var executable = await FindGitAsync(cancellationToken).ConfigureAwait(false);
        if (executable is null) return null;
        var input = System.Text.Encoding.UTF8.GetBytes(string.Concat(ids.Select(id => id + '\n')));
        string[] arguments = ["-c", "core.quotepath=false", "-C", repositoryRoot, "cat-file", "--batch-check"];
        var result = await runner.RunWithInputAsync(executable, arguments, input, Timeout, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded) return null;
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || !long.TryParse(fields[2], out var size)) return null;
            sizes[fields[0]] = size;
        }
        return ids.All(sizes.ContainsKey) ? sizes : null;
    }

    public async Task<string?> ListWorktreeDiffRawNulAsync(string repositoryRoot, bool staged, CancellationToken cancellationToken = default)
    {
        var args = staged
            ? new[] { "-C", repositoryRoot, "diff", "--cached", "--raw", "-z", "--full-index", "--abbrev=40", "--no-renames", "HEAD", "--" }
            : new[] { "-C", repositoryRoot, "diff", "--raw", "-z", "--full-index", "--abbrev=40", "--no-renames", "--" };
        var result = await RunAsync(args, null, cancellationToken).ConfigureAwait(false);
        return result is { Succeeded: true } ? result.StandardOutput : null;
    }

    public async Task<GitSnapshotInputMetadata?> ListSnapshotInputMetadataAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        var tree = await ListHeadTreeEntriesNulAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        var index = await ListIndexEntriesNulAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        var untracked = await ListUntrackedFilesNulAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        return tree is null || index is null || untracked is null ? null : new GitSnapshotInputMetadata(tree, index, untracked);
    }

    public async Task<IReadOnlySet<string>?> FilterIgnoredPathsAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        var git = await FindGitAsync(cancellationToken).ConfigureAwait(false);
        if (git is null) return null;
        var input = System.Text.Encoding.UTF8.GetBytes(string.Concat(paths.Select(path => path + '\0')));
        string[] arguments = ["-c", "core.quotepath=false", "-C", repositoryRoot, "check-ignore", "-z", "--stdin"];
        var result = await runner.RunWithInputAsync(git, arguments, input, Timeout, cancellationToken).ConfigureAwait(false);
        // check-ignore exits 1 when no path is ignored; that is a valid empty answer, while anything above 1 is an error.
        if (result.TimedOut || result.ExitCode > 1) return null;
        return result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    public async Task<string?> ListHeadTreeEntriesNulAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        var result = await RunAsync(["-C", repositoryRoot, "ls-tree", "-r", "-z", "HEAD"], null, cancellationToken).ConfigureAwait(false);
        return result is { Succeeded: true } ? result.StandardOutput : null;
    }

    public async Task<GitCommandResult> ReplaceIndexEntriesAsync(string repositoryRoot, ReadOnlyMemory<byte> indexEntriesNul, CancellationToken cancellationToken = default)
    {
        var empty = await RunAsync(["-C", repositoryRoot, "read-tree", "--empty"], null, cancellationToken).ConfigureAwait(false);
        if (Failure(empty) is { } emptyFailure) return emptyFailure;
        var git = await FindGitAsync(cancellationToken).ConfigureAwait(false);
        if (git is null) return new GitCommandResult(false, "git was not found.");
        try
        {
            string[] arguments = ["-c", "core.quotepath=false", "-C", repositoryRoot, "update-index", "-z", "--index-info"];
            var result = await runner.RunWithInputAsync(git, arguments, indexEntriesNul, Timeout, cancellationToken).ConfigureAwait(false);
            return Failure(result) ?? GitCommandResult.Ok;
        }
        catch (NotSupportedException e)
        {
            return new GitCommandResult(false, e.Message);
        }
    }

    public async Task<GitCommandResult> ApplyPatchAsync(string repositoryRoot, string patchPath, bool updateIndex, CancellationToken cancellationToken = default)
    {
        var args = updateIndex
            ? new[] { "-C", repositoryRoot, "apply", "--index", "--whitespace=nowarn", "--binary", patchPath }
            : new[] { "-C", repositoryRoot, "apply", "--whitespace=nowarn", "--binary", patchPath };
        var result = await RunAsync(args, null, cancellationToken).ConfigureAwait(false);
        return Failure(result) ?? GitCommandResult.Ok;
    }

    public Task<GitCommandResult> StageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        ChangeIndexAsync(repositoryRoot, ["add", "-A"], paths, cancellationToken);

    public Task<GitCommandResult> UnstageAsync(string repositoryRoot, IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        // "reset" also works before the first commit, where "restore --staged" has no HEAD to restore from.
        ChangeIndexAsync(repositoryRoot, ["reset", "-q"], paths, cancellationToken);

    private async Task<GitCommandResult> ChangeIndexAsync(string repositoryRoot, string[] command, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (paths.Count == 0) return GitCommandResult.Ok;
        // A path that starts with ":" would be a pathspec magic; "--" alone does not stop that.
        foreach (var batch in paths.Distinct(StringComparer.Ordinal).Select(p => p.StartsWith(':') ? "./" + p : p).Chunk(PathBatch))
        {
            var result = await RunAsync(["-C", repositoryRoot, .. command, "--", .. batch], null, cancellationToken).ConfigureAwait(false);
            if (Failure(result) is { } failure) return failure;
        }
        return GitCommandResult.Ok;
    }

    public async Task<GitCommandResult> CommitAsync(string repositoryRoot, string message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(message)) return new GitCommandResult(false, "Empty commit message.");
        return await RunLongAsync(["-C", repositoryRoot, "commit", "-q", "-m", message], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The environment of a command that runs the repository's hooks or reaches a remote: the login shell's PATH (hooks are
    /// programs such as husky; ssh and credential helpers live there too) and the SSH agent; never a terminal prompt or
    /// an editor, which would wait for ever with no one to answer.
    /// </summary>
    private async Task<Dictionary<string, string>> LongEnvironmentAsync(CancellationToken cancellationToken)
    {
        var login = await loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
        var environment = new Dictionary<string, string>(GitEnvironment)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_EDITOR"] = "true",
            ["GIT_MERGE_AUTOEDIT"] = "no",
        };
        foreach (var name in new[] { "PATH", "SSH_AUTH_SOCK", "HOME" })
        {
            if (login.TryGetValue(name, out var value) && value.Length > 0) environment[name] = value;
        }
        // ssh would ask on its terminal for an unknown host or a passphrase: there is none, so it must fail instead.
        if (!login.ContainsKey("GIT_SSH_COMMAND") && Environment.GetEnvironmentVariable("GIT_SSH_COMMAND") is null)
        {
            environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes";
        }
        return environment;
    }

    private async Task<GitCommandResult> RunLongAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var environment = await LongEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        var result = await RunAsync(arguments, null, cancellationToken, CommitTimeout, environment).ConfigureAwait(false);
        return Failure(result) ?? GitCommandResult.Ok;
    }

    private static GitCommandResult? Failure(ProcessResult? result)
    {
        if (result is null) return new GitCommandResult(false, "git was not found.");
        if (result.TimedOut) return new GitCommandResult(false, "git did not finish in time.");
        if (result.ExitCode == 0) return null;
        var text = (result.StandardError.Trim().Length > 0 ? result.StandardError : result.StandardOutput).Trim();
        // The last lines say why; a hook may have printed pages before them.
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new GitCommandResult(false, lines.Length == 0 ? $"git exited with {result.ExitCode}." : string.Join('\n', lines.TakeLast(8)));
    }

    private async Task<ProcessResult?> RunAsync(string[] arguments, string? workingDirectory, CancellationToken cancellationToken, TimeSpan? timeout = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        var git = await FindGitAsync(cancellationToken).ConfigureAwait(false);
        if (git is null) return null;
        string[] full = ["-c", "core.quotepath=false", .. arguments];
        return await runner.RunAsync(git, full, environment ?? GitEnvironment, workingDirectory, timeout ?? Timeout, cancellationToken).ConfigureAwait(false);
    }

    private Task<string?> FindGitAsync(CancellationToken cancellationToken)
    {
        Task<string?> task;
        lock (_gitLookupGate)
        {
            task = _findGitTask ??= ResolveGitCoreAsync();
        }
        if (task.IsCompletedSuccessfully) return task;
        return cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
    }

    private async Task<string?> ResolveGitCoreAsync()
    {
        try
        {
            var environment = await loginEnvironment.GetAsync(CancellationToken.None).ConfigureAwait(false);
            environment.TryGetValue("PATH", out var path);
            return locator.FindAll("git", path).FirstOrDefault();
        }
        catch
        {
            lock (_gitLookupGate)
            {
                _findGitTask = null;
            }
            throw;
        }
    }
}
