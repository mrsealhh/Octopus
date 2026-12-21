using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Common;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Settings;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>
/// Exports and restores non-secret Octopus configuration archives verified with per-entry SHA-256 checksums.
/// Never reads <c>ISecretStore</c>, never exports API keys, tokens, private keys, or session histories/caches,
/// and never executes agent or project commands during restore.
/// </summary>
public interface IConfigBackupService
{
    event EventHandler? Restored;

    Task<BackupExportResult> ExportBackupAsync(string destinationPath, CancellationToken cancellationToken = default) =>
        ExportBackupAsync(destinationPath, BackupSectionFilter.All, cancellationToken);

    Task<BackupExportResult> ExportBackupAsync(string destinationPath, BackupSectionFilter? sections, CancellationToken cancellationToken = default);

    Task<BackupInspectionResult> InspectBackupAsync(string archivePath, CancellationToken cancellationToken = default);

    Task<BackupRestoreResult> RestoreBackupAsync(string archivePath, BackupRestoreMode mode, CancellationToken cancellationToken = default) =>
        RestoreBackupAsync(archivePath, new BackupRestoreOptions(mode), cancellationToken);

    Task<BackupRestoreResult> RestoreBackupAsync(string archivePath, BackupRestoreOptions options, CancellationToken cancellationToken = default);
}

public sealed class ConfigBackupService : IConfigBackupService
{
    private const string ManifestEntryName = "manifest.json";
    private const string ManifestChecksumEntryName = "manifest.sha256";
    private const string SettingsEntryName = "payload/settings.json";
    private const string ProjectsEntryName = "payload/projects.json";
    private const string ProvidersEntryName = "payload/providers.json";
    private const string AccountsEntryName = "payload/accounts.json";
    private const string BotsEntryName = "payload/bots.json";
    private const string BotGroupsEntryName = "payload/bot-groups.json";
    private const string PluginsEntryName = "payload/plugins.json";
    private const string SandboxesEntryName = "payload/sandboxes.json";
    private const string AgentsEntryName = "payload/agents.json";
    private const long MaxEntryBytes = 64 * 1024 * 1024;

    private static readonly HashSet<string> KnownPayloadEntries = new(StringComparer.Ordinal)
    {
        SettingsEntryName,
        ProjectsEntryName,
        ProvidersEntryName,
        AccountsEntryName,
        BotsEntryName,
        BotGroupsEntryName,
        PluginsEntryName,
        SandboxesEntryName,
        AgentsEntryName,
    };

    private readonly IAppPaths _paths;
    private readonly IProjectStore _projects;
    private readonly ISettingsStore _settings;
    private readonly IProviderStore _providers;
    private readonly IAccountStore? _accounts;
    private readonly IBotStore? _bots;
    private readonly IBotGroupStore? _botGroups;
    private readonly ISandboxStore? _sandboxes;
    private readonly IPluginStateStore? _pluginState;

    public ConfigBackupService(
        IAppPaths paths,
        IProjectStore projects,
        ISettingsStore settings,
        IProviderStore providers,
        IAccountStore? accounts = null,
        IBotStore? bots = null,
        IBotGroupStore? botGroups = null,
        ISandboxStore? sandboxes = null,
        IPluginStateStore? pluginState = null)
    {
        _paths = paths;
        _projects = projects;
        _settings = settings;
        _providers = providers;
        _accounts = accounts;
        _bots = bots;
        _botGroups = botGroups;
        _sandboxes = sandboxes;
        _pluginState = pluginState;
    }

    public event EventHandler? Restored;

    public Task<BackupExportResult> ExportBackupAsync(string destinationPath, CancellationToken cancellationToken = default) =>
        ExportBackupAsync(destinationPath, BackupSectionFilter.All, cancellationToken);

