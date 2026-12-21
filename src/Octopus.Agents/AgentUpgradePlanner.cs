using System.Text.RegularExpressions;
using Octopus.Core.Agents;

namespace Octopus.Agents;

/// <summary>
/// Derives upgrade commands and version-check metadata from an agent's existing <see cref="AgentInstallHint"/> list
/// and detected installation path, without hardcoding individual agent IDs.
/// </summary>
public static partial class AgentUpgradePlanner
{
    /// <summary>
    /// Orders the agent's install hints to prefer the package manager matching <paramref name="installedPath"/> and
    /// converts each hint into its corresponding upgrade command (e.g. <c>npm i -g pkg@latest</c>, <c>brew upgrade</c>).
    /// </summary>
    public static IReadOnlyList<AgentInstallHint> BuildUpgradeHints(
        IReadOnlyList<AgentInstallHint> hints,
        string? installedPath = null)
    {
        if (hints.Count == 0)
        {
            return [];
        }

        var preferredKind = InferPreferredKind(installedPath);
        IEnumerable<AgentInstallHint> ordered = hints;
        if (preferredKind is not null)
        {
            ordered = hints
                .Select((hint, index) => (Hint: hint, Index: index, Match: MatchesPreferredKind(hint, preferredKind) ? 0 : 1))
                .OrderBy(x => x.Match)
                .ThenBy(x => x.Index)
                .Select(x => x.Hint);
        }

        return [.. ordered.Select(ToUpgradeHint)];
    }

    /// <summary>Converts a single install hint into an idempotent upgrade command.</summary>
    public static AgentInstallHint ToUpgradeHint(AgentInstallHint hint)
    {
        var command = hint.Command.Trim();
        if (command.Length == 0)
        {
            return hint;
        }

        var upgraded = RewriteUpgradeCommand(command);
        return string.Equals(upgraded, hint.Command, StringComparison.Ordinal)
            ? hint
            : new AgentInstallHint { Kind = hint.Kind, Command = upgraded };
    }

    /// <summary>Extracts the npm package name from an <c>npm i -g &lt;pkg&gt;</c> hint, or null if none is present.</summary>
    public static string? TryExtractNpmPackage(IReadOnlyList<AgentInstallHint> hints)
    {
        foreach (var hint in hints)
        {
            var words = SplitWords(hint.Command);
            if (words.Count < 3)
            {
                continue;
            }
            var start = words[0].Equals("sudo", StringComparison.Ordinal) ? 1 : 0;
            if (words.Count - start < 3)
            {
                continue;
            }
            if (words[start] is not ("npm" or "npm.cmd"))
            {
                continue;
            }
            if (words[start + 1] is not ("i" or "install" or "add" or "update" or "up"))
            {
                continue;
            }
            if (!words.Skip(start + 2).Any(w => w is "-g" or "--global"))
            {
                continue;
            }
            var pkg = words.Skip(start + 2).FirstOrDefault(w => !w.StartsWith('-'));
            if (string.IsNullOrWhiteSpace(pkg))
            {
                continue;
            }
            return StripNpmVersionSuffix(pkg);
        }

        return null;
    }

    /// <summary>Returns true when <paramref name="latestVersion"/> parses as a strictly newer version than <paramref name="installedVersion"/>.</summary>
    public static bool IsNewerVersion(string? installedVersion, string? latestVersion)
    {
        if (!TryParseSemver(installedVersion, out var installed) || !TryParseSemver(latestVersion, out var latest))
        {
            return false;
        }

        return latest > installed;
    }

