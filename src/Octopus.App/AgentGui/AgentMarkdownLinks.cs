using Octopus.Core.Common;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Plugins;
using StreamMark.Mermaid;

namespace Octopus.App.AgentGui;

/// <summary>A resolved local file link target with optional 1-based line and column coordinates.</summary>
public readonly record struct ResolvedFileTarget(string Path, int? Line = null, int? Column = null);

/// <summary>
/// Links to local files in an agent's Markdown replies. Arc's default policy only allows http, https and mailto, so
/// <c>[plan.html](file:///Users/me/plan.html)</c> showed as plain text. Here <c>file:</c> links on this machine (and
/// Windows drive paths) are allowed and, like absolute and relative paths, open in an Octopus tab: never with the
/// system's default application, so a link can't run a script or an app bundle.
/// </summary>
public static class AgentMarkdownLinks
{
    /// <summary>Shared Mermaid plugin instance so every desktop Markdown surface hits the same diagram cache.</summary>
    internal static MermaidPlugin SharedMermaidPlugin { get; } = new();

    /// <summary>Arc's default Markdown plugins plus <see cref="SharedMermaidPlugin"/> for <c>```mermaid</c> diagrams.</summary>
    internal static IReadOnlyList<IMarkdownPlugin> DefaultPlugins { get; } =
        [.. TKCode.Arc.Markdown.DefaultServices.Plugins, SharedMermaidPlugin];

    /// <summary>Arc's Markdown defaults plus Mermaid diagrams, keeping the safe default link policy (no local <c>file:</c> links).</summary>
    public static MarkdownServices DefaultServices { get; } = new()
    {
        Plugins = DefaultPlugins,
        CodeBlocks = TKCode.Arc.Markdown.DefaultServices.CodeBlocks,
    };

    /// <summary>Arc's Markdown defaults with Mermaid diagrams and local file links made clickable.</summary>
    public static MarkdownServices Services { get; } = new()
    {
        Plugins = DefaultPlugins,
        CodeBlocks = TKCode.Arc.Markdown.DefaultServices.CodeBlocks,
        Links = LinkPolicy.Default with
        {
            // A link to a local or remote host file opens in Octopus; its text ("plan.html", "README.md") never needs to match a host.
            Override = static (url, decision) =>
            {
                var trimmed = url.Trim();
                return IsLocalFileUrl(trimmed)
                    || IsRemoteHostFileUrl(trimmed)
                    || IsDrivePath(trimmed)
                    || IsLeadingSlashDrivePath(trimmed)
                    || IsBareFileWithLineSuffix(trimmed)
                    ? LinkDecision.Allow
                    : decision;
            },
        },
    };

    /// <summary>
    /// The local path a clicked link points at: a <c>file:</c> URL on this machine, an absolute path (including
    /// Windows drive paths such as <c>/C:/...</c>, <c>C:/...</c>, and <c>C:\...</c>), or a path relative
    /// to <paramref name="workingDirectory"/>. Percent-encoding is decoded. Null for web links and anything else.
    /// </summary>
    public static string? ResolvePath(string url, string? workingDirectory) =>
        ResolveTarget(url, workingDirectory)?.Path;

