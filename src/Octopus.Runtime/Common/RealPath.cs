namespace Octopus.App.Common;

/// <summary>
/// Follows the symbolic links of a path (on macOS <c>/var</c> and <c>/tmp</c> are links), because git reports
/// the real location of a repository and file paths from git are matched against the project's path.
/// </summary>
public static class RealPath
{
    // Same bound as the kernel's ELOOP limit, so a link cycle ends instead of recursing forever.
    private const int MaxLinkHops = 40;

    public static string Resolve(string path)
    {
        try
        {
            var hops = 0;
            return ResolveFull(Path.GetFullPath(path), ref hops);
        }
        catch (Exception)
        {
            return path;
        }
    }

    private static string ResolveFull(string full, ref int hops)
    {
        var root = Path.GetPathRoot(full) ?? "";
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if (new DirectoryInfo(current).LinkTarget is { } link)
            {
                if (++hops > MaxLinkHops) throw new IOException("Too many levels of symbolic links: " + full);
                // A link stores its target as written, and that target may itself pass through linked folders
                // (on macOS a link into /var/... really points into /private/var/...), so resolve it again from its root.
                var target = Path.GetFullPath(link, Path.GetDirectoryName(current) ?? root);
                current = ResolveFull(target, ref hops);
            }
        }
        return current.Length > root.Length ? current.TrimEnd(Path.DirectorySeparatorChar) : current;
    }

    /// <summary><paramref name="path"/> relative to <paramref name="root"/> with forward slashes; null when it lies outside.</summary>
    public static string? Relative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            return null;
        }
        return relative.Replace('\\', '/');
    }

    /// <summary>
    /// Computes <paramref name="path"/> relative to <paramref name="root"/> using OS-agnostic slash normalization so
    /// remote Linux/macOS/Windows paths match correctly regardless of the desktop client's OS (#347).
    /// Returns an empty string when equal, or null when <paramref name="path"/> lies outside <paramref name="root"/>.
    /// </summary>
    public static string? RelativeCrossPlatform(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path)) return null;
        var normRoot = NormalizeSlashes(root);
        var normPath = NormalizeSlashes(path);
        var comparison = IsWindowsStylePath(normRoot) || IsWindowsStylePath(normPath)
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (string.Equals(normPath, normRoot, comparison)) return "";

        var prefix = normRoot.EndsWith('/') ? normRoot : normRoot + "/";
        if (!normPath.StartsWith(prefix, comparison)) return null;
        var relative = normPath[prefix.Length..].TrimStart('/');
        return relative.Length == 0 ? "" : relative;
    }

    private static string NormalizeSlashes(string path)
    {
        var normalized = path.Replace('\\', '/');
        if (normalized.Length > 1 && normalized.EndsWith('/'))
        {
            // Keep POSIX root "/" and Windows drive roots like "C:/".
            if (!(normalized.Length == 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':'))
            {
                normalized = normalized.TrimEnd('/');
            }
        }
        return normalized;
    }

    private static bool IsWindowsStylePath(string normalized) =>
        (normalized.Length >= 2 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':')
        || normalized.StartsWith("//", StringComparison.Ordinal);
}
