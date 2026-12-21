using System.Globalization;

namespace Octopus.Git;

/// <summary>Reads the output of <c>git status --porcelain=v2 --branch -z</c>.</summary>
internal static class PorcelainV2Parser
{
    public static GitStatus Parse(string output, string repositoryRoot)
    {
        string? branch = null;
        string? head = null;
        string? upstream = null;
        var ahead = 0;
        var behind = 0;
        var changes = new List<GitChange>();

        var span = output.AsSpan();
        var pos = 0;
        while (TryReadNextRecord(span, ref pos, out var record))
        {
            if (record.Length < 2) continue;
            switch (record[0])
            {
                case '#':
                    ParseHeader(record, ref branch, ref head, ref upstream, ref ahead, ref behind);
                    break;
                case '1':
                {
                    // 1 XY sub mH mI mW hH hI path
                    if (TryExtractFields(record, spacesBeforePath: 8, out var xy, out var path))
                    {
                        AddPair(changes, repositoryRoot, xy, path, null);
                    }
                    break;
                }
                case '2':
                {
                    // 2 XY sub mH mI mW hH hI Xscore path NUL origPath
                    var original = TryReadNextRecord(span, ref pos, out var origSpan) ? origSpan.ToString() : null;
                    if (TryExtractFields(record, spacesBeforePath: 9, out var xy, out var path))
                    {
                        AddPair(changes, repositoryRoot, xy, path, original);
                    }
                    break;
                }
                case 'u':
                {
                    // u XY sub m1 m2 m3 mW h1 h2 h3 path
                    if (TryExtractFields(record, spacesBeforePath: 10, out _, out var path))
                    {
                        changes.Add(Make(repositoryRoot, path.ToString(), GitChangeKind.Conflicted, false, null));
                    }
                    break;
                }
                case '?':
                {
                    // A folder listed whole (--untracked-files=normal) ends with a slash.
                    var pathSpan = record[2..];
                    var isDirectory = pathSpan.EndsWith('/');
                    var trimmed = isDirectory ? pathSpan.TrimEnd('/') : pathSpan;
                    changes.Add(Make(repositoryRoot, trimmed.ToString(), GitChangeKind.Untracked, false, null, isDirectory));
                    break;
                }
            }
        }
        return new GitStatus(branch, head, upstream, ahead, behind, changes);
    }

    private static bool TryReadNextRecord(ReadOnlySpan<char> output, ref int pos, out ReadOnlySpan<char> record)
    {
        if (pos > output.Length)
        {
            record = default;
            return false;
        }
        var nul = output[pos..].IndexOf('\0');
        if (nul < 0)
        {
            record = output[pos..];
            pos = output.Length + 1;
        }
        else
        {
            record = output.Slice(pos, nul);
            pos += nul + 1;
        }
        return true;
    }

    /// <summary>
    /// Extracts field 1 (<paramref name="xy"/>) and the tail starting after <paramref name="spacesBeforePath"/> ASCII
    /// space delimiters, matching <c>record.Split(' ', spacesBeforePath + 1)</c> without allocating a <see cref="string"/>[].
    /// </summary>
    private static bool TryExtractFields(
        ReadOnlySpan<char> record,
        int spacesBeforePath,
        out ReadOnlySpan<char> xy,
        out ReadOnlySpan<char> path)
    {
        xy = default;
        path = default;

        var firstSpace = record.IndexOf(' ');
        if (firstSpace < 0) return false;
        var rest = record[(firstSpace + 1)..];

        var secondSpace = rest.IndexOf(' ');
        if (secondSpace < 0) return false;
        xy = rest[..secondSpace];
        rest = rest[(secondSpace + 1)..];

        for (var s = 2; s < spacesBeforePath; s++)
        {
            var nextSpace = rest.IndexOf(' ');
            if (nextSpace < 0) return false;
            rest = rest[(nextSpace + 1)..];
        }

        path = rest;
        return true;
    }

    private static void ParseHeader(
        ReadOnlySpan<char> record,
        ref string? branch,
        ref string? head,
        ref string? upstream,
        ref int ahead,
        ref int behind)
    {
        var firstSpace = record.IndexOf(' ');
        if (firstSpace < 0) return;
        var afterFirst = record[(firstSpace + 1)..];
        var secondSpace = afterFirst.IndexOf(' ');
        if (secondSpace < 0) return;
        var key = afterFirst[..secondSpace];
        var value = afterFirst[(secondSpace + 1)..];

        if (key.SequenceEqual("branch.head"))
        {
            branch = value.SequenceEqual("(detached)") ? null : value.ToString();
        }
        else if (key.SequenceEqual("branch.oid"))
        {
            head = value.SequenceEqual("(initial)") ? null : value[..Math.Min(7, value.Length)].ToString();
        }
        else if (key.SequenceEqual("branch.upstream"))
        {
            upstream = value.ToString();
        }
        else if (key.SequenceEqual("branch.ab"))
        {
            var remaining = value;
            while (!remaining.IsEmpty)
            {
                while (!remaining.IsEmpty && remaining[0] == ' ') remaining = remaining[1..];
                if (remaining.IsEmpty) break;
                var space = remaining.IndexOf(' ');
                var token = space >= 0 ? remaining[..space] : remaining;
                remaining = space >= 0 ? remaining[(space + 1)..] : ReadOnlySpan<char>.Empty;
                if (token.Length < 2 || !int.TryParse(token[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) continue;
                if (token[0] == '+') ahead = n;
                else if (token[0] == '-') behind = n;
            }
        }
    }

    /// <summary>X is the index side (staged), Y the working tree side (unstaged): each non-'.' letter is one change.</summary>
    private static void AddPair(List<GitChange> changes, string root, ReadOnlySpan<char> xy, ReadOnlySpan<char> pathSpan, string? original)
    {
        if (xy.Length < 2) return;
        var staged = KindOf(xy[0]);
        var unstaged = KindOf(xy[1]);
        if (staged is null && unstaged is null) return;
        var path = pathSpan.ToString();
        if (staged is { } s)
            changes.Add(Make(root, path, s, true, s == GitChangeKind.Renamed ? original : null));
        if (unstaged is { } u)
            changes.Add(Make(root, path, u, false, u == GitChangeKind.Renamed ? original : null));
    }

    private static GitChangeKind? KindOf(char letter) => letter switch
    {
        'M' or 'T' => GitChangeKind.Modified,
        'A' or 'C' => GitChangeKind.Added,
        'D' => GitChangeKind.Deleted,
        'R' => GitChangeKind.Renamed,
        'U' => GitChangeKind.Conflicted,
        _ => null,
    };

    private static GitChange Make(string root, string path, GitChangeKind kind, bool staged, string? original, bool isDirectory = false)
    {
        var nativePath = Path.DirectorySeparatorChar == '/' ? path : path.Replace('/', Path.DirectorySeparatorChar);
        return new(path, Path.Combine(root, nativePath), kind, staged, original, isDirectory);
    }
}