    /// <summary>Extracts the leading semantic version triple (major.minor.patch) from a CLI version output.</summary>
    public static bool TryParseSemver(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var match = SemverPattern().Match(raw);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups[1].Value, out var major)
            || !int.TryParse(match.Groups[2].Value, out var minor)
            || !int.TryParse(match.Groups[3].Value, out var patch))
        {
            return false;
        }

        version = new Version(major, minor, patch);
        return true;
    }

    internal static string RewriteUpgradeCommand(string command)
    {
        // Compound shell scripts (curl ... | bash, irm ... | iex, multi-command &&) already install latest as-is.
        if (command.Contains('|') || command.Contains("&&", StringComparison.Ordinal) || command.Contains(';'))
        {
            return command;
        }

        var words = SplitWords(command);
        if (words.Count < 2)
        {
            return command;
        }

        var prefix = "";
        var start = 0;
        if (words[0].Equals("sudo", StringComparison.Ordinal))
        {
            prefix = "sudo ";
            start = 1;
        }

        if (words.Count - start < 2)
        {
            return command;
        }

        var tool = words[start];
        var sub = words[start + 1];

        // npm i -g <pkg> -> npm i -g <pkg>@latest
        if (tool is "npm" or "npm.cmd" && sub is "i" or "install" or "add"
            && words.Skip(start + 2).Any(w => w is "-g" or "--global"))
        {
            var updated = words.Skip(start).ToList();
            for (var i = 2; i < updated.Count; i++)
            {
                if (updated[i].StartsWith('-'))
                {
                    continue;
                }
                var pkg = StripNpmVersionSuffix(updated[i]);
                updated[i] = pkg + "@latest";
            }
            return prefix + string.Join(' ', updated);
        }

        // brew install [--cask] <pkg> -> brew upgrade [--cask] <pkg>
        if (tool.Equals("brew", StringComparison.OrdinalIgnoreCase) && sub.Equals("install", StringComparison.OrdinalIgnoreCase))
        {
            var updated = words.Skip(start).ToList();
            updated[1] = "upgrade";
            return prefix + string.Join(' ', updated);
        }

        // uv tool install <pkg> -> uv tool upgrade <pkg>
        if (tool.Equals("uv", StringComparison.OrdinalIgnoreCase)
            && words.Count - start >= 4
            && sub.Equals("tool", StringComparison.OrdinalIgnoreCase)
            && words[start + 2].Equals("install", StringComparison.OrdinalIgnoreCase))
        {
            var updated = words.Skip(start).ToList();
            updated[2] = "upgrade";
            return prefix + string.Join(' ', updated);
        }

        // pipx install <pkg> -> pipx upgrade <pkg>
        if (tool.Equals("pipx", StringComparison.OrdinalIgnoreCase) && sub.Equals("install", StringComparison.OrdinalIgnoreCase))
        {
            var updated = words.Skip(start).ToList();
            updated[1] = "upgrade";
            return prefix + string.Join(' ', updated);
        }

        // winget install <pkg> -> winget upgrade <pkg>
        if (tool.Equals("winget", StringComparison.OrdinalIgnoreCase) && sub.Equals("install", StringComparison.OrdinalIgnoreCase))
        {
            var updated = words.Skip(start).ToList();
            updated[1] = "upgrade";
            return prefix + string.Join(' ', updated);
        }

        // pip/pip3 install <pkg> or python -m pip install <pkg> -> add --upgrade
        if (tool is "pip" or "pip3" && sub.Equals("install", StringComparison.OrdinalIgnoreCase))
        {
            var updated = words.Skip(start).ToList();
            if (!updated.Any(w => w is "-U" or "--upgrade"))
            {
                updated.Insert(2, "--upgrade");
            }
            return prefix + string.Join(' ', updated);
        }

        if (tool is "python" or "python3"
            && words.Count - start >= 4
            && sub == "-m"
            && words[start + 2].Equals("pip", StringComparison.OrdinalIgnoreCase)
            && words[start + 3].Equals("install", StringComparison.OrdinalIgnoreCase))
        {
            var updated = words.Skip(start).ToList();
            if (!updated.Any(w => w is "-U" or "--upgrade"))
            {
                updated.Insert(4, "--upgrade");
            }
            return prefix + string.Join(' ', updated);
        }

        return command;
    }

    private static string? InferPreferredKind(string? installedPath)
    {
        if (string.IsNullOrWhiteSpace(installedPath))
        {
            return null;
        }

        var normalized = installedPath.Replace('\\', '/');
        if (normalized.Contains("/Cellar/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/opt/homebrew/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/linuxbrew/", StringComparison.OrdinalIgnoreCase))
        {
            return "brew";
        }

        if (normalized.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/.npm", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/nvm/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/fnm/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/volta/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/pnpm/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/AppData/Roaming/npm/", StringComparison.OrdinalIgnoreCase))
        {
            return "npm";
        }

        if (normalized.Contains("/uv/tools/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/.local/share/uv/", StringComparison.OrdinalIgnoreCase))
        {
            return "uv";
        }

        if (normalized.Contains("/pipx/", StringComparison.OrdinalIgnoreCase))
        {
            return "pipx";
        }

        if (normalized.Contains("/.cargo/bin/", StringComparison.OrdinalIgnoreCase))
        {
            return "cargo";
        }

        return null;
    }

    private static bool MatchesPreferredKind(AgentInstallHint hint, string preferredKind)
    {
        if (string.Equals(hint.Kind, preferredKind, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var first = AgentInstaller.FirstWord(hint.Command);
        return string.Equals(first, preferredKind, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripNpmVersionSuffix(string packageSpec)
    {
        // Scoped package like @scope/name@1.2.3 keeps the leading '@'.
        var atIndex = packageSpec.StartsWith('@')
            ? packageSpec.IndexOf('@', 1)
            : packageSpec.IndexOf('@');
        return atIndex > 0 ? packageSpec[..atIndex] : packageSpec;
    }

    private static List<string> SplitWords(string command) =>
        [.. command.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)];

    [GeneratedRegex(@"(?:^|[^0-9])v?(\d+)\.(\d+)\.(\d+)(?:[^0-9]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex SemverPattern();
}
