namespace Octopus.Terminal.AwAUI;

/// <summary>What the paste confirmation shows: how many lines, and the first few.</summary>
/// <param name="LineCount">Number of lines in the pasted text.</param>
/// <param name="Lines">The first lines, long ones cut.</param>
/// <param name="MoreLines">How many lines are not in <paramref name="Lines"/>.</param>
public sealed record PastePreview(int LineCount, IReadOnlyList<string> Lines, int MoreLines);

/// <summary>Decides when a paste needs a confirmation and builds its preview.</summary>
public static class TerminalPasteGuard
{
    /// <summary>
    /// True when the text has more than one line, confirmation is switched on, and the program did not enable
    /// bracketed paste (under bracketed paste the program knows it is a paste, so it is safe).
    /// </summary>
    public static bool NeedsConfirmation(string text, bool bracketedPaste, bool confirmMultiline) =>
        confirmMultiline && !bracketedPaste && CountLines(text) > 1;

    /// <summary>Number of lines; one trailing line break does not start a new line.</summary>
    public static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var count = 1;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '\n' && c != '\r') continue;
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            if (i + 1 < text.Length) count++;
        }
        return count;
    }

    /// <summary>The first <paramref name="maxLines"/> lines, each cut at <paramref name="maxColumns"/> characters.</summary>
    public static PastePreview Preview(string text, int maxLines = 6, int maxColumns = 100)
    {
        if (text.Length == 0)
        {
            List<string> empty = maxLines > 0 ? [""] : [];
            return new PastePreview(1, empty, Math.Max(0, 1 - empty.Count));
        }

        var span = text.AsSpan();
        List<string> shown = [with(capacity: Math.Max(0, maxLines))];
        var lineCount = 0;
        var lineStart = 0;
        var i = 0;
        while (i < span.Length)
        {
            var c = span[i];
            if (c != '\n' && c != '\r')
            {
                i++;
                continue;
            }
            var lineEnd = i;
            if (c == '\r' && i + 1 < span.Length && span[i + 1] == '\n') i += 2;
            else i++;

            AddPreviewLine(span[lineStart..lineEnd], shown, maxLines, maxColumns);
            lineCount++;
            lineStart = i;
        }

        if (lineStart < span.Length || lineCount == 0)
        {
            AddPreviewLine(span[lineStart..], shown, maxLines, maxColumns);
            lineCount++;
        }

        return new PastePreview(lineCount, shown, Math.Max(0, lineCount - shown.Count));
    }

    private static void AddPreviewLine(ReadOnlySpan<char> line, List<string> shown, int maxLines, int maxColumns)
    {
        if (shown.Count >= maxLines) return;
        shown.Add(line.Length > maxColumns ? string.Concat(line[..maxColumns], "…") : line.ToString());
    }
}
