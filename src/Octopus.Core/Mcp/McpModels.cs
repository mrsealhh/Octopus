using System.Text.Json.Serialization;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;

namespace Octopus.Core.Mcp;

public static class McpTransportKinds
{
    public const string Stdio = "stdio";
    public const string Http = "http";
    public const string Sse = "sse";

    public static string Normalize(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Http => Http,
        Sse => Sse,
        _ => Stdio,
    };
}

public static class McpScopes
{
    public const string Global = "global";
    public const string Project = "project";

    public static string Normalize(string? value) =>
        string.Equals(value?.Trim(), Project, StringComparison.OrdinalIgnoreCase) ? Project : Global;
}

public static class McpAssignModes
{
    public const string All = "all";
    public const string Selected = "selected";

    public static string Normalize(string? value) =>
        string.Equals(value?.Trim(), Selected, StringComparison.OrdinalIgnoreCase) ? Selected : All;
}

/// <summary>
/// Helpers for referencing MCP credentials stored in <c>ISecretStore</c> instead of plaintext in <c>settings.json</c>.
/// </summary>
public static class McpSecretReference
{
    public const string SecretServiceName = "Octopus/mcp";
    public const string Prefix = "octo-secret://mcp/";

    public static bool IsReference(string? value) =>
        value is not null && value.StartsWith(Prefix, StringComparison.Ordinal) && value.Length > Prefix.Length;

    public static bool TryParseSecretName(string? value, out string secretName)
    {
        if (IsReference(value))
        {
            secretName = value![Prefix.Length..];
            return true;
        }
        secretName = "";
        return false;
    }

    public static string SecretNameForServerEnv(string serverId, string key) =>
        $"server/{Uri.EscapeDataString(serverId)}/env/{Uri.EscapeDataString(key)}";

    public static string SecretNameForServerHeader(string serverId, string key) =>
        $"server/{Uri.EscapeDataString(serverId)}/header/{Uri.EscapeDataString(key)}";

    public static string SecretNameForAcpEnv(string serverKey, string key) =>
        $"acp/{Uri.EscapeDataString(serverKey)}/env/{Uri.EscapeDataString(key)}";

    public static string SecretNameForAcpHeader(string serverKey, string key) =>
        $"acp/{Uri.EscapeDataString(serverKey)}/header/{Uri.EscapeDataString(key)}";
}

/// <summary>User-managed MCP server entry persisted in <c>settings.json</c> and injected into ACP &amp; CLI agents.</summary>
public sealed class McpServerRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Transport { get; set; } = McpTransportKinds.Stdio;
    public string Scope { get; set; } = McpScopes.Global;
    public string? ProjectPath { get; set; }
    public bool Enabled { get; set; } = true;

    // stdio transport
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);

    // http / sse transport
    public string? Url { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.Ordinal);

    // per-agent assignment
    public string AssignMode { get; set; } = McpAssignModes.All;
    public List<string> AssignedAgentIds { get; set; } = [];
    public string? SourceTemplateId { get; set; }

    /// <summary>Runtime-only source tag (e.g. <c>"team"</c> for entries loaded from <c>.octopus/team.json</c>); never written to <c>settings.json</c>.</summary>
    [JsonIgnore]
    public string? Origin { get; set; }

    [JsonIgnore]
    public bool IsTeamSourced => string.Equals(Origin, ConfigOrigins.Team, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool IsTeamCloudSourced => string.Equals(Origin, ConfigOrigins.TeamCloud, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether this server record has a valid name and matches the target project scope (independent of
    /// <see cref="Enabled"/> and per-agent assignment).
    /// </summary>
    public bool MatchesScope(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(Name)) return false;

        if (McpScopes.Normalize(Scope) == McpScopes.Project)
        {
            if (string.IsNullOrWhiteSpace(ProjectPath) || string.IsNullOrWhiteSpace(projectPath)) return false;
            var normTarget = NormalizePath(projectPath);
            var normScope = NormalizePath(ProjectPath);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(normTarget, normScope, cmp)
                && !normTarget.StartsWith(normScope + Path.DirectorySeparatorChar, cmp))
            {
                return false;
            }
        }

        return true;
    }

    public bool AppliesTo(string agentId, string? projectPath)
    {
        if (!Enabled || !MatchesScope(projectPath)) return false;

        if (McpAssignModes.Normalize(AssignMode) == McpAssignModes.Selected)
        {
            return AssignedAgentIds.Any(id => string.Equals(id, agentId, StringComparison.OrdinalIgnoreCase));
        }
        return true;
    }

    public bool IsAssignedToAgent(string agentId) =>
        McpAssignModes.Normalize(AssignMode) == McpAssignModes.All
        || AssignedAgentIds.Any(id => string.Equals(id, agentId, StringComparison.OrdinalIgnoreCase));

    public AcpMcpServerConfig ToAcpConfig() => new()
    {
        Name = BotCatalog.NormalizeMcpServerName(Name),
        Transport = McpTransportKinds.Normalize(Transport),
        Command = string.IsNullOrWhiteSpace(Command) ? null : Command.Trim(),
        Args = [.. Args],
        Env = new Dictionary<string, string>(Env, StringComparer.Ordinal),
        Url = string.IsNullOrWhiteSpace(Url) ? null : Url.Trim(),
        Headers = new Dictionary<string, string>(Headers, StringComparer.Ordinal),
        Enabled = Enabled,
    };

    public McpServerRecord Clone() => new()
    {
        Id = Id,
        Name = Name,
        Description = Description,
        Transport = Transport,
        Scope = Scope,
        ProjectPath = ProjectPath,
        Enabled = Enabled,
        Command = Command,
        Args = [.. Args],
        Env = new Dictionary<string, string>(Env, StringComparer.Ordinal),
        Url = Url,
        Headers = new Dictionary<string, string>(Headers, StringComparer.Ordinal),
        AssignMode = AssignMode,
        AssignedAgentIds = [.. AssignedAgentIds],
        SourceTemplateId = SourceTemplateId,
        Origin = Origin,
    };

    private static string NormalizePath(string path) =>
        path.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}

