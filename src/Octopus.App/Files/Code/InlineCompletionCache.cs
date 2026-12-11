namespace Octopus.App.Files.Code;

/// <summary>
/// Bounded prefix cache for editor inline completions (Issue #73 P1): avoids duplicate LLM calls when
/// the cursor returns to an identical context OR when the user types ahead matching the start of a cached suggestion.
/// </summary>
internal sealed class InlineCompletionCache(int capacity = 48)
{
    private const int KeyPrefixMaxChars = 256;
    private const int KeySuffixMaxChars = 128;

    private readonly int _capacity = Math.Max(4, capacity);
    private readonly LinkedList<CacheEntry> _entries = [];

    private sealed record CacheEntry(
        string FileKey,
        string PrefixTail,
        string SuffixHead,
        IReadOnlyList<string> Candidates);

    public bool TryGet(string fileKey, string prefix, string suffix, out IReadOnlyList<string> candidates)
    {
        var prefixTail = Tail(prefix, KeyPrefixMaxChars);
        var suffixHead = Head(suffix, KeySuffixMaxChars);

        // 1. Exact context match.
        for (var node = _entries.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            if (!string.Equals(entry.FileKey, fileKey, StringComparison.Ordinal)
                || !string.Equals(entry.SuffixHead, suffixHead, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(entry.PrefixTail, prefixTail, StringComparison.Ordinal))
            {
                Promote(node);
                candidates = entry.Candidates;
                return true;
            }
        }

        // 2. Forward type-ahead match: the user typed additional chars that match the start of cached candidates.
        for (var node = _entries.First; node is not null; node = node.Next)
        {
            var entry = node.Value;
            if (!string.Equals(entry.FileKey, fileKey, StringComparison.Ordinal)
                || !string.Equals(entry.SuffixHead, suffixHead, StringComparison.Ordinal))
            {
                continue;
            }

            if (prefixTail.Length <= entry.PrefixTail.Length)
            {
                continue;
            }

            // Look for entry.PrefixTail inside prefixTail so even sliding window tails match cleanly.
            var idx = prefixTail.LastIndexOf(entry.PrefixTail, StringComparison.Ordinal);
            if (idx < 0)
            {
                continue;
            }

            var typed = prefixTail[(idx + entry.PrefixTail.Length)..];
            if (typed.Length == 0 || typed.Length > 64)
            {
                continue;
            }

            List<string>? remaining = null;
            foreach (var cand in entry.Candidates)
            {
                if (cand.Length > typed.Length && cand.StartsWith(typed, StringComparison.Ordinal))
                {
                    remaining ??= [];
                    remaining.Add(cand[typed.Length..]);
                }
            }

            if (remaining is { Count: > 0 })
            {
                Promote(node);
                candidates = remaining;
                return true;
            }
        }

        candidates = [];
        return false;
    }

    public void Put(string fileKey, string prefix, string suffix, IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return;

        var prefixTail = Tail(prefix, KeyPrefixMaxChars);
        var suffixHead = Head(suffix, KeySuffixMaxChars);

        for (var node = _entries.First; node is not null; node = node.Next)
        {
            var e = node.Value;
            if (string.Equals(e.FileKey, fileKey, StringComparison.Ordinal)
                && string.Equals(e.PrefixTail, prefixTail, StringComparison.Ordinal)
                && string.Equals(e.SuffixHead, suffixHead, StringComparison.Ordinal))
            {
                _entries.Remove(node);
                break;
            }
        }

        _entries.AddFirst(new CacheEntry(fileKey, prefixTail, suffixHead, [.. candidates]));
        while (_entries.Count > _capacity)
        {
            _entries.RemoveLast();
        }
    }

    public void Clear() => _entries.Clear();

    /// <summary>Extracts the leading word/token (or single newline) from a ghost-text completion for partial accept.</summary>
    public static string ExtractNextWordChunk(string ghostText)
    {
        if (string.IsNullOrEmpty(ghostText)) return "";
        if (ghostText[0] == '\n') return "\n";

        var i = 0;
        // Include leading horizontal whitespace with the first token.
        while (i < ghostText.Length && ghostText[i] is ' ' or '\t') i++;
        if (i >= ghostText.Length || ghostText[i] == '\n')
        {
            return i > 0 ? ghostText[..i] : "\n";
        }

        var isWord = IsWordChar(ghostText[i]);
        while (i < ghostText.Length && ghostText[i] != '\n')
        {
            if (isWord)
            {
                if (!IsWordChar(ghostText[i])) break;
            }
            else
            {
                if (IsWordChar(ghostText[i]) || ghostText[i] is ' ' or '\t') break;
            }
            i++;
        }

        return ghostText[..Math.Max(1, i)];
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private void Promote(LinkedListNode<CacheEntry> node)
    {
        if (node == _entries.First) return;
        _entries.Remove(node);
        _entries.AddFirst(node);
    }

    private static string Tail(string s, int max) => s.Length <= max ? s : s[^max..];
    private static string Head(string s, int max) => s.Length <= max ? s : s[..max];
}
