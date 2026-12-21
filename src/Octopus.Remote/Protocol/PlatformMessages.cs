using System.Text.RegularExpressions;

namespace Octopus.Remote.Protocol;

// ---- Global ACP Inbox Pending Approvals (acp/pendingApprovals) ----

/// <summary>Shared NativeAOT-safe metadata helper used by desktop and headless hosts to populate optional approval risk and summary fields.</summary>
public static partial class ApprovalProtocolMetadata
{
    public static string ClassifyRisk(string? title, string? detail, string? warning, string? kind = "permission")
    {
        if (!string.IsNullOrWhiteSpace(warning)) return "high";

        var combined = $"{title}\n{detail}";
        if (DestructiveRmRegex().IsMatch(combined)
            || GitForcePushRegex().IsMatch(combined)
            || DestructiveSqlRegex().IsMatch(combined)
            || SudoRegex().IsMatch(combined)
            || RecursiveChmodRegex().IsMatch(combined)
            || RemotePipeShellRegex().IsMatch(combined)
            || SecretPathRegex().IsMatch(combined))
        {
            return "high";
        }

        if (IsReadOnly(detail, title)) return "low";
        if (string.Equals(kind, "plan", StringComparison.OrdinalIgnoreCase)) return "medium";
        return "medium";
    }

    public static string? BuildSummary(string? title, string? detail, string? kind = "permission")
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        var normalizedTitle = (title ?? "").Trim();
        foreach (var rawLine in detail.Split('\n'))
        {
            var line = rawLine.Trim().TrimStart('#', '-', '*', '>').Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal)) continue;
            line = WhitespaceRegex().Replace(line, " ");
            if (string.Equals(line, normalizedTitle, StringComparison.OrdinalIgnoreCase)) continue;
            return line.Length <= 120 ? line : line[..119].TrimEnd() + "…";
        }
        return null;
    }

    private static bool IsReadOnly(string? detail, string? title)
    {
        var candidate = !string.IsNullOrWhiteSpace(detail) ? detail.Trim() : (title ?? "").Trim();
        if (candidate.Length == 0) return false;
        if (candidate.Contains('>', StringComparison.Ordinal) || candidate.Contains("&&", StringComparison.Ordinal) || candidate.Contains(';', StringComparison.Ordinal))
        {
            return false;
        }
        return ReadOnlyCommandRegex().IsMatch(candidate);
    }

    [GeneratedRegex(@"(?i)(?:^|[\s;&|])rm\s+(?:-[a-z]*[rf][a-z]*\b|--force\b|--recursive\b)", RegexOptions.CultureInvariant)]
    private static partial Regex DestructiveRmRegex();

    [GeneratedRegex(@"(?i)\bgit\s+(?:push\b[^\n]*(?:--force(?:-with-lease)?\b|\s-f\b)|reset\s+--hard\b|clean\s+-[a-z]*f)", RegexOptions.CultureInvariant)]
    private static partial Regex GitForcePushRegex();

    [GeneratedRegex(@"(?i)\b(?:DROP\s+(?:TABLE|DATABASE|SCHEMA)|TRUNCATE\s+TABLE|DELETE\s+FROM\s+\w+\s*(?:;|$)|ALTER\s+TABLE\s+\w+\s+DROP)\b", RegexOptions.CultureInvariant)]
    private static partial Regex DestructiveSqlRegex();

    [GeneratedRegex(@"(?i)(?:^|[\s;&|])sudo\s+", RegexOptions.CultureInvariant)]
    private static partial Regex SudoRegex();

    [GeneratedRegex(@"(?i)(?:^|[\s;&|])(?:chmod|chown)\s+(?:-[a-z]*R|777)", RegexOptions.CultureInvariant)]
    private static partial Regex RecursiveChmodRegex();

    [GeneratedRegex(@"(?i)\b(?:curl|wget)\b[^\n]*\|\s*(?:ba|z|da|k)?sh\b", RegexOptions.CultureInvariant)]
    private static partial Regex RemotePipeShellRegex();

    [GeneratedRegex(@"(?i)(?:^|[\s/\\""'=])(?:\.env(?:\.[\w-]+)?|id_rsa|id_ed25519|\.pem|\.p12|credentials\.json|secrets?\.(?:ya?ml|json))\b", RegexOptions.CultureInvariant)]
    private static partial Regex SecretPathRegex();

    [GeneratedRegex(@"(?i)^(?:read\s+file|list\s+directory|search|grep|rg|find|cat|head|tail|ls|pwd|git\s+(?:status|diff|log|show|branch\s+-l))\b", RegexOptions.CultureInvariant)]
    private static partial Regex ReadOnlyCommandRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}

