using System.Text;
using System.Text.RegularExpressions;
using Octopus.Core.Mcp;

namespace Octopus.Core.Common;

/// <summary>
/// NativeAOT-safe secret key/value detector shared between <c>ConfigBackupService</c> and <c>TeamConfigService</c>
/// so backups and <c>.octopus/team.json</c> enforce a single source of truth for secret detection and exclusion.
/// </summary>
public static partial class ConfigSecretScanner
{
    public const string TeamSecretPrefix = "octo-secret://team/";
    public const string TeamSecretServiceName = "Octopus/team-config";

    public static IReadOnlyList<string> SecretKeyMarkers { get; } =
    [
        "API_KEY",
        "APIKEY",
        "AUTH_TOKEN",
        "ACCESS_TOKEN",
        "REFRESH_TOKEN",
        "PRIVATE_KEY",
        "SECRET",
        "PASSWORD",
        "PASSWD",
        "PASSPHRASE",
        "CREDENTIAL",
        "AUTHORIZATION",
        "X-API-KEY",
        "X-AUTH-TOKEN",
        "PROXY-AUTHORIZATION",
        "BEARER",
        "COOKIE",
        "SESSION_TOKEN",
        "SIGNING_KEY",
    ];

    public static IReadOnlyList<string> SecretValuePrefixes { get; } =
    [
        "octo-secret://",
        "bearer ",
        "basic ",
        "sk-ant-",
        "sk-proj-",
        "sk-",
        "ghp_",
        "gho_",
        "ghu_",
        "ghs_",
        "ghr_",
        "github_pat_",
        "glpat-",
        "xoxb-",
        "xoxp-",
        "aiza",
        "akia",
        "-----begin ",
    ];

    // Pure env var reference: ${ENV_VAR}
    [GeneratedRegex(@"^\$\{[A-Za-z_][A-Za-z0-9_]*\}$", RegexOptions.CultureInvariant)]
    private static partial Regex PureEnvVarPlaceholderRegex();

    // Embedded token pattern inside commands/args/urls (e.g. sk-ant-..., ghp_..., github_pat_..., glpat-..., xoxb-..., AIza..., AKIA...)
    [GeneratedRegex(@"(?i)(?:^|[\s='""?&:/])(?:sk-ant-[A-Za-z0-9_-]{8,}|sk-proj-[A-Za-z0-9_-]{8,}|sk-[A-Za-z0-9_-]{16,}|gh[pousr]_[A-Za-z0-9]{12,}|github_pat_[A-Za-z0-9_]{12,}|glpat-[A-Za-z0-9_-]{10,}|xox[bp]-[A-Za-z0-9-]{10,}|aiza[0-9A-Za-z_-]{20,}|akia[0-9A-Z]{12,}|-----begin\s+[a-z0-9\s]+key-----)", RegexOptions.CultureInvariant)]
    private static partial Regex EmbeddedTokenRegex();

