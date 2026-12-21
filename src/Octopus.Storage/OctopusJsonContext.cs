using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Settings;

namespace Octopus.Storage;

/// <summary>Source-generated JSON metadata for the files Octopus writes. Use <see cref="FileOptions"/> to (de)serialize.</summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    Converters = [typeof(OctopusJsonContext.KindConverter), typeof(OctopusJsonContext.ProjectItemSortModeConverter), typeof(OctopusJsonContext.SessionOutcomeConverter), typeof(OctopusJsonContext.SessionStatusFilterConverter), typeof(OctopusJsonContext.PluginSourceConverter), typeof(OctopusJsonContext.FileAccessConverter), typeof(OctopusJsonContext.TunnelKindConverter), typeof(OctopusJsonContext.AccountOriginConverter), typeof(OctopusJsonContext.ProviderProtocolConverter), typeof(OctopusJsonContext.ModelSlotTierConverter), typeof(OctopusJsonContext.WorkspaceTaskKindConverter), typeof(OctopusJsonContext.WorkspaceSyncStateConverter), typeof(OctopusJsonContext.AgentSurfaceConverter), typeof(OctopusJsonContext.AcpAdapterPolicyConverter), typeof(OctopusJsonContext.AcpPermissionStrategyConverter), typeof(OctopusJsonContext.CollabIsolationModeConverter), typeof(OctopusJsonContext.BotChatKindConverter), typeof(OctopusJsonContext.BotChatStatusConverter), typeof(OctopusJsonContext.BotWorkItemStatusConverter), typeof(OctopusJsonContext.BotWorkItemPriorityConverter), typeof(OctopusJsonContext.BotGroupReplyModeKindConverter), typeof(OctopusJsonContext.BotGroupTurnStatusConverter), typeof(OctopusJsonContext.SandboxProviderKindConverter), typeof(OctopusJsonContext.SandboxNetworkPolicyConverter), typeof(OctopusJsonContext.SandboxLifecyclePolicyConverter), typeof(OctopusJsonContext.SandboxWorktreeModeConverter), typeof(OctopusJsonContext.SandboxGitMountModeConverter), typeof(OctopusJsonContext.SandboxInstanceStateConverter), typeof(OctopusJsonContext.OnboardingStatusConverter), typeof(OctopusJsonContext.OnboardingStepConverter), typeof(OctopusJsonContext.ProjectScheduleKindConverter), typeof(OctopusJsonContext.ProjectScheduleMisfirePolicyConverter), typeof(OctopusJsonContext.ProjectScheduleRunStatusConverter)])]
[JsonSerializable(typeof(ProjectsDocument))]
[JsonSerializable(typeof(ProjectSchedulesDocument))]
[JsonSerializable(typeof(AppSettingsModel))]
[JsonSerializable(typeof(InlineAiSettings))]
[JsonSerializable(typeof(PluginsDocument))]
[JsonSerializable(typeof(AccountsDocument))]
[JsonSerializable(typeof(ProvidersDocument))]
[JsonSerializable(typeof(SandboxesDocument))]
[JsonSerializable(typeof(BotsDocument))]
[JsonSerializable(typeof(BotGroupsDocument))]
[JsonSerializable(typeof(BotGroupRoomDocument))]
[JsonSerializable(typeof(BotChannelStateDocument))]
[JsonSerializable(typeof(BotChannelBinding))]
[JsonSerializable(typeof(ChannelCapabilities))]
[JsonSerializable(typeof(BotHomeManifest))]
[JsonSerializable(typeof(BotSharePayload))]
[JsonSerializable(typeof(BotMcpFileDocument))]
[JsonSerializable(typeof(BackupManifest))]
[JsonSerializable(typeof(BackupAgentsDocument))]
[JsonSerializable(typeof(AgentDefinition))]
[JsonSerializable(typeof(TeamConfigDocument))]
public sealed partial class OctopusJsonContext : JsonSerializerContext
{
    /// <summary>Writes <see cref="ProjectItemKind"/> as a camelCase string.</summary>
    public sealed class KindConverter() : JsonStringEnumConverter<ProjectItemKind>(JsonNamingPolicy.CamelCase);

    public sealed class ProjectScheduleKindConverter() : JsonStringEnumConverter<ProjectScheduleKind>(JsonNamingPolicy.CamelCase);

    public sealed class ProjectScheduleMisfirePolicyConverter() : JsonStringEnumConverter<ProjectScheduleMisfirePolicy>(JsonNamingPolicy.CamelCase);

    public sealed class ProjectScheduleRunStatusConverter() : JsonStringEnumConverter<ProjectScheduleRunStatus>(JsonNamingPolicy.CamelCase);

    /// <summary>Writes <see cref="ProjectItemSortMode"/> as a camelCase string.</summary>
    public sealed class ProjectItemSortModeConverter() : JsonStringEnumConverter<ProjectItemSortMode>(JsonNamingPolicy.CamelCase);

    /// <summary>Writes <see cref="SessionOutcome"/> as a camelCase string.</summary>
    public sealed class SessionOutcomeConverter() : JsonStringEnumConverter<SessionOutcome>(JsonNamingPolicy.CamelCase);

    /// <summary>Writes <see cref="SessionStatusFilter"/> as a camelCase string.</summary>
    public sealed class SessionStatusFilterConverter() : JsonStringEnumConverter<SessionStatusFilter>(JsonNamingPolicy.CamelCase);