/// <summary>All unresolved permission / plan-approval cards across live GUI conversations on this host.</summary>
public sealed class PendingApprovalListMessage
{
    public List<PendingApprovalMessage> Approvals { get; set; } = [];
}

/// <summary>One unresolved permission or plan approval card that a remote device can answer inline without opening the conversation.</summary>
public sealed class PendingApprovalMessage
{
    public string ItemId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string SessionTitle { get; set; } = "";
    public string? AgentId { get; set; }
    /// <summary>Stable timeline entry id accepted directly by <see cref="RemoteMethods.AcpRespond"/>.</summary>
    public string EntryId { get; set; } = "";
    /// <summary><c>"permission"</c> or <c>"plan"</c>.</summary>
    public string Kind { get; set; } = "permission";
    public string Title { get; set; } = "";
    public string? Detail { get; set; }
    public string? Warning { get; set; }
    /// <summary>Optional server-assessed risk tier (<c>"low"</c> / <c>"medium"</c> / <c>"high"</c>); older clients ignore, newer clients fall back to heuristics when null.</summary>
    public string? Risk { get; set; }
    /// <summary>Optional plain-language consequence summary (UI must label it as an AI summary).</summary>
    public string? Summary { get; set; }
    /// <summary>Optional Unix epoch milliseconds when this approval was created on the host.</summary>
    public long? CreatedAtMs { get; set; }
    public List<AcpOptionMessage> Options { get; set; } = [];
}

// ---- Multi-Agent Usage & Quota Summary (usage/summary) ----

public sealed class UsageSummaryRequestMessage
{
    /// <summary>When true, requests a best-effort live refresh before returning cached snapshots.</summary>
    public bool ForceRefresh { get; set; }
}

public sealed class HostUsageSummaryMessage
{
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<AgentUsageCardMessage> Agents { get; set; } = [];
    public List<AgentAccountSummaryMessage> Accounts { get; set; } = [];
}

public sealed class AgentUsageCardMessage
{
    public string AgentId { get; set; } = "";
    public string AgentName { get; set; } = "";
    public string? Account { get; set; }
    public string? Plan { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool IsStale { get; set; }
    public string? UnavailableReason { get; set; }
    public string? UnavailableHint { get; set; }
    public double? SessionCostUsd { get; set; }
    public double? ContextPercent { get; set; }
    public string? SessionModel { get; set; }
    public string? CreditsBalance { get; set; }
    public bool CreditsUnlimited { get; set; }
    public List<UsageWindowMessage> Windows { get; set; } = [];
}

public sealed class UsageWindowMessage
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public double UsedPercent { get; set; }
    public DateTimeOffset? ResetsAt { get; set; }
    public bool Reset { get; set; }
    public string? Tag { get; set; }
}

