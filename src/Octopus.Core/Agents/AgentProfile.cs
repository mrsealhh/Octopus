using System.Text.Json.Serialization;

namespace Octopus.Core.Agents;

/// <summary>The user's defaults for one agent (Settings → Agents). Null means "the agent's own default".</summary>
public sealed class AgentProfile
{
    public bool Enabled { get; set; } = true;
    /// <summary>Replaces the detected executable; may carry arguments, e.g. <c>rec --profile work</c>.</summary>
    public string? Command { get; set; }
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public bool? Fast { get; set; }
    /// <summary>A <see cref="PermissionModes"/> id; null follows the global default.</summary>
    public string? Permission { get; set; }
    /// <summary>Per-agent surface override (GUI vs Terminal); null follows <c>AgentSettings.DefaultSurface</c>. Ignored when the agent does not support ACP.</summary>
    public AgentSurface? Surface { get; set; }
    /// <summary>Per-agent native prompt suggestions override; null follows <c>AgentSettings.AcpEnablePromptSuggestions</c>.</summary>
    public bool? PromptSuggestions { get; set; }
    /// <summary>Global default account id for this agent; null uses the implicit <c>default</c> account.</summary>
    public string? DefaultAccountId { get; set; }
    /// <summary>Unified global default backend (<c>account:&lt;id&gt;</c> or <c>provider:&lt;id&gt;</c>); falls back to <see cref="DefaultAccountId"/> when null.</summary>
    public string? DefaultBackend { get; set; }
    public List<string> ExtraArgs { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = [];
    /// <summary>Feature id to value. bool: "true"; list: items separated by newlines.</summary>
    public Dictionary<string, string> Features { get; set; } = [];
}

/// <summary>What was chosen for one launch (the "+" menu). Overrides the profile where set.</summary>
public sealed class AgentLaunchOptions
{
    public string? Model { get; set; }
    public string? Effort { get; set; }
    /// <summary>When true, <see cref="Model"/> is the complete admission-time selector even when null; no profile/default may be injected.</summary>
    public bool ModelPinned { get; set; }
    /// <summary>When true, <see cref="Effort"/> is the complete admission-time selector even when null; no profile value may be injected.</summary>
    public bool EffortPinned { get; set; }
    /// <summary>When true, <see cref="BackendRef"/> is the complete admission-time route even when null; no project/profile/default route may be injected.</summary>
    public bool BackendPinned { get; set; }
    public bool? Fast { get; set; }
    /// <summary>Optional per-launch permission mode override (e.g. <c>plan</c> for read-only delegated agents).</summary>
    public string? Permission { get; set; }
    /// <summary>Account chosen for this tab in the "+" launcher; overrides project and profile defaults when set.</summary>
    public string? AccountId { get; set; }
    /// <summary>Unified backend chosen for this tab (<c>account:&lt;id&gt;</c>, <c>provider:&lt;id&gt;</c>, or <c>tunnel:&lt;id&gt;</c>); overrides project and profile defaults when set.</summary>
    public string? BackendRef { get; set; }
    /// <summary>Surface explicitly chosen for this launch (GUI or Terminal); null follows the profile and global default.</summary>
    public AgentSurface? Surface { get; set; }

    /// <summary>
    /// Per-session MCP server allowlist (normalized server names).
    /// <list type="bullet">
    /// <item><c>null</c>: follow global / project / agent default MCP assignment rules.</item>
    /// <item>Empty list: disable all user/team/legacy-ACP MCP servers for this session.</item>
    /// <item>Non-empty list: enable exactly these scope-eligible MCP servers for this session (still subject to team enforced blocklists).</item>
    /// </list>
    /// </summary>
    public List<string>? McpServers { get; set; }

    /// <summary>The initial prompt. Used for the first start only and never saved.</summary>
    [JsonIgnore]
    public string? Prompt { get; set; }

