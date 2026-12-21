using Octopus.Core.Agents;

namespace Octopus.App.AgentLauncher;

/// <summary>One installed agent row shown in the first-level launcher menu.</summary>
public sealed record AwLauncherAgentItem(
    string Id,
    string Name,
    bool SupportsAcp,
    bool IsDefault = false,
    string? SourceBadge = null);

/// <summary>One pinned quick-launch preset shown at the top of the first-level launcher menu.</summary>
public sealed record AwLauncherPinnedPresetItem(
    string Id,
    string AgentId,
    string AgentName,
    string Title,
    string? Subtitle = null,
    string? BackendRef = null,
    string? ModelId = null,
    string? Effort = null);

/// <summary>One plugin-contributed view entry shown in the launcher menu (e.g. Usage History).</summary>
public sealed record AwLauncherPluginViewItem(
    string ViewId,
    string Title,
    string? IconName = null,
    string? PluginName = null);

/// <summary>One selectable model row (or cross-provider group header) shown in <c>AwAgentLaunchPanel</c>.</summary>
public sealed record AwLauncherModelOption(
    string Id,
    string Label,
    string? IconKey = null,
    string? Badge = null,
    string? Note = null,
    bool IsDefault = false,
    bool IsCustom = false,
    string? ProviderTag = null,
    bool IsGroupHeader = false,
    string? SwitchBackendRef = null);

/// <summary>One clickable provider tag filter chip shown above the model list in <c>AwAgentLaunchPanel</c>.</summary>
public sealed record AwLauncherProviderTagChip(
    string? TagKey,
    string Label,
    int Count,
    bool IsSelected);

/// <summary>One selectable effort choice shown in <c>AwAgentLaunchPanel</c>.</summary>
public sealed record AwLauncherEffortOption(
    string Id,
    string Label);

/// <summary>One scope-eligible MCP server choice shown in the collapsible MCP drawer of <c>AwAgentLaunchPanel</c>.</summary>
public sealed record AwLauncherMcpChoice(
    string Id,
    string NormalizedName,
    string DisplayName,
    string TransportBadge,
    string EndpointSummary,
    string? StatusTagText,
    bool IsDefaultEnabled,
    bool IsSelected);

/// <summary>Full launch configuration emitted by <c>AwAgentLaunchPanel</c> when starting a session.</summary>
public sealed record AwAgentLaunchSpec(
    string ProjectId,
    string AgentId,
    string? ModelId,
    string? Effort,
    bool? Fast,
    string? Permission,
    string? BackendRef,
    string? AccountId,
    string? Prompt,
    AgentSurface Surface,
    IReadOnlyList<string>? EnabledMcpServerIds = null);
