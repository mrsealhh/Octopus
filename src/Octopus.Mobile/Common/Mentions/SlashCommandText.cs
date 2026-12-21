namespace Octopus.App.Common.Mentions;

/// <summary>A slash or skill-sigil trigger being typed before the caret.</summary>
public readonly record struct SlashTriggerQuery(int Start, int End, char Prefix, string Query, bool IsLeading, string TriggerKey);

/// <summary>Plain-text slash-command and inline skill trigger rules shared by desktop and mobile composers.</summary>
public static class SlashCommandText
{
    private const int MaxQueryLength = 80;

    /// <summary>
    /// Finds the slash/skill trigger immediately before <paramref name="caret"/>. A leading slash accepts commands and
    /// skills; a slash after whitespace or a dialect skill sigil accepts skills only.
    /// </summary>
    public static SlashTriggerQuery? FindQuery(string? text, int caret, IReadOnlyList<MentionSpan> spans, char? skillSigil = null)
    {
        if (string.IsNullOrEmpty(text)) return null;
        caret = Math.Clamp(caret, 0, text.Length);
        var wordEnd = caret;
        while (wordEnd < text.Length && !char.IsWhiteSpace(text[wordEnd])) wordEnd++;
        var limit = Math.Max(0, caret - MaxQueryLength - 1);
        for (var i = caret - 1; i >= limit; i--)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) return null;
            if (c != '/' && (!skillSigil.HasValue || c != skillSigil.Value)) continue;

            var isSlash = c == '/';
            if (i > 0 && !char.IsWhiteSpace(text[i - 1])) return null;
            foreach (var span in spans)
            {
                if (i >= span.Start && i < span.End) return null;
            }

            var query = text[(i + 1)..caret];
            if (!IsValidQuery(text[(i + 1)..wordEnd])) return null;
            if (!isSlash && IsShellForm(query)) return null;
            return new SlashTriggerQuery(i, caret, c, query, isSlash && i == 0, c + ":" + i);
        }
        return null;
    }

    /// <summary>
    /// Replaces only the active trigger with <paramref name="tokenText"/> plus one trailing space. A matching remainder
    /// of the same token right of the caret is absorbed; unrelated text on both sides is preserved.
    /// </summary>
    public static (string Text, int Caret) ApplyInsertion(
        string text,
        int caret,
        SlashTriggerQuery query,
        string tokenText,
        IReadOnlyList<string>? aliases = null)
    {
        caret = Math.Clamp(caret, query.Start, text.Length);
        var wordEnd = caret;
        while (wordEnd < text.Length && !char.IsWhiteSpace(text[wordEnd])) wordEnd++;
        var typedWholeToken = text[query.Start..wordEnd];
        var replaceEnd = MatchesTokenPrefix(typedWholeToken, query.Prefix, tokenText, aliases) ? wordEnd : caret;
        if (replaceEnd < text.Length && text[replaceEnd] == ' ') replaceEnd++;

        var replacement = tokenText + " ";
        var nextText = string.Concat(text.AsSpan(0, query.Start), replacement, text.AsSpan(replaceEnd));
        return (nextText, query.Start + replacement.Length);
    }

    private static bool IsValidQuery(string query)
    {
        if (query.Contains('/') || query.Any(char.IsWhiteSpace)) return false;
        if (query.StartsWith("skill:", StringComparison.Ordinal)) query = query[6..];
        return !query.Contains(':');
    }

    private static bool IsShellForm(string query)
    {
        if (query.Length == 0) return false;
        if (query == "_" || char.IsAsciiDigit(query[0]) || query[0] is '(' or '{' or '?' or '#' or '@' or '*' or '-' or '$' or '!') return true;
        return query.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_')
            && query.Any(char.IsAsciiLetterUpper);
    }

    private static bool MatchesTokenPrefix(string typedWholeToken, char prefix, string tokenText, IReadOnlyList<string>? aliases)
    {
        foreach (var candidate in Candidates(tokenText, aliases))
        {
            var fullToken = candidate.Length > 0 && candidate[0] is '/' or '$' ? candidate : prefix + candidate;
            if (typedWholeToken.Length <= fullToken.Length && fullToken.StartsWith(typedWholeToken, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static IEnumerable<string> Candidates(string tokenText, IReadOnlyList<string>? aliases)
    {
        yield return tokenText;
        var bare = tokenText.TrimStart('/', '$');
        if (bare.Length > 0) yield return bare;
        if (aliases is null) yield break;
        foreach (var alias in aliases)
        {
            if (!string.IsNullOrWhiteSpace(alias)) yield return alias;
        }
    }
}