    // Query parameter carrying a literal secret (not a ${VAR} placeholder)
    [GeneratedRegex(@"(?i)[?&](?:api_?key|access_?token|auth_?token|token|secret|password|passwd|key)=([^&#\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretQueryParamRegex();

    // Absolute home paths on macOS (/Users/<user>), Linux (/home/<user>), and Windows (C:\Users\<user> or C:/Users/<user>)
    [GeneratedRegex(@"^(?:/Users/[^/\s]+(?:/|$)|/home/[^/\s]+(?:/|$)|[A-Za-z]:[/\\]Users[/\\][^/\\\s]+(?:[/\\]|$)|~[/\\]?$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AbsoluteHomePathPrefixRegex();

    /// <summary>Returns true when <paramref name="key"/> names a credential, token, secret, or auth header/variable.</summary>
    public static bool IsSecretKeyName(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        var upper = key.Trim().ToUpperInvariant();
        if (upper is "KEY" or "TOKEN" or "AUTH") return true;
        if (upper.EndsWith("_KEY", StringComparison.Ordinal)
            || upper.EndsWith("_TOKEN", StringComparison.Ordinal)
            || upper.EndsWith("_SECRET", StringComparison.Ordinal)
            || upper.EndsWith("-KEY", StringComparison.Ordinal)
            || upper.EndsWith("-TOKEN", StringComparison.Ordinal)
            || upper.EndsWith("-SECRET", StringComparison.Ordinal))
        {
            return true;
        }
        foreach (var marker in SecretKeyMarkers)
        {
            if (upper.Contains(marker, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="value"/> matches any known secret prefix or <c>octo-secret://</c> reference.
    /// Used by backup sanitization where all secret values and secret references are stripped.
    /// </summary>
    public static bool IsSecretValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (McpSecretReference.IsReference(trimmed)) return true;
        foreach (var prefix in SecretValuePrefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Returns true when <paramref name="value"/> is an environment variable placeholder like <c>${GITHUB_TOKEN}</c>.</summary>
    public static bool IsEnvVarPlaceholder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return PureEnvVarPlaceholderRegex().IsMatch(value.Trim());
    }

    /// <summary>Parses a <c>${ENV_VAR}</c> placeholder into its variable name.</summary>
    public static bool TryParseEnvVarPlaceholder(string? value, out string envVarName)
    {
        if (IsEnvVarPlaceholder(value))
        {
            var trimmed = value!.Trim();
            envVarName = trimmed[2..^1];
            return true;
        }
        envVarName = "";
        return false;
    }

    /// <summary>Returns true when <paramref name="value"/> is a valid <c>octo-secret://team/&lt;project&gt;/&lt;key&gt;</c> placeholder.</summary>
    public static bool IsTeamSecretPlaceholder(string? value) =>
        TryParseTeamSecretPlaceholder(value, out _, out _);

    /// <summary>Parses a <c>octo-secret://team/&lt;project&gt;/&lt;key&gt;</c> placeholder.</summary>
    public static bool TryParseTeamSecretPlaceholder(string? value, out string projectSlug, out string key)
    {
        projectSlug = "";
        key = "";
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (!trimmed.StartsWith(TeamSecretPrefix, StringComparison.Ordinal) || trimmed.Length <= TeamSecretPrefix.Length)
        {
            return false;
        }
        var remainder = trimmed[TeamSecretPrefix.Length..];
        var slash = remainder.IndexOf('/');
        if (slash <= 0 || slash >= remainder.Length - 1) return false;
        var p = remainder[..slash];
        var k = remainder[(slash + 1)..];
        if (p.Contains("..", StringComparison.Ordinal) || k.Contains("..", StringComparison.Ordinal)
            || k.Contains('/', StringComparison.Ordinal) || k.Contains('\\', StringComparison.Ordinal)
            || p.Contains('\\', StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(p) || string.IsNullOrWhiteSpace(k))
        {
            return false;
        }
        projectSlug = p;
        key = k;
        return true;
    }

    /// <summary>Builds a canonical <c>octo-secret://team/&lt;project&gt;/&lt;key&gt;</c> placeholder.</summary>
    public static string FormatTeamSecretPlaceholder(string projectSlug, string key) =>
        $"{TeamSecretPrefix}{Uri.EscapeDataString(projectSlug.Trim())}/{Uri.EscapeDataString(key.Trim())}";

    /// <summary>
    /// Returns true when <paramref name="value"/> is a safe placeholder allowed in <c>.octopus/team.json</c>:
    /// <c>${ENV_VAR}</c>, <c>octo-secret://team/&lt;project&gt;/&lt;key&gt;</c>, or <c>Bearer/Basic</c> wrapping one of those.
    /// </summary>
    public static bool IsSafeTeamPlaceholder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (IsEnvVarPlaceholder(trimmed) || IsTeamSecretPlaceholder(trimmed))
        {
            return true;
        }
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var tokenPart = trimmed[7..].Trim();
            return IsEnvVarPlaceholder(tokenPart) || IsTeamSecretPlaceholder(tokenPart);
        }
        if (trimmed.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            var tokenPart = trimmed[6..].Trim();
            return IsEnvVarPlaceholder(tokenPart) || IsTeamSecretPlaceholder(tokenPart);
        }
        return false;
    }

    /// <summary>
    /// Returns true when a key/value entry in <c>.octopus/team.json</c> contains a literal secret (rather than a safe
    /// <c>${ENV_VAR}</c> or <c>octo-secret://team/...</c> placeholder).
    /// </summary>
    public static bool ContainsLiteralSecret(string? key, string? value)
    {
        if (IsSafeTeamPlaceholder(value)) return false;
        if (IsSecretValue(value)) return true;
        if (ContainsEmbeddedSecret(value)) return true;
        if (IsSecretKeyName(key) && !string.IsNullOrWhiteSpace(value)) return true;
        return false;
    }

    /// <summary>
    /// Returns true when arbitrary text (URL, CLI argument, or command) embeds a literal secret such as a token prefix,
    /// basic-auth URL credentials (<c>https://user:pass@host</c>), or a secret query parameter.
    /// </summary>
    public static bool ContainsEmbeddedSecret(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (IsSafeTeamPlaceholder(trimmed)) return false;

        if (EmbeddedTokenRegex().IsMatch(trimmed)) return true;

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            if (!string.IsNullOrEmpty(uri.UserInfo) && !IsSafeTeamPlaceholder(uri.UserInfo))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(uri.Query))
            {
                foreach (Match match in SecretQueryParamRegex().Matches(uri.Query))
                {
                    var paramVal = match.Groups[1].Value;
                    if (!string.IsNullOrWhiteSpace(paramVal) && !IsSafeTeamPlaceholder(paramVal))
                    {
                        return true;
                    }
                }
            }
        }
        else if (SecretQueryParamRegex().Match(trimmed) is { Success: true } match)
        {
            var paramVal = match.Groups[1].Value;
            if (!string.IsNullOrWhiteSpace(paramVal) && !IsSafeTeamPlaceholder(paramVal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns true when <paramref name="value"/> points into a user home directory (macOS/Linux/Windows).</summary>
    public static bool LooksLikeAbsoluteHomePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            return true;
        }
        if (AbsoluteHomePathPrefixRegex().IsMatch(trimmed))
        {
            return true;
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && home.Length > 1)
        {
            var normHome = home.TrimEnd('/', '\\');
            var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (string.Equals(trimmed, normHome, cmp)
                || trimmed.StartsWith(normHome + "/", cmp)
                || trimmed.StartsWith(normHome + "\\", cmp))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Normalizes a key or HTTP header name into an uppercase POSIX environment variable identifier.</summary>
    public static string ToEnvVarName(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "SECRET_VALUE";
        var sb = new StringBuilder(key.Length);
        foreach (var ch in key.Trim())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(char.ToUpperInvariant(ch));
            }
            else if (sb.Length > 0 && sb[^1] != '_')
            {
                sb.Append('_');
            }
        }
        var result = sb.ToString().Trim('_');
        if (result.Length == 0) return "SECRET_VALUE";
        if (char.IsAsciiDigit(result[0])) result = "_" + result;
        return result;
    }

    /// <summary>Converts a detected secret env/header value into a safe <c>${VAR}</c> (or <c>Bearer ${VAR}</c>) placeholder.</summary>
    public static string ToEnvPlaceholder(string key, string? currentValue, bool isHeader = false)
    {
        var envName = ToEnvVarName(key);
        if (isHeader && !string.IsNullOrWhiteSpace(currentValue))
        {
            var trimmed = currentValue.Trim();
            if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return $"Bearer ${{{envName}}}";
            }
            if (trimmed.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                return $"Basic ${{{envName}}}";
            }
        }
        return $"${{{envName}}}";
    }

    /// <summary>Removes entries whose key or value looks like a secret. Returns true if any entry was removed.</summary>
    public static bool StripSecretEntries(Dictionary<string, string> map)
    {
        var changed = false;
        foreach (var key in map.Keys.ToList())
        {
            var value = map[key];
            if (IsSecretKeyName(key) || IsSecretValue(value))
            {
                map.Remove(key);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Removes entries whose value looks like a secret or secret reference. Returns true if any entry was removed.</summary>
    public static bool StripSecretReferenceEntries(Dictionary<string, string> map)
    {
        var changed = false;
        foreach (var key in map.Keys.ToList())
        {
            if (IsSecretValue(map[key]))
            {
                map.Remove(key);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>Removes all non-empty entries and any entry whose key names a secret. Returns true if any entry was removed.</summary>
    public static bool StripAllNonEmptyEntries(Dictionary<string, string> map)
    {
        var changed = false;
        foreach (var key in map.Keys.ToList())
        {
            var value = map[key];
            if (!string.IsNullOrEmpty(value) || IsSecretKeyName(key))
            {
                map.Remove(key);
                changed = true;
            }
        }
        return changed;
    }
}
