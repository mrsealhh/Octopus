using System.Text;

namespace Octopus.App.Common.Mentions;

/// <summary>Structured result of splitting a composed prompt into its leading quote blocks and follow-up body.</summary>
/// <param name="Quotes">Normalized quoted excerpts in display order (without leading <c>&gt; </c> prefixes).</param>
/// <param name="Body">The remaining user-authored prompt text after the leading quote blocks.</param>
public sealed record ParsedQuotePrompt(IReadOnlyList<string> Quotes, string Body)
{
    public bool HasQuotes => Quotes.Count > 0;
    public bool HasBody => !string.IsNullOrWhiteSpace(Body);
}

/// <summary>
/// Turns text selected in a conversation into Markdown quote blocks (<c>&gt; line</c>) that go out ahead of the prompt,
/// and parses composed prompts back into structured quote excerpts + body for display, editing, and queuing.
/// </summary>
public static class QuoteText
{
    /// <summary>Longest selection quoted whole; more is cut and ends with <see cref="Ellipsis"/>.</summary>
    public const int MaxChars = 4000;

    public const string Ellipsis = "…";

    /// <summary>
    /// Normalizes a raw text selection for staging or formatting: converts CRLF/CR to LF, trims trailing spaces on each
    /// line, and drops leading/trailing blank lines. Returns empty string for blank input.
    /// </summary>
    public static string Normalize(string? selection)
    {
        if (string.IsNullOrWhiteSpace(selection)) return "";
        var normalized = selection.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');

        var start = 0;
        while (start < rawLines.Length && string.IsNullOrWhiteSpace(rawLines[start])) start++;
        var end = rawLines.Length - 1;
        while (end >= start && string.IsNullOrWhiteSpace(rawLines[end])) end--;
        if (start > end) return "";

        var sb = new StringBuilder(normalized.Length);
        for (var i = start; i <= end; i++)
        {
            if (i > start) sb.Append('\n');
            var trimmed = rawLines[i].TrimEnd();
            if (trimmed.Length > 0) sb.Append(trimmed);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Truncates a normalized quote to <paramref name="maxChars"/> (matching what <see cref="Format"/> will send),
    /// appending <see cref="Ellipsis"/> on a new line when cut.
    /// </summary>
    public static (string Text, bool Truncated) ClampForSend(string? selection, int maxChars = MaxChars)
    {
        var text = Normalize(selection);
        if (text.Length == 0) return ("", false);
        if (text.Length <= maxChars) return (text, false);

        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        var head = text[..cut].TrimEnd();
        return (head.Length == 0 ? Ellipsis : head + "\n" + Ellipsis, true);
    }

    /// <summary>
    /// The quote block for <paramref name="selection"/>: every line behind <c>&gt; </c> (empty lines behind a bare
    /// <c>&gt;</c>, so the block stays one quote and code fences and lists inside it keep their shape). Empty for a
    /// blank selection.
    /// </summary>
    public static string Format(string? selection, int maxChars = MaxChars)
    {
        var (text, _) = ClampForSend(selection, maxChars);
        if (text.Length == 0) return "";

        var lines = text.Split('\n');
        var quoted = lines.Select(static line => line.Length == 0 ? ">" : "> " + line.TrimEnd());
        return string.Join('\n', quoted);
    }

    /// <summary>
    /// The prompt that goes out for a draft with staged quotes: each quote as a Markdown quote block, an empty line
    /// between them, then <paramref name="text"/> underneath. Without quotes, <paramref name="text"/> unchanged.
    /// </summary>
    public static string Compose(IEnumerable<string> quotes, string text)
    {
        var blocks = quotes.Select(static q => Format(q)).Where(static b => b.Length > 0).ToList();
        if (blocks.Count == 0) return text;
        var head = string.Join("\n\n", blocks);
        return text.Length == 0 ? head : head + "\n\n" + text;
    }

    /// <summary>
    /// Extracts leading Markdown quote blocks from a prompt (round-tripping <see cref="Compose"/>), returning the
    /// stripped quote texts and the remaining body. Non-leading quote lines stay untouched in <see cref="ParsedQuotePrompt.Body"/>.
    /// </summary>
    public static ParsedQuotePrompt Split(string? prompt)
    {
        if (string.IsNullOrEmpty(prompt)) return new ParsedQuotePrompt([], prompt ?? "");

        var normalized = prompt.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var i = 0;

        // Allow leading blank lines only if followed immediately by a quote block.
        while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
        if (i >= lines.Length || !IsQuoteLine(lines[i]))
        {
            return new ParsedQuotePrompt([], prompt);
        }

        List<string> quotes = [];
        var current = new List<string>();
        var bodyStart = lines.Length;

        while (i < lines.Length)
        {
            if (IsQuoteLine(lines[i]))
            {
                current.Add(StripQuotePrefix(lines[i]));
                i++;
                continue;
            }

            if (current.Count > 0)
            {
                var block = Normalize(string.Join('\n', current));
                if (block.Length > 0) quotes.Add(block);
                current.Clear();
            }

            // Skip blank separator lines between consecutive quote blocks or between quotes and body.
            var blankStart = i;
            while (i < lines.Length && string.IsNullOrWhiteSpace(lines[i])) i++;
            if (i < lines.Length && IsQuoteLine(lines[i]))
            {
                continue;
            }

            bodyStart = i < lines.Length ? i : lines.Length;
            _ = blankStart;
            break;
        }

        if (current.Count > 0)
        {
            var block = Normalize(string.Join('\n', current));
            if (block.Length > 0) quotes.Add(block);
        }

        if (quotes.Count == 0)
        {
            return new ParsedQuotePrompt([], prompt);
        }

        var body = bodyStart >= lines.Length
            ? ""
            : string.Join('\n', lines, bodyStart, lines.Length - bodyStart);
        return new ParsedQuotePrompt(quotes, body);
    }

    /// <summary>Counts logical lines in <paramref name="quote"/> (at least 1 for non-empty text).</summary>
    public static int CountLines(string? quote)
    {
        if (string.IsNullOrEmpty(quote)) return 0;
        var count = 1;
        for (var i = 0; i < quote.Length; i++)
        {
            if (quote[i] == '\n') count++;
        }
        return count;
    }

    /// <summary>One-line preview of a quote for a chip: whitespace collapsed, cut to <paramref name="maxChars"/>.</summary>
    public static string Preview(string quote, int maxChars = 200)
    {
        var sb = new StringBuilder(Math.Min(quote.Length, maxChars + 1));
        var space = false;
        foreach (var c in quote)
        {
            if (char.IsWhiteSpace(c)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
            if (sb.Length >= maxChars) return sb.ToString() + Ellipsis;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Compact multi-line excerpt for a collapsed quote card: keeps line structure (skipping blank lines and trimming
    /// outer whitespace per line), caps at <paramref name="maxLines"/> lines and <paramref name="maxChars"/> characters.
    /// </summary>
    public static string Excerpt(string quote, int maxLines = 2, int maxChars = 240)
    {
        var normalized = Normalize(quote);
        if (normalized.Length == 0) return "";

        var lines = normalized.Split('\n');
        var sb = new StringBuilder(Math.Min(normalized.Length, maxChars + 1));
        var emittedLines = 0;
        var cut = false;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0) continue;

            if (emittedLines >= maxLines)
            {
                cut = true;
                break;
            }

            if (emittedLines > 0)
            {
                if (sb.Length + 1 >= maxChars)
                {
                    cut = true;
                    break;
                }
                sb.Append('\n');
            }

            var remaining = maxChars - sb.Length;
            if (line.Length > remaining)
            {
                var sliceLen = remaining;
                if (sliceLen > 0 && char.IsHighSurrogate(line[sliceLen - 1])) sliceLen--;
                sb.Append(line, 0, Math.Max(0, sliceLen));
                cut = true;
                break;
            }

            sb.Append(line);
            emittedLines++;
        }

        if (cut)
        {
            var result = sb.ToString().TrimEnd();
            return result.EndsWith(Ellipsis, StringComparison.Ordinal) ? result : result + Ellipsis;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Clean single-line summary for a prompt that may start with quote blocks (used in queue trays, editing bars, and
    /// collapsed historical turns): prefers the follow-up body when present, otherwise summarizes the first quote cleanly.
    /// </summary>
    public static string SingleLineSummary(string? prompt, int maxChars = 120)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return "";
        var parsed = Split(prompt);
        if (parsed.HasBody) return Preview(parsed.Body, maxChars);
        if (parsed.HasQuotes) return Preview(parsed.Quotes[0], maxChars);
        return Preview(prompt, maxChars);
    }

    private static bool IsQuoteLine(string line) => line.Length > 0 && line[0] == '>';

    private static string StripQuotePrefix(string line)
    {
        if (line.Length <= 1) return "";
        return line[1] == ' ' ? line[2..] : line[1..];
    }
}
