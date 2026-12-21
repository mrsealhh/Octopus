using System.Globalization;
using System.Text;

namespace Octopus.Git;

public enum GitLineHunkKind : byte
{
    Added,
    Modified,
    Deleted,
}

/// <summary>
/// A contiguous line-level change between a base revision and a current buffer.
/// Line numbers are 1-based; for <see cref="GitLineHunkKind.Deleted"/>, <see cref="StartLine"/> and
/// <see cref="EndLine"/> both hold the line immediately above the deletion point (0 when deleted before line 1).
/// </summary>
public sealed record GitLineHunk(
    GitLineHunkKind Kind,
    int StartLine,
    int EndLine,
    int OldStartLine,
    int OldEndLine,
    IReadOnlyList<string>? RemovedLines = null);

/// <summary>
/// Fast, bounded line-level Myers diff tailored for editor gutter markers and single-hunk staging.
/// Trims common prefix/suffix lines first so typical single-line edits in large files execute in O(1) edit space,
/// and falls back cleanly when an adversarial diff exceeds <see cref="MaxEditDistance"/>.
/// </summary>
public static class GitLineDiff
{
    /// <summary>Upper bound on Myers edit distance D before falling back to a single consolidated hunk.</summary>
    public const int MaxEditDistance = 2048;

    /// <summary>Upper bound on line count for detailed Myers trace.</summary>
    public const int MaxDetailedLines = 30_000;

    /// <summary>Default maximum number of removed lines captured per hunk for inline previews.</summary>
    public const int DefaultMaxRemovedLinesPerHunk = 40;

    public static IReadOnlyList<GitLineHunk> ComputeHunks(
        string? baseText,
        string currentText,
        bool includeRemovedLines = false,
        int maxRemovedLinesPerHunk = DefaultMaxRemovedLinesPerHunk)
    {
        ArgumentNullException.ThrowIfNull(currentText);
        var maxPreview = Math.Clamp(maxRemovedLinesPerHunk, 0, 200);

        if (baseText is null)
        {
            var addedLines = SplitLines(currentText);
            return addedLines.Length == 0
                ? []
                : [new GitLineHunk(GitLineHunkKind.Added, 1, addedLines.Length, 0, 0)];
        }

        if (string.Equals(baseText, currentText, StringComparison.Ordinal))
        {
            return [];
        }

        var oldLines = SplitLines(baseText);
        var newLines = SplitLines(currentText);
        return ComputeHunks(oldLines, newLines, includeRemovedLines, maxPreview);
    }