public sealed class AgentAccountSummaryMessage
{
    public string Id { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Identity { get; set; }
    public string? PlanTier { get; set; }
    public string Origin { get; set; } = "";
    public bool IsActive { get; set; }
}

// ---- SSH Hosts & Port-Forwarding Tunnels (ssh/*, tunnel/*) ----

public sealed class SshHostListMessage
{
    public List<SshHostMessage> Hosts { get; set; } = [];
}

public sealed class SshHostMessage
{
    public string Alias { get; set; } = "";
    public string? HostName { get; set; }
    public string? User { get; set; }
    public int? Port { get; set; }
    public string Protocol { get; set; } = "ssh";
    public bool Editable { get; set; }
}

public sealed class SshHostTestRequestMessage
{
    public string Alias { get; set; } = "";
}

public sealed class SshHostTestResultMessage
{
    /// <summary><c>"connected"</c>, <c>"authNeeded"</c>, <c>"moshMissing"</c>, or <c>"failed"</c>.</summary>
    public string Outcome { get; set; } = "failed";
    public string Detail { get; set; } = "";
}

public sealed class TunnelListMessage
{
    public List<TunnelItemMessage> Tunnels { get; set; } = [];
}

public sealed class TunnelItemMessage
{
    public string ProjectId { get; set; } = "";
    public string ProjectName { get; set; } = "";
    public string SshHost { get; set; } = "";
    public string TunnelId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary><c>"local"</c> (-L) or <c>"remote"</c> (-R).</summary>
    public string Kind { get; set; } = "local";
    public string BindAddress { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; }
    public string TargetHost { get; set; } = "localhost";
    public int TargetPort { get; set; }
    public bool AutoStart { get; set; }
    public bool AutoReconnect { get; set; } = true;
    /// <summary><c>"stopped"</c>, <c>"connecting"</c>, <c>"running"</c>, <c>"reconnecting"</c>, <c>"waiting"</c>, or <c>"failed"</c>.</summary>
    public string State { get; set; } = "stopped";
    public string? Failure { get; set; }
    public string? Detail { get; set; }
    public string? Warning { get; set; }
    public bool IsActive { get; set; }
    public List<string> RecentLog { get; set; } = [];
}

public sealed class CreateTunnelMessage
{
    public string SshHost { get; set; } = "";
    public string? ProjectId { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "local";
    public string BindAddress { get; set; } = "127.0.0.1";
    public int ListenPort { get; set; }
    public string TargetHost { get; set; } = "localhost";
    public int TargetPort { get; set; }
    public bool AutoStart { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public bool StartImmediately { get; set; } = true;
}

public sealed class TunnelRefMessage
{
    public string ProjectId { get; set; } = "";
    public string TunnelId { get; set; } = "";
}

// ---- Remote Desktop Settings & Workspace Cleanup (host/settings/*, host/cleanup/*) ----

public sealed class HostSettingsSnapshotMessage
{
    // Host Identity & Runtime Info
    public string? DeviceName { get; set; }
    public string? AppVersion { get; set; }
    public string? Platform { get; set; }
    public bool IsHeadless { get; set; }
    public string? DataDirectory { get; set; }
    public bool LanEnabled { get; set; }
    public int LanPort { get; set; } = 47600;
    public bool RelayHostEnabled { get; set; }

    // General & Appearance
    public string Theme { get; set; } = "system";
    public string Density { get; set; } = "compact";
    public string? Language { get; set; }
    public bool LaunchAtLogin { get; set; }
    public bool StartInTray { get; set; }
    public bool CloseToTray { get; set; }
    public string UpdateMode { get; set; } = "notify";
    public string UpdateChannel { get; set; } = "stable";
    public int UpdateDeferDays { get; set; }

    // Terminal
    public double TerminalFontSize { get; set; } = 13;
    public int ScrollbackLines { get; set; } = 10000;
    public string? Shell { get; set; }
    public List<string> AvailableShells { get; set; } = [];
    public bool RestoreItemsOnStartup { get; set; }
    public bool ResumeAgentsOnRestart { get; set; }
    public bool ConfirmMultilinePaste { get; set; } = true;
    public bool EnableShellIntegration { get; set; } = true;

    // Agents, ACP & Collaboration
    public string? DefaultAgentId { get; set; }
    public string DefaultSurface { get; set; } = "gui";
    public string DefaultPermission { get; set; } = "default";
    public string? DefaultModel { get; set; }
    public string AcpAdapterPolicy { get; set; } = "use_local_runners";
    public bool AcpEnableFormElicitation { get; set; } = true;
    public bool AcpEnableUrlElicitation { get; set; } = true;
    public bool AcpEnableClientFileSystem { get; set; }
    public bool AcpEnableClientTerminal { get; set; }
    public bool UseSystemProxy { get; set; }
    public bool CollabEnabled { get; set; }
    public string CollabDefaultIsolation { get; set; } = "shared";
    public bool CollabEnableTerminalBridge { get; set; } = true;
    public bool AllowRemoteHosts { get; set; }
    public List<HostAgentSettingMessage> Agents { get; set; } = [];

    // Model Providers
    public List<HostProviderSummaryMessage> Providers { get; set; } = [];

    // MCP Servers
    public List<HostMcpServerMessage> McpServers { get; set; } = [];

    // Usage Budget
    public HostBudgetSettingsMessage? Budget { get; set; }

    // Workspace Cleanup
    public string? WorkspaceRootDirectory { get; set; }
    public bool CleanupDeleteMerged { get; set; }
    public bool CleanupDeleteMergedBranch { get; set; } = true;
    public bool CleanupDeleteUnchanged { get; set; }
    public bool CleanupDeleteInactive { get; set; }
    public int CleanupInactiveDays { get; set; } = 14;
    public int CleanupCandidateCount { get; set; }
    public string? CleanupLastSummary { get; set; }

    // SSH Hosts (read-only snapshot; testing uses ssh/host/test)
    public List<SshHostMessage> SshHosts { get; set; } = [];

    // Plugins
    public List<HostPluginSummaryMessage> Plugins { get; set; } = [];
}

public sealed class HostAgentSettingMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Installed { get; set; }
    public string? Version { get; set; }
    public bool Enabled { get; set; } = true;
    public string? DefaultModel { get; set; }
    public string? DefaultBackend { get; set; }
    public string? DefaultEffort { get; set; }
    public string? Surface { get; set; }
    public bool SupportsAcp { get; set; }
}

public sealed class HostProviderModelMessage
{
    public string Id { get; set; } = "";
    public string? DisplayName { get; set; }
    public bool Enabled { get; set; } = true;
    public string? Tier { get; set; }
}

public sealed class HostProviderSummaryMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "";
    public string? BaseUrl { get; set; }
    public bool Enabled { get; set; } = true;
    public bool HasSecret { get; set; }
    public int ModelCount { get; set; }
    public bool AllowRemoteTunnel { get; set; }
    public string? ModelVendor { get; set; }
    public string? AuthEnvPreference { get; set; }
    public bool IsolateConfigDir { get; set; } = true;
    public bool EnableAutoModeServer { get; set; }
    public string? Source { get; set; }
    public List<string> ModelIds { get; set; } = [];
    public List<HostProviderModelMessage> Models { get; set; } = [];
}

public sealed class HostProviderUpsertMessage
{
    public string? Id { get; set; }
    public string Name { get; set; } = "";
    public string Protocol { get; set; } = "anthropic";
    public string BaseUrl { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool AllowRemoteTunnel { get; set; }
    public string? ApiKey { get; set; }
    public bool? ClearApiKey { get; set; }
    public string? ModelVendor { get; set; }
    public string? AuthEnvPreference { get; set; }
    public bool? IsolateConfigDir { get; set; }
    public bool? EnableAutoModeServer { get; set; }
    public bool ReplaceModels { get; set; }
    public List<string> ModelIds { get; set; } = [];
    public List<HostProviderModelMessage>? Models { get; set; }
}

public sealed class HostMcpServerMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Transport { get; set; } = "stdio";
    public string? Command { get; set; }
    public List<string> Args { get; set; } = [];
    public string? Url { get; set; }
    public bool Enabled { get; set; } = true;
    public string AssignMode { get; set; } = "all";
    public List<string> AssignedAgentIds { get; set; } = [];
}

public sealed class HostBudgetSettingsMessage
{
    public bool Enabled { get; set; }
    public double? DailyLimitUsd { get; set; }
    public double? WeeklyLimitUsd { get; set; }
    public double? MonthlyLimitUsd { get; set; }
    public string Action { get; set; } = "pause_all";
    public string? FallbackModelId { get; set; }
}

public sealed class HostPluginSummaryMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Source { get; set; } = "";
    public bool Enabled { get; set; }
    public string State { get; set; } = "";
    public string? LastError { get; set; }
}