    /// <summary>
    /// Text put in the composer (not sent) the first time the tab shows, for the user to finish and send. Never saved.
    /// Unlike <see cref="Prompt"/> it waits for the user.
    /// </summary>
    [JsonIgnore]
    public string? DraftText { get; set; }

    /// <summary>
    /// Item id of the session the draft was taken from. The draft starts with an @mention of it, so the new session can
    /// read what that one is doing right now. Never saved.
    /// </summary>
    [JsonIgnore]
    public string? DraftSourceItemId { get; set; }

    /// <summary>
    /// Opaque in-memory seed id carrying a sliced timeline and portable context handoff when forking from an earlier
    /// turn without native ACP cursor fork support (#341). Consumed once when the new tab initializes. Never saved.
    /// </summary>
    [JsonIgnore]
    public string? ForkedTimelineSeedId { get; set; }

    /// <summary>Collaboration thread id for the initial delegated prompt. Never saved.</summary>
    [JsonIgnore]
    public string? CollabThreadId { get; set; }

    /// <summary>Collaboration task id for the initial delegated prompt. Never saved.</summary>
    [JsonIgnore]
    public string? CollabTaskId { get; set; }

    /// <summary>Collaboration per-delivery id for the initial delegated prompt. Never saved.</summary>
    [JsonIgnore]
    public string? CollabDeliveryId { get; set; }

    /// <summary>Continue the most recent session (used when a tab is restored after a restart).</summary>
    [JsonIgnore]
    public bool Resume { get; set; }

    /// <summary>
    /// The saved session the tab continues (chosen in the session list, or made by a migration). Kept with the tab, so a
    /// restored tab continues this one rather than whichever session is the latest.
    /// </summary>
    public string? SessionId { get; set; }

    /// <summary>
    /// Variables for this tab only, over the profile's: the account the session belongs to (<c>CLAUDE_CONFIG_DIR</c>,
    /// <c>CODEX_HOME</c>). Null when the tab runs with the profile's account.
    /// </summary>
    public Dictionary<string, string>? Env { get; set; }

    /// <summary>
    /// Runtime-only remote host tunnel provider spec (populated on the remote host when a controller launches a tunneled
    /// session). Never persisted to disk.
    /// </summary>
    [JsonIgnore]
    public RemoteTunnelProviderSpec? TunnelProvider { get; set; }

    /// <summary>Runtime-only loopback proxy base URL on the remote host (e.g. <c>http://127.0.0.1:54321/t/&lt;grant&gt;</c>). Never persisted.</summary>
    [JsonIgnore]
    public string? TunnelLoopbackBaseUrl { get; set; }
}

/// <summary>Where an agent was found on this machine.</summary>
public sealed class AgentInstallation
{
    public string AgentId { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Version { get; set; }
    /// <summary>Canonical resolved target path at last probe (tracks symlink retargets on npm/nvm/brew upgrades).</summary>
    public string? RealPath { get; set; }
    /// <summary>Target file byte length at last probe; used with <see cref="LastWriteUtcTicks"/> to skip unchanged <c>--version</c> spawns.</summary>
    public long? FileLength { get; set; }
    /// <summary>Target file UTC last-write ticks at last probe.</summary>
    public long? LastWriteUtcTicks { get; set; }
}

/// <summary>The content of agent-scan.json.</summary>
public sealed class AgentScanResult
{
    public DateTimeOffset ScannedAt { get; set; }
    public List<AgentInstallation> Installations { get; set; } = [];
}

/// <summary>The compiled command of an agent launch: an executable with an argument array, never a joined string.</summary>
public sealed record AgentCommand(
    string Executable,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string>? UnsetEnvironment = null,
    IReadOnlyList<string>? ForceEnvironment = null,
    IReadOnlyDictionary<string, string>? ForceEnvironmentValues = null,
    string? DefaultAccountEnvironment = null,
    string? DefaultAccountDirectory = null);
