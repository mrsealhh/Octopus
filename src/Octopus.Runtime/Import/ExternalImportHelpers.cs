using System.Globalization;
using System.Text.Json;
using Octopus.Core.Import;
using Octopus.Core.Projects;
using Octopus.Git;

namespace Octopus.Runtime.Import;

/// <summary>Shared normalization, timestamp, script parsing, and git worktree lookup helpers for external importers.</summary>
internal static class ExternalImportHelpers
{
    public static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        var expanded = WorkspacePaths.ExpandHome(path.Trim());
        if (expanded.Length == 0 || expanded.Contains('\0'))
        {
            return null;
        }
        try
        {
            var full = Path.GetFullPath(expanded);
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    public static string? NormalizeHexColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return null;
        }
        var trimmed = color.Trim();
        if (trimmed.Length is 7 or 9 && trimmed[0] == '#')
        {
            for (var i = 1; i < trimmed.Length; i++)
            {
                if (!Uri.IsHexDigit(trimmed[i]))
                {
                    return null;
                }
            }
            return trimmed;
        }
        return null;
    }

    public static string? NormalizeAgentId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        return raw.Trim().ToLowerInvariant() switch
        {
            "claude" or "claudeagent" or "claude-agent" or "claude-code" or "claudecode" or "claude_code" => "claude",
            "codex" or "openai-codex" or "codex-cli" => "codex",
            "opencode" or "open-code" => "opencode",
            "agy" or "antigravity" or "anti-gravity" => "agy",
            "gemini" or "gemini-cli" => "gemini",
            "cursor" or "cursor-cli" or "cursor-agent" => "cursor",
            "grok" => "grok",
            "copilot" or "github-copilot" => "copilot",
            "pi" or "pi-coding-agent" => "pi",
            "aider" => "aider",
            "goose" => "goose",
            "amp" => "amp",
            "qwen" or "qwen-code" => "qwen",
            "kiro" or "kiro-cli" => "kiro",
            "cline" => "cline",
            "kilo" or "kilocode" => "kilo",
            "devin" => "devin",
            "hermes" => "hermes",
            "omp" => "omp",
            "droid" => "droid",
            "vibe" => "vibe",
            "openhands" => "openhands",
            "continue" => "continue",
            var other => other,
        };
    }

    public static string? NormalizeTheme(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "light" => "light",
        "dark" => "dark",
        "system" or "auto" => "system",
        _ => null,
    };

    public static string? NormalizeLanguage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var lower = raw.Trim().ToLowerInvariant();
        if (lower.StartsWith("zh", StringComparison.Ordinal))
        {
            return "zh-CN";
        }
        if (lower.StartsWith("en", StringComparison.Ordinal))
        {
            return "en-US";
        }
        return null;
    }

    public static DateTimeOffset? ParseTimestamp(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var numeric))
                {
                    return FromUnixNumeric(numeric);
                }
                if (element.TryGetDouble(out var dbl) && double.IsFinite(dbl))
                {
                    return FromUnixNumeric((long)dbl);
                }
                return null;
            case JsonValueKind.String:
                return ParseTimestampString(element.GetString());
            default:
                return null;
        }
    }

    public static DateTimeOffset? ParseTimestamp(object? dbValue) => dbValue switch
    {
        null or DBNull => null,
        long l => FromUnixNumeric(l),
        int i => FromUnixNumeric(i),
        double d when double.IsFinite(d) => FromUnixNumeric((long)d),
        string s => ParseTimestampString(s),
        _ => null,
    };

    private static DateTimeOffset? ParseTimestampString(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var trimmed = value.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric))
        {
            return FromUnixNumeric(numeric);
        }
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static DateTimeOffset? FromUnixNumeric(long value)
    {
        if (value <= 0)
        {
            return null;
        }
        try
        {
            // Distinguish epoch milliseconds (>= 1e12) from epoch seconds.
            return value >= 1_000_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(value)
                : DateTimeOffset.FromUnixTimeSeconds(value);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static bool TryGetString(JsonElement obj, string propertyName, out string value)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString() ?? "";
            return true;
        }
        value = "";
        return false;
    }

    public static bool TryGetBool(JsonElement obj, string propertyName, out bool value)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            return true;
        }
        value = false;
        return false;
    }

    public static bool TryGetDouble(JsonElement obj, string propertyName, out double value)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetDouble(out var d)
            && double.IsFinite(d))
        {
            value = d;
            return true;
        }
        value = 0;
        return false;
    }

    public static bool TryGetInt32(JsonElement obj, string propertyName, out int value)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propertyName, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out var i))
        {
            value = i;
            return true;
        }
        value = 0;
        return false;
    }

    public static string? GetOptionalString(JsonElement obj, string propertyName) =>
        TryGetString(obj, propertyName, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;

    /// <summary>
    /// Reads <c>scripts:</c> entries from a repository's <c>orca.yaml</c> (lightweight line parser, zero reflection).
    /// Supports simple key-value scripts (<c>setup: pnpm install</c>) and list-style script items.
    /// </summary>
    public static IReadOnlyList<ExternalImportRunConfigCandidate> ReadOrcaYamlScripts(string repoPath)
    {
        if (!Directory.Exists(repoPath))
        {
            return [];
        }

        string? yamlPath = null;
        foreach (var candidateName in new[] { "orca.yaml", "orca.yml" })
        {
            var full = Path.Combine(repoPath, candidateName);
            if (File.Exists(full))
            {
                yamlPath = full;
                break;
            }
        }
        if (yamlPath is null)
        {
            return [];
        }

        string[] lines;
        try
        {
            lines = File.ReadAllLines(yamlPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var results = new List<ExternalImportRunConfigCandidate>();
        var inScripts = false;
        var scriptsIndent = -1;

        foreach (var rawLine in lines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var indent = CountLeadingSpaces(rawLine);
            if (!inScripts)
            {
                if (indent == 0 && (trimmed == "scripts:" || trimmed.StartsWith("scripts: ", StringComparison.Ordinal)))
                {
                    inScripts = true;
                    scriptsIndent = indent;
                }
                continue;
            }

            if (indent <= scriptsIndent)
            {
                break;
            }

            // Only parse direct children under scripts: (e.g. `setup: pnpm install`, `archive: ...`).
            var colon = trimmed.IndexOf(':');
            if (colon <= 0 || trimmed.StartsWith('-'))
            {
                continue;
            }
            var key = trimmed[..colon].Trim();
            var val = StripYamlScalarQuotes(trimmed[(colon + 1)..].Trim());
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(val) || val is "|" or ">" or "|-" or ">-")
            {
                continue;
            }
            results.Add(new ExternalImportRunConfigCandidate(FormatScriptName(key), val));
        }

        return results;
    }

    /// <summary>Reads <c>scripts[]</c> from a repository's <c>t3.json</c> file.</summary>
    public static IReadOnlyList<ExternalImportRunConfigCandidate> ReadT3JsonScripts(string repoPath)
    {
        if (!Directory.Exists(repoPath))
        {
            return [];
        }
        var path = Path.Combine(repoPath, "t3.json");
        if (!File.Exists(path))
        {
            return [];
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("scripts", out var scriptsEl)
                || scriptsEl.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            return ParseT3ScriptArray(scriptsEl);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    public static IReadOnlyList<ExternalImportRunConfigCandidate> ParseT3ScriptArray(JsonElement scriptsEl)
    {
        if (scriptsEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        var results = new List<ExternalImportRunConfigCandidate>();
        foreach (var item in scriptsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var name = GetOptionalString(item, "name");
            var command = GetOptionalString(item, "command");
            var workingDir = GetOptionalString(item, "workingDirectory") ?? GetOptionalString(item, "cwd");
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(command))
            {
                continue;
            }
            results.Add(new ExternalImportRunConfigCandidate(name, command, workingDir));
        }
        return results;
    }

    public static string FormatScriptName(string key) => key.Trim().ToLowerInvariant() switch
    {
        "setup" => "Setup Worktree",
        "archive" => "Archive Worktree",
        "dev" => "Dev",
        "test" => "Test",
        "build" => "Build",
        _ => key.Trim(),
    };

    public static async Task<Dictionary<string, string>> ResolveGitWorktreeBranchesAsync(
        IGitService? git,
        string repoPath,
        StringComparer pathComparer,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(pathComparer);
        if (git is null || !Directory.Exists(repoPath))
        {
            return map;
        }
        try
        {
            var worktrees = await git.GetWorktreesAsync(repoPath, cancellationToken).ConfigureAwait(false);
            foreach (var wt in worktrees)
            {
                var normalized = NormalizePath(wt.Path);
                if (normalized is not null && !string.IsNullOrWhiteSpace(wt.Branch))
                {
                    map[normalized] = wt.Branch.Trim();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            // Non-git folder or unreadable repo: ignore gracefully.
        }
        return map;
    }

    public static bool IsInsideDirectory(string candidatePath, string rootPath, StringComparer pathComparer)
    {
        var normCandidate = NormalizePath(candidatePath);
        var normRoot = NormalizePath(rootPath);
        if (normCandidate is null || normRoot is null)
        {
            return false;
        }
        if (pathComparer.Equals(normCandidate, normRoot))
        {
            return true;
        }
        var prefix = normRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normRoot
            : normRoot + Path.DirectorySeparatorChar;
        var comparison = pathComparer.Equals("a", "A") ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return normCandidate.StartsWith(prefix, comparison);
    }

    public static string FallbackDirectoryName(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    private static int CountLeadingSpaces(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == ' ')
        {
            count++;
        }
        return count;
    }

    private static string StripYamlScalarQuotes(string value)
    {
        if (value.Length >= 2
            && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Trim();
        }
        return value;
    }
}
