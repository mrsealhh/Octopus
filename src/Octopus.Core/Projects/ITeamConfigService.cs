using Octopus.Core.Agents;
using Octopus.Core.Mcp;

namespace Octopus.Core.Projects;

/// <summary>
/// Loads, validates, trust-gates, merges, and exports project-scoped <c>.octopus/team.json</c> shared configuration.
/// </summary>
public interface ITeamConfigService
{
    /// <summary>Raised when Workspace Trust approvals, synced team cloud config, or exported <c>.octopus/team.json</c> change.</summary>
    event EventHandler? Changed;

    /// <summary>Updates the synced Team Cloud Config (Layer 3) and Team Enforced Policy (Layer 6) snapshot for a team.</summary>
    void SetTeamCloudConfig(TeamCloudConfigSnapshot snapshot);

    /// <summary>Removes the synced Team Cloud Config snapshot for <paramref name="teamId"/> (e.g. on sign-out or team offboarding).</summary>
    void ClearTeamCloudConfig(string teamId);

    /// <summary>Returns the currently synced cloud config snapshot for <paramref name="teamId"/>, if any.</summary>
    TeamCloudConfigSnapshot? GetTeamCloudConfig(string? teamId);

    /// <summary>Resolves the active Layer 6 <see cref="TeamEnforcedPolicy"/> governing <paramref name="project"/>, if bound to a team.</summary>
    TeamEnforcedPolicy? ResolveEnforcedPolicy(Project? project);

    /// <summary>
    /// Loads and validates <c>&lt;workspaceRoot&gt;/.octopus/team.json</c> for <paramref name="project"/>,
    /// preferring <paramref name="activeWorkspacePath"/> (active git worktree) and falling back to <c>project.Path</c>.
    /// </summary>
    TeamConfigLoadResult Load(Project? project, string? activeWorkspacePath = null);

    /// <summary>Loads and validates <c>.octopus/team.json</c> directly from a workspace/project root path.</summary>
    TeamConfigLoadResult LoadFromRoot(string? workspaceRoot, string? fallbackProjectRoot = null, string? trustKey = null);

    /// <summary>Returns true when <paramref name="executableHash"/> matches the locally approved SHA-256 hash for <paramref name="trustKey"/>.</summary>
    bool IsTrusted(string trustKey, string? executableHash);

    /// <summary>Records local Workspace Trust approval for the given project/workspace key and canonical executable SHA-256 hash.</summary>
    void ApproveTrust(string trustKey, string executableHash);

    /// <summary>Records local Workspace Trust approval for <paramref name="project"/> and the given canonical executable SHA-256 hash.</summary>
    void ApproveTrust(Project project, string executableHash);

    /// <summary>Revokes local Workspace Trust approval for <paramref name="trustKey"/>.</summary>
    void RevokeTrust(string trustKey);

    /// <summary>Revokes local Workspace Trust approval for <paramref name="project"/>.</summary>
    void RevokeTrust(Project project);

    /// <summary>
    /// Resolves effective MCP servers merging local project overrides, trusted team MCPs, and global user MCPs
    /// in deterministic precedence order so <c>McpConfigInjector.ResolveForAgent</c> (first-seen wins) honors
    /// <c>Global User &lt; .octopus/team.json &lt; Local Project Override</c>.
    /// </summary>
    IReadOnlyList<McpServerRecord> ResolveEffectiveMcpServers(
        Project? project,
        string? activeWorkspacePath = null,
        bool resolvePlaceholders = true);

    /// <summary>
    /// Resolves effective Run/Test configurations combining local <c>project.RunConfigurations</c> with trusted
    /// team configurations (tagged <c>Origin = "team"</c>), with local entries overriding matching team entries by Id/Name.
    /// </summary>
    IReadOnlyList<ProjectRunConfiguration> ResolveEffectiveRunConfigurations(
        Project project,
        string? activeWorkspacePath = null);

    /// <summary>
    /// Resolves the effective default agent id using <c>BuiltIn &lt; Global User &lt; .octopus/team.json &lt; Local Override</c>.
    /// Non-executable: applies even before Workspace Trust is approved.
    /// </summary>
    string? ResolveEffectiveDefaultAgentId(
        Project? project,
        string? activeWorkspacePath = null,
        string? localOverride = null);

    /// <summary>
    /// Resolves effective non-secret per-agent defaults using <c>BuiltIn &lt; Global User &lt; .octopus/team.json &lt; Local Override</c>.
    /// Non-executable: applies even before Workspace Trust is approved.
    /// </summary>
    EffectiveAgentDefaults ResolveEffectiveAgentDefaults(
        Project? project,
        string agentId,
        string? activeWorkspacePath = null,
        AgentLaunchOptions? localOverride = null);

    /// <summary>
    /// Builds a sanitized <c>.octopus/team.json</c> export preview for <paramref name="project"/>, stripping accounts,
    /// secrets, and absolute home paths and converting detected secret env/header keys into placeholders.
    /// </summary>
    Task<TeamConfigExportPreview> PreviewExportAsync(
        Project project,
        TeamConfigExportOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>Exports sanitized project configuration to <c>&lt;projectRoot&gt;/.octopus/team.json</c>.</summary>
    Task<TeamConfigExportResult> ExportAsync(
        Project project,
        TeamConfigExportOptions? options = null,
        CancellationToken cancellationToken = default);
}
