namespace Octopus.Core.Common;

/// <summary>A file path found in plain message text, with an optional 1-based line number.</summary>
public sealed record FilePathReference(string Token, string Path, int? Line = null);

/// <summary>
/// Recognizes file paths in plain text without relying on the UI or the file system. A bare path is not a markdown
/// link, so this is the shared first step for turning one into quick actions (copy, reveal, open).
/// </summary>
public static class FilePathDetector
{
    private static readonly char[] Delimiters =
    [
        ' ', '\t', '\r', '\n', '"', '\'', '`', '<', '>', '(', ')', '[', ']',
        '　', '，', '。', '：', '；', '！', '？', '、', '（', '）', '【', '】', '“', '”', '‘', '’', '《', '》',
    ];
    private static readonly char[] TrailingPunctuation = ['.', ',', ';', '!', '?', ')', ']', '}'];

    /// <summary>Returns the first resolved path accepted by the optional existence check.</summary>
    public static FilePathReference? FindFirst(string? text, string? workingDirectory, Func<string, bool>? exists = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var index = 0;
        while (index < text.Length)
        {
            while (index < text.Length && Array.IndexOf(Delimiters, text[index]) >= 0) index++;
            var start = index;
            while (index < text.Length && Array.IndexOf(Delimiters, text[index]) < 0) index++;
            if (index > start)
            {
                var token = text[start..index].TrimEnd(TrailingPunctuation);
                if (LooksLikePath(token) && TryResolve(token, workingDirectory, out var path, out var line) &&
                    (exists is null || exists(path)))
                {
                    return new FilePathReference(token, path, line);
                }
            }
        }
        return null;
    }

    private static bool LooksLikePath(string token)
    {
        if (token.Length == 0 || token.Contains("://", StringComparison.Ordinal)) return false;
        // "/", "//", "../", "./" are prose ("A / B") or comment markers ("// note"), not paths; they would resolve to a
        // root or the working directory, which always exist.
        if (token.All(static c => c is '/' or '\\' or '.')) return false;
        if (token.Contains('/') || token.Contains('\\')) return true;
        return token.Length > 2 && token[1] == ':' && char.IsAsciiLetter(token[0]);
    }

    private static bool TryResolve(string token, string? workingDirectory, out string path, out int? line)
    {
        path = "";
        line = null;
        var end = token.Length;
        var colon = token.LastIndexOf(':');
        if (colon > 1 && colon + 1 < token.Length && token[(colon + 1)..].All(char.IsAsciiDigit))
        {
            if (!int.TryParse(token[(colon + 1)..], out var parsed) || parsed <= 0) return false;
            line = parsed;
            end = colon;
        }
        var raw = token[..end];
        if (raw.Length == 0) return false;

        try
        {
            if (Path.IsPathRooted(raw))
            {
                path = Path.GetFullPath(raw);
            }
            else if (string.IsNullOrWhiteSpace(workingDirectory))
            {
                // Nothing to resolve a relative path against: the process's current directory ("/" when launched from
                // Finder) would turn "usr/bin" into "/usr/bin".
                return false;
            }
            else
            {
                path = Path.GetFullPath(Path.Combine(workingDirectory, raw));
            }
            // A filesystem root ("/", "C:\") is never the file a message points at, and it always exists.
            return !IsRoot(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsRoot(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        return !string.IsNullOrEmpty(root)
            && string.Equals(Path.TrimEndingDirectorySeparator(fullPath), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
    }
}