public sealed record McpTemplateDefinition(
    string Id,
    string Name,
    string Title,
    string Description,
    string Transport,
    string? Command = null,
    string[]? Args = null,
    string? Url = null);

public enum McpServerStatus
{
    Disabled,
    Unknown,
    Connected,
    Failed,
}

public sealed record McpToolInfo(string Name, string Description, string InputSchemaJson);

public sealed record McpProbeResult(
    McpServerStatus Status,
    string Message,
    IReadOnlyList<McpToolInfo> Tools,
    string? ServerName = null,
    string? ServerVersion = null);

public sealed record McpToolCallResult(
    bool Succeeded,
    string RequestJson,
    string ResponseJson,
    string? Error = null);

/// <summary>
/// A scope-eligible MCP server candidate that can be toggled on or off for a single session.
/// </summary>
public sealed record SessionMcpCandidate(
    string NormalizedName,
    McpServerRecord Record,
    bool IsDefaultEnabled,
    bool IsGloballyEnabled,
    bool IsAssignedToAgent);

/// <summary>Origin category of an MCP server attached to an agent session.</summary>
public enum SessionMcpSourceKind
{
    User,
    Team,
    TeamCloud,
    LegacyAcp,
    BotConnector,
    BuiltIn,
    Plugin,
}

/// <summary>Effective attachment status of an MCP server in a live or launched session.</summary>
public enum SessionMcpLoadState
{
    Loaded,
    SkippedUnsupportedTransport,
    SkippedInvalidConfig,
    FailedAndDropped,
}

/// <summary>Runtime summary of one MCP server attached (or skipped/dropped) in a session.</summary>
public sealed record SessionMcpEntry(
    string Name,
    string Transport,
    string? EndpointSummary,
    SessionMcpSourceKind Source,
    SessionMcpLoadState State,
    string? Reason = null,
    McpServerRecord? ProbeRecord = null);

/// <summary>Built-in common MCP templates plus bridge helpers to reuse <see cref="BotCatalog.ConnectorApps"/>.</summary>
public static class McpTemplateCatalog
{
    public static IReadOnlyList<McpTemplateDefinition> BuiltIn { get; } =
    [
        new("filesystem", "filesystem", "Filesystem", "Read and write files inside allowed directories via @modelcontextprotocol/server-filesystem.",
            McpTransportKinds.Stdio, Command: "npx", Args: ["-y", "@modelcontextprotocol/server-filesystem", "."]),
        new("fetch", "fetch", "Fetch", "Fetch web pages and convert HTML to Markdown via mcp-server-fetch.",
            McpTransportKinds.Stdio, Command: "uvx", Args: ["mcp-server-fetch"]),
        new("git", "git", "Git", "Inspect repository status, diffs, and history via mcp-server-git.",
            McpTransportKinds.Stdio, Command: "uvx", Args: ["mcp-server-git"]),
        new("memory", "memory", "Memory", "Persistent knowledge-graph memory via @modelcontextprotocol/server-memory.",
            McpTransportKinds.Stdio, Command: "npx", Args: ["-y", "@modelcontextprotocol/server-memory"]),
        new("playwright", "playwright", "Playwright", "Browser automation and visual inspection via @playwright/mcp.",
            McpTransportKinds.Stdio, Command: "npx", Args: ["-y", "@playwright/mcp@latest"]),
        new("sequential-thinking", "sequential-thinking", "Sequential Thinking", "Structured multi-step reasoning tool via @modelcontextprotocol/server-sequential-thinking.",
            McpTransportKinds.Stdio, Command: "npx", Args: ["-y", "@modelcontextprotocol/server-sequential-thinking"]),
    ];

    public static IReadOnlyList<McpTemplateDefinition> AllWithBotConnectors()
    {
        var list = new List<McpTemplateDefinition>(BuiltIn);
        foreach (var app in BotCatalog.ConnectorApps)
        {
            if (string.IsNullOrWhiteSpace(app.McpUrl)) continue;
            list.Add(new McpTemplateDefinition(
                Id: $"connector:{app.Id}",
                Name: BotCatalog.NormalizeMcpServerName(app.Id),
                Title: app.Name,
                Description: app.DescriptionEn,
                Transport: McpTransportKinds.Normalize(app.Transport),
                Url: app.McpUrl));
        }
        return list;
    }

    public static McpServerRecord Instantiate(McpTemplateDefinition template) => new()
    {
        Name = template.Name,
        Description = template.Description,
        Transport = template.Transport,
        Scope = McpScopes.Global,
        Enabled = true,
        Command = template.Command,
        Args = template.Args is null ? [] : [.. template.Args],
        Url = template.Url,
        AssignMode = McpAssignModes.All,
        SourceTemplateId = template.Id,
    };
}