    /// <summary>
    /// Resolves a clicked local file link to its filesystem path plus optional 1-based line/column coordinates
    /// (supporting <c>#L42</c>, <c>#L42-L50</c>, <c>#L42C10</c>, <c>#42</c>, <c>:42</c>, and <c>:42:10</c>).
    /// </summary>
    public static ResolvedFileTarget? ResolveTarget(string url, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (url.Length == 0 || url[0] == '#') return null;

        if (IsLocalFileUrl(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
            var (fragLine, fragCol) = ParseLocationFragment(uri.Fragment);
            var localPath = uri.LocalPath;
            var line = fragLine;
            var col = fragCol;
            if (line is null && TryExtractLineColumnSuffix(localPath, out var strippedFile, out var sufLine, out var sufCol))
            {
                localPath = strippedFile;
                line = sufLine;
                col = sufCol;
            }
            var normalizedLocal = NormalizeLocalPath(localPath);
            return normalizedLocal is null ? null : new ResolvedFileTarget(normalizedLocal, line, col);
        }
        if (!IsDrivePath(url) && !IsLeadingSlashDrivePath(url) && HasScheme(url)) return null;

        var fragment = ExtractFragment(url);
        var (lineFromFrag, colFromFrag) = ParseLocationFragment(fragment);
        var rawPath = Unescape(StripQueryAndFragment(url));
        if (rawPath.Length == 0) return null;

        var targetLine = lineFromFrag;
        var targetCol = colFromFrag;
        if (targetLine is null && TryExtractLineColumnSuffix(rawPath, out var strippedPath, out var sufLine2, out var sufCol2))
        {
            rawPath = strippedPath;
            targetLine = sufLine2;
            targetCol = sufCol2;
        }

        string? resolvedPath;
        if (TryNormalizeWindowsDrivePath(rawPath, out var winPath))
        {
            resolvedPath = winPath;
        }
        else if (Path.IsPathRooted(rawPath))
        {
            resolvedPath = TryGetFullPath(rawPath);
        }
        else if (string.IsNullOrEmpty(workingDirectory))
        {
            return null;
        }
        else if (!OperatingSystem.IsWindows() && TryNormalizeWindowsDrivePath(workingDirectory, out var winBase))
        {
            resolvedPath = TryNormalizeWindowsDrivePath(winBase + "\\" + rawPath, out var combinedWin) ? combinedWin : null;
        }
        else
        {
            resolvedPath = TryGetFullPath(Path.Combine(workingDirectory, rawPath));
        }

        return resolvedPath is null ? null : new ResolvedFileTarget(resolvedPath, targetLine, targetCol);
    }

    /// <summary>
    /// Resolves a clicked file link for a remote host (paired Octopus host, Cloud host, or SSH machine) without
    /// mangling POSIX/Windows paths through the local machine's <see cref="Path.GetFullPath(string)"/>.
    /// Supports <c>file://</c>, <c>octopus-file://</c>, <c>~/...</c>, POSIX/Windows absolute paths, relative paths
    /// against <paramref name="workingDirectory"/>, and optional line/column suffixes (<c>#L42</c>, <c>:42:10</c>).
    /// </summary>
    public static ResolvedFileTarget? ResolveRemoteTarget(string url, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        url = url.Trim();
        if (url.Length == 0 || url[0] == '#') return null;

        int? targetLine = null;
        int? targetCol = null;
        string rawForPath;

        if (IsRemoteHostFileUrl(url) && Uri.TryCreate(url, UriKind.Absolute, out var hostUri)
            && RemoteMarkdownImageUri.TryParseHostPath(hostUri, out _, out var parsedHostPath))
        {
            (targetLine, targetCol) = ParseLocationFragment(hostUri.Fragment);
            rawForPath = parsedHostPath;
            if (targetLine is null && TryExtractLineColumnSuffix(rawForPath, out var strippedHost, out var sufLine, out var sufCol))
            {
                rawForPath = strippedHost;
                targetLine = sufLine;
                targetCol = sufCol;
            }
            var normalizedHost = RemoteMarkdownImageUri.ResolveDecodedRemotePath(rawForPath, workingDirectory);
            return normalizedHost is null ? null : new ResolvedFileTarget(normalizedHost, targetLine, targetCol);
        }

        if (IsLocalFileUrl(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
            (targetLine, targetCol) = ParseLocationFragment(uri.Fragment);
            rawForPath = uri.LocalPath;
            if (targetLine is null && TryExtractLineColumnSuffix(rawForPath, out var strippedFile, out var sufLine, out var sufCol))
            {
                rawForPath = strippedFile;
                targetLine = sufLine;
                targetCol = sufCol;
            }
            var normalizedFile = RemoteMarkdownImageUri.ResolveDecodedRemotePath(rawForPath, workingDirectory);
            return normalizedFile is null ? null : new ResolvedFileTarget(normalizedFile, targetLine, targetCol);
        }

        if (!IsDrivePath(url) && !IsLeadingSlashDrivePath(url) && HasScheme(url)) return null;

        var fragment = ExtractFragment(url);
        (targetLine, targetCol) = ParseLocationFragment(fragment);
        var rawPath = Unescape(StripQueryAndFragment(url));
        if (rawPath.Length == 0) return null;

        if (targetLine is null && TryExtractLineColumnSuffix(rawPath, out var strippedPath, out var sufLine2, out var sufCol2))
        {
            rawPath = strippedPath;
            targetLine = sufLine2;
            targetCol = sufCol2;
        }

        var resolvedRemote = RemoteMarkdownImageUri.ResolveDecodedRemotePath(rawPath, workingDirectory);
        return resolvedRemote is null ? null : new ResolvedFileTarget(resolvedRemote, targetLine, targetCol);
    }

    /// <summary>
    /// Extracts trailing <c>:line</c> or <c>:line:column</c> suffixes from a path without disturbing a Windows drive
    /// prefix such as <c>C:\</c> or <c>/C:/</c>.
    /// </summary>
    internal static bool TryExtractLineColumnSuffix(string path, out string stripped, out int line, out int? column)
    {
        stripped = path;
        line = 0;
        column = null;
        if (string.IsNullOrEmpty(path)) return false;

        var minColonIndex = IsLeadingSlashDrivePath(path) ? 3 : IsDrivePath(path) ? 2 : 0;
        var numbers = new List<int>(2);
        var candidate = path;
        for (var pass = 0; pass < 2; pass++)
        {
            var colon = candidate.LastIndexOf(':');
            if (colon <= minColonIndex || colon >= candidate.Length - 1) break;
            var tail = candidate[(colon + 1)..];
            if (!TryParsePositiveInt(tail, out var value)) break;
            numbers.Add(value);
            candidate = candidate[..colon];
        }

        if (numbers.Count == 0 || string.IsNullOrWhiteSpace(candidate)) return false;
        stripped = candidate;
        if (numbers.Count == 1)
        {
            line = numbers[0];
        }
        else
        {
            line = numbers[1];
            column = numbers[0];
        }
        return true;
    }

    /// <summary>
    /// Parses Markdown/editor line fragments such as <c>#L42</c>, <c>#L42-L50</c>, <c>#L42-50</c>,
    /// <c>#L42C10</c>, <c>#L42C10-L50C20</c>, <c>#42</c>, and <c>#42:10</c>.
    /// </summary>
    internal static (int? Line, int? Column) ParseLocationFragment(string? fragment)
    {
        if (string.IsNullOrWhiteSpace(fragment)) return (null, null);
        var s = fragment.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length == 0) return (null, null);

        // Strip range suffix such as "-L50" or "-50"
        var dash = s.IndexOf('-');
        if (dash > 0) s = s[..dash];

        // Form: L42 or L42C10 (case-insensitive)
        if (s[0] is 'L' or 'l')
        {
            var body = s[1..];
            var colIdx = body.IndexOfAny(['C', 'c', ':']);
            if (colIdx < 0)
            {
                return TryParsePositiveInt(body, out var lineOnly) ? (lineOnly, null) : (null, null);
            }
            var linePart = body[..colIdx];
            var colPart = body[(colIdx + 1)..];
            if (!TryParsePositiveInt(linePart, out var lineVal)) return (null, null);
            return TryParsePositiveInt(colPart, out var colVal) ? (lineVal, colVal) : (lineVal, null);
        }

        // Form: 42 or 42:10
        var colon = s.IndexOf(':');
        if (colon < 0)
        {
            return TryParsePositiveInt(s, out var plainLine) ? (plainLine, null) : (null, null);
        }
        if (!TryParsePositiveInt(s[..colon], out var numLine)) return (null, null);
        return TryParsePositiveInt(s[(colon + 1)..], out var numCol) ? (numLine, numCol) : (numLine, null);
    }

    private static bool TryParsePositiveInt(string text, out int value)
    {
        value = 0;
        if (text.Length == 0) return false;
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsAsciiDigit(text[i])) return false;
        }
        return int.TryParse(text, out value) && value >= 1;
    }

    private static string? ExtractFragment(string url)
    {
        var hash = url.IndexOf('#');
        return hash >= 0 && hash < url.Length - 1 ? url[(hash + 1)..] : null;
    }

    /// <summary>
    /// Normalizes a local filesystem path, handling Windows drive paths with a leading slash (<c>/C:/...</c>)
    /// as well as forward/backslash forms (<c>C:/...</c>, <c>C:\...</c>) without producing duplicate drive roots.
    /// </summary>
    internal static string? NormalizeLocalPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (TryNormalizeWindowsDrivePath(trimmed, out var winPath))
        {
            return winPath;
        }
        return TryGetFullPath(trimmed);
    }

    internal static bool IsDrivePath(string url) =>
        url.Length > 2 && char.IsAsciiLetter(url[0]) && url[1] == ':' && url[2] is '\\' or '/';

    internal static bool IsLeadingSlashDrivePath(string url) =>
        url.Length > 3 && url[0] is '/' or '\\' && char.IsAsciiLetter(url[1]) && url[2] == ':' && url[3] is '\\' or '/';

    private static bool TryNormalizeWindowsDrivePath(string path, out string normalized)
    {
        normalized = "";
        string? drivePath = null;
        if (IsLeadingSlashDrivePath(path))
        {
            drivePath = path[1..];
        }
        else if (IsDrivePath(path))
        {
            drivePath = path;
        }
        if (drivePath is null) return false;

        if (OperatingSystem.IsWindows())
        {
            var resolved = TryGetFullPath(drivePath);
            if (resolved is null) return false;
            normalized = resolved;
            return true;
        }

        // Cross-platform deterministic Windows drive path normalization (used on non-Windows hosts / tests / remote Windows paths).
        var drive = drivePath[0];
        var remainder = drivePath[2..].Replace('/', '\\');
        var segments = new List<string>();
        foreach (var rawSegment in remainder.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rawSegment == ".") continue;
            if (rawSegment == "..")
            {
                if (segments.Count > 0) segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(rawSegment);
        }
        normalized = segments.Count == 0
            ? $"{drive}:\\"
            : $"{drive}:\\{string.Join('\\', segments)}";
        return true;
    }

    private static string? TryGetFullPath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsLocalFileUrl(string url) =>
        url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile
        && (uri.Host.Length == 0 || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase));

    private static bool IsRemoteHostFileUrl(string url) =>
        url.StartsWith(RemoteMarkdownImageUri.Scheme + "://", StringComparison.OrdinalIgnoreCase)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && RemoteMarkdownImageUri.TryParseHostPath(uri, out _, out _);

    private static bool IsBareFileWithLineSuffix(string url)
    {
        var colon = url.IndexOf(':');
        if (colon <= 0) return false;
        var slash = url.IndexOfAny(['/', '\\', '?', '#']);
        if (slash >= 0 && colon > slash) return false;
        var before = url[..colon];
        return before.Contains('.') && colon + 1 < url.Length && char.IsAsciiDigit(url[colon + 1]);
    }

    // Same rule as Arc's LinkPolicy: a colon before any '/', '?' or '#' starts a scheme (except bare file.ext:42).
    private static bool HasScheme(string url)
    {
        var colon = url.IndexOf(':');
        var slash = url.IndexOfAny(['/', '?', '#']);
        if (colon < 0 || (slash >= 0 && colon > slash)) return false;
        return !IsBareFileWithLineSuffix(url);
    }

    private static string StripQueryAndFragment(string url)
    {
        var end = url.IndexOfAny(['?', '#']);
        return end >= 0 ? url[..end] : url;
    }

    private static string Unescape(string path)
    {
        try { return Uri.UnescapeDataString(path); }
        catch (UriFormatException) { return path; }
    }
}
