namespace Octopus.Core.Import;

/// <summary>External agent development environments supported by the one-click importer.</summary>
public enum ExternalImportSourceKind
{
    Orca,
    T3Code,
}

/// <summary>Helpers for canonical string identifiers of <see cref="ExternalImportSourceKind"/>.</summary>
public static class ExternalImportSourceKinds
{
    public const string Orca = "orca";
    public const string T3Code = "t3code";

    public static string ToId(ExternalImportSourceKind kind) => kind switch
    {
        ExternalImportSourceKind.Orca => Orca,
        ExternalImportSourceKind.T3Code => T3Code,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported external import source."),
    };

    public static string DisplayName(ExternalImportSourceKind kind) => kind switch
    {
        ExternalImportSourceKind.Orca => "Orca",
        ExternalImportSourceKind.T3Code => "T3 Code",
        _ => kind.ToString(),
    };

    public static bool TryParse(string? value, out ExternalImportSourceKind kind)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "orca":
                kind = ExternalImportSourceKind.Orca;
                return true;
            case "t3":
            case "t3code":
            case "t3-code":
            case "t3_code":
                kind = ExternalImportSourceKind.T3Code;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}

/// <summary>One profile inside an external tool installation (e.g. Orca's <c>local-default</c> profile).</summary>
public sealed record ExternalImportProfileInfo(
    string Id,
    string Name,
    bool IsActive,
    string DataPath);

/// <summary>Lightweight availability probe for an external tool on this computer.</summary>
public sealed record ExternalImportDetection(
    ExternalImportSourceKind Kind,
    string DisplayName,
    bool IsDetected,
    string? ResolvedRootPath,
    IReadOnlyList<ExternalImportProfileInfo> Profiles);

/// <summary>A project group discovered in the external tool.</summary>
public sealed record ExternalImportGroupCandidate(
    string SourceId,
    string Name,
    string? Color,
    bool AlreadyInOctopus = false);

/// <summary>A git worktree workspace discovered for a project.</summary>
public sealed record ExternalImportWorkspaceCandidate(
    string SourceId,
    string ProjectSourceId,
    string Name,
    string Branch,
    string Path,
    bool ExistsOnDisk,
    bool AlreadyInOctopus = false,
    DateTimeOffset? LastActivityAt = null);

/// <summary>A project-level run/setup script discovered in the external tool.</summary>
public sealed record ExternalImportRunConfigCandidate(
    string Name,
    string Command,
    string? WorkingDirectory = null,
    bool AlreadyInOctopus = false);

/// <summary>A recent agent session with a native provider session id that can be resumed in Octopus.</summary>
public sealed record ExternalImportSessionCandidate(
    string SourceId,
    string ProjectSourceId,
    string? WorkspacePath,
    string AgentId,
    string NativeSessionId,
    string Title,
    string? Model,
    string? Effort,
    DateTimeOffset UpdatedAt,
    bool AlreadyInOctopus = false);

/// <summary>A local project (git repository or folder workspace) discovered in the external tool.</summary>
public sealed record ExternalImportProjectCandidate(
    string SourceId,
    string Name,
    string Path,
    string? Color,
    string? GroupSourceId,
    string? GroupName,
    bool IsFolderWorkspace,
    bool ExistsOnDisk,
    IReadOnlyList<ExternalImportWorkspaceCandidate> Workspaces,
    IReadOnlyList<ExternalImportRunConfigCandidate> RunConfigurations,
    IReadOnlyList<ExternalImportSessionCandidate> Sessions,
    bool AlreadyInOctopus = false);

/// <summary>A bot definition and its local home folder discovered in Orca.</summary>
public sealed record ExternalImportBotCandidate(
    string SourceId,
    string Name,
    string Slug,
    string AgentId,
    string? Model,
    string Color,
    bool IsPaused,
    bool NotifyNeedsPermission,
    bool NotifyTaskCompleted,
    bool NotifyUnableToComplete,
    string? SourceHomeDirectory,
    bool HasSoul,
    bool HasMemory,
    int MemoryFileCount,
    bool AlreadyInOctopus = false);

