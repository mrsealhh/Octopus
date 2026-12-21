using System.Text;
using System.Text.RegularExpressions;

namespace Octopus.App.Files.Documents;

/// <summary>One GFM task-list item extracted from a Markdown document.</summary>
public sealed record AwMarkdownChecklistItem(
    int LineNumber,
    bool IsChecked,
    string Text,
    int IndentLevel);

/// <summary>Metadata extracted from an optional YAML frontmatter block at the top of a Markdown file.</summary>
public sealed record AwMarkdownFrontmatter(
    string? Title,
    string? Description,
    IReadOnlyList<string> Tags,
    IReadOnlyDictionary<string, string> Properties,
    int StartLine,
    int EndLine);

/// <summary>
/// Fidelity-preserving Markdown helpers for local relative image resolution, GFM checklist extraction/toggling,
/// and non-destructive YAML frontmatter parsing.
/// </summary>
public static partial class AwMarkdownDocumentHelpers
{
    /// <summary>The largest picture file read for a document (20 MiB).</summary>
    public const long MaxImageBytes = 20L * 1024 * 1024;

    private const int MaxFrontmatterLines = 500;

    /// <summary>
    /// Computes the <c>file://</c> base directory URI for a Markdown file path so relative image links resolve
    /// against the document's parent folder.
    /// </summary>
    public static string? ComputeBaseUri(string? filePath)
    {
        var directory = ResolveDocumentDirectory(filePath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        try
        {
            var normalized = EnsureTrailingDirectorySeparator(directory);
            return new Uri(normalized).AbsoluteUri;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves a relative or rooted Markdown image address against <paramref name="documentDirectory"/>.
    /// Returns <see langword="null"/> for remote/non-file schemes (<c>http:</c>, <c>https:</c>, <c>data:</c>,
    /// <c>file:</c>, <c>avares:</c>) or when path traversal escapes <paramref name="rootBoundaryDirectory"/>
    /// (or <paramref name="documentDirectory"/> when <paramref name="allowParentTraversal"/> is <see langword="false"/>).
    /// </summary>
    public static string? ResolveLocalImagePath(
        string? documentDirectory,
        string? source,
        bool allowParentTraversal = true,
        string? rootBoundaryDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(documentDirectory))
        {
            return null;
        }

        var address = TrimImageDestination(source);
        if (address.Length == 0 || address.Contains('\0'))
        {
            return null;
        }

        var cut = address.IndexOfAny(['#', '?']);
        if (cut >= 0)
        {
            address = address[..cut];
        }

        if (address.Length == 0)
        {
            return null;
        }

        // Schemes like "https:", "data:", "avares:", "file:" have a colon past index 1; index 1 may be a Windows drive letter.
        var colon = address.IndexOf(':');
        if (colon > 1)
        {
            return null;
        }

        string unescaped;
        try
        {
            unescaped = Uri.UnescapeDataString(address);
        }
        catch (UriFormatException)
        {
            unescaped = address;
        }

        if (unescaped.Contains('\0'))
        {
            return null;
        }

        try
        {
            var normalizedDir = Path.GetFullPath(documentDirectory);
            var resolved = Path.IsPathRooted(unescaped)
                ? Path.GetFullPath(unescaped)
                : Path.GetFullPath(Path.Combine(normalizedDir, unescaped));

            var boundary = !string.IsNullOrWhiteSpace(rootBoundaryDirectory)
                ? Path.GetFullPath(rootBoundaryDirectory)
                : (!allowParentTraversal ? normalizedDir : null);

            if (boundary is not null && !IsPathWithinDirectory(resolved, boundary))
            {
                return null;
            }

            return resolved;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolves a local Markdown image source relative to <paramref name="documentFilePath"/> (or directory)
    /// into a <c>file://</c> <see cref="Uri"/>, enforcing optional path-traversal boundaries.
    /// </summary>
    public static Uri? ResolveLocalImageUri(
        string? documentFilePath,
        string? source,
        bool allowParentTraversal = true,
        string? rootBoundaryDirectory = null)
    {
        var directory = ResolveDocumentDirectory(documentFilePath);
        if (directory is null)
        {
            return null;
        }

        var resolvedPath = ResolveLocalImagePath(directory, source, allowParentTraversal, rootBoundaryDirectory);
        if (resolvedPath is null)
        {
            return null;
        }

        try
        {
            return new Uri(resolvedPath);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Rewrites relative local Markdown image destinations (<c>![alt](./img.png)</c>) into <c>file://</c> URIs
    /// while skipping fenced code blocks and leaving remote URLs or blocked traversal paths untouched.
    /// </summary>
    public static string RewriteRelativeImagePaths(
        string? markdown,
        string? documentFilePath,
        bool allowParentTraversal = true,
        string? rootBoundaryDirectory = null)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return markdown ?? string.Empty;
        }

        var directory = ResolveDocumentDirectory(documentFilePath);
        if (directory is null)
        {
            return markdown;
        }

        var sb = new StringBuilder(markdown.Length);
        var inFence = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        var pos = 0;

        while (pos < markdown.Length)
        {
            var (contentEnd, nextPos) = ReadNextLineBounds(markdown, pos);
            var lineText = markdown[pos..contentEnd];
            var lineEnding = markdown[contentEnd..nextPos];

            if (TryUpdateFenceState(lineText.AsSpan(), ref inFence, ref fenceChar, ref fenceLength))
            {
                sb.Append(lineText).Append(lineEnding);
                pos = nextPos;
                continue;
            }

            if (inFence)
            {
                sb.Append(lineText).Append(lineEnding);
                pos = nextPos;
                continue;
            }

            var rewritten = MarkdownImageRegex().Replace(lineText, match =>
            {
                var alt = match.Groups["alt"].Value;
                var rawDest = match.Groups["dest"].Value;
                var title = match.Groups["title"].Value;

                var resolvedPath = ResolveLocalImagePath(directory, rawDest, allowParentTraversal, rootBoundaryDirectory);
                if (resolvedPath is null)
                {
                    return match.Value;
                }

                string uriString;
                try
                {
                    uriString = new Uri(resolvedPath).AbsoluteUri;
                }
                catch (UriFormatException)
                {
                    return match.Value;
                }

                return string.IsNullOrEmpty(title)
                    ? $"![{alt}]({uriString})"
                    : $"![{alt}]({uriString}{title})";
            });

            sb.Append(rewritten).Append(lineEnding);
            pos = nextPos;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Extracts GFM task-list items (<c>- [ ]</c>, <c>* [x]</c>, <c>+ [X]</c>, <c>1. [ ]</c>) with 1-based line
    /// numbers, skipping optional YAML frontmatter and fenced code blocks.
    /// </summary>
    public static IReadOnlyList<AwMarkdownChecklistItem> ParseChecklists(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return [];
        }

        var items = new List<AwMarkdownChecklistItem>();
        var frontmatterEndLine = GetFrontmatterEndLine(markdown);
        var inFence = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        var pos = 0;
        var lineNumber = 0;

        while (pos < markdown.Length)
        {
            var (contentEnd, nextPos) = ReadNextLineBounds(markdown, pos);
            lineNumber++;
            var lineSpan = markdown.AsSpan(pos, contentEnd - pos);

            if (lineNumber <= frontmatterEndLine)
            {
                pos = nextPos;
                continue;
            }

            if (TryUpdateFenceState(lineSpan, ref inFence, ref fenceChar, ref fenceLength))
            {
                pos = nextPos;
                continue;
            }

            if (!inFence && TryParseChecklistLine(lineSpan, out var isChecked, out var text, out var indentLevel))
            {
                items.Add(new AwMarkdownChecklistItem(lineNumber, isChecked, text, indentLevel));
            }

            pos = nextPos;
        }

        return items;
    }

    /// <summary>
    /// Toggles the checkbox on the 1-based <paramref name="lineNumber"/> in-place, replacing only the single
    /// state character inside <c>[ ]</c> / <c>[x]</c> / <c>[X]</c> so line endings (CRLF/LF), bullet markers,
    /// indentation, and all surrounding text are preserved with 100% fidelity.
    /// </summary>
    public static string ToggleChecklistItem(string? markdown, int lineNumber)
    {
        if (string.IsNullOrEmpty(markdown) || lineNumber < 1)
        {
            return markdown ?? string.Empty;
        }

        var frontmatterEndLine = GetFrontmatterEndLine(markdown);
        if (lineNumber <= frontmatterEndLine)
        {
            return markdown;
        }

        var inFence = false;
        var fenceChar = '\0';
        var fenceLength = 0;
        var pos = 0;
        var currentLine = 0;

        while (pos < markdown.Length)
        {
            var (contentEnd, nextPos) = ReadNextLineBounds(markdown, pos);
            currentLine++;
            var lineSpan = markdown.AsSpan(pos, contentEnd - pos);

            if (currentLine <= frontmatterEndLine)
            {
                pos = nextPos;
                continue;
            }

            if (TryUpdateFenceState(lineSpan, ref inFence, ref fenceChar, ref fenceLength))
            {
                if (currentLine == lineNumber)
                {
                    return markdown;
                }

                pos = nextPos;
                continue;
            }

            if (currentLine == lineNumber)
            {
                if (inFence)
                {
                    return markdown;
                }

                var checkboxOffset = FindChecklistStateCharIndex(lineSpan);
                if (checkboxOffset < 0)
                {
                    return markdown;
                }

                var absoluteIndex = pos + checkboxOffset;
                var replacement = markdown[absoluteIndex] == ' ' ? "x" : " ";
                return string.Concat(markdown.AsSpan(0, absoluteIndex), replacement, markdown.AsSpan(absoluteIndex + 1));
            }

            pos = nextPos;
        }

        return markdown;
    }

    /// <summary>
    /// Returns the 1-based closing line number of a YAML frontmatter block (<c>---</c> ... <c>---</c>/<c>...</c>)
    /// at the top of the document, or <c>0</c> if none exists.
    /// </summary>
    public static int GetFrontmatterEndLine(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return 0;
        }

        var (firstEnd, pos) = ReadNextLineBounds(markdown, 0);
        var open = markdown.AsSpan(0, firstEnd).TrimEnd();
        if (!open.SequenceEqual("---"))
        {
            return 0;
        }

        var lineNumber = 1;
        while (pos < markdown.Length && lineNumber <= MaxFrontmatterLines)
        {
            var (contentEnd, nextPos) = ReadNextLineBounds(markdown, pos);
            lineNumber++;
            var line = markdown.AsSpan(pos, contentEnd - pos).TrimEnd();
            if (line.SequenceEqual("---") || line.SequenceEqual("..."))
            {
                return lineNumber;
            }

            pos = nextPos;
        }

        return 0;
    }

    /// <summary>
    /// Extracts optional YAML frontmatter metadata (<c>title</c>, <c>description</c>, <c>tags</c>, and raw
    /// key/value pairs) without modifying the document body.
    /// </summary>
    public static AwMarkdownFrontmatter? ExtractFrontmatter(string? markdown)
    {
        var endLine = GetFrontmatterEndLine(markdown);
        if (endLine < 2 || string.IsNullOrEmpty(markdown))
        {
            return null;
        }

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var listValues = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string? activeListKey = null;

        var pos = 0;
        var lineNumber = 0;
        while (pos < markdown.Length)
        {
            var (contentEnd, nextPos) = ReadNextLineBounds(markdown, pos);
            lineNumber++;
            if (lineNumber == 1)
            {
                pos = nextPos;
                continue;
            }

            if (lineNumber >= endLine)
            {
                break;
            }

            var rawLine = markdown.AsSpan(pos, contentEnd - pos);
            var trimmed = rawLine.Trim();
            pos = nextPos;

            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            if (activeListKey is not null && trimmed.StartsWith("-", StringComparison.Ordinal) && (trimmed.Length == 1 || char.IsWhiteSpace(trimmed[1])))
            {
                var item = UnquoteYamlScalar(trimmed[1..].Trim());
                if (item.Length > 0)
                {
                    listValues[activeListKey].Add(item);
                }

                continue;
            }

            activeListKey = null;
            var colonIndex = rawLine.IndexOf(':');
            if (colonIndex <= 0)
            {
                continue;
            }

            var key = rawLine[..colonIndex].Trim().ToString();
            if (key.Length == 0)
            {
                continue;
            }

            var valueSpan = rawLine[(colonIndex + 1)..].Trim();
            if (valueSpan.Length == 0)
            {
                activeListKey = key;
                if (!listValues.ContainsKey(key))
                {
                    listValues[key] = [];
                }

                properties[key] = string.Empty;
                continue;
            }

            if (valueSpan.Length >= 2 && valueSpan[0] == '[' && valueSpan[^1] == ']')
            {
                var parsedItems = ParseInlineYamlList(valueSpan[1..^1]);
                listValues[key] = parsedItems;
                properties[key] = string.Join(", ", parsedItems);
                continue;
            }

            properties[key] = UnquoteYamlScalar(valueSpan);
        }

        foreach (var (key, items) in listValues)
        {
            if (items.Count > 0)
            {
                properties[key] = string.Join(", ", items);
            }
        }

        properties.TryGetValue("title", out var title);
        if (!properties.TryGetValue("description", out var description) || string.IsNullOrWhiteSpace(description))
        {
            properties.TryGetValue("summary", out description);
        }

        var tags = ResolveTags(properties, listValues);

        return new AwMarkdownFrontmatter(
            Title: string.IsNullOrWhiteSpace(title) ? null : title,
            Description: string.IsNullOrWhiteSpace(description) ? null : description,
            Tags: tags,
            Properties: properties,
            StartLine: 1,
            EndLine: endLine);
    }

    private static IReadOnlyList<string> ResolveTags(
        Dictionary<string, string> properties,
        Dictionary<string, List<string>> listValues)
    {
        if (listValues.TryGetValue("tags", out var tagList) && tagList.Count > 0)
        {
            return tagList;
        }

        if (listValues.TryGetValue("keywords", out var keywordList) && keywordList.Count > 0)
        {
            return keywordList;
        }

        if (properties.TryGetValue("tags", out var rawTags) && !string.IsNullOrWhiteSpace(rawTags))
        {
            return SplitCommaValues(rawTags);
        }

        if (properties.TryGetValue("keywords", out var rawKeywords) && !string.IsNullOrWhiteSpace(rawKeywords))
        {
            return SplitCommaValues(rawKeywords);
        }

        return [];
    }

    private static List<string> ParseInlineYamlList(ReadOnlySpan<char> inner)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';

        for (var i = 0; i < inner.Length; i++)
        {
            var ch = inner[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }
                else
                {
                    current.Append(ch);
                }

                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }

            if (ch == ',')
            {
                var item = current.ToString().Trim();
                if (item.Length > 0)
                {
                    result.Add(item);
                }

                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        var tail = current.ToString().Trim();
        if (tail.Length > 0)
        {
            result.Add(tail);
        }

        return result;
    }

    private static List<string> SplitCommaValues(string raw)
    {
        var items = new List<string>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var unquoted = UnquoteYamlScalar(part.AsSpan());
            if (unquoted.Length > 0)
            {
                items.Add(unquoted);
            }
        }

        return items;
    }

    private static string UnquoteYamlScalar(ReadOnlySpan<char> span)
    {
        var trimmed = span.Trim();
        if (trimmed.Length >= 2)
        {
            var first = trimmed[0];
            var last = trimmed[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\''))
            {
                return trimmed[1..^1].ToString();
            }
        }

        return trimmed.ToString();
    }

    private static bool TryParseChecklistLine(
        ReadOnlySpan<char> line,
        out bool isChecked,
        out string text,
        out int indentLevel)
    {
        isChecked = false;
        text = string.Empty;
        indentLevel = 0;

        var stateIndex = FindChecklistStateCharIndex(line);
        if (stateIndex < 0)
        {
            return false;
        }

        var indentSpaces = 0;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == ' ')
            {
                indentSpaces++;
            }
            else if (line[i] == '\t')
            {
                indentSpaces += 4;
            }
            else
            {
                break;
            }
        }

        indentLevel = indentSpaces / 2;
        isChecked = line[stateIndex] is 'x' or 'X';

        var afterBracket = stateIndex + 2;
        text = afterBracket < line.Length
            ? line[afterBracket..].Trim().ToString()
            : string.Empty;
        return true;
    }