public sealed class UpdateHostSettingsMessage
{
    public string? DeviceName { get; set; }
    public string? Theme { get; set; }
    public string? Density { get; set; }
    public bool? LaunchAtLogin { get; set; }
    public bool? StartInTray { get; set; }
    public bool? CloseToTray { get; set; }
    public string? UpdateMode { get; set; }
    public string? UpdateChannel { get; set; }
    public int? UpdateDeferDays { get; set; }
    public double? TerminalFontSize { get; set; }
    public int? ScrollbackLines { get; set; }
    public string? Shell { get; set; }
    public bool? ClearShell { get; set; }
    public bool? RestoreItemsOnStartup { get; set; }
    public bool? ResumeAgentsOnRestart { get; set; }
    public bool? ConfirmMultilinePaste { get; set; }
    public bool? EnableShellIntegration { get; set; }
    public string? DefaultAgentId { get; set; }
    public string? DefaultSurface { get; set; }
    public string? DefaultPermission { get; set; }
    public string? DefaultModel { get; set; }
    public bool? ClearDefaultModel { get; set; }
    public string? AcpAdapterPolicy { get; set; }
    public bool? AcpEnableFormElicitation { get; set; }
    public bool? AcpEnableUrlElicitation { get; set; }
    public bool? AcpEnableClientFileSystem { get; set; }
    public bool? AcpEnableClientTerminal { get; set; }
    public bool? UseSystemProxy { get; set; }
    public bool? CollabEnabled { get; set; }
    public string? CollabDefaultIsolation { get; set; }
    public bool? CollabEnableTerminalBridge { get; set; }
    public bool? AllowRemoteHosts { get; set; }
    public string? WorkspaceRootDirectory { get; set; }
    public bool? ClearWorkspaceRootDirectory { get; set; }
    public bool? CleanupDeleteMerged { get; set; }
    public bool? CleanupDeleteMergedBranch { get; set; }
    public bool? CleanupDeleteUnchanged { get; set; }
    public bool? CleanupDeleteInactive { get; set; }
    public int? CleanupInactiveDays { get; set; }

