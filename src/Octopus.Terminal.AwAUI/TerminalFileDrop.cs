using System.Text;
using AwAUI.Platform;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// Extracts local paths from AwAUI drag-and-drop payloads and formats them as shell-safe absolute paths
/// for insertion into a terminal.
/// </summary>
public static class TerminalFileDrop
{
    private const string UnixSpecialChars = "'\"\\$`!&|;()<>*?[]{}#~^%=,";
    private const string WindowsSpecialChars = "&()^;,=%!`$'\"" + "{}[]#@<>|";
    private const string WindowsSingleQuoteChars = "$`%!\"";

    /// <summary>
    /// Fast, allocation-light check for whether <paramref name="data"/> carries file items or local file URIs.
    /// </summary>
    public static bool HasFiles(DataTransfer? data)
    {
        if (data is null) return false;
        if (data.Files is { Count: > 0 }) return true;
        if (data.Uris is { Count: > 0 } uris)
        {
            for (var i = 0; i < uris.Count; i++)
            {
                if (uris[i].IsFile) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Extracts normalized local file/folder paths from <paramref name="data"/>.
    /// </summary>
    public static IReadOnlyList<string> ExtractLocalPaths(DataTransfer? data)
    {
        if (data is null) return [];
        var paths = new List<string>();
        if (data.Files is { Count: > 0 } files)
        {
            for (var i = 0; i < files.Count; i++)
            {
                var local = files[i].Path;
                if (string.IsNullOrWhiteSpace(local)) continue;
                paths.Add(NormalizePath(local));
            }
        }
        if (paths.Count == 0 && data.Uris is { Count: > 0 } uris)
        {
            for (var i = 0; i < uris.Count; i++)
            {
                var uri = uris[i];
                if (!uri.IsFile) continue;
                var local = uri.LocalPath;
                if (string.IsNullOrWhiteSpace(local)) continue;
                paths.Add(NormalizePath(local));
            }
        }
        return paths;
    }

    /// <summary>Formats one or more paths into a space-separated string suitable for pasting into a shell.</summary>
    public static string FormatPaths(IEnumerable<string> paths, bool? isWindows = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        var sb = new StringBuilder();
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var formatted = FormatPath(raw, windows);
            if (formatted.Length == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(formatted);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Formats a single file or folder path for the active shell platform: plain paths stay unquoted, while
    /// paths containing whitespace or shell metacharacters are safely quoted.
    /// </summary>
    public static string FormatPath(string path, bool? isWindows = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var windows = isWindows ?? OperatingSystem.IsWindows();
        var normalized = NormalizePath(path, windows);
        return windows ? QuoteWindows(normalized) : QuoteUnix(normalized);
    }

    private static string NormalizePath(string path, bool? isWindows = null)
    {
        var windows = isWindows ?? OperatingSystem.IsWindows();
        if (windows)
        {
            if (path.Length > 3 && (path[^1] == '\\' || path[^1] == '/') && path[1] == ':')
            {
                return path.TrimEnd('\\', '/');
            }
            if (path.Length > 1 && !path.EndsWith(":\\", StringComparison.Ordinal) && !path.EndsWith(":/", StringComparison.Ordinal))
            {
                var trimmed = path.TrimEnd('\\', '/');
                if (trimmed.Length > 0) return trimmed;
            }
            return path;
        }
        if (path.Length > 1 && path[^1] == '/')
        {
            var trimmed = path.TrimEnd('/');
            return trimmed.Length > 0 ? trimmed : "/";
        }
        return path;
    }

    private static bool IsAsciiControl(char c) => c < 0x20 || c == 0x7F;

    private static string QuoteUnix(string path)
    {
        var hasControl = false;
        var needsQuoting = false;
        foreach (var c in path)
        {
            if (IsAsciiControl(c))
            {
                hasControl = true;
                break;
            }
            if (char.IsWhiteSpace(c) || UnixSpecialChars.Contains(c, StringComparison.Ordinal))
            {
                needsQuoting = true;
            }
        }
        if (hasControl)
        {
            var sb = new StringBuilder(path.Length + 8);
            sb.Append("$'");
            foreach (var c in path)
            {
                switch (c)
                {
                    case '\'':
                        sb.Append("\\'");
                        break;
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\r':
                        sb.Append("\\r");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    case '\x1b':
                        sb.Append("\\e");
                        break;
                    default:
                        if (IsAsciiControl(c))
                        {
                            sb.Append($"\\x{(int)c:x2}");
                        }
                        else
                        {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('\'');
            return sb.ToString();
        }
        if (!needsQuoting) return path;
        return $"'{path.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }

    private static string QuoteWindows(string path)
    {
        var sanitized = StripControlChars(path);
        if (string.IsNullOrWhiteSpace(sanitized)) return string.Empty;

        var needsSingleQuotes = false;
        var needsQuoting = false;
        foreach (var c in sanitized)
        {
            if (WindowsSingleQuoteChars.Contains(c, StringComparison.Ordinal))
            {
                needsSingleQuotes = true;
                break;
            }
            if (char.IsWhiteSpace(c) || WindowsSpecialChars.Contains(c, StringComparison.Ordinal))
            {
                needsQuoting = true;
            }
        }
        if (needsSingleQuotes)
        {
            return $"'{sanitized.Replace("'", "''", StringComparison.Ordinal)}'";
        }
        if (!needsQuoting) return sanitized;
        return $"\"{sanitized}\"";
    }

    private static string StripControlChars(string value)
    {
        var hasControl = false;
        foreach (var c in value)
        {
            if (IsAsciiControl(c))
            {
                hasControl = true;
                break;
            }
        }
        if (!hasControl) return value;

        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (!IsAsciiControl(c)) sb.Append(c);
        }
        return sb.ToString();
    }
}