    /// <summary>
    /// Returns the index of the single checkbox state character (<c>' '</c>, <c>'x'</c>, or <c>'X'</c>)
    /// inside a valid GFM task-list marker on <paramref name="line"/>, or <c>-1</c> if the line is not a task item.
    /// </summary>
    private static int FindChecklistStateCharIndex(ReadOnlySpan<char> line)
    {
        var i = 0;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
        {
            i++;
        }

        if (i >= line.Length)
        {
            return -1;
        }

        // Unordered bullet (-, *, +) or ordered list marker (1., 2)).
        if (line[i] is '-' or '*' or '+')
        {
            i++;
        }
        else if (char.IsAsciiDigit(line[i]))
        {
            var digits = 0;
            while (i < line.Length && char.IsAsciiDigit(line[i]) && digits < 9)
            {
                i++;
                digits++;
            }

            if (i >= line.Length || line[i] is not ('.' or ')'))
            {
                return -1;
            }

            i++;
        }
        else
        {
            return -1;
        }

        // At least one space or tab between list marker and '['.
        var wsStart = i;
        while (i < line.Length && (line[i] == ' ' || line[i] == '\t'))
        {
            i++;
        }

        if (i == wsStart || i + 2 >= line.Length)
        {
            return -1;
        }

        if (line[i] != '[' || line[i + 2] != ']')
        {
            return -1;
        }

        var stateChar = line[i + 1];
        if (stateChar is not (' ' or 'x' or 'X'))
        {
            return -1;
        }

        // CommonMark/GFM requires whitespace (or end of line) immediately after ']'.
        if (i + 3 < line.Length && line[i + 3] is not (' ' or '\t'))
        {
            return -1;
        }

        return i + 1;
    }