    public sealed class TunnelKindConverter() : JsonStringEnumConverter<TunnelKind>(JsonNamingPolicy.CamelCase);

    public sealed class PluginSourceConverter() : JsonStringEnumConverter<PluginSource>(JsonNamingPolicy.CamelCase);

    public sealed class FileAccessConverter() : JsonStringEnumConverter<FileAccessKind>(JsonNamingPolicy.CamelCase);

    public sealed class AccountOriginConverter() : JsonStringEnumConverter<AccountOrigin>(JsonNamingPolicy.CamelCase);

    public sealed class ProviderProtocolConverter() : JsonStringEnumConverter<ProviderProtocol>(JsonNamingPolicy.CamelCase);

    public sealed class ModelSlotTierConverter() : JsonStringEnumConverter<ModelSlotTier>(JsonNamingPolicy.CamelCase);

    public sealed class WorkspaceTaskKindConverter() : JsonStringEnumConverter<WorkspaceTaskKind>(JsonNamingPolicy.CamelCase);

    public sealed class WorkspaceSyncStateConverter() : JsonStringEnumConverter<WorkspaceSyncState>(JsonNamingPolicy.CamelCase);

    public sealed class AgentSurfaceConverter() : JsonStringEnumConverter<AgentSurface>(JsonNamingPolicy.CamelCase);

    public sealed class AcpAdapterPolicyConverter() : JsonStringEnumConverter<AcpAdapterPolicy>(JsonNamingPolicy.CamelCase);

    public sealed class AcpPermissionStrategyConverter() : JsonStringEnumConverter<AcpPermissionStrategy>(JsonNamingPolicy.CamelCase);

    public sealed class CollabIsolationModeConverter() : JsonStringEnumConverter<CollabIsolationMode>(JsonNamingPolicy.CamelCase);

    public sealed class BotChatKindConverter() : JsonStringEnumConverter<BotChatKind>(JsonNamingPolicy.CamelCase);

    public sealed class BotChatStatusConverter() : JsonStringEnumConverter<BotChatStatus>(JsonNamingPolicy.CamelCase);

    public sealed class BotWorkItemStatusConverter() : JsonStringEnumConverter<BotWorkItemStatus>(JsonNamingPolicy.CamelCase);

    public sealed class BotWorkItemPriorityConverter() : JsonStringEnumConverter<BotWorkItemPriority>(JsonNamingPolicy.CamelCase);

    public sealed class BotGroupReplyModeKindConverter() : JsonStringEnumConverter<BotGroupReplyModeKind>(JsonNamingPolicy.CamelCase);

    public sealed class BotGroupTurnStatusConverter() : JsonStringEnumConverter<BotGroupTurnStatus>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxProviderKindConverter() : JsonStringEnumConverter<SandboxProviderKind>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxNetworkPolicyConverter() : JsonStringEnumConverter<SandboxNetworkPolicy>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxLifecyclePolicyConverter() : JsonStringEnumConverter<SandboxLifecyclePolicy>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxWorktreeModeConverter() : JsonStringEnumConverter<SandboxWorktreeMode>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxGitMountModeConverter() : JsonStringEnumConverter<SandboxGitMountMode>(JsonNamingPolicy.CamelCase);

    public sealed class SandboxInstanceStateConverter() : JsonStringEnumConverter<SandboxInstanceState>(JsonNamingPolicy.CamelCase);

    /// <summary>Writes <see cref="OnboardingStatus"/> as a camelCase string.</summary>
    public sealed class OnboardingStatusConverter() : JsonStringEnumConverter<OnboardingStatus>(JsonNamingPolicy.CamelCase);

    /// <summary>Writes <see cref="OnboardingStep"/> as a camelCase string.</summary>
    public sealed class OnboardingStepConverter() : JsonStringEnumConverter<OnboardingStep>(JsonNamingPolicy.CamelCase);

    /// <summary>The context's options with the computed <c>DisplayTitle</c> property removed from the contract.</summary>
    public static JsonSerializerOptions FileOptions => s_fileOptions ??= CreateOptions();

    /// <summary>Typed metadata for a file model.</summary>
    public static JsonTypeInfo<T> FileTypeInfo<T>() => FileOptions.GetTypeInfo<T>();

    private static JsonSerializerOptions? s_fileOptions;

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(Default.Options)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            TypeInfoResolver = Default.WithAddedModifier(info =>
            {
                if (info.Type == typeof(ProjectItem))
                {
                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        if (info.Properties[i].Name == "displayTitle") info.Properties.RemoveAt(i);
                    }
                }
                else if (info.Type == typeof(ProjectWorkspace))
                {
                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        if (info.Properties[i].Name == "displayName") info.Properties.RemoveAt(i);
                    }
                }
                else if (info.Type == typeof(BotChat))
                {
                    for (var i = info.Properties.Count - 1; i >= 0; i--)
                    {
                        if (info.Properties[i].Name == "displayTitle") info.Properties.RemoveAt(i);
                    }
                }
            })
        };
        options.MakeReadOnly();
        return options;
    }
}

/// <summary>Case-insensitive JSON context matching <c>AgentJsonContext</c> for reading/writing user <c>agents/*.json</c> files.</summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(AgentDefinition))]
internal sealed partial class BackupAgentJsonContext : JsonSerializerContext;