/// <summary>Optional user preferences discovered in the external tool (opt-in on import).</summary>
public sealed record ExternalImportSettingsCandidate(
    string? Theme = null,
    string? Language = null,
    string? TerminalFontFamily = null,
    double? TerminalFontSize = null,
    double? TerminalLineHeight = null,
    string? TerminalShell = null,
    string? DefaultAgentId = null,
    bool? CleanupDeleteMerged = null,
    bool? CleanupDeleteUnchanged = null,
    bool? CleanupDeleteInactive = null,
    int? CleanupInactiveDays = null,
    IReadOnlyDictionary<string, string>? AgentBinaryOverrides = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? AgentExtraArgs = null)
{
    public bool HasAnyValue =>
        !string.IsNullOrWhiteSpace(Theme)
        || !string.IsNullOrWhiteSpace(Language)
        || !string.IsNullOrWhiteSpace(TerminalFontFamily)
        || TerminalFontSize is not null
        || TerminalLineHeight is not null
        || !string.IsNullOrWhiteSpace(TerminalShell)
        || !string.IsNullOrWhiteSpace(DefaultAgentId)
        || CleanupDeleteMerged is not null
        || CleanupDeleteUnchanged is not null
        || CleanupDeleteInactive is not null
        || CleanupInactiveDays is not null
        || (AgentBinaryOverrides is { Count: > 0 })
        || (AgentExtraArgs is { Count: > 0 });
}

/// <summary>Complete read-only scan snapshot of an external tool, annotated with Octopus de-duplication status.</summary>
public sealed record ExternalImportScanResult(
    ExternalImportSourceKind Kind,
    string RootPath,
    string? ProfileId,
    IReadOnlyList<ExternalImportProfileInfo> Profiles,
    IReadOnlyList<ExternalImportGroupCandidate> Groups,
    IReadOnlyList<ExternalImportProjectCandidate> Projects,
    IReadOnlyList<ExternalImportBotCandidate> Bots,
    ExternalImportSettingsCandidate? Settings,
    IReadOnlyList<string> Warnings,
    int SessionMaxAgeDays = ExternalImportDefaults.SessionMaxAgeDays)
{
    public int ExistingOnDiskProjectCount => Projects.Count(p => p.ExistsOnDisk);
    public int TotalWorkspaceCount => Projects.Sum(p => p.Workspaces.Count(w => w.ExistsOnDisk));
    public int TotalRunConfigurationCount => Projects.Sum(p => p.RunConfigurations.Count);
    public int TotalSessionCount => Projects.Sum(p => p.Sessions.Count);
    public bool HasAnythingToImport =>
        Projects.Any(p => p.ExistsOnDisk)
        || Bots.Count > 0
        || (Settings?.HasAnyValue ?? false);
}

/// <summary>Shared default parameters for external tool imports.</summary>
public static class ExternalImportDefaults
{
    /// <summary>Only active sessions updated within the past 14 days are imported by default.</summary>
    public const int SessionMaxAgeDays = 14;
}

/// <summary>User-chosen subset of a scan to apply into Octopus.</summary>
public sealed record ExternalImportSelection
{
    /// <summary>
    /// Source project ids selected by the user; null selects every project that exists on disk.
    /// </summary>
    public IReadOnlySet<string>? SelectedProjectSourceIds { get; init; }

    /// <summary>
    /// Source bot ids selected by the user; null selects every discovered bot when <see cref="IncludeBots"/> is true.
    /// </summary>
    public IReadOnlySet<string>? SelectedBotSourceIds { get; init; }

    public bool IncludeGroups { get; init; } = true;
    public bool IncludeWorkspaces { get; init; } = true;
    public bool IncludeRunConfigurations { get; init; } = true;
    public bool IncludeSessions { get; init; } = true;
    public bool IncludeBots { get; init; } = true;

    /// <summary>Preferences are opt-in (off by default) so importing projects never alters tuned Octopus settings unexpectedly.</summary>
    public bool IncludeSettings { get; init; }

    public static ExternalImportSelection Default { get; } = new();
}

/// <summary>Summary of what was written (and skipped) by an external import run.</summary>
public sealed record ExternalImportResult(
    ExternalImportSourceKind Kind,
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
    IReadOnlyList<string> Warnings)
{
    public int TotalAdded =>
        ProjectsAdded + GroupsAdded + WorkspacesAdded + RunConfigurationsAdded + SessionsAdded + BotsAdded + SettingsApplied;
}
