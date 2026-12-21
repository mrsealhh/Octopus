using System.Text.Json.Serialization;
using Octopus.Cli.Control;

namespace Octopus.Cli;

internal sealed record VersionOutput(
    string Version,
    string Target,
    string Os,
    string Arch,
    string DataDirectory,
    string ServerUrl);

internal sealed record WhoAmIOutput(
    bool SignedIn,
    string? AccountId,
    string? AccountName,
    string? Email,
    string DeviceId,
    string DeviceName,
    string ServerUrl);

internal sealed record HostEntryOutput(
    string DeviceId,
    string Name,
    string Kind,
    bool Online,
    bool Paired,
    string? Platform,
    string? AppVersion,
    DateTimeOffset? LastSeenAt);

internal sealed record CloudMachineOutput(
    string Id,
    string Name,
    string State,
    string Stage,
    bool Online,
    string? DeviceId,
    string PlanName,
    string ImageVersion,
    long TotalTrafficBytes,
    long TrafficLimitBytes);

internal sealed record ProjectOutput(
    string Id,
    string Name,
    string Path,
    int ItemCount);

internal sealed record AgentOutput(
    string Id,
    string Name,
    bool Installed,
    string? ExecutablePath,
    string? Version);

internal sealed record DoctorCheckOutput(
    string Name,
    bool Ok,
    string Detail);

internal sealed record DoctorOutput(
    bool Healthy,
    string Version,
    string Target,
    string DataDirectory,
    string Shell,
    IReadOnlyList<DoctorCheckOutput> Checks);

internal sealed record UpdateCheckOutput(
    string CurrentVersion,
    string Target,
    string Channel,
    bool UpdateAvailable,
    string? LatestVersion,
    string? AssetName,
    long? AssetSize);

internal sealed record ServiceStatusOutput(
    string Platform,
    string ServiceName,
    bool Supported,
    bool Installed,
    bool Running,
    string Detail);

internal sealed record PairedDeviceOutput(
    string DeviceId,
    string Name,
    string Kind,
    bool Connected,
    DateTimeOffset PairedAt,
    DateTimeOffset LastSeenAt);

internal sealed record SimpleOkOutput(bool Ok, string Message);

internal sealed record TeamSummaryOutput(
    string Id,
    string Name,
    string? Slug,
    string Role,
    string? Plan,
    int? MemberCount,
    DateTimeOffset? CreatedAt);

internal sealed record TeamMachineOutput(
    string Id,
    string Name,
    string? Region,
    string State,
    bool Online,
    string AccessLevel,
    string? DeviceId,
    string? PlanId,
    string? ImageVersion);

internal sealed record TeamUsageRollupOutput(
    string Day,
    string? AccountId,
    string? DisplayName,
    string? Model,
    long RequestCount,
    long InputTokens,
    long OutputTokens,
    long CachedTokens,
    long TotalTokens,
    double CostUsd);

internal sealed record TeamUsageRequestOutput(
    string? Id,
    string? AccountId,
    string? DisplayName,
    string? Model,
    string? AgentId,
    string? MachineId,
    long InputTokens,
    long OutputTokens,
    double CostUsd,
    string? Status,
    DateTimeOffset? CreatedAt);

internal sealed record TeamUsageOutput(
    string TeamId,
    string FromDay,
    string ToDay,
    long TotalRequests,
    long TotalInputTokens,
    long TotalOutputTokens,
    double TotalCostUsd,
    IReadOnlyList<TeamUsageRollupOutput> DailyRollups,
    IReadOnlyList<TeamUsageRequestOutput> RecentRequests);

internal sealed record TeamAuditEventOutput(
    string Id,
    string Action,
    string? ActorAccountId,
    string? ActorName,
    string? TargetType,
    string? TargetId,
    string? Summary,
    DateTimeOffset? CreatedAt);

