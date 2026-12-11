using System.Net;
using System.Text;

namespace Octopus.App.Common;

/// <summary>
/// Extracts readable plain text from the clean semantic HTML fragment Octopus produces for a Markdown message or
/// selection (#303). Rich copy writes this into the clipboard's plain-text slot so pasting into a terminal, editor,
/// or address bar drops Markdown syntax (<c>**bold**</c>, <c>`code`</c>, fences, <c>[text](url)</c>), while
/// "Copy as Markdown" continues to write the raw source.
/// <para>
/// Content inside <c>&lt;pre&gt;</c> blocks is emitted as verbatim segments so leading, consecutive middle, and
/// trailing blank lines inside fenced code blocks survive character for character.
/// </para>
/// </summary>
public static class ClipboardPlainText
{
    private static readonly HashSet<string> LineTags = new(StringComparer.Ordinal)
    {
        "div", "section", "article", "blockquote", "hr", "table", "thead", "tbody", "tr", "dt", "dd", "ul", "ol", "dl",
    };

    private static readonly HashSet<string> ParagraphTags = new(StringComparer.Ordinal)
    {
        "p", "h1", "h2", "h3", "h4", "h5", "h6",
    };

    /// <summary>
    /// Converts <paramref name="htmlFragment"/> into readable plain text, or returns <paramref name="fallback"/> when
    /// no HTML is available. Links keep their text, code blocks keep their exact lines verbatim, table cells separate
    /// columns with a tab, and list items keep a leading <c>- </c>.
    /// </summary>
    public static string FromHtml(string? htmlFragment, string fallback)
    {
        if (string.IsNullOrWhiteSpace(htmlFragment)) return fallback;

        var segments = new List<(string Text, bool Verbatim)>();
        var current = new StringBuilder(htmlFragment.Length);
        var preDepth = 0;
        var position = 0;

        while (position < htmlFragment.Length)
        {
            if (htmlFragment[position] != '<')
            {
                var next = htmlFragment.IndexOf('<', position);
                if (next < 0) next = htmlFragment.Length;
                current.Append(WebUtility.HtmlDecode(htmlFragment[position..next]));
                position = next;
                continue;
            }

            var close = htmlFragment.IndexOf('>', position);
            if (close < 0) break;
            var closing = position + 1 < close && htmlFragment[position + 1] == '/';
            var name = TagName(htmlFragment, position + 1, close);
            position = close + 1;

            if (name == "pre")
            {
                if (!closing)
                {
                    if (preDepth++ == 0)
                    {
                        FlushSegment(segments, current, verbatim: false);
                    }
                }
                else if (preDepth > 0 && --preDepth == 0)
                {
                    FlushSegment(segments, current, verbatim: true);
                }
                continue;
            }

            if (preDepth > 0)
            {
                // Inside a code block only text and explicit line breaks matter: never normalize whitespace.
                if (name == "br") current.Append('\n');
                continue;
            }

            switch (name)
            {
                case "br":
                    EnsureBreak(current, 1);
                    break;
                case "li":
                    EnsureBreak(current, 1);
                    if (!closing) current.Append("- ");
                    break;
                case "td" or "th":
                    if (!closing && current.Length > 0 && current[^1] is not ('\n' or '\t'))
                    {
                        current.Append('\t');
                    }
                    break;
                default:
                    if (ParagraphTags.Contains(name)) EnsureBreak(current, 2);
                    else if (LineTags.Contains(name)) EnsureBreak(current, 1);
                    break;
            }
        }

        FlushSegment(segments, current, verbatim: preDepth > 0);
        return Assemble(segments);
    }

    private static void FlushSegment(List<(string Text, bool Verbatim)> segments, StringBuilder buffer, bool verbatim)
    {
        if (buffer.Length == 0) return;
        segments.Add((buffer.ToString(), verbatim));
        buffer.Clear();
    }

    private static string Assemble(List<(string Text, bool Verbatim)> segments)
    {
        var result = new StringBuilder();
        var wroteAny = false;

        foreach (var (raw, verbatim) in segments)
        {
            var chunk = verbatim ? raw : NormalizeProse(raw);
            if (chunk.Length == 0) continue;

            if (wroteAny)
            {
                result.Append("\n\n");
            }
            result.Append(chunk);
            wroteAny = true;
        }

        return result.ToString();
    }

    private static string NormalizeProse(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var result = new StringBuilder(normalized.Length);
        var pendingBlank = false;
        var wroteAny = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimEnd('\t', ' ');
            if (trimmed.Length == 0)
            {
                if (wroteAny) pendingBlank = true;
                continue;
            }

            if (wroteAny)
            {
                result.Append('\n');
                if (pendingBlank) result.Append('\n');
            }
            pendingBlank = false;
            wroteAny = true;
            result.Append(trimmed);
        }

        return result.ToString();
    }

    private static string TagName(string html, int start, int end)
    {
        var nameStart = start;
        if (nameStart < end && html[nameStart] == '/') nameStart++;
        var nameEnd = nameStart;
        while (nameEnd < end && (char.IsAsciiLetterOrDigit(html[nameEnd]) || html[nameEnd] is '-' or ':')) nameEnd++;
        return html[nameStart..nameEnd].ToLowerInvariant();
    }

    private static void EnsureBreak(StringBuilder text, int count)
    {
        if (text.Length == 0) return;
        var trailing = 0;
        for (var i = text.Length - 1; i >= 0 && trailing < count && text[i] == '\n'; i--) trailing++;
        for (; trailing < count; trailing++) text.Append('\n');
    }
}