    private static bool TryUpdateFenceState(
        ReadOnlySpan<char> line,
        ref bool inFence,
        ref char fenceChar,
        ref int fenceLength)
    {
        var trimmedStart = line.TrimStart();
        if (trimmedStart.Length < 3)
        {
            return false;
        }

        var leadingSpaces = line.Length - trimmedStart.Length;
        if (leadingSpaces > 3)
        {
            return false;
        }

        var marker = trimmedStart[0];
        if (marker is not ('`' or '~'))
        {
            return false;
        }

        var run = 0;
        while (run < trimmedStart.Length && trimmedStart[run] == marker)
        {
            run++;
        }

        if (run < 3)
        {
            return false;
        }

        var rest = trimmedStart[run..];
        if (!inFence)
        {
            // Backtick info strings cannot contain backticks per CommonMark.
            if (marker == '`' && rest.Contains('`'))
            {
                return false;
            }

            inFence = true;
            fenceChar = marker;
            fenceLength = run;
            return true;
        }

        if (marker == fenceChar && run >= fenceLength && rest.Trim().Length == 0)
        {
            inFence = false;
            fenceChar = '\0';
            fenceLength = 0;
            return true;
        }

        return false;
    }

    private static (int ContentEnd, int NextPos) ReadNextLineBounds(string text, int start)
    {
        var i = start;
        while (i < text.Length && text[i] is not ('\r' or '\n'))
        {
            i++;
        }

        var contentEnd = i;
        if (i < text.Length)
        {
            if (text[i] == '\r')
            {
                i++;
                if (i < text.Length && text[i] == '\n')
                {
                    i++;
                }
            }
            else if (text[i] == '\n')
            {
                i++;
            }
        }

        return (contentEnd, i);
    }