internal sealed record ScheduleRunOutput(
    string Id,
    DateTimeOffset ScheduledAt,
    DateTimeOffset ExecutedAt,
    string Status,
    string? SessionItemId,
    string? Summary,
    string? Error);

internal sealed record ScheduleOutput(
    string Id,
    string ProjectId,
    string? ProjectName,
    string Title,
    string AgentId,
    string? Model,
    string? Effort,
    string Prompt,
    string Kind,
    DateTimeOffset? RunAt,
    string? TimeOfDay,
    int[]? DaysOfWeek,
    string? Cron,
    string TimeZoneId,
    string MisfirePolicy,
    bool Enabled,
    bool IsCompleted,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastRunAt,
    string? LastRunStatus,
    string? LastRunError,
    string? LastSessionItemId,
    int RunCount,
    string? CreatedBy,
    DateTimeOffset CreatedAt);

internal sealed record ImportDetectionOutput(
    string Source,
    string DisplayName,
    bool Detected,
    string? RootPath,
    string[] Profiles);

internal sealed record ImportScanOutput(
    string Source,
    string RootPath,
    string? ProfileId,
    int ProjectsTotal,
    int ProjectsOnDisk,
    int Groups,
    int Workspaces,
    int RunConfigurations,
    int Sessions,
    int Bots,
    bool HasSettings,
    string[] Warnings);

internal sealed record ImportExecutionOutput(
    string Source,
    int ProjectsAdded,
    int ProjectsMerged,
    int ProjectsSkipped,
    int GroupsAdded,
    int WorkspacesAdded,
    int WorkspacesSkipped,
    int RunConfigurationsAdded,
    int RunConfigurationsSkipped,
    int SessionsAdded,
    int SessionsSkipped,
    int BotsAdded,
    int BotsSkipped,
    int SettingsApplied,
    string[] Warnings);

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(VersionOutput))]
[JsonSerializable(typeof(WhoAmIOutput))]
[JsonSerializable(typeof(HostEntryOutput[]))]
[JsonSerializable(typeof(CloudMachineOutput[]))]
[JsonSerializable(typeof(ProjectOutput[]))]
[JsonSerializable(typeof(ScheduleOutput))]
[JsonSerializable(typeof(ScheduleOutput[]))]
[JsonSerializable(typeof(ScheduleRunOutput[]))]
[JsonSerializable(typeof(AgentOutput[]))]
[JsonSerializable(typeof(DoctorOutput))]
[JsonSerializable(typeof(UpdateCheckOutput))]
[JsonSerializable(typeof(ServiceStatusOutput))]
[JsonSerializable(typeof(PairedDeviceOutput[]))]
[JsonSerializable(typeof(SimpleOkOutput))]
[JsonSerializable(typeof(TeamSummaryOutput[]))]
[JsonSerializable(typeof(TeamMachineOutput[]))]
[JsonSerializable(typeof(TeamUsageOutput))]
[JsonSerializable(typeof(TeamAuditEventOutput[]))]
[JsonSerializable(typeof(DaemonStatusPayload))]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlResponse))]
[JsonSerializable(typeof(ControlPasswordResult))]
[JsonSerializable(typeof(ControlPairResult))]
[JsonSerializable(typeof(ControlDeviceEntry[]))]
[JsonSerializable(typeof(ImportDetectionOutput[]))]
[JsonSerializable(typeof(ImportScanOutput))]
[JsonSerializable(typeof(ImportExecutionOutput))]
internal sealed partial class CliJsonContext : JsonSerializerContext;

/// <summary>Compact single-line JSON context for the line-delimited local control channel.</summary>
[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlResponse))]
[JsonSerializable(typeof(DaemonStatusPayload))]
[JsonSerializable(typeof(ControlPasswordResult))]
[JsonSerializable(typeof(ControlPairResult))]
[JsonSerializable(typeof(ControlDeviceEntry[]))]
internal sealed partial class ControlJsonContext : JsonSerializerContext;
