namespace Octopus.App.Services;

/// <summary>
/// Resolves a configured directory the way a child process sees it. Environment values are literal (a leading
/// <c>~</c> is not expanded), relative values use the child's working directory, and existing symbolic links are
/// followed before <c>..</c> is applied. Paths that do not exist keep their remaining components.
/// </summary>
public static class LaunchPathIdentity
{
    public static bool Same(string left, string right, string childWorkingDirectory)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return TryResolve(left, childWorkingDirectory, out var resolvedLeft)
            && TryResolve(right, childWorkingDirectory, out var resolvedRight)
            && string.Equals(resolvedLeft, resolvedRight, comparison);
    }

    /// <summary>
    /// Resolves a value, or returns it unchanged when the child's per-drive current directory is unknown. Callers that
    /// need an exact identity use <see cref="Same"/>, which treats such a value as unmatched.
    /// </summary>
    public static string Resolve(string value, string childWorkingDirectory) =>
        TryResolve(value, childWorkingDirectory, out var resolved) ? resolved : value;

    private static bool TryResolve(string value, string childWorkingDirectory, out string resolved)
    {
        resolved = "";
        var basePath = string.IsNullOrWhiteSpace(childWorkingDirectory)
            ? Environment.CurrentDirectory
            : childWorkingDirectory;
        if (!Path.IsPathFullyQualified(basePath))
        {
            try
            {
                basePath = Path.GetFullPath(basePath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
            {
                // Keep the given base; the comparison remains conservative.
            }
        }
        // Win32 resolves a non-fully-qualified value against the *child's* current directory. A drive-relative
        // C:dir uses the child's current directory on that drive; root-relative \dir uses its current drive. When
        // the child's directory is on another drive (or is a UNC path), the inherited per-drive directory is not
        // observable here, so the identity is indeterminate and the explicit selection must be refused.
        string path;
        if (Path.IsPathFullyQualified(value))
        {
            path = value;
        }
        else if (OperatingSystem.IsWindows() && TryDrive(value, out var valueDrive))
        {
            if (!TryDrive(basePath, out var childDrive)
                || !string.Equals(valueDrive, childDrive, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            var remainder = value[2..].TrimStart('\\', '/');
            path = remainder.Length == 0 ? basePath : Path.Combine(basePath, remainder);
        }
        else if (OperatingSystem.IsWindows() && Path.IsPathRooted(value))
        {
            if (!TryDrive(basePath, out var childDrive))
            {
                return false;
            }
            // TryDrive returns the drive including its colon ("D:"); append only the separator so the root is D:\.
            path = Path.Combine(childDrive + Path.DirectorySeparatorChar, value.TrimStart('\\', '/'));
        }
        else
        {
            path = Path.Combine(basePath, value);
        }
        var extended = OperatingSystem.IsWindows() && IsExtendedPath(path);
        resolved = ResolveComponents(path, depth: 0, extended: extended);
        if (OperatingSystem.IsWindows() && !extended)
        {
            resolved = resolved.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        }
        return true;
    }

    private static bool TryDrive(string path, out string drive)
    {
        if (path.Length >= 2
            && path[1] == ':'
            && char.IsAsciiLetter(path[0]))
        {
            drive = path[..2];
            return true;
        }
        drive = "";
        return false;
    }

    private static bool IsExtendedPath(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal);

    /// <summary>
    /// Converts an absolute Windows path to its extended-length device form so <see cref="Directory.Exists"/> and
    /// <see cref="FileSystemInfo"/> inspect the exact entry rather than normalizing away trailing ASCII spaces.
    /// </summary>
    private static string ToExactWindowsProbePath(string path)
    {
        if (!OperatingSystem.IsWindows() || IsExtendedPath(path))
        {
            return path;
        }
        var normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return @"\\?\UNC\" + normalized[2..];
        }
        if (TryDrive(normalized, out _)
            && normalized.Length >= 3
            && normalized[2] == Path.DirectorySeparatorChar)
        {
            return @"\\?\" + normalized;
        }
        return normalized;
    }

    /// <summary>
    /// Removes the <c>\\?\</c> prefix that link inspection or Win32 target resolution may attach so ordinary paths
    /// stay in the ordinary comparison namespace.
    /// </summary>
    private static string StripWindowsExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)
            && path.Length >= 7
            && TryDrive(path[4..], out _)
            && path[6] == '\\')
        {
            return path[4..];
        }
        return path;
    }

    private static string ResolveComponents(string path, int depth, bool extended)
    {
        if (depth > 40)
        {
            return TrimTrailingSeparators(path);
        }
        var root = Path.GetPathRoot(path) ?? "";
        var current = OperatingSystem.IsWindows() && !extended
            ? root.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            : root;
        var rest = path[root.Length..];
        var parts = rest.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawPart in parts)
        {
            var part = rawPart;
            if (part == ".")
            {
                continue;
            }
            if (part == "..")
            {
                current = Parent(current) ?? root;
                continue;
            }
            if (OperatingSystem.IsWindows() && !extended)
            {
                // Win32 normalizes trailing dots on ordinary segments before opening a child file, while trailing
                // ASCII spaces stay literal when followed by a file name (Path.Combine(dir, file)). Trim dots before
                // link inspection so "nominal." follows a "nominal" junction while "nominal " probes the literal
                // spaced entry instead of aliasing an adjacent "nominal" junction.
                var trimmed = part.TrimEnd('.');
                if (trimmed.Length > 0)
                {
                    part = trimmed;
                }
            }
            var next = Path.Combine(current, part);
            current = TryResolveLink(next, depth, extended) ?? next;
        }
        return TrimTrailingSeparators(current);
    }

    private static string? TryResolveLink(string path, int depth, bool extended)
    {
        try
        {
            var probePath = ToExactWindowsProbePath(path);
            FileSystemInfo info = Directory.Exists(probePath) ? new DirectoryInfo(probePath) : new FileInfo(probePath);
            if (info.LinkTarget is null)
            {
                return null;
            }
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target is null)
            {
                return null;
            }
            var targetPath = target.FullName;
            if (OperatingSystem.IsWindows() && !extended)
            {
                targetPath = StripWindowsExtendedPrefix(targetPath);
            }
            return ResolveComponents(targetPath, depth + 1, extended);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? Parent(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        if (path.Length <= root.Length)
        {
            return root;
        }
        var trimmed = TrimTrailingSeparators(path);
        if (trimmed.Length <= root.Length)
        {
            return root;
        }
        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrEmpty(parent) ? root : parent;
    }

    private static string TrimTrailingSeparators(string path)
    {
        var root = Path.GetPathRoot(path) ?? "";
        while (path.Length > root.Length
            && (path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)))
        {
            path = path[..^1];
        }
        return path;
    }
}