    private static string? ResolveDocumentDirectory(string? filePathOrDirectory)
    {
        if (string.IsNullOrWhiteSpace(filePathOrDirectory))
        {
            return null;
        }

        try
        {
            var trimmed = filePathOrDirectory.Trim();
            var endsWithSeparator = trimmed.EndsWith(Path.DirectorySeparatorChar)
                || trimmed.EndsWith(Path.AltDirectorySeparatorChar);
            var fullPath = Path.GetFullPath(trimmed);
            if (endsWithSeparator || Directory.Exists(fullPath))
            {
                return fullPath;
            }

            return Path.GetDirectoryName(fullPath);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool IsPathWithinDirectory(string candidateFullPath, string boundaryFullPath)
    {
        var normalizedBoundary = boundaryFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedCandidate = candidateFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (normalizedBoundary.Length == 0)
        {
            normalizedBoundary = boundaryFullPath;
        }

        var relative = Path.GetRelativePath(normalizedBoundary, normalizedCandidate);
        if (Path.IsPathRooted(relative))
        {
            return false;
        }

        return !string.Equals(relative, "..", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
            && !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static string EnsureTrailingDirectorySeparator(string directory) =>
        directory.EndsWith(Path.DirectorySeparatorChar) || directory.EndsWith(Path.AltDirectorySeparatorChar)
            ? directory
            : directory + Path.DirectorySeparatorChar;

    private static string TrimImageDestination(string source)
    {
        var address = source.Trim();
        if (address.Length >= 2 && address[0] == '<' && address[^1] == '>')
        {
            address = address[1..^1].Trim();
        }

        return address;
    }

    [GeneratedRegex(@"!\[(?<alt>[^\]]*)\]\((?<dest><[^>]+>|[^\s)]+)(?<title>(?:\s+(?:""[^""]*""|'[^']*'))?)\)")]
    private static partial Regex MarkdownImageRegex();
}
