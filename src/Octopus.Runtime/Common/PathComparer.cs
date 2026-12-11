namespace Octopus.App.Common;

/// <summary>
/// Compares paths the way the file system of the platform does: ignoring a trailing separator, and ignoring case where
/// the platform's file system does. Which one applies is decided once, in <c>PlatformRegistration</c>.
/// </summary>
public sealed class PathComparer(bool ignoreCase) : IEqualityComparer<string>
{
    private readonly StringComparison _comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public bool Equals(string? x, string? y) =>
        x is null || y is null ? x is null && y is null : string.Equals(Normalize(x), Normalize(y), _comparison);

    public int GetHashCode(string path) =>
        ignoreCase ? StringComparer.OrdinalIgnoreCase.GetHashCode(Normalize(path)) : Normalize(path).GetHashCode(StringComparison.Ordinal);

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> itself or a path inside it.</summary>
    public bool IsUnderOrEqual(string root, string path)
    {
        var r = Normalize(root);
        var p = Normalize(path);
        if (string.Equals(p, r, _comparison)) return true;
        return p.Length > r.Length
            && p.StartsWith(r, _comparison)
            && (r is "/" or "\\" || p[r.Length] is '/' or '\\');
    }

    private static string Normalize(string path)
    {
        var value = Path.DirectorySeparatorChar == '\\' ? path.Replace('/', '\\') : path;
        return value.Length > 1 ? value.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : value;
    }
}
