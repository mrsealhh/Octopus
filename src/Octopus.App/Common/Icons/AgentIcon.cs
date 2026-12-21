using System.Globalization;
using AwAUI.UI;

namespace Octopus.App.Common.Icons;

/// <summary>
/// Renders an agent's brand mark from <see cref="AgentLogoStore"/> (Assets/AgentLogos/&lt;id&gt;.json), or falls
/// back to a rounded colored square containing the agent's identity letter for unknown or custom agents.
/// </summary>
public sealed class AgentIcon : Component
{
    private static readonly Dictionary<string, (string Color, string Letter)> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = ("#D97757", "C"),
        ["codex"] = ("#10A37F", "X"),
        ["grok"] = ("#4B4B57", "G"),
        ["opencode"] = ("#6B7280", "O"),
        ["cursor"] = ("#2563EB", "▲"),
        ["muse"] = ("#0866FF", "M"),
        ["gemini"] = ("#4285F4", "✦"),
        ["copilot"] = ("#8250DF", "P"),
        ["amp"] = ("#F34E3F", "A"),
        ["droid"] = ("#EF6F2E", "D"),
        ["aider"] = ("#14B8A6", "A"),
        ["qwen"] = ("#615CED", "Q"),
        ["kiro"] = ("#9046FF", "K"),
        ["goose"] = ("#3F3F46", "G"),
        ["crush"] = ("#E0489B", "C"),
        ["kimi"] = ("#1E293B", "K"),
        ["cline"] = ("#0F766E", "C"),
        ["kilo"] = ("#CA8A04", "K"),
        ["auggie"] = ("#16A34A", "A"),
        ["codebuddy"] = ("#2563EB", "C"),
        ["qoder"] = ("#22C55E", "Q"),
        ["qoder-cn"] = ("#22C55E", "Q"),
        ["vibe"] = ("#FA5310", "V"),
        ["pi"] = ("#7C3AED", "π"),
        ["openhands"] = ("#CA8A04", "H"),
        ["continue"] = ("#E11D48", "C"),
        ["junie"] = ("#FE315D", "J"),
        ["letta"] = ("#4F46E5", "L"),
        ["codebuff"] = ("#65A30D", "B"),
        ["nanocoder"] = ("#0891B2", "N"),
        ["jules"] = ("#9333EA", "J"),
        ["omp"] = ("#0EA5E9", "O"),
        ["agy"] = ("#4F46E5", "A"),
        ["devin"] = ("#14B8A6", "D"),
        ["hermes"] = ("#8B5CF6", "H"),
        ["autohand"] = ("#F97316", "A"),
        ["mimo"] = ("#FF6900", "M"),
        ["vtcode"] = ("#059669", "V"),
        ["bob"] = ("#0F62FE", "B"),
        ["stakpak"] = ("#6366F1", "S"),
        ["minimax"] = ("#EC4899", "M"),
        ["glm"] = ("#3859FF", "G"),
        ["comate"] = ("#2932E1", "C"),
        ["trae"] = ("#10B981", "T"),
        ["doubao"] = ("#1E37FC", "D"),
        ["dimcode"] = ("#6366F1", "D"),
        ["cortex"] = ("#29B5E8", "C"),
        ["poolside"] = ("#0EA5E9", "P"),
        ["deepagents"] = ("#1C3C3C", "D"),
        ["fast-agent"] = ("#F59E0B", "F"),
        ["dirac"] = ("#7C3AED", "D"),
        ["sigit"] = ("#0D9488", "S"),
        ["nova"] = ("#4F46E5", "N"),
        ["kimchi"] = ("#DC2626", "K"),
        ["harn"] = ("#9333EA", "H"),
        ["crow"] = ("#27272A", "C"),
        ["corust"] = ("#EA580C", "R"),
        ["minion"] = ("#EAB308", "M"),
        ["agoragentic"] = ("#0284C7", "A"),
        ["oz"] = ("#01A4FF", "O"),
        ["forge"] = ("#F97316", "F"),
        ["openclaw"] = ("#E11D48", "C"),
    };

    public string? AgentId { get; set; }

    /// <summary>The agent's display name; its first letter is used for an agent that has no known tile.</summary>
    public string? AgentName { get; set; }

    public double Size { get; set; } = 18;

    public ClassValue Class { get; set; }

    /// <summary>Resolves the fallback color and letter tile for an agent without a vector logo.</summary>
    public static (string ColorHex, string Letter) ResolveFallbackTile(string? agentId, string? agentName = null) =>
        agentId is not null && Known.TryGetValue(agentId, out var known)
            ? known
            : ("#71717A", FirstLetter(agentName ?? agentId));

    protected override Node Build()
    {
        var size = Math.Max(0, Size);
        var sizePx = Px(size);
        var logo = AgentLogoStore.Instance.Get(AgentId);

        if (logo is not null)
        {
            var svg = new Svg(logo.Document)
            {
                Class = Class.IsEmpty ? (ClassValue)"octopus-icon-inline" : (ClassValue)("octopus-icon-inline " + Class),
                Style = $"width:{sizePx};height:{sizePx};flex-shrink:0;",
            };
            svg.Attributes["data-agent-icon"] = "logo";
            svg.Attributes["aria-hidden"] = "true";
            return svg;
        }

        var (color, letter) = ResolveFallbackTile(AgentId, AgentName);
        var radius = Math.Round(size * 0.28);
        var fontSize = Math.Max(8, Math.Round(size * 0.56));

        var tile = new Div
        {
            Class = Class.IsEmpty ? (ClassValue)"octopus-agent-tile" : (ClassValue)("octopus-agent-tile " + Class),
            Style = $"width:{sizePx};height:{sizePx};border-radius:{Px(radius)};background-color:{color};font-size:{Px(fontSize)};",
            Children = [new Text(letter)],
        };
        tile.Attributes["data-agent-icon"] = "tile";
        tile.Attributes["aria-hidden"] = "true";
        return tile;
    }

    protected override bool PropsEqual(Component other) =>
        other is AgentIcon o
        && string.Equals(o.AgentId, AgentId, StringComparison.Ordinal)
        && string.Equals(o.AgentName, AgentName, StringComparison.Ordinal)
        && o.Size.Equals(Size)
        && o.Class == Class;

    protected override void AdoptProps(Component other)
    {
        var o = (AgentIcon)other;
        AgentId = o.AgentId;
        AgentName = o.AgentName;
        Size = o.Size;
        Class = o.Class;
    }

    private static string FirstLetter(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "?" : name.Trim()[..1].ToUpperInvariant();

    private static string Px(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture) + "px";
}