    public static IReadOnlyList<GitLineHunk> ComputeHunks(
        string[] oldLines,
        string[] newLines,
        bool includeRemovedLines = false,
        int maxRemovedLinesPerHunk = DefaultMaxRemovedLinesPerHunk)
    {
        var oldCount = oldLines.Length;
        var newCount = newLines.Length;
        if (oldCount == 0 && newCount == 0) return [];
        if (oldCount == 0)
        {
            return [new GitLineHunk(GitLineHunkKind.Added, 1, newCount, 0, 0)];
        }
        if (newCount == 0)
        {
            var removed = includeRemovedLines ? SlicePreview(oldLines, 0, oldCount, maxRemovedLinesPerHunk) : null;
            return [new GitLineHunk(GitLineHunkKind.Deleted, 0, 0, 1, oldCount, removed)];
        }

        // 1. Trim matching prefix and suffix so typical edits shrink to a tiny middle window.
        var prefix = 0;
        var minLen = Math.Min(oldCount, newCount);
        while (prefix < minLen && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        if (prefix == oldCount && prefix == newCount)
        {
            return [];
        }

        var suffix = 0;
        var oldRemaining = oldCount - prefix;
        var newRemaining = newCount - prefix;
        var maxSuffix = Math.Min(oldRemaining, newRemaining);
        while (suffix < maxSuffix && string.Equals(oldLines[oldCount - 1 - suffix], newLines[newCount - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        var midOldLen = oldCount - prefix - suffix;
        var midNewLen = newCount - prefix - suffix;

        if (midOldLen == 0 && midNewLen == 0)
        {
            return [];
        }
        if (midOldLen == 0)
        {
            return [new GitLineHunk(GitLineHunkKind.Added, prefix + 1, prefix + midNewLen, prefix, prefix)];
        }
        if (midNewLen == 0)
        {
            var removed = includeRemovedLines ? SlicePreview(oldLines, prefix, midOldLen, maxRemovedLinesPerHunk) : null;
            return [new GitLineHunk(GitLineHunkKind.Deleted, prefix, prefix, prefix + 1, prefix + midOldLen, removed)];
        }

        if (midOldLen + midNewLen > MaxDetailedLines)
        {
            return [BuildConsolidatedModifiedHunk(oldLines, prefix, midOldLen, midNewLen, includeRemovedLines, maxRemovedLinesPerHunk)];
        }

        var oldHashes = ComputeHashes(oldLines, prefix, midOldLen);
        var newHashes = ComputeHashes(newLines, prefix, midNewLen);

        var edits = RunBoundedMyers(oldLines, newLines, oldHashes, newHashes, prefix, midOldLen, midNewLen);
        if (edits is null)
        {
            return [BuildConsolidatedModifiedHunk(oldLines, prefix, midOldLen, midNewLen, includeRemovedLines, maxRemovedLinesPerHunk)];
        }

        return GroupEditsIntoHunks(edits, oldLines, prefix, includeRemovedLines, maxRemovedLinesPerHunk);
    }

    /// <summary>
    /// Builds a zero-context unified diff patch (<c>git apply --cached --unidiff-zero</c>) containing only the hunk
    /// intersecting [<paramref name="targetStartLine"/>, <paramref name="targetEndLine"/>] (1-based in <paramref name="currentText"/>;
    /// pass 0 for a deletion before line 1). Returns null when no matching hunk exists.
    /// </summary>
    public static string? BuildSingleHunkPatch(
        string relativePath,
        string baseText,
        string currentText,
        int targetStartLine,
        int targetEndLine)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentNullException.ThrowIfNull(baseText);
        ArgumentNullException.ThrowIfNull(currentText);

        var normalizedPath = relativePath.Replace('\\', '/').TrimStart('/');
        var oldLines = SplitLines(baseText);
        var newLines = SplitLines(currentText);
        var hunks = ComputeHunks(oldLines, newLines, includeRemovedLines: false);

        GitLineHunk? match = null;
        foreach (var hunk in hunks)
        {
            if (hunk.EndLine >= targetStartLine && hunk.StartLine <= targetEndLine)
            {
                match = hunk;
                break;
            }
        }
        if (match is null) return null;

        var oldStart = match.OldStartLine;
        var oldCount = match.Kind == GitLineHunkKind.Added ? 0 : match.OldEndLine - match.OldStartLine + 1;
        var newCount = match.Kind == GitLineHunkKind.Deleted ? 0 : match.EndLine - match.StartLine + 1;
        // Single-hunk patches apply directly to baseText without earlier unstaged hunks,
        // so the patch's +start coordinate must be anchored to oldStart, not match.StartLine.
        var patchNewStart = match.Kind switch
        {
            GitLineHunkKind.Added => oldStart + 1,
            GitLineHunkKind.Deleted => Math.Max(0, oldStart - 1),
            _ => oldStart,
        };

        var sb = new StringBuilder();
        sb.Append("diff --git a/").Append(normalizedPath).Append(" b/").Append(normalizedPath).Append('\n');
        sb.Append("--- a/").Append(normalizedPath).Append('\n');
        sb.Append("+++ b/").Append(normalizedPath).Append('\n');
        sb.Append("@@ -")
            .Append(oldStart.ToString(CultureInfo.InvariantCulture))
            .Append(',')
            .Append(oldCount.ToString(CultureInfo.InvariantCulture))
            .Append(" +")
            .Append(patchNewStart.ToString(CultureInfo.InvariantCulture))
            .Append(',')
            .Append(newCount.ToString(CultureInfo.InvariantCulture))
            .Append(" @@\n");

        if (oldCount > 0)
        {
            for (var i = match.OldStartLine - 1; i < match.OldEndLine; i++)
            {
                sb.Append('-').Append(oldLines[i]).Append('\n');
            }
            if (match.OldEndLine == oldLines.Length && !EndsWithNewline(baseText))
            {
                sb.Append("\\ No newline at end of file\n");
            }
        }

        if (newCount > 0)
        {
            for (var i = match.StartLine - 1; i < match.EndLine; i++)
            {
                sb.Append('+').Append(newLines[i]).Append('\n');
            }
            if (match.EndLine == newLines.Length && !EndsWithNewline(currentText))
            {
                sb.Append("\\ No newline at end of file\n");
            }
        }

        return sb.ToString();
    }

    internal static string[] SplitLines(string text)
    {
        if (text.Length == 0) return [];

        var effectiveLength = text.Length;
        if (text[effectiveLength - 1] == '\n')
        {
            effectiveLength--;
            if (effectiveLength > 0 && text[effectiveLength - 1] == '\r')
            {
                effectiveLength--;
            }
        }
        else if (text[effectiveLength - 1] == '\r')
        {
            effectiveLength--;
        }

        if (effectiveLength == 0)
        {
            // A single bare newline is one empty line, matching git diff.
            return [""];
        }

        var count = 1;
        for (var i = 0; i < effectiveLength; i++)
        {
            var c = text[i];
            if (c == '\n')
            {
                count++;
            }
            else if (c == '\r')
            {
                count++;
                if (i + 1 < effectiveLength && text[i + 1] == '\n') i++;
            }
        }

        var lines = new string[count];
        var lineIndex = 0;
        var start = 0;
        for (var i = 0; i < effectiveLength; i++)
        {
            var c = text[i];
            if (c == '\n' || c == '\r')
            {
                lines[lineIndex++] = text.Substring(start, i - start);
                if (c == '\r' && i + 1 < effectiveLength && text[i + 1] == '\n') i++;
                start = i + 1;
            }
        }
        lines[lineIndex] = text.Substring(start, effectiveLength - start);
        return lines;
    }

    private static bool EndsWithNewline(string text) =>
        text.Length > 0 && (text[^1] == '\n' || text[^1] == '\r');

    private static int[] ComputeHashes(string[] lines, int offset, int length)
    {
        var hashes = new int[length];
        for (var i = 0; i < length; i++)
        {
            hashes[i] = string.GetHashCode(lines[offset + i], StringComparison.Ordinal);
        }
        return hashes;
    }

    private static GitLineHunk BuildConsolidatedModifiedHunk(
        string[] oldLines,
        int prefix,
        int midOldLen,
        int midNewLen,
        bool includeRemovedLines,
        int maxRemovedLinesPerHunk)
    {
        var removed = includeRemovedLines ? SlicePreview(oldLines, prefix, midOldLen, maxRemovedLinesPerHunk) : null;
        return new GitLineHunk(
            GitLineHunkKind.Modified,
            prefix + 1,
            prefix + midNewLen,
            prefix + 1,
            prefix + midOldLen,
            removed);
    }

    private static string[] SlicePreview(string[] lines, int start, int count, int maxPreview)
    {
        var take = Math.Min(count, maxPreview);
        if (take <= 0) return [];
        var result = new string[take];
        Array.Copy(lines, start, result, 0, take);
        return result;
    }

    private enum EditOp : byte
    {
        Equal,
        Delete,
        Insert,
    }

    /// <summary>
    /// Standard Myers O((N+M)D) forward algorithm bounded by <see cref="MaxEditDistance"/>.
    /// Stores minimal diagonal snapshots per D to backtrack the shortest edit script.
    /// </summary>
    private static EditOp[]? RunBoundedMyers(
        string[] oldLines,
        string[] newLines,
        int[] oldHashes,
        int[] newHashes,
        int prefix,
        int n,
        int m)
    {
        var maxD = Math.Min(n + m, MaxEditDistance);
        var offset = maxD;
        var v = new int[(2 * maxD) + 1];
        var trace = new List<int[]>(Math.Min(maxD + 1, 64));

        for (var d = 0; d <= maxD; d++)
        {
            // Snapshot only the active slice [-d..d] to keep allocations tiny for small edits.
            var slice = new int[(2 * d) + 1];
            Array.Copy(v, offset - d, slice, 0, slice.Length);
            trace.Add(slice);

            for (var k = -d; k <= d; k += 2)
            {
                int x;
                if (k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]))
                {
                    x = v[offset + k + 1];
                }
                else
                {
                    x = v[offset + k - 1] + 1;
                }

                var y = x - k;
                while (x < n && y < m
                    && oldHashes[x] == newHashes[y]
                    && string.Equals(oldLines[prefix + x], newLines[prefix + y], StringComparison.Ordinal))
                {
                    x++;
                    y++;
                }

                v[offset + k] = x;

                if (x >= n && y >= m)
                {
                    return BacktrackMyers(trace, d, n, m);
                }
            }
        }

        return null;
    }

    private static EditOp[] BacktrackMyers(List<int[]> trace, int finalD, int n, int m)
    {
        var ops = new List<EditOp>(n + m);
        var x = n;
        var y = m;

        for (var d = finalD; d > 0; d--)
        {
            var prev = trace[d]; // v state at the start of iteration d (holds results of d - 1)
            var k = x - y;
            var prevOffset = d;

            int prevK;
            if (k == -d || (k != d && prev[prevOffset + k - 1] < prev[prevOffset + k + 1]))
            {
                prevK = k + 1;
            }
            else
            {
                prevK = k - 1;
            }

            var prevX = prev[prevOffset + prevK];
            var prevY = prevX - prevK;

            while (x > prevX && y > prevY)
            {
                ops.Add(EditOp.Equal);
                x--;
                y--;
            }

            if (x == prevX)
            {
                ops.Add(EditOp.Insert);
                y--;
            }
            else
            {
                ops.Add(EditOp.Delete);
                x--;
            }
        }

        while (x > 0 && y > 0)
        {
            ops.Add(EditOp.Equal);
            x--;
            y--;
        }

        ops.Reverse();
        return [.. ops];
    }

    private static List<GitLineHunk> GroupEditsIntoHunks(
        EditOp[] edits,
        string[] oldLines,
        int prefix,
        bool includeRemovedLines,
        int maxRemovedLinesPerHunk)
    {
        var hunks = new List<GitLineHunk>();
        var oldPos = prefix; // 0-based index into oldLines
        var newPos = prefix; // 0-based index into newLines
        var i = 0;

        while (i < edits.Length)
        {
            if (edits[i] == EditOp.Equal)
            {
                oldPos++;
                newPos++;
                i++;
                continue;
            }

            var runOldStart = oldPos;
            var runNewStart = newPos;
            var deletedCount = 0;
            var insertedCount = 0;

            while (i < edits.Length && edits[i] != EditOp.Equal)
            {
                if (edits[i] == EditOp.Delete)
                {
                    deletedCount++;
                    oldPos++;
                }
                else
                {
                    insertedCount++;
                    newPos++;
                }
                i++;
            }

            if (deletedCount > 0 && insertedCount > 0)
            {
                var removed = includeRemovedLines
                    ? SlicePreview(oldLines, runOldStart, deletedCount, maxRemovedLinesPerHunk)
                    : null;
                hunks.Add(new GitLineHunk(
                    GitLineHunkKind.Modified,
                    runNewStart + 1,
                    runNewStart + insertedCount,
                    runOldStart + 1,
                    runOldStart + deletedCount,
                    removed));
            }
            else if (insertedCount > 0)
            {
                hunks.Add(new GitLineHunk(
                    GitLineHunkKind.Added,
                    runNewStart + 1,
                    runNewStart + insertedCount,
                    runOldStart,
                    runOldStart));
            }
            else if (deletedCount > 0)
            {
                var removed = includeRemovedLines
                    ? SlicePreview(oldLines, runOldStart, deletedCount, maxRemovedLinesPerHunk)
                    : null;
                // Anchor to the line right above the deletion point (0 when deleted before line 1).
                var anchorLine = runNewStart;
                hunks.Add(new GitLineHunk(
                    GitLineHunkKind.Deleted,
                    anchorLine,
                    anchorLine,
                    runOldStart + 1,
                    runOldStart + deletedCount,
                    removed));
            }
        }

        return hunks;
    }
}
