using TKCode.Arc.Editor;

namespace Octopus.App.Files.Code;

/// <summary>
/// Captured editor selection, surrounding ±N lines context, and document snapshot taken when an inline AI request
/// begins so Accept can verify the document was not modified concurrently before applying <c>ExecuteEdits</c>.
/// </summary>
public sealed record InlineAiSnapshot(
    TextRange Range,
    string DocumentText,
    int DocumentRevision,
    string Prefix,
    string SelectedText,
    string Suffix);

/// <summary>
/// Pure helper that slices a normalized LF document into exact selection text plus ±N surrounding context lines.
/// </summary>
public static class InlineAiContextBuilder
{
    public const int DefaultSurroundingLines = 80;

    public static InlineAiSnapshot Capture(
        string? documentText,
        TextSelection? selection,
        int documentRevision,
        int surroundingLines = DefaultSurroundingLines)
    {
        var text = documentText ?? "";
        var lineStarts = ComputeLineStarts(text);
        var lineCount = lineStarts.Count;

        var rawRange = selection?.Range ?? new TextRange(1, 1, 1, 1);
        var startLine = Math.Clamp(rawRange.StartLineNumber, 1, lineCount);
        var endLine = Math.Clamp(rawRange.EndLineNumber, startLine, lineCount);

        var startLineLength = LineLength(text, lineStarts, startLine);
        var endLineLength = LineLength(text, lineStarts, endLine);

        var startCol = Math.Clamp(rawRange.StartColumn, 1, startLineLength + 1);
        var endCol = Math.Clamp(rawRange.EndColumn, 1, endLineLength + 1);
        if (startLine == endLine && endCol < startCol)
        {
            endCol = startCol;
        }

        var clampedRange = new TextRange(startLine, startCol, endLine, endCol);

        var selStartOffset = OffsetOf(lineStarts, startLine, startCol);
        var selEndOffset = OffsetOf(lineStarts, endLine, endCol);

        var contextLines = Math.Max(0, surroundingLines);
        var prefixStartLine = Math.Max(1, startLine - contextLines);
        var prefixStartOffset = lineStarts[prefixStartLine - 1];

        var suffixEndLine = Math.Min(lineCount, endLine + contextLines);
        var suffixEndOffset = LineEndOffset(text, lineStarts, suffixEndLine);

        var prefix = selStartOffset > prefixStartOffset ? text[prefixStartOffset..selStartOffset] : "";
        var selected = selEndOffset > selStartOffset ? text[selStartOffset..selEndOffset] : "";
        var suffix = suffixEndOffset > selEndOffset ? text[selEndOffset..suffixEndOffset] : "";

        return new InlineAiSnapshot(clampedRange, text, documentRevision, prefix, selected, suffix);
    }

    private static List<int> ComputeLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }
        return starts;
    }

    private static int LineEndOffset(string text, List<int> lineStarts, int lineNumber)
    {
        var idx = lineNumber - 1;
        if (idx + 1 < lineStarts.Count)
        {
            // Exclude the '\n' terminating this line.
            return lineStarts[idx + 1] - 1;
        }
        return text.Length;
    }

    private static int LineLength(string text, List<int> lineStarts, int lineNumber) =>
        LineEndOffset(text, lineStarts, lineNumber) - lineStarts[lineNumber - 1];

    private static int OffsetOf(List<int> lineStarts, int lineNumber, int column) =>
        lineStarts[lineNumber - 1] + (column - 1);
}