    // Optional targeted toggles & edits
    public string? ToggleAgentId { get; set; }
    public bool? ToggleAgentEnabled { get; set; }
    public string? SetAgentModelId { get; set; }
    public string? SetAgentModelValue { get; set; }
    public string? SetAgentBackendId { get; set; }
    public string? SetAgentBackendValue { get; set; }
    public string? ToggleProviderId { get; set; }
    public bool? ToggleProviderEnabled { get; set; }
    public string? ToggleProviderTunnelId { get; set; }
    public bool? ToggleProviderTunnelEnabled { get; set; }
    public bool? SyncCoWorkProviders { get; set; }
    public List<HostProviderUpsertMessage>? UpsertProviders { get; set; }
    public string? RemoveProviderId { get; set; }
    public string? ToggleMcpServerId { get; set; }
    public bool? ToggleMcpServerEnabled { get; set; }
    public List<HostMcpServerMessage>? UpsertMcpServers { get; set; }
    public HostBudgetSettingsMessage? Budget { get; set; }
    public string? TogglePluginId { get; set; }
    public bool? TogglePluginEnabled { get; set; }
}

public sealed class CleanupRunResultMessage
{
    public int RemovedCount { get; set; }
    public int SkippedCount { get; set; }
    public string Summary { get; set; } = "";
}

// ---- Selective Secret-Free Config Snapshot Push (host/config/*) ----

public sealed class ConfigUploadStreamMessage
{
    public uint Channel { get; set; }
    public long Size { get; set; }
}

public sealed class ConfigUploadFinishedMessage
{
    public string UploadId { get; set; } = "";
    public long Size { get; set; }
}

public sealed class ConfigPreviewRequestMessage
{
    public string UploadId { get; set; } = "";
}

public sealed class ConfigSectionFilterMessage
{
    public bool Settings { get; set; } = true;
    public bool Providers { get; set; } = true;
    public bool AgentDefinitions { get; set; } = true;
    public bool Plugins { get; set; } = true;
    public bool Projects { get; set; }
    public bool Accounts { get; set; }
    public bool Sandboxes { get; set; }
    public bool Bots { get; set; }
    public bool BotGroups { get; set; }
}

public sealed class ConfigSectionCountsMessage
{
    public int Projects { get; set; }
    public int ProjectGroups { get; set; }
    public int Workspaces { get; set; }
    public int Tunnels { get; set; }
    public int AgentDefinitions { get; set; }
    public int Providers { get; set; }
    public int PinnedPresets { get; set; }
    public int Accounts { get; set; }
    public int Bots { get; set; }
    public int BotConnectors { get; set; }
    public int BotGroups { get; set; }
    public int Plugins { get; set; }
    public int Sandboxes { get; set; }
    public int McpServers { get; set; }
    public int AcpMcpServers { get; set; }
}

public sealed class ConfigLocalPathMessage
{
    public string Section { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string Path { get; set; } = "";
    public string Kind { get; set; } = "";
}

public sealed class ConfigReauthItemMessage
{
    public string Category { get; set; } = "";
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Reason { get; set; } = "";
}

public sealed class ConfigPreviewResponseMessage
{
    public bool IsValid { get; set; }
    public bool ChecksumValid { get; set; }
    public string? ValidationError { get; set; }
    public int SchemaVersion { get; set; }
    public DateTimeOffset? CreatedAtUtc { get; set; }
    public string? SourceDeviceName { get; set; }
    public ConfigSectionCountsMessage Counts { get; set; } = new();
    public List<ConfigLocalPathMessage> MachineLocalPaths { get; set; } = [];
    public List<ConfigReauthItemMessage> ReauthorizationItems { get; set; } = [];
}

public sealed class ConfigApplyRequestMessage
{
    public string UploadId { get; set; } = "";
    /// <summary><c>"merge"</c> or <c>"overwrite"</c>.</summary>
    public string Mode { get; set; } = "merge";
    public ConfigSectionFilterMessage? Sections { get; set; }
    /// <summary>Always enforced true on remote/cloud hosts so host network identity, workspace root, and shell are preserved.</summary>
    public bool PreserveHostIdentity { get; set; } = true;
}

public sealed class ConfigApplyResponseMessage
{
    public bool Success { get; set; }
    public string Mode { get; set; } = "merge";
    public string? Error { get; set; }
    public ConfigSectionCountsMessage RestoredCounts { get; set; } = new();
    public List<ConfigLocalPathMessage> MachineLocalPaths { get; set; } = [];
    public List<ConfigReauthItemMessage> ReauthorizationItems { get; set; } = [];
}
