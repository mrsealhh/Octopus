using System.Text;

namespace Octopus.Localization.Generator;

/// <summary>
/// Canonicalizes BCP 47 language tags (e.g. zh_cn -> zh-CN, zh-hant-tw -> zh-Hant-TW).
/// </summary>
internal static class LanguageTagNormalizer
{
    public static string Normalize(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
        {
            return string.Empty;
        }

        var parts = tag!.Trim().Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(tag.Length);
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (i > 0)
            {
                sb.Append('-');
            }

            if (i == 0)
            {
                sb.Append(part.ToLowerInvariant());
            }
            else if (i == 1 && part.Length == 4 && IsAllLetters(part))
            {
                sb.Append(char.ToUpperInvariant(part[0]));
                sb.Append(part.Substring(1).ToLowerInvariant());
            }
            else if ((part.Length == 2 && IsAllLetters(part)) || (part.Length == 3 && IsAllDigits(part)))
            {
                sb.Append(part.ToUpperInvariant());
            }
            else
            {
                sb.Append(part.ToLowerInvariant());
            }
        }

        return sb.ToString();
    }

    private static bool IsAllLetters(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsAllDigits(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return true;
    }
}
