using System.Buffers;

namespace Octopus.FileSystem;

/// <summary>
/// A glob over relative paths, as written in manifests (<c>**/*.md</c>, <c>docs/**</c>, <c>projects/**/*.jsonl</c>).
/// <c>**</c> as a whole segment matches any number of segments (also none), <c>*</c> any characters within one
/// segment, <c>?</c> one character within one segment; everything else is literal. A pattern with a separator is
/// anchored at the root it is relative to (<c>docs/*.md</c> does not match <c>a/docs/x.md</c>); a pattern without one
/// matches the name at any depth, as in <c>.gitignore</c> and the plugin selectors (<c>*.md</c> is <c>**/*.md</c>).
/// Both <c>/</c> and <c>\</c> separate segments, in patterns and in paths.
/// </summary>
public sealed class PathGlob
{
    private const string AnySegments = "**";

    private readonly string[] _segments;
    private readonly StringComparison _comparison;

    public PathGlob(string pattern, bool ignoreCase)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        Pattern = pattern;
        IgnoreCase = ignoreCase;
        _comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var segments = Split(pattern);
        // "*.md" means any file named like that, anywhere below the root; "/x" or "docs/x" stay anchored.
        var anywhere = segments.Length == 1 && segments[0] != AnySegments && pattern.AsSpan().IndexOfAny('/', '\\') < 0;
        _segments = anywhere ? [AnySegments, segments[0]] : segments;
    }

    public string Pattern { get; }

    public bool IgnoreCase { get; }

    /// <summary>Case rules of the platform's usual file system: insensitive on macOS and Windows, sensitive elsewhere.</summary>
    public static bool PlatformIgnoresCase => OperatingSystem.IsMacOS() || OperatingSystem.IsWindows();

    /// <summary>Whether <paramref name="relativePath"/> (no leading separator) matches the whole pattern.</summary>
    public bool IsMatch(string relativePath) => IsMatch(relativePath.AsSpan());

    /// <summary>Whether <paramref name="relativePath"/> (no leading separator) matches the whole pattern.</summary>
    public bool IsMatch(ReadOnlySpan<char> relativePath)
    {
        Span<Range> stackRanges = stackalloc Range[64];
        Range[]? rented = null;
        var ranges = stackRanges;
        var count = 0;

        var pos = 0;
        while (pos < relativePath.Length)
        {
            while (pos < relativePath.Length && relativePath[pos] is '/' or '\\') pos++;
            if (pos >= relativePath.Length) break;
            var start = pos;
            while (pos < relativePath.Length && relativePath[pos] is not ('/' or '\\')) pos++;
            if (count == ranges.Length)
            {
                var next = ArrayPool<Range>.Shared.Rent(ranges.Length * 2);
                ranges.CopyTo(next);
                if (rented is not null) ArrayPool<Range>.Shared.Return(rented);
                rented = next;
                ranges = next;
            }
            ranges[count++] = new Range(start, pos);
        }

        try
        {
            // Wildcard matching at segment level: "**" plays the part of "*", a segment pattern the part of a character.
            // Greedy with back-tracking to the last "**" is complete for patterns with only that one kind of star.
            var p = 0;
            var s = 0;
            var star = -1;
            var starPath = 0;
            while (s < count)
            {
                if (p < _segments.Length && _segments[p] == AnySegments)
                {
                    star = p++;
                    starPath = s;
                }
                else if (p < _segments.Length && SegmentMatches(_segments[p], relativePath[ranges[s]]))
                {
                    p++;
                    s++;
                }
                else if (star >= 0)
                {
                    p = star + 1;
                    s = ++starPath;
                }
                else
                {
                    return false;
                }
            }
            while (p < _segments.Length && _segments[p] == AnySegments) p++;
            return p == _segments.Length;
        }
        finally
        {
            if (rented is not null) ArrayPool<Range>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Whether something below the directory <paramref name="relativeDirectory"/> could match: false only when the
    /// pattern certainly cannot reach inside it, so a walk can skip it. True for the root itself (empty path) unless
    /// the pattern is empty.
    /// </summary>
    public bool CouldMatchInside(string relativeDirectory) => CouldMatchInside(relativeDirectory.AsSpan());

    /// <summary>
    /// Whether something below the directory <paramref name="relativeDirectory"/> could match: false only when the
    /// pattern certainly cannot reach inside it, so a walk can skip it.
    /// </summary>
    public bool CouldMatchInside(ReadOnlySpan<char> relativeDirectory)
    {
        var i = 0;
        var remaining = relativeDirectory;
        while (TryReadNextSegment(ref remaining, out var segment))
        {
            if (i >= _segments.Length) return false;
            if (_segments[i] == AnySegments) return true;
            if (!SegmentMatches(_segments[i], segment)) return false;
            i++;
        }
        // Every directory segment matched; the pattern must still have something left for the entries inside.
        return _segments.Length > i;
    }

    /// <summary>
    /// Whether every entry below <paramref name="relativeDirectory"/> is guaranteed to match this glob (so an exclude
    /// walk can skip the entire directory without descending into it).
    /// </summary>
    public bool MatchesAllInside(ReadOnlySpan<char> relativeDirectory) =>
        _segments.Length > 0
        && _segments[^1] == AnySegments
        && IsMatch(relativeDirectory);

    public override string ToString() => Pattern;

    private static string[] Split(string path) =>
        path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);

    private static bool TryReadNextSegment(ref ReadOnlySpan<char> remaining, out ReadOnlySpan<char> segment)
    {
        var start = 0;
        while (start < remaining.Length && remaining[start] is '/' or '\\') start++;
        if (start >= remaining.Length)
        {
            remaining = ReadOnlySpan<char>.Empty;
            segment = ReadOnlySpan<char>.Empty;
            return false;
        }
        var end = start;
        while (end < remaining.Length && remaining[end] is not ('/' or '\\')) end++;
        segment = remaining[start..end];
        remaining = remaining[end..];
        return true;
    }

    /// <summary>One segment against one name: <c>*</c> and <c>?</c> never cross a separator because the input is a single segment.</summary>
    private bool SegmentMatches(string pattern, ReadOnlySpan<char> name)
    {
        var patternSpan = pattern.AsSpan();
        if (patternSpan.IndexOfAny('*', '?') < 0) return patternSpan.Equals(name, _comparison);
        var p = 0;
        var n = 0;
        var star = -1;
        var starName = 0;
        while (n < name.Length)
        {
            if (p < patternSpan.Length && patternSpan[p] == '*')
            {
                star = p++;
                starName = n;
            }
            else if (p < patternSpan.Length && (patternSpan[p] == '?' || CharEquals(patternSpan[p], name[n])))
            {
                p++;
                n++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                n = ++starName;
            }
            else
            {
                return false;
            }
        }
        while (p < patternSpan.Length && patternSpan[p] == '*') p++;
        return p == patternSpan.Length;
    }

    private bool CharEquals(char a, char b) =>
        a == b || (IgnoreCase && char.ToUpperInvariant(a) == char.ToUpperInvariant(b));
}