    public async Task<BackupExportResult> ExportBackupAsync(
        string destinationPath,
        BackupSectionFilter? sections,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
        {
            return new BackupExportResult(false, destinationPath ?? "", Error: "Destination path is required.");
        }

        var filter = sections ?? BackupSectionFilter.All;
        if (!filter.AnySelected)
        {
            return new BackupExportResult(false, destinationPath, Error: "At least one configuration section must be selected.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var projects = filter.Projects ? await _projects.LoadAsync(cancellationToken).ConfigureAwait(false) : new ProjectsDocument();
            var settings = filter.Settings ? _settings.Current : new AppSettingsModel();
            var providers = filter.Providers ? _providers.Current : new ProvidersDocument();
            var accounts = filter.Accounts && _accounts is not null ? _accounts.Current : new AccountsDocument();
            var bots = filter.Bots && _bots is not null ? _bots.Current : new BotsDocument();
            var botGroups = filter.BotGroups && _botGroups is not null ? _botGroups.Current : new BotGroupsDocument();
            var sandboxes = filter.Sandboxes && _sandboxes is not null ? _sandboxes.Current : new SandboxesDocument();
            var plugins = filter.Plugins ? ReadCurrentPlugins() : new PluginsDocument();
            var customAgents = filter.AgentDefinitions ? ReadCustomAgentDefinitions() : new BackupAgentsDocument();

            var redacted = new List<BackupRedactedNotice>();
            var payload = SanitizePayload(
                settings,
                projects,
                providers,
                accounts,
                bots,
                botGroups,
                plugins,
                sandboxes,
                customAgents,
                redacted);

            var payloadBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                [SettingsEntryName] = Serialize(payload.Settings, OctopusJsonContext.FileTypeInfo<AppSettingsModel>()),
                [ProjectsEntryName] = Serialize(payload.Projects, OctopusJsonContext.FileTypeInfo<ProjectsDocument>()),
                [ProvidersEntryName] = Serialize(payload.Providers, OctopusJsonContext.FileTypeInfo<ProvidersDocument>()),
                [AccountsEntryName] = Serialize(payload.Accounts, OctopusJsonContext.FileTypeInfo<AccountsDocument>()),
                [BotsEntryName] = Serialize(payload.Bots, OctopusJsonContext.FileTypeInfo<BotsDocument>()),
                [BotGroupsEntryName] = Serialize(payload.BotGroups, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>()),
                [PluginsEntryName] = Serialize(payload.Plugins, OctopusJsonContext.FileTypeInfo<PluginsDocument>()),
                [SandboxesEntryName] = Serialize(payload.Sandboxes, OctopusJsonContext.FileTypeInfo<SandboxesDocument>()),
                [AgentsEntryName] = Serialize(payload.Agents, OctopusJsonContext.FileTypeInfo<BackupAgentsDocument>()),
            };

            var manifest = new BackupManifest
            {
                SchemaVersion = BackupManifest.CurrentSchemaVersion,
                AppName = "Octopus",
                CreatedAtUtc = DateTimeOffset.UtcNow,
                SourceDeviceName = ResolveSourceDeviceName(_settings.Current),
                IncludesSecrets = false,
                Counts = ComputeCounts(payload),
                RedactedItems = redacted,
            };

            foreach (var (entryName, bytes) in payloadBytes)
            {
                manifest.Entries[entryName] = ComputeSha256Hex(bytes);
            }

            var manifestBytes = Serialize(manifest, OctopusJsonContext.FileTypeInfo<BackupManifest>());
            var manifestHashBytes = System.Text.Encoding.UTF8.GetBytes(ComputeSha256Hex(manifestBytes) + "\n");

            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteZipEntry(zip, ManifestEntryName, manifestBytes);
                WriteZipEntry(zip, ManifestChecksumEntryName, manifestHashBytes);
                foreach (var (entryName, bytes) in payloadBytes)
                {
                    WriteZipEntry(zip, entryName, bytes);
                }
            }

            AtomicFile.WriteAllBytes(destinationPath, memory.ToArray(), privateMode: true);
            return new BackupExportResult(true, destinationPath, manifest);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            return new BackupExportResult(false, destinationPath, Error: ex.Message);
        }
    }

    public Task<BackupInspectionResult> InspectBackupAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var verified = VerifyAndLoadArchive(archivePath, cancellationToken);
        if (!verified.IsValid)
        {
            return Task.FromResult(new BackupInspectionResult(
                IsValid: false,
                ChecksumValid: verified.ChecksumValid,
                ValidationError: verified.Error,
                SchemaVersion: verified.SchemaVersion,
                CreatedAtUtc: verified.CreatedAtUtc,
                SourceDeviceName: verified.SourceDeviceName,
                Counts: new BackupSectionCounts(),
                MachineLocalPaths: [],
                DeviceIds: [],
                ReauthorizationItems: []));
        }

        var findings = AnalyzePayload(verified.Payload!, verified.Manifest!.RedactedItems);
        return Task.FromResult(new BackupInspectionResult(
            IsValid: true,
            ChecksumValid: true,
            ValidationError: null,
            SchemaVersion: verified.Manifest.SchemaVersion,
            CreatedAtUtc: verified.Manifest.CreatedAtUtc,
            SourceDeviceName: verified.Manifest.SourceDeviceName,
            Counts: ComputeCounts(verified.Payload!),
            MachineLocalPaths: findings.LocalPaths,
            DeviceIds: findings.DeviceIds,
            ReauthorizationItems: findings.ReauthItems));
    }

    public Task<BackupRestoreResult> RestoreBackupAsync(
        string archivePath,
        BackupRestoreMode mode,
        CancellationToken cancellationToken = default) =>
        RestoreBackupAsync(archivePath, new BackupRestoreOptions(mode), cancellationToken);

    public async Task<BackupRestoreResult> RestoreBackupAsync(
        string archivePath,
        BackupRestoreOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var mode = options.Mode;
        var filter = options.Sections ?? BackupSectionFilter.All;

        cancellationToken.ThrowIfCancellationRequested();
        if (!filter.AnySelected)
        {
            return new BackupRestoreResult(
                Success: false,
                Mode: mode,
                Error: "At least one configuration section must be selected.",
                RestoredCounts: new BackupSectionCounts(),
                MachineLocalPaths: [],
                DeviceIds: [],
                ReauthorizationItems: []);
        }

        var verified = VerifyAndLoadArchive(archivePath, cancellationToken);
        if (!verified.IsValid)
        {
            return new BackupRestoreResult(
                Success: false,
                Mode: mode,
                Error: verified.Error ?? "Backup verification failed.",
                RestoredCounts: new BackupSectionCounts(),
                MachineLocalPaths: [],
                DeviceIds: [],
                ReauthorizationItems: []);
        }

        // Defense in depth: re-sanitize incoming payload before writing to live stores.
        // Only pull sections allowed by the caller's section filter so excluded sections never affect counts/notices or stores.
        var redacted = new List<BackupRedactedNotice>(verified.Manifest!.RedactedItems);
        var incoming = SanitizePayload(
            filter.Settings ? verified.Payload!.Settings : new AppSettingsModel(),
            filter.Projects ? verified.Payload!.Projects : new ProjectsDocument(),
            filter.Providers ? verified.Payload!.Providers : new ProvidersDocument(),
            filter.Accounts ? verified.Payload!.Accounts : new AccountsDocument(),
            filter.Bots ? verified.Payload!.Bots : new BotsDocument(),
            filter.BotGroups ? verified.Payload!.BotGroups : new BotGroupsDocument(),
            filter.Plugins ? verified.Payload!.Plugins : new PluginsDocument(),
            filter.Sandboxes ? verified.Payload!.Sandboxes : new SandboxesDocument(),
            filter.AgentDefinitions ? verified.Payload!.Agents : new BackupAgentsDocument(),
            redacted);

        var pluginStore = filter.Plugins ? GetOrCreatePluginStore() : null;
        var existingProjects = filter.Projects
            ? await _projects.LoadAsync(cancellationToken).ConfigureAwait(false)
            : new ProjectsDocument();
        var snapshot = CaptureSnapshot(existingProjects, pluginStore, filter);

        try
        {
            if (filter.Settings)
            {
                var nextSettings = mode == BackupRestoreMode.Overwrite
                    ? SettingsNormalizer.Normalize(incoming.Settings)
                    : MergeSettings(_settings.Current, incoming.Settings);
                if (options.PreserveHostIdentity)
                {
                    ApplyHostIdentityPreservation(_settings.Current, nextSettings);
                }

                _settings.Update(target => CopySettings(nextSettings, target));
                _settings.Flush();
                ThrowIfStoreFailed(_settings, "settings");
            }

            if (filter.Projects)
            {
                var nextProjects = mode == BackupRestoreMode.Overwrite
                    ? ProjectsDocumentNormalizer.Normalize(incoming.Projects)
                    : MergeProjects(existingProjects, incoming.Projects);
                await _projects.SaveAsync(nextProjects, cancellationToken).ConfigureAwait(false);
            }

            if (filter.Providers)
            {
                var nextProviders = mode == BackupRestoreMode.Overwrite
                    ? JsonProviderStore.Normalize(incoming.Providers)
                    : MergeProviders(_providers.Current, incoming.Providers);
                _providers.Update(target =>
                {
                    target.Version = nextProviders.Version;
                    target.Providers = nextProviders.Providers;
                    target.PinnedPresets = nextProviders.PinnedPresets;
                });
                ThrowIfStoreFailed(_providers, "providers");
            }

            if (filter.Accounts && _accounts is not null)
            {
                var nextAccounts = mode == BackupRestoreMode.Overwrite
                    ? JsonAccountStore.Normalize(incoming.Accounts)
                    : MergeAccounts(_accounts.Current, incoming.Accounts);
                _accounts.Update(target =>
                {
                    target.Version = nextAccounts.Version;
                    target.Accounts = nextAccounts.Accounts;
                    target.ActiveGlobalAccounts = nextAccounts.ActiveGlobalAccounts;
                });
                ThrowIfStoreFailed(_accounts, "accounts");
            }

            if (filter.Bots && _bots is not null)
            {
                var nextBots = mode == BackupRestoreMode.Overwrite
                    ? JsonBotStore.Normalize(incoming.Bots)
                    : MergeBots(_bots.Current, incoming.Bots);
                _bots.Update(target =>
                {
                    target.Version = nextBots.Version;
                    target.IsBotMode = nextBots.IsBotMode;
                    target.ActiveBotId = nextBots.ActiveBotId;
                    target.ActiveChatId = nextBots.ActiveChatId;
                    target.ActiveGroupId = nextBots.ActiveGroupId;
                    target.ActiveGroupThreadId = nextBots.ActiveGroupThreadId;
                    target.Bots = nextBots.Bots;
                });
                _bots.Flush();
                ThrowIfStoreFailed(_bots, "bots");
            }

            if (filter.BotGroups && _botGroups is not null)
            {
                var nextBotGroups = mode == BackupRestoreMode.Overwrite
                    ? JsonBotGroupStore.Normalize(incoming.BotGroups)
                    : MergeBotGroups(_botGroups.Current, incoming.BotGroups);
                _botGroups.Update(target =>
                {
                    target.Version = nextBotGroups.Version;
                    target.Groups = nextBotGroups.Groups;
                });
                _botGroups.Flush();
                ThrowIfStoreFailed(_botGroups, "bot-groups");
            }

            if (filter.Plugins && pluginStore is not null)
            {
                var nextPlugins = mode == BackupRestoreMode.Overwrite
                    ? JsonPluginStateStore.Normalize(incoming.Plugins)
                    : MergePlugins(pluginStore.Current, incoming.Plugins);
                pluginStore.Update(target =>
                {
                    target.Version = nextPlugins.Version;
                    target.Plugins = nextPlugins.Plugins;
                    target.Themes = nextPlugins.Themes;
                });
                ThrowIfStoreFailed(pluginStore, "plugins");
            }

            if (filter.Sandboxes && _sandboxes is not null)
            {
                var nextSandboxes = mode == BackupRestoreMode.Overwrite
                    ? JsonSandboxStore.Normalize(incoming.Sandboxes)
                    : MergeSandboxes(_sandboxes.Current, incoming.Sandboxes);
                _sandboxes.Update(target =>
                {
                    target.Version = nextSandboxes.Version;
                    target.DefaultProfileId = nextSandboxes.DefaultProfileId;
                    target.Profiles = nextSandboxes.Profiles;
                });
                ThrowIfStoreFailed(_sandboxes, "sandboxes");
            }

            if (filter.AgentDefinitions)
            {
                WriteCustomAgentDefinitions(incoming.Agents.Agents, mode);
            }

            var findings = AnalyzePayload(incoming, redacted);
            Restored?.Invoke(this, EventArgs.Empty);

            return new BackupRestoreResult(
                Success: true,
                Mode: mode,
                Error: null,
                RestoredCounts: ComputeCounts(incoming),
                MachineLocalPaths: findings.LocalPaths,
                DeviceIds: findings.DeviceIds,
                ReauthorizationItems: findings.ReauthItems);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TryRollbackAsync(snapshot, pluginStore, filter).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            await TryRollbackAsync(snapshot, pluginStore, filter).ConfigureAwait(false);
            return new BackupRestoreResult(
                Success: false,
                Mode: mode,
                Error: $"Restore failed and previous state was preserved: {ex.Message}",
                RestoredCounts: new BackupSectionCounts(),
                MachineLocalPaths: [],
                DeviceIds: [],
                ReauthorizationItems: []);
        }
    }

    private static void ApplyHostIdentityPreservation(AppSettingsModel currentRaw, AppSettingsModel next)
    {
        var preserved = Clone(currentRaw, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
        // Never overwrite host remote identity / connectivity settings, workspace root, or machine-local terminal shell.
        next.Remote = preserved.Remote;
        next.Workspaces.RootDirectory = preserved.Workspaces.RootDirectory;
        next.Terminal.Shell = preserved.Terminal.Shell;
    }

    private sealed record BackupPayload(
        AppSettingsModel Settings,
        ProjectsDocument Projects,
        ProvidersDocument Providers,
        AccountsDocument Accounts,
        BotsDocument Bots,
        BotGroupsDocument BotGroups,
        PluginsDocument Plugins,
        SandboxesDocument Sandboxes,
        BackupAgentsDocument Agents);

    private sealed record ArchiveVerificationResult(
        bool IsValid,
        bool ChecksumValid,
        string? Error,
        int SchemaVersion,
        DateTimeOffset? CreatedAtUtc,
        string? SourceDeviceName,
        BackupManifest? Manifest,
        BackupPayload? Payload);

    private sealed record BackupSnapshot(
        AppSettingsModel Settings,
        ProjectsDocument Projects,
        ProvidersDocument Providers,
        AccountsDocument Accounts,
        BotsDocument Bots,
        BotGroupsDocument BotGroups,
        PluginsDocument Plugins,
        SandboxesDocument Sandboxes,
        Dictionary<string, string> AgentFiles);

    private ArchiveVerificationResult VerifyAndLoadArchive(string archivePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            return new ArchiveVerificationResult(false, false, "Backup archive file does not exist.", 0, null, null, null, null);
        }

        try
        {
            using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

            Dictionary<string, ZipArchiveEntry> entriesByName = [with(StringComparer.Ordinal)];
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith('/')) continue;
                if (!IsSafeArchiveEntryPath(entry.FullName) || !entriesByName.TryAdd(entry.FullName, entry))
                {
                    return new ArchiveVerificationResult(false, false, $"Invalid or duplicate archive entry '{entry.FullName}'.", 0, null, null, null, null);
                }
            }

            if (!entriesByName.TryGetValue(ManifestEntryName, out var manifestEntry))
            {
                return new ArchiveVerificationResult(false, false, "Backup archive is missing manifest.json.", 0, null, null, null, null);
            }
            if (!entriesByName.TryGetValue(ManifestChecksumEntryName, out var manifestHashEntry))
            {
                return new ArchiveVerificationResult(false, false, "Backup archive is missing manifest.sha256.", 0, null, null, null, null);
            }

            var manifestBytes = ReadEntryBytes(manifestEntry);
            var expectedManifestHex = System.Text.Encoding.UTF8.GetString(ReadEntryBytes(manifestHashEntry)).Trim();
            var actualManifestHex = ComputeSha256Hex(manifestBytes);
            if (!FixedTimeEqualsHex(actualManifestHex, expectedManifestHex))
            {
                return new ArchiveVerificationResult(false, false, "Manifest checksum verification failed (manifest.json may be corrupted or tampered).", 0, null, null, null, null);
            }

            var manifest = JsonSerializer.Deserialize(manifestBytes, OctopusJsonContext.FileTypeInfo<BackupManifest>());
            if (manifest is null)
            {
                return new ArchiveVerificationResult(false, false, "Backup manifest could not be parsed.", 0, null, null, null, null);
            }

            if (manifest.SchemaVersion != BackupManifest.CurrentSchemaVersion)
            {
                return new ArchiveVerificationResult(false, false, $"Unsupported backup schema version {manifest.SchemaVersion}.", manifest.SchemaVersion, manifest.CreatedAtUtc, manifest.SourceDeviceName, null, null);
            }

            if (manifest.IncludesSecrets)
            {
                return new ArchiveVerificationResult(false, false, "Backup archive declares secrets; refusing untrusted secret-bearing archive.", manifest.SchemaVersion, manifest.CreatedAtUtc, manifest.SourceDeviceName, null, null);
            }

            if (manifest.Entries is null || manifest.Entries.Count == 0)
            {
                return new ArchiveVerificationResult(false, false, "Backup manifest contains no payload checksum entries.", manifest.SchemaVersion, manifest.CreatedAtUtc, manifest.SourceDeviceName, null, null);
            }

            var archivePayloadNames = entriesByName.Keys
                .Where(k => k.StartsWith("payload/", StringComparison.Ordinal))
                .ToHashSet(StringComparer.Ordinal);
            var manifestPayloadNames = manifest.Entries.Keys.ToHashSet(StringComparer.Ordinal);
            if (!archivePayloadNames.SetEquals(manifestPayloadNames))
            {
                return new ArchiveVerificationResult(false, false, "Backup archive payload entries do not match manifest checksum table.", manifest.SchemaVersion, manifest.CreatedAtUtc, manifest.SourceDeviceName, null, null);
            }

            Dictionary<string, byte[]> rawPayloads = [with(StringComparer.Ordinal)];
            foreach (var (entryName, expectedHex) in manifest.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!KnownPayloadEntries.Contains(entryName))
                {
                    return new ArchiveVerificationResult(false, false, $"Unknown payload entry '{entryName}' in manifest.", manifest.SchemaVersion, manifest.CreatedAtUtc, manifest.SourceDeviceName, null, null);
                }

                if (!entriesByName.TryGetValue(entryName, out var entry))
                {
                    return new ArchiveVerificationResult(false, false, $"Missing payload entry '{entryName}'.", manifest.SchemaVersion, manifest.CreatedAtUtc, manifest.SourceDeviceName, null, null);
                }

                var entryBytes = ReadEntryBytes(entry);
                var actualHex = ComputeSha256Hex(entryBytes);
                if (!FixedTimeEqualsHex(actualHex, expectedHex))
                {
                    return new ArchiveVerificationResult(false, false, $"Checksum mismatch for '{entryName}'. Backup may be corrupt or tampered.", manifest.SchemaVersion, manifest.CreatedAtUtc, manifest.SourceDeviceName, null, null);
                }
                rawPayloads[entryName] = entryBytes;
            }

            var settings = DeserializeRequired(rawPayloads, SettingsEntryName, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
            var projects = DeserializeRequired(rawPayloads, ProjectsEntryName, OctopusJsonContext.FileTypeInfo<ProjectsDocument>());
            var providers = DeserializeRequired(rawPayloads, ProvidersEntryName, OctopusJsonContext.FileTypeInfo<ProvidersDocument>());
            var accounts = DeserializeRequired(rawPayloads, AccountsEntryName, OctopusJsonContext.FileTypeInfo<AccountsDocument>());
            var bots = DeserializeRequired(rawPayloads, BotsEntryName, OctopusJsonContext.FileTypeInfo<BotsDocument>());
            var botGroups = DeserializeRequired(rawPayloads, BotGroupsEntryName, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>());
            var plugins = DeserializeRequired(rawPayloads, PluginsEntryName, OctopusJsonContext.FileTypeInfo<PluginsDocument>());
            var sandboxes = DeserializeRequired(rawPayloads, SandboxesEntryName, OctopusJsonContext.FileTypeInfo<SandboxesDocument>());
            var agents = DeserializeRequired(rawPayloads, AgentsEntryName, OctopusJsonContext.FileTypeInfo<BackupAgentsDocument>());

            var payload = new BackupPayload(settings, projects, providers, accounts, bots, botGroups, plugins, sandboxes, agents);
            return new ArchiveVerificationResult(
                true,
                true,
                null,
                manifest.SchemaVersion,
                manifest.CreatedAtUtc,
                manifest.SourceDeviceName,
                manifest,
                payload);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return new ArchiveVerificationResult(false, false, $"Backup archive is invalid or corrupted: {ex.Message}", 0, null, null, null, null);
        }
    }

    private static T DeserializeRequired<T>(
        Dictionary<string, byte[]> rawPayloads,
        string entryName,
        JsonTypeInfo<T> typeInfo)
    {
        if (!rawPayloads.TryGetValue(entryName, out var bytes))
        {
            throw new InvalidDataException($"Missing required backup section '{entryName}'.");
        }
        return JsonSerializer.Deserialize(bytes, typeInfo)
            ?? throw new JsonException($"Null JSON document in '{entryName}'.");
    }

    private static BackupPayload SanitizePayload(
        AppSettingsModel settings,
        ProjectsDocument projects,
        ProvidersDocument providers,
        AccountsDocument accounts,
        BotsDocument bots,
        BotGroupsDocument botGroups,
        PluginsDocument plugins,
        SandboxesDocument sandboxes,
        BackupAgentsDocument agents,
        List<BackupRedactedNotice> redacted)
    {
        var clonedSettings = SettingsNormalizer.Normalize(Clone(settings, OctopusJsonContext.FileTypeInfo<AppSettingsModel>()));
        SanitizeSettings(clonedSettings, redacted);

        var clonedProjects = ProjectsDocumentNormalizer.Normalize(Clone(projects, OctopusJsonContext.FileTypeInfo<ProjectsDocument>()));
        SanitizeProjects(clonedProjects, redacted);

        var clonedProviders = JsonProviderStore.Normalize(Clone(providers, OctopusJsonContext.FileTypeInfo<ProvidersDocument>()));
        SanitizeProviders(clonedProviders, redacted);

        var clonedAccounts = JsonAccountStore.Normalize(Clone(accounts, OctopusJsonContext.FileTypeInfo<AccountsDocument>()));

        var clonedBots = JsonBotStore.Normalize(Clone(bots, OctopusJsonContext.FileTypeInfo<BotsDocument>()));
        SanitizeBots(clonedBots);

        var clonedBotGroups = JsonBotGroupStore.Normalize(Clone(botGroups, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>()));
        SanitizeBotGroups(clonedBotGroups);

        var clonedPlugins = JsonPluginStateStore.Normalize(Clone(plugins, OctopusJsonContext.FileTypeInfo<PluginsDocument>()));
        SanitizePlugins(clonedPlugins);

        var clonedSandboxes = JsonSandboxStore.Normalize(Clone(sandboxes, OctopusJsonContext.FileTypeInfo<SandboxesDocument>()));
        SanitizeSandboxes(clonedSandboxes, redacted);

        var clonedAgents = Clone(agents, OctopusJsonContext.FileTypeInfo<BackupAgentsDocument>());
        SanitizeAgentDefinitions(clonedAgents, redacted);

        return new BackupPayload(
            clonedSettings,
            clonedProjects,
            clonedProviders,
            clonedAccounts,
            clonedBots,
            clonedBotGroups,
            clonedPlugins,
            clonedSandboxes,
            clonedAgents);
    }

    private static void SanitizeSettings(AppSettingsModel settings, List<BackupRedactedNotice> redacted)
    {
        foreach (var server in settings.Agents.McpServers)
        {
            var stripped = StripAllNonEmptyEntries(server.Env) | StripAllNonEmptyEntries(server.Headers);
            if (stripped)
            {
                AddNoticeOnce(redacted, "McpServer", server.Id, string.IsNullOrWhiteSpace(server.Name) ? server.Id : server.Name,
                    "MCP server credentials and secret references were stripped; re-enter secrets after restore.");
            }
        }

        foreach (var acpServer in settings.Agents.AcpMcpServers)
        {
            var stripped = StripAllNonEmptyEntries(acpServer.Env) | StripAllNonEmptyEntries(acpServer.Headers);
            if (stripped)
            {
                AddNoticeOnce(redacted, "McpServer", acpServer.Name, acpServer.Name,
                    "ACP MCP server credentials were stripped; re-enter secrets after restore.");
            }
        }

        foreach (var (agentId, profile) in settings.Agents.Profiles)
        {
            var strippedEnv = StripSecretEntries(profile.Env);
            var strippedFeat = StripSecretReferenceEntries(profile.Features);
            if (strippedEnv || strippedFeat)
            {
                AddNoticeOnce(redacted, "AgentProfile", agentId, agentId,
                    "Secret environment variables or references were stripped from agent profile.");
            }
        }

        // Workspace Trust approvals are strictly machine-local and must never travel in backups.
        settings.TrustedTeamConfigHashes.Clear();
    }

    private static void SanitizeProjects(ProjectsDocument projects, List<BackupRedactedNotice> redacted)
    {
        foreach (var project in projects.Projects)
        {
            if (project.Sandbox is not null)
            {
                project.Sandbox.SharedInstanceId = null;
                project.Sandbox.SharedState = SandboxInstanceState.NotCreated;
                project.Sandbox.SharedPortMappings = [];
            }

            foreach (var ws in project.Workspaces)
            {
                if (ws.Sandbox is not null)
                {
                    ws.Sandbox.InstanceId = null;
                    ws.Sandbox.State = SandboxInstanceState.NotCreated;
                    ws.Sandbox.PortMappings = [];
                    ws.Sandbox.LastError = null;
                    ws.Sandbox.LastActiveAt = null;
                }
            }

            foreach (var item in project.Items)
            {
                item.AcpSessionId = null;
                item.ViewState = null;
                item.PluginViewState = null;
                if (item.Launch is not null)
                {
                    item.Launch.SessionId = null;
                    if (item.Launch.Env is not null && StripSecretEntries(item.Launch.Env))
                    {
                        AddNoticeOnce(redacted, "ProjectItem", item.Id, item.DisplayTitle,
                            "Secret environment variables were stripped from project item launch options.");
                    }
                    // Per-tab Env typically binds local account config directories; drop empty or secret-only residue.
                    item.Launch.Env = null;
                }
            }
        }
    }

    private static void SanitizeProviders(ProvidersDocument providers, List<BackupRedactedNotice> redacted)
    {
        foreach (var provider in providers.Providers)
        {
            if (StripSecretEntries(provider.Headers))
            {
                AddNoticeOnce(redacted, "Provider", provider.Id, provider.Name,
                    "Secret HTTP headers were stripped from provider metadata.");
            }
        }
    }

    private static void SanitizeBots(BotsDocument bots)
    {
        bots.ActiveChatId = null;
        bots.ActiveGroupThreadId = null;
        foreach (var bot in bots.Bots)
        {
            bot.Chats = [];
            bot.HomeChatId = null;
            bot.ActiveChatId = null;
            bot.Items = [];
            bot.DockLayout = null;
            bot.IsUnread = false;

            foreach (var connector in bot.Connectors)
            {
                connector.HasSecret = false;
                connector.StatusText = null;
            }

            foreach (var channel in bot.Channels)
            {
                channel.Access.PendingRequests = [];
                if (channel.Settings.Count > 0)
                {
                    Dictionary<string, JsonElement> sanitizedSettings = [with(StringComparer.Ordinal)];
                    foreach (var (k, v) in channel.Settings)
                    {
                        var lower = k.ToLowerInvariant();
                        if (lower.Contains("secret") || lower.Contains("token") || lower.Contains("password")
                            || lower.Contains("apikey") || lower.Contains("api_key") || lower.Contains("cookie")
                            || lower.Contains("credential") || lower.Contains("auth"))
                        {
                            continue;
                        }
                        if (v.ValueKind == JsonValueKind.String)
                        {
                            var redacted = Octopus.Core.Bots.Channels.ChannelSecretRedactor.Redact(v.GetString());
                            using var doc = JsonDocument.Parse(System.Text.Json.Nodes.JsonValue.Create(redacted)!.ToJsonString());
                            sanitizedSettings[k] = doc.RootElement.Clone();
                        }
                        else
                        {
                            sanitizedSettings[k] = v.Clone();
                        }
                    }
                    channel.Settings = sanitizedSettings;
                }
            }

            foreach (var schedule in bot.Schedules)
            {
                schedule.ChatId = null;
                schedule.NextRunAt = null;
                schedule.LastRunAt = null;
                schedule.LastRunStatus = null;
                schedule.LastRunError = null;
                schedule.RunCount = 0;
            }
        }
    }

    private static void SanitizeBotGroups(BotGroupsDocument botGroups)
    {
        foreach (var group in botGroups.Groups)
        {
            group.Latest = null;
            group.IsUnread = false;
            group.FormerChatIds = [];
            group.Threads = [];
            foreach (var member in group.Members)
            {
                member.StoppedThroughSequence = 0;
            }
        }
    }

    private static void SanitizePlugins(PluginsDocument plugins)
    {
        foreach (var record in plugins.Plugins.Values)
        {
            record.Crashes = [];
        }
    }

    private static void SanitizeSandboxes(SandboxesDocument sandboxes, List<BackupRedactedNotice> redacted)
    {
        foreach (var profile in sandboxes.Profiles)
        {
            var hadSecretFlag = profile.HasSecret;
            profile.HasSecret = false;
            var strippedEnv = StripSecretEntries(profile.ExtraEnv);
            if (hadSecretFlag || strippedEnv)
            {
                AddNoticeOnce(redacted, "Sandbox", profile.Id, profile.Name,
                    "Sandbox API keys and secret environment variables were excluded; re-authorize after restore.");
            }
        }
    }

    private static void SanitizeAgentDefinitions(BackupAgentsDocument agents, List<BackupRedactedNotice> redacted)
    {
        agents.Agents ??= [];
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
        agents.Agents.RemoveAll(a => a is null || string.IsNullOrWhiteSpace(a.Id) || !seen.Add(a.Id.Trim()));

        foreach (var def in agents.Agents)
        {
            def.Id = def.Id.Trim();
            def.Name = string.IsNullOrWhiteSpace(def.Name) ? def.Id : def.Name.Trim();

            var stripped = false;
            if (def.Detect?.ProbeEnv is not null) stripped |= StripSecretEntries(def.Detect.ProbeEnv);
            if (def.Capabilities?.BaseEnv is not null) stripped |= StripSecretEntries(def.Capabilities.BaseEnv);
            if (def.Capabilities?.Permission?.Modes is not null)
            {
                foreach (var modeSpec in def.Capabilities.Permission.Modes.Values)
                {
                    if (modeSpec.Env is not null) stripped |= StripSecretEntries(modeSpec.Env);
                }
            }
            if (def.Signals?.Attach is not null)
            {
                foreach (var attach in def.Signals.Attach)
                {
                    if (attach.Env is not null) stripped |= StripSecretEntries(attach.Env);
                }
            }
            if (def.Acp is not null)
            {
                stripped |= StripSecretEntries(def.Acp.Env);
                stripped |= StripSecretEntries(def.Acp.Headers);
            }

            if (stripped)
            {
                AddNoticeOnce(redacted, "AgentDefinition", def.Id, def.Name,
                    "Secret headers or environment variables were stripped from custom agent definition.");
            }
        }
    }

    private static (
        IReadOnlyList<BackupLocalPathReference> LocalPaths,
        IReadOnlyList<BackupDeviceReference> DeviceIds,
        IReadOnlyList<BackupReauthItem> ReauthItems) AnalyzePayload(
            BackupPayload payload,
            IReadOnlyList<BackupRedactedNotice> redactedItems)
    {
        var localPaths = new List<BackupLocalPathReference>();
        var seenPaths = new HashSet<(string Section, string Path, string Kind)>();

        void AddLocalPath(string section, string itemName, string? path, string kind)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var trimmed = path.Trim();
            if (seenPaths.Add((section, trimmed, kind)))
            {
                localPaths.Add(new BackupLocalPathReference(section, itemName, trimmed, kind));
            }
        }

        if (!string.IsNullOrWhiteSpace(payload.Settings.Workspaces.RootDirectory))
        {
            AddLocalPath("Settings", "Workspaces Root", payload.Settings.Workspaces.RootDirectory, "WorkspacesRoot");
        }
        if (!string.IsNullOrWhiteSpace(payload.Settings.Terminal.Shell))
        {
            AddLocalPath("Settings", "Terminal Shell", payload.Settings.Terminal.Shell, "ShellPath");
        }
        foreach (var (agentId, profile) in payload.Settings.Agents.Profiles)
        {
            if (LooksLikeFileSystemPath(profile.Command))
            {
                AddLocalPath("AgentProfile", agentId, profile.Command, "AgentCommandPath");
            }
        }
        foreach (var mcp in payload.Settings.Agents.McpServers)
        {
            if (!string.IsNullOrWhiteSpace(mcp.ProjectPath))
            {
                AddLocalPath("McpServer", string.IsNullOrWhiteSpace(mcp.Name) ? mcp.Id : mcp.Name, mcp.ProjectPath, "McpProjectPath");
            }
        }

        foreach (var project in payload.Projects.Projects)
        {
            if (string.IsNullOrWhiteSpace(project.SshHost) && string.IsNullOrWhiteSpace(project.RemoteHost))
            {
                AddLocalPath("Project", project.Name, project.Path, "ProjectPath");
            }
            foreach (var ws in project.Workspaces)
            {
                if (string.IsNullOrWhiteSpace(project.SshHost) && string.IsNullOrWhiteSpace(project.RemoteHost))
                {
                    AddLocalPath("Workspace", $"{project.Name} / {ws.DisplayName}", ws.Path, "WorkspacePath");
                }
            }
            foreach (var item in project.Items)
            {
                if (string.IsNullOrWhiteSpace(project.SshHost) && string.IsNullOrWhiteSpace(project.RemoteHost))
                {
                    AddLocalPath("ProjectItem", item.DisplayTitle, item.WorkingDirectory, "ItemWorkingDirectory");
                    AddLocalPath("ProjectItem", item.DisplayTitle, item.FilePath, "ItemFilePath");
                }
            }
        }

        foreach (var account in payload.Accounts.Accounts)
        {
            AddLocalPath("Account", $"{account.AgentId}:{account.Label}", account.Directory, "AccountDirectory");
        }

        foreach (var (pluginId, record) in payload.Plugins.Plugins)
        {
            foreach (var grant in record.PathGrants)
            {
                AddLocalPath("Plugin", pluginId, grant.Path, "PluginPathGrant");
            }
        }

        foreach (var sandbox in payload.Sandboxes.Profiles)
        {
            if (LooksLikeLocalSocketOrPath(sandbox.Endpoint))
            {
                AddLocalPath("Sandbox", sandbox.Name, sandbox.Endpoint, "SandboxEndpointPath");
            }
            foreach (var hostPath in sandbox.MountPolicy.ReadOnlyExtraMounts.Keys)
            {
                AddLocalPath("Sandbox", sandbox.Name, hostPath, "SandboxExtraMount");
            }
        }

        foreach (var agent in payload.Agents.Agents)
        {
            foreach (var dir in agent.Detect.ExtraDirs)
            {
                AddLocalPath("AgentDefinition", agent.Name, dir, "AgentExtraDir");
            }
        }

        var deviceIds = new List<BackupDeviceReference>();
        var seenDevices = new HashSet<(string Key, string UsedBy)>();

        void AddDevice(string? deviceKey, string kind, string usedBy)
        {
            if (string.IsNullOrWhiteSpace(deviceKey)) return;
            var normalized = deviceKey.Trim();
            if (string.Equals(normalized, DeviceKeys.Local, StringComparison.OrdinalIgnoreCase)) return;
            if (seenDevices.Add((normalized, usedBy)))
            {
                deviceIds.Add(new BackupDeviceReference(normalized, kind, usedBy));
            }
        }

        AddDevice(payload.Projects.ActiveDeviceKey, "ActiveDeviceKey", "Projects");
        foreach (var key in payload.Projects.LastProjectByDevice.Keys)
        {
            AddDevice(key, "LastProjectDevice", "Projects");
        }
        foreach (var key in payload.Projects.DeviceAppearances.Keys)
        {
            AddDevice(key, "DeviceAppearance", "Projects");
        }

        foreach (var project in payload.Projects.Projects)
        {
            if (!string.IsNullOrWhiteSpace(project.RemoteHost))
            {
                AddDevice(DeviceKeys.Remote(project.RemoteHost), "RemoteHost", $"Project '{project.Name}'");
            }
            if (!string.IsNullOrWhiteSpace(project.SshHost))
            {
                AddDevice(DeviceKeys.Ssh(project.SshHost), "SshHost", $"Project '{project.Name}'");
            }
        }

        foreach (var bot in payload.Bots.Bots)
        {
            AddDevice(bot.HostDeviceKey, "BotHostDevice", $"Bot '{bot.Name}'");
        }
        foreach (var group in payload.BotGroups.Groups)
        {
            AddDevice(group.HostDeviceKey, "BotGroupHostDevice", $"Bot Group '{group.Name}'");
        }
        foreach (var sandbox in payload.Sandboxes.Profiles)
        {
            if (!string.IsNullOrWhiteSpace(sandbox.SshHost))
            {
                AddDevice(DeviceKeys.Ssh(sandbox.SshHost), "SshHost", $"Sandbox '{sandbox.Name}'");
            }
        }
        if (!string.IsNullOrWhiteSpace(payload.Settings.Remote.DeviceName))
        {
            AddDevice(payload.Settings.Remote.DeviceName, "LocalRemoteDeviceName", "Remote Settings");
        }

        var reauth = new List<BackupReauthItem>();
        var seenReauth = new HashSet<(string Category, string Id)>();

        void AddReauth(string category, string id, string displayName, string reason)
        {
            if (seenReauth.Add((category, id)))
            {
                reauth.Add(new BackupReauthItem(category, id, displayName, reason));
            }
        }

        foreach (var provider in payload.Providers.Providers)
        {
            AddReauth(
                "Provider",
                provider.Id,
                provider.Name,
                $"API key excluded ({ProviderProtocolNames.DisplayLabel(provider.Protocol)}). Re-enter API key in Settings → Providers.");
        }

        foreach (var account in payload.Accounts.Accounts)
        {
            var identitySuffix = string.IsNullOrWhiteSpace(account.Identity) ? "" : $" ({account.Identity})";
            AddReauth(
                "Account",
                $"{account.AgentId}:{account.Id}",
                $"{account.AgentId} · {account.Label}{identitySuffix}",
                "Account tokens/keyring snapshots are excluded. Sign in or verify account credentials on this device.");
        }

        foreach (var project in payload.Projects.Projects)
        {
            if (!string.IsNullOrWhiteSpace(project.SshHost))
            {
                AddReauth(
                    "Host",
                    $"ssh:{project.SshHost}",
                    $"SSH: {project.SshHost}",
                    "SSH private keys are never exported. Verify ~/.ssh/config and SSH key access on this machine.");
            }
            if (!string.IsNullOrWhiteSpace(project.RemoteHost))
            {
                AddReauth(
                    "Host",
                    $"remote:{project.RemoteHost}",
                    $"Remote Host: {project.RemoteHost}",
                    "Device private keys and pairing tokens are excluded. Re-pair or sign in to reconnect this host.");
            }
        }

        if (payload.Settings.Remote.RelayHostEnabled || !string.IsNullOrWhiteSpace(payload.Settings.Remote.RelayUrl))
        {
            AddReauth(
                "Host",
                "remote:relay",
                string.IsNullOrWhiteSpace(payload.Settings.Remote.RelayUrl) ? "Octopus Relay" : payload.Settings.Remote.RelayUrl!,
                "Relay access tokens and device identity keys are excluded. Re-authenticate Remote Access if needed.");
        }

        foreach (var bot in payload.Bots.Bots)
        {
            foreach (var connector in bot.Connectors)
            {
                if (string.Equals(connector.AuthMode, "oauth", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(connector.AuthMode, "bearer", StringComparison.OrdinalIgnoreCase))
                {
                    AddReauth(
                        "Connector",
                        $"{bot.Id}:{connector.Id}",
                        $"{bot.Name} → {connector.DisplayName}",
                        $"Connector credential ({connector.AuthMode}) excluded. Re-authorize in Bot connector settings.");
                }
            }
        }

        foreach (var sandbox in payload.Sandboxes.Profiles)
        {
            if (!string.IsNullOrWhiteSpace(sandbox.SshHost))
            {
                AddReauth(
                    "Host",
                    $"ssh:{sandbox.SshHost}",
                    $"SSH: {sandbox.SshHost}",
                    "SSH keys for RemoteDocker sandbox are not included in backup. Verify SSH connectivity.");
            }
            if (sandbox.ProviderKind is SandboxProviderKind.OpenSandbox or SandboxProviderKind.OctopusCloud or SandboxProviderKind.RemoteDocker)
            {
                AddReauth(
                    "Sandbox",
                    sandbox.Id,
                    sandbox.Name,
                    $"Sandbox ({sandbox.ProviderKind}) credentials excluded. Re-enter API token or verify endpoint.");
            }
        }

        foreach (var notice in redactedItems)
        {
            AddReauth(notice.Category, notice.Id, notice.Name, notice.Reason);
        }

        return (localPaths, deviceIds, reauth);
    }

    private static BackupSectionCounts ComputeCounts(BackupPayload payload) => new()
    {
        Projects = payload.Projects.Projects.Count,
        ProjectGroups = payload.Projects.Groups.Count,
        Workspaces = payload.Projects.Projects.Sum(p => p.Workspaces.Count),
        Tunnels = payload.Projects.Projects.Sum(p => p.Tunnels.Count),
        AgentDefinitions = payload.Agents.Agents.Count,
        Providers = payload.Providers.Providers.Count,
        PinnedPresets = payload.Providers.PinnedPresets.Count,
        Accounts = payload.Accounts.Accounts.Count,
        Bots = payload.Bots.Bots.Count,
        BotConnectors = payload.Bots.Bots.Sum(b => b.Connectors.Count),
        BotGroups = payload.BotGroups.Groups.Count,
        Plugins = payload.Plugins.Plugins.Count,
        Sandboxes = payload.Sandboxes.Profiles.Count,
        McpServers = payload.Settings.Agents.McpServers.Count,
        AcpMcpServers = payload.Settings.Agents.AcpMcpServers.Count,
    };

    private BackupAgentsDocument ReadCustomAgentDefinitions()
    {
        var result = new BackupAgentsDocument();
        var dir = Path.Combine(_paths.DataDirectory, "agents");
        if (!Directory.Exists(dir)) return result;

        string[] files;
        try
        {
            files = Directory.GetFiles(dir, "*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result;
        }
        Array.Sort(files, StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            try
            {
                var json = File.ReadAllText(file);
                var def = JsonSerializer.Deserialize(json, BackupAgentJsonContext.Default.AgentDefinition);
                if (def is not null && !string.IsNullOrWhiteSpace(def.Id))
                {
                    result.Agents.Add(def);
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // Skip unreadable/corrupt custom agent file on export.
            }
        }
        return result;
    }

    private void WriteCustomAgentDefinitions(List<AgentDefinition> incomingAgents, BackupRestoreMode mode)
    {
        var dir = Path.Combine(_paths.DataDirectory, "agents");
        Dictionary<string, AgentDefinition> incomingById = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var def in incomingAgents)
        {
            if (!string.IsNullOrWhiteSpace(def.Id))
            {
                incomingById[def.Id.Trim()] = def;
            }
        }

        if (mode == BackupRestoreMode.Overwrite)
        {
            if (Directory.Exists(dir))
            {
                foreach (var file in Directory.GetFiles(dir, "*.json"))
                {
                    var id = TryReadAgentId(file);
                    if (id is null || !incomingById.ContainsKey(id))
                    {
                        File.Delete(file);
                    }
                }
            }

            foreach (var def in incomingById.Values)
            {
                var targetPath = Path.Combine(dir, SanitizeAgentFileId(def.Id) + ".json");
                var json = JsonSerializer.Serialize(def, BackupAgentJsonContext.Default.AgentDefinition) + "\n";
                AtomicFile.WriteAllText(targetPath, json);
            }
            return;
        }

        // Merge mode: preserve existing files for matching agent ids; only add new ones.
        HashSet<string> existingIds = [with(StringComparer.OrdinalIgnoreCase)];
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                var id = TryReadAgentId(file);
                if (!string.IsNullOrWhiteSpace(id)) existingIds.Add(id);
            }
        }

        foreach (var def in incomingById.Values)
        {
            if (existingIds.Contains(def.Id)) continue;
            var targetPath = Path.Combine(dir, SanitizeAgentFileId(def.Id) + ".json");
            var json = JsonSerializer.Serialize(def, BackupAgentJsonContext.Default.AgentDefinition) + "\n";
            AtomicFile.WriteAllText(targetPath, json);
        }
    }

    private static string? TryReadAgentId(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            using var doc = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, "id", StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.String } prop)
            {
                return prop.Value.GetString();
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    private static string SanitizeAgentFileId(string id)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = id.Trim().Select(ch => invalid.Contains(ch) || ch is '/' or '\\' ? '_' : ch).ToArray();
        return chars.Length == 0 ? "agent" : new string(chars);
    }

    private PluginsDocument ReadCurrentPlugins()
    {
        var store = GetOrCreatePluginStore();
        return store.Current;
    }

    private IPluginStateStore GetOrCreatePluginStore()
    {
        if (_pluginState is not null) return _pluginState;
        var store = new JsonPluginStateStore(_paths);
        store.Load();
        return store;
    }

    private BackupSnapshot CaptureSnapshot(
        ProjectsDocument existingProjects,
        IPluginStateStore? pluginStore,
        BackupSectionFilter filter)
    {
        Dictionary<string, string> agentFiles = [with(StringComparer.Ordinal)];
        if (filter.AgentDefinitions)
        {
            var agentsDir = Path.Combine(_paths.DataDirectory, "agents");
            if (Directory.Exists(agentsDir))
            {
                foreach (var file in Directory.GetFiles(agentsDir, "*.json"))
                {
                    if (AtomicFile.TryReadAllText(file, out var text))
                    {
                        agentFiles[file] = text;
                    }
                }
            }
        }

        return new BackupSnapshot(
            filter.Settings ? Clone(_settings.Current, OctopusJsonContext.FileTypeInfo<AppSettingsModel>()) : new AppSettingsModel(),
            filter.Projects ? Clone(existingProjects, OctopusJsonContext.FileTypeInfo<ProjectsDocument>()) : new ProjectsDocument(),
            filter.Providers ? Clone(_providers.Current, OctopusJsonContext.FileTypeInfo<ProvidersDocument>()) : new ProvidersDocument(),
            filter.Accounts && _accounts is not null ? Clone(_accounts.Current, OctopusJsonContext.FileTypeInfo<AccountsDocument>()) : new AccountsDocument(),
            filter.Bots && _bots is not null ? Clone(_bots.Current, OctopusJsonContext.FileTypeInfo<BotsDocument>()) : new BotsDocument(),
            filter.BotGroups && _botGroups is not null ? Clone(_botGroups.Current, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>()) : new BotGroupsDocument(),
            filter.Plugins && pluginStore is not null ? Clone(pluginStore.Current, OctopusJsonContext.FileTypeInfo<PluginsDocument>()) : new PluginsDocument(),
            filter.Sandboxes && _sandboxes is not null ? Clone(_sandboxes.Current, OctopusJsonContext.FileTypeInfo<SandboxesDocument>()) : new SandboxesDocument(),
            agentFiles);
    }

    private async Task TryRollbackAsync(BackupSnapshot snapshot, IPluginStateStore? pluginStore, BackupSectionFilter filter)
    {
        try
        {
            if (filter.Settings)
            {
                _settings.Update(t => CopySettings(snapshot.Settings, t));
                _settings.Flush();
            }
            if (filter.Projects)
            {
                await _projects.SaveAsync(snapshot.Projects).ConfigureAwait(false);
            }
            if (filter.Providers)
            {
                _providers.Update(t =>
                {
                    t.Version = snapshot.Providers.Version;
                    t.Providers = snapshot.Providers.Providers;
                    t.PinnedPresets = snapshot.Providers.PinnedPresets;
                });
            }
            if (filter.Accounts && _accounts is not null)
            {
                _accounts.Update(t =>
                {
                    t.Version = snapshot.Accounts.Version;
                    t.Accounts = snapshot.Accounts.Accounts;
                    t.ActiveGlobalAccounts = snapshot.Accounts.ActiveGlobalAccounts;
                });
            }
            if (filter.Bots && _bots is not null)
            {
                _bots.Update(t =>
                {
                    t.Version = snapshot.Bots.Version;
                    t.IsBotMode = snapshot.Bots.IsBotMode;
                    t.ActiveBotId = snapshot.Bots.ActiveBotId;
                    t.ActiveChatId = snapshot.Bots.ActiveChatId;
                    t.ActiveGroupId = snapshot.Bots.ActiveGroupId;
                    t.ActiveGroupThreadId = snapshot.Bots.ActiveGroupThreadId;
                    t.Bots = snapshot.Bots.Bots;
                });
                _bots.Flush();
            }
            if (filter.BotGroups && _botGroups is not null)
            {
                _botGroups.Update(t =>
                {
                    t.Version = snapshot.BotGroups.Version;
                    t.Groups = snapshot.BotGroups.Groups;
                });
                _botGroups.Flush();
            }
            if (filter.Plugins && pluginStore is not null)
            {
                pluginStore.Update(t =>
                {
                    t.Version = snapshot.Plugins.Version;
                    t.Plugins = snapshot.Plugins.Plugins;
                    t.Themes = snapshot.Plugins.Themes;
                });
            }
            if (filter.Sandboxes && _sandboxes is not null)
            {
                _sandboxes.Update(t =>
                {
                    t.Version = snapshot.Sandboxes.Version;
                    t.DefaultProfileId = snapshot.Sandboxes.DefaultProfileId;
                    t.Profiles = snapshot.Sandboxes.Profiles;
                });
            }

            if (filter.AgentDefinitions)
            {
                var agentsDir = Path.Combine(_paths.DataDirectory, "agents");
                if (Directory.Exists(agentsDir))
                {
                    foreach (var file in Directory.GetFiles(agentsDir, "*.json"))
                    {
                        if (!snapshot.AgentFiles.ContainsKey(file))
                        {
                            File.Delete(file);
                        }
                    }
                }
                foreach (var (file, text) in snapshot.AgentFiles)
                {
                    AtomicFile.WriteAllText(file, text);
                }
            }
        }
        catch
        {
            // Best-effort rollback only.
        }
    }

    private static AppSettingsModel MergeSettings(AppSettingsModel currentRaw, AppSettingsModel incomingRaw)
    {
        var current = SettingsNormalizer.Normalize(Clone(currentRaw, OctopusJsonContext.FileTypeInfo<AppSettingsModel>()));
        var incoming = SettingsNormalizer.Normalize(incomingRaw);

        current.Appearance.Language ??= incoming.Appearance.Language;
        current.Appearance.Accent ??= incoming.Appearance.Accent;
        current.Appearance.FontFamily ??= incoming.Appearance.FontFamily;
        current.Appearance.FontSize ??= incoming.Appearance.FontSize;
        current.Window ??= incoming.Window;
        current.Terminal.FontFamily ??= incoming.Terminal.FontFamily;
        current.Terminal.Shell ??= incoming.Terminal.Shell;
        current.Updates.Channel ??= incoming.Updates.Channel;
        if (current.Updates.DeferDays == Octopus.Core.Updates.UpdateSettingValues.DeferImmediate)
            current.Updates.DeferDays = incoming.Updates.DeferDays;
        if (current.Power.EffectivePreventSleep() == PreventSleepModes.Off)
            current.Power.PreventSleep = incoming.Power.EffectivePreventSleep();
        current.Workspaces.RootDirectory ??= incoming.Workspaces.RootDirectory;
        current.Remote.DeviceName ??= incoming.Remote.DeviceName;
        current.Remote.RelayUrl ??= incoming.Remote.RelayUrl;
        current.Agents.DefaultAgentId ??= incoming.Agents.DefaultAgentId;
        current.UsageBudget.FallbackModelId ??= incoming.UsageBudget.FallbackModelId;

        foreach (var id in incoming.Layout.SidebarSectionOrder)
        {
            if (!current.Layout.SidebarSectionOrder.Contains(id, StringComparer.Ordinal))
                current.Layout.SidebarSectionOrder.Add(id);
        }
        foreach (var id in incoming.Layout.HiddenSidebarSections)
        {
            if (!current.Layout.HiddenSidebarSections.Contains(id, StringComparer.Ordinal))
                current.Layout.HiddenSidebarSections.Add(id);
        }
        foreach (var id in incoming.Layout.HiddenProjectMenuItems)
        {
            if (!current.Layout.HiddenProjectMenuItems.Contains(id, StringComparer.Ordinal))
                current.Layout.HiddenProjectMenuItems.Add(id);
        }
        foreach (var id in incoming.Layout.HiddenStatusBarItems)
        {
            if (!current.Layout.HiddenStatusBarItems.Contains(id, StringComparer.Ordinal))
                current.Layout.HiddenStatusBarItems.Add(id);
        }

        foreach (var (agentId, limit) in incoming.UsageBudget.PerAgentDailyLimits)
        {
            current.UsageBudget.PerAgentDailyLimits.TryAdd(agentId, limit);
        }
        foreach (var (projectKey, limit) in incoming.UsageBudget.PerProjectDailyLimits)
        {
            current.UsageBudget.PerProjectDailyLimits.TryAdd(projectKey, limit);
        }

        foreach (var (agentId, expanded) in incoming.Agents.ExpansionStates)
        {
            current.Agents.ExpansionStates.TryAdd(agentId, expanded);
        }

        foreach (var (agentId, profile) in incoming.Agents.Profiles)
        {
            current.Agents.Profiles.TryAdd(agentId, profile);
        }

        var existingMcpIds = current.Agents.McpServers.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var mcp in incoming.Agents.McpServers)
        {
            if (existingMcpIds.Add(mcp.Id))
            {
                current.Agents.McpServers.Add(mcp);
            }
        }

        var existingAcpMcpNames = current.Agents.AcpMcpServers.Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var acp in incoming.Agents.AcpMcpServers)
        {
            if (!string.IsNullOrWhiteSpace(acp.Name) && existingAcpMcpNames.Add(acp.Name))
            {
                current.Agents.AcpMcpServers.Add(acp);
            }
        }

        return SettingsNormalizer.Normalize(current);
    }

    private static ProjectsDocument MergeProjects(ProjectsDocument currentRaw, ProjectsDocument incomingRaw)
    {
        var current = ProjectsDocumentNormalizer.Normalize(Clone(currentRaw, OctopusJsonContext.FileTypeInfo<ProjectsDocument>()));
        var incoming = ProjectsDocumentNormalizer.Normalize(incomingRaw);

        var groupsById = current.Groups.ToDictionary(g => g.Id, StringComparer.Ordinal);
        foreach (var group in incoming.Groups)
        {
            if (groupsById.TryAdd(group.Id, group))
            {
                current.Groups.Add(group);
            }
        }

        var projectsById = current.Projects.ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var project in incoming.Projects)
        {
            if (!projectsById.TryGetValue(project.Id, out var existing))
            {
                current.Projects.Add(project);
                projectsById[project.Id] = project;
                continue;
            }

            var existingWsIds = existing.Workspaces.Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var ws in project.Workspaces)
            {
                if (existingWsIds.Add(ws.Id)) existing.Workspaces.Add(ws);
            }

            var existingTunnelIds = existing.Tunnels.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var tunnel in project.Tunnels)
            {
                if (existingTunnelIds.Add(tunnel.Id)) existing.Tunnels.Add(tunnel);
            }

            var existingItemIds = existing.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var item in project.Items)
            {
                if (existingItemIds.Add(item.Id)) existing.Items.Add(item);
            }

            foreach (var (agentId, accountId) in project.AgentAccounts)
            {
                existing.AgentAccounts.TryAdd(agentId, accountId);
            }
            foreach (var (agentId, backendRef) in project.AgentBackends)
            {
                existing.AgentBackends.TryAdd(agentId, backendRef);
            }
            existing.Sandbox ??= project.Sandbox;
        }

        current.ActiveProjectId ??= incoming.ActiveProjectId;
        current.ExpandedGroupId ??= incoming.ExpandedGroupId;
        current.ActiveDeviceKey ??= incoming.ActiveDeviceKey;

        foreach (var (device, projectId) in incoming.LastProjectByDevice)
        {
            current.LastProjectByDevice.TryAdd(device, projectId);
        }
        foreach (var (device, appearance) in incoming.DeviceAppearances)
        {
            current.DeviceAppearances.TryAdd(device, appearance);
        }

        return ProjectsDocumentNormalizer.Normalize(current);
    }

    private static ProvidersDocument MergeProviders(ProvidersDocument currentRaw, ProvidersDocument incomingRaw)
    {
        var current = JsonProviderStore.Normalize(Clone(currentRaw, OctopusJsonContext.FileTypeInfo<ProvidersDocument>()));
        var incoming = JsonProviderStore.Normalize(incomingRaw);

        var byId = current.Providers.ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var provider in incoming.Providers)
        {
            if (!byId.TryGetValue(provider.Id, out var existing))
            {
                current.Providers.Add(provider);
                byId[provider.Id] = provider;
                continue;
            }

            var existingModelIds = existing.Models.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var model in provider.Models)
            {
                if (existingModelIds.Add(model.Id)) existing.Models.Add(model);
            }
        }

        var presetIds = current.PinnedPresets.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var preset in incoming.PinnedPresets)
        {
            if (presetIds.Add(preset.Id)) current.PinnedPresets.Add(preset);
        }

        return JsonProviderStore.Normalize(current);
    }

    private static AccountsDocument MergeAccounts(AccountsDocument currentRaw, AccountsDocument incomingRaw)
    {
        var current = JsonAccountStore.Normalize(Clone(currentRaw, OctopusJsonContext.FileTypeInfo<AccountsDocument>()));
        var incoming = JsonAccountStore.Normalize(incomingRaw);

        var seen = current.Accounts.Select(a => (a.AgentId, a.Id)).ToHashSet();
        foreach (var account in incoming.Accounts)
        {
            if (seen.Add((account.AgentId, account.Id)))
            {
                current.Accounts.Add(account);
            }
        }

        foreach (var (agentId, accountId) in incoming.ActiveGlobalAccounts)
        {
            current.ActiveGlobalAccounts.TryAdd(agentId, accountId);
        }

        return JsonAccountStore.Normalize(current);
    }

    private static BotsDocument MergeBots(BotsDocument currentRaw, BotsDocument incomingRaw)
    {
        var current = JsonBotStore.Normalize(Clone(currentRaw, OctopusJsonContext.FileTypeInfo<BotsDocument>()));
        var incoming = JsonBotStore.Normalize(incomingRaw);

        var existingIds = current.Bots.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var existingSlugs = current.Bots.Select(b => b.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var bot in incoming.Bots)
        {
            if (!existingIds.Add(bot.Id)) continue;
            bot.Slug = JsonBotStore.AllocateUniqueSlug(bot.Slug, bot.Name, existingSlugs);
            existingSlugs.Add(bot.Slug);
            current.Bots.Add(bot);
        }

        current.ActiveBotId ??= incoming.ActiveBotId;
        current.ActiveGroupId ??= incoming.ActiveGroupId;

        return JsonBotStore.Normalize(current);
    }

    private static BotGroupsDocument MergeBotGroups(BotGroupsDocument currentRaw, BotGroupsDocument incomingRaw)
    {
        var current = JsonBotGroupStore.Normalize(Clone(currentRaw, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>()));
        var incoming = JsonBotGroupStore.Normalize(incomingRaw);

        var existingIds = current.Groups.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var group in incoming.Groups)
        {
            if (existingIds.Add(group.Id))
            {
                current.Groups.Add(group);
            }
        }

        return JsonBotGroupStore.Normalize(current);
    }

    private static PluginsDocument MergePlugins(PluginsDocument currentRaw, PluginsDocument incomingRaw)
    {
        var current = JsonPluginStateStore.Normalize(Clone(currentRaw, OctopusJsonContext.FileTypeInfo<PluginsDocument>()));
        var incoming = JsonPluginStateStore.Normalize(incomingRaw);

        foreach (var (pluginId, record) in incoming.Plugins)
        {
            current.Plugins.TryAdd(pluginId, record);
        }

        current.Themes.Light ??= incoming.Themes.Light;
        current.Themes.Dark ??= incoming.Themes.Dark;
        current.Themes.TerminalLight ??= incoming.Themes.TerminalLight;
        current.Themes.TerminalDark ??= incoming.Themes.TerminalDark;

        return JsonPluginStateStore.Normalize(current);
    }

    private static SandboxesDocument MergeSandboxes(SandboxesDocument currentRaw, SandboxesDocument incomingRaw)
    {
        var current = JsonSandboxStore.Normalize(Clone(currentRaw, OctopusJsonContext.FileTypeInfo<SandboxesDocument>()));
        var incoming = JsonSandboxStore.Normalize(incomingRaw);

        var existingIds = current.Profiles.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var profile in incoming.Profiles)
        {
            if (existingIds.Add(profile.Id))
            {
                current.Profiles.Add(profile);
            }
        }

        current.DefaultProfileId ??= incoming.DefaultProfileId;
        return JsonSandboxStore.Normalize(current);
    }

    private static void CopySettings(AppSettingsModel source, AppSettingsModel target)
    {
        target.Version = source.Version;
        target.Appearance = source.Appearance;
        target.Window = source.Window;
        target.Sidebar = source.Sidebar;
        target.Layout = source.Layout;
        target.RightPanel = source.RightPanel;
        target.Terminal = source.Terminal;
        target.Agents = source.Agents;
        target.Updates = source.Updates;
        target.Tray = source.Tray;
        target.Startup = source.Startup;
        target.Power = source.Power;
        target.Remote = source.Remote;
        target.Workspaces = source.Workspaces;
        target.WorkspaceCleanup = source.WorkspaceCleanup;
        target.Experiments = source.Experiments;
        target.Cache = source.Cache;
        target.StarPrompt = source.StarPrompt;
        target.CoWorkPrompt = source.CoWorkPrompt;
        target.Onboarding = source.Onboarding;
        target.UsageBudget = source.UsageBudget;
        target.InlineAi = source.InlineAi;
        target.ComposerSendShortcut = source.ComposerSendShortcut;
        target.TrustedTeamConfigHashes = source.TrustedTeamConfigHashes;
    }

    private static void ThrowIfStoreFailed(object store, string name)
    {
        var error = store switch
        {
            JsonSettingsStore s => s.LastError,
            JsonProviderStore p => p.LastError,
            JsonAccountStore a => a.LastError,
            JsonBotStore b => b.LastError,
            JsonBotGroupStore bg => bg.LastError,
            JsonPluginStateStore pl => pl.LastError,
            JsonSandboxStore sb => sb.LastError,
            _ => null,
        };
        if (error is not null)
        {
            throw new IOException($"Failed writing {name} store: {error.Message}", error);
        }
    }

    private static string? ResolveSourceDeviceName(AppSettingsModel settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Remote.DeviceName))
        {
            return settings.Remote.DeviceName.Trim();
        }
        return string.IsNullOrWhiteSpace(Environment.MachineName) ? null : Environment.MachineName;
    }

    private static bool StripAllNonEmptyEntries(Dictionary<string, string> map) =>
        ConfigSecretScanner.StripAllNonEmptyEntries(map);

    private static bool StripSecretEntries(Dictionary<string, string> map) =>
        ConfigSecretScanner.StripSecretEntries(map);

    private static bool StripSecretReferenceEntries(Dictionary<string, string> map) =>
        ConfigSecretScanner.StripSecretReferenceEntries(map);

    private static bool LooksLikeFileSystemPath(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var firstToken = command.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        return Path.IsPathRooted(firstToken)
            || firstToken.StartsWith("~/", StringComparison.Ordinal)
            || firstToken.StartsWith("~\\", StringComparison.Ordinal)
            || firstToken.Contains('/', StringComparison.Ordinal)
            || firstToken.Contains('\\', StringComparison.Ordinal);
    }

    private static bool LooksLikeLocalSocketOrPath(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return false;
        var trimmed = endpoint.Trim();
        return trimmed.StartsWith("unix://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("npipe://", StringComparison.OrdinalIgnoreCase)
            || Path.IsPathRooted(trimmed)
            || trimmed.StartsWith("~/", StringComparison.Ordinal);
    }

    private static void AddNoticeOnce(List<BackupRedactedNotice> notices, string category, string id, string name, string reason)
    {
        if (!notices.Any(n => string.Equals(n.Category, category, StringComparison.Ordinal)
                              && string.Equals(n.Id, id, StringComparison.Ordinal)))
        {
            notices.Add(new BackupRedactedNotice(category, id, name, reason));
        }
    }

    private static T Clone<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);
        return JsonSerializer.Deserialize(bytes, typeInfo)!;
    }

    private static byte[] Serialize<T>(T value, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.SerializeToUtf8Bytes(value, typeInfo);

    private static void WriteZipEntry(ZipArchive zip, string entryName, byte[] bytes)
    {
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        entryStream.Write(bytes, 0, bytes.Length);
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxEntryBytes)
        {
            throw new InvalidDataException($"Archive entry '{entry.FullName}' exceeds maximum allowed size.");
        }
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > MaxEntryBytes)
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' exceeds maximum allowed size.");
            }
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static bool IsSafeArchiveEntryPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.StartsWith('/') || path.Contains('\\', StringComparison.Ordinal)) return false;
        foreach (var segment in path.Split('/'))
        {
            if (segment is "" or "." or "..") return false;
        }
        return true;
    }

    private static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static bool FixedTimeEqualsHex(string actualHex, string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(expectedHex) || actualHex.Length != expectedHex.Trim().Length)
        {
            return false;
        }
        try
        {
            var actualBytes = Convert.FromHexString(actualHex);
            var expectedBytes = Convert.FromHexString(expectedHex.Trim());
            return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
