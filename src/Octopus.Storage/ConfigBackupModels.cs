using Octopus.Core.Agents;

namespace Octopus.Storage;

/// <summary>How a configuration backup is applied to existing live stores.</summary>
public enum BackupRestoreMode
{
    /// <summary>Preserves existing local items and adds missing entries from the backup.</summary>
    Merge,
    /// <summary>Replaces each configuration store with the sanitized contents of the backup.</summary>
    Overwrite,
}

/// <summary>Selects which configuration sections are included in a backup export or applied during restore.</summary>
public sealed record BackupSectionFilter(
    bool Settings = true,
    bool Providers = true,
    bool AgentDefinitions = true,
    bool Plugins = true,
    bool Projects = true,
    bool Accounts = true,
    bool Sandboxes = true,
    bool Bots = true,
    bool BotGroups = true)
{
    public static BackupSectionFilter All { get; } = new();

    /// <summary>Default portable sections recommended when pushing desktop config to a remote or cloud host.</summary>
    public static BackupSectionFilter PortableDefaults { get; } = new(
        Settings: true,
        Providers: true,
        AgentDefinitions: true,
        Plugins: true,
        Projects: false,
        Accounts: false,
        Sandboxes: false,
        Bots: false,
        BotGroups: false);

    public bool AnySelected =>
        Settings || Providers || AgentDefinitions || Plugins || Projects || Accounts || Sandboxes || Bots || BotGroups;
}

/// <summary>Options controlling how a configuration backup archive is applied during restore.</summary>
public sealed record BackupRestoreOptions(
    BackupRestoreMode Mode,
    BackupSectionFilter? Sections = null,
    bool PreserveHostIdentity = false);

/// <summary>Per-section item counts recorded in a backup manifest and inspection preview.</summary>
public sealed class BackupSectionCounts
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

/// <summary>Non-secret notice recorded during export when credentials were stripped from a configuration item.</summary>
public sealed record BackupRedactedNotice(
    string Category,
    string Id,
    string Name,
    string Reason);

/// <summary>Manifest embedded at <c>manifest.json</c> inside a configuration backup archive.</summary>
public sealed class BackupManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public string AppName { get; set; } = "Octopus";
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string? SourceDeviceName { get; set; }
    public bool IncludesSecrets { get; set; }
    public BackupSectionCounts Counts { get; set; } = new();
    /// <summary>Lowercase hex SHA-256 checksum for every payload entry path in the archive.</summary>
    public Dictionary<string, string> Entries { get; set; } = new(StringComparer.Ordinal);
    public List<BackupRedactedNotice> RedactedItems { get; set; } = [];
}

/// <summary>Custom user agent definitions persisted under <c>&lt;DataDirectory&gt;/agents/*.json</c>.</summary>
public sealed class BackupAgentsDocument
{
    public int Version { get; set; } = 1;
    public List<AgentDefinition> Agents { get; set; } = [];
}

/// <summary>Machine-local filesystem path found in a backup that may need re-association on a different computer.</summary>
public sealed record BackupLocalPathReference(
    string Section,
    string ItemName,
    string Path,
    string Kind);

/// <summary>Remote or SSH device identifier referenced in a backup that may require re-association.</summary>
public sealed record BackupDeviceReference(
    string DeviceKey,
    string Kind,
    string UsedBy);

/// <summary>Account, provider, host, connector, sandbox, or MCP server requiring re-authorization after restore.</summary>
public sealed record BackupReauthItem(
    string Category,
    string Id,
    string DisplayName,
    string Reason);

/// <summary>Result of exporting a configuration backup archive.</summary>
public sealed record BackupExportResult(
    bool Success,
    string FilePath,
    BackupManifest? Manifest = null,
    string? Error = null);

/// <summary>Preview and integrity report returned by <see cref="IConfigBackupService.InspectBackupAsync"/>.</summary>
public sealed record BackupInspectionResult(
    bool IsValid,
    bool ChecksumValid,
    string? ValidationError,
    int SchemaVersion,
    DateTimeOffset? CreatedAtUtc,
    string? SourceDeviceName,
    BackupSectionCounts Counts,
    IReadOnlyList<BackupLocalPathReference> MachineLocalPaths,
    IReadOnlyList<BackupDeviceReference> DeviceIds,
    IReadOnlyList<BackupReauthItem> ReauthorizationItems);

/// <summary>Result of restoring a configuration backup archive.</summary>
public sealed record BackupRestoreResult(
    bool Success,
    BackupRestoreMode Mode,
    string? Error,
    BackupSectionCounts RestoredCounts,
    IReadOnlyList<BackupLocalPathReference> MachineLocalPaths,
    IReadOnlyList<BackupDeviceReference> DeviceIds,
    IReadOnlyList<BackupReauthItem> ReauthorizationItems);
