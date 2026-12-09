using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Common;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.General;

/// <summary>Checklist row representing an account, provider, host, connector, sandbox, or MCP server requiring re-authorization after restore.</summary>
public sealed partial class BackupReauthChecklistItem : ObservableObject
{
    public BackupReauthChecklistItem(BackupReauthItem item)
    {
        Category = item.Category;
        Id = item.Id;
        DisplayName = item.DisplayName;
        Reason = item.Reason;
    }

    public string Category { get; }
    public string Id { get; }
    public string DisplayName { get; }
    public string Reason { get; }

    [ObservableProperty] public partial bool IsDone { get; set; }
}

/// <summary>The general page: language, launch at login, startup agent restore, system tray, storage cache management, and config backup/restore.</summary>
public sealed partial class GeneralSettingsViewModel : ObservableObject
{
    public const string RestoreModeMerge = "merge";
    public const string RestoreModeOverwrite = "overwrite";

    private static readonly int[] CacheLimitMbOptions = [128, 256, 512, 1024];

    private readonly ISettingsStore _settings;
    private readonly IAutoStartService _autoStart;
    private readonly MarkdownImageCacheService? _imageCache;
    private readonly IConfigBackupService? _backupService;
    private readonly IPickerService? _pickers;
    private readonly IAgentCatalog? _agentCatalog;
    private readonly ITeamConfigService? _teamConfig;
    private readonly IProjectService? _projects;
    private Task? _refreshTask;

    public GeneralSettingsViewModel(
        ISettingsStore settings,
        IAutoStartService autoStart,
        MarkdownImageCacheService? imageCache = null,
        IConfigBackupService? backupService = null,
        IPickerService? pickers = null,
        IAgentCatalog? agentCatalog = null,
        ITeamConfigService? teamConfig = null,
        IProjectService? projects = null)
    {
        _settings = settings;
        _autoStart = autoStart;
        _imageCache = imageCache ?? MarkdownImageCacheService.TryCurrent;
        _backupService = backupService;
        _pickers = pickers;
        _agentCatalog = agentCatalog;
        _teamConfig = teamConfig;
        _projects = projects;
        Languages = [.. AppLanguages.All.Select(l => new SelectOption(l.Tag.ToString(), l.Name))];
        CloseActions = BuildCloseActions();
        CacheLimits = BuildCacheLimits();
        RestoreModeOptions =
        [
            new SelectOption(RestoreModeMerge, "Merge (keep existing, add from backup)"),
            new SelectOption(RestoreModeOverwrite, "Overwrite (replace current configuration)"),
        ];
        CacheUsageSummary = AppLangResources.Get(AppLangResourceKind.SettingsCacheUsageLoading);
        _ = RefreshCacheUsageAsync();
    }

    public IReadOnlyList<SelectOption> Languages { get; }

    public IReadOnlyList<SelectOption> CacheLimits { get; }

    public IReadOnlyList<SelectOption> RestoreModeOptions { get; }

    [ObservableProperty] public partial IReadOnlyList<SelectOption> CloseActions { get; private set; }
    [ObservableProperty] public partial string CacheUsageSummary { get; private set; } = "";
    [ObservableProperty] public partial string CacheUsageDetail { get; private set; } = "";
    [ObservableProperty] public partial long CacheDiskBytes { get; private set; }
    [ObservableProperty] public partial long CacheMemoryBytes { get; private set; }
    [ObservableProperty] public partial bool IsLoadingCacheUsage { get; private set; }
    [ObservableProperty] public partial bool IsClearingCache { get; private set; }
    [ObservableProperty] public partial string? CacheNotice { get; private set; }

    [ObservableProperty] public partial bool IsBackupBusy { get; private set; }
    [ObservableProperty] public partial string? BackupNotice { get; private set; }
    [ObservableProperty] public partial string? BackupError { get; private set; }
    [ObservableProperty] public partial string? PendingBackupPath { get; private set; }
    [ObservableProperty] public partial bool HasPendingBackup { get; private set; }
    [ObservableProperty] public partial string PendingBackupMetaText { get; private set; } = "";
    [ObservableProperty] public partial string PendingBackupCountsText { get; private set; } = "";
    [ObservableProperty] public partial string PendingLocalPathsText { get; private set; } = "";
    [ObservableProperty] public partial string PendingDeviceIdsText { get; private set; } = "";
    [ObservableProperty] public partial string PendingReauthSummaryText { get; private set; } = "";
    [ObservableProperty] public partial string SelectedRestoreMode { get; set; } = RestoreModeMerge;
    [ObservableProperty] public partial string PostRestoreSummary { get; private set; } = "";
    [ObservableProperty] public partial bool HasPostRestoreChecklist { get; private set; }

    // Team Config (.octopus/team.json) export preview state
    [ObservableProperty] public partial bool IsExportingTeamConfig { get; private set; }
    [ObservableProperty] public partial bool HasPendingTeamExport { get; private set; }
    [ObservableProperty] public partial string PendingTeamExportPath { get; private set; } = "";
    [ObservableProperty] public partial string PendingTeamExportCountsText { get; private set; } = "";
    [ObservableProperty] public partial string PendingTeamExportWarningsText { get; private set; } = "";
    [ObservableProperty] public partial string PendingTeamExportJson { get; private set; } = "";

    public ObservableCollection<BackupReauthChecklistItem> PostRestoreChecklist { get; } = [];

    public bool HasBackupNotice => !string.IsNullOrEmpty(BackupNotice);
    public bool HasBackupError => !string.IsNullOrEmpty(BackupError);
    public bool HasPendingLocalPaths => !string.IsNullOrEmpty(PendingLocalPathsText);
    public bool HasPendingDeviceIds => !string.IsNullOrEmpty(PendingDeviceIdsText);
    public bool HasPendingReauth => !string.IsNullOrEmpty(PendingReauthSummaryText);
    public bool HasPendingTeamExportWarnings => !string.IsNullOrEmpty(PendingTeamExportWarningsText);
    public bool IsOverwriteRestoreMode => string.Equals(SelectedRestoreMode, RestoreModeOverwrite, StringComparison.Ordinal);
    public bool CanManageBackup => _backupService is not null && !IsBackupBusy;
    public bool CanExportTeamConfig => _teamConfig is not null && !IsExportingTeamConfig && _projects?.Current is { } p && ProjectLocation.IsOnThisComputer(p);

    public bool HasCacheDetail => !string.IsNullOrEmpty(CacheUsageDetail);
    public bool HasCacheNotice => !string.IsNullOrEmpty(CacheNotice);
    public bool CanClearCache => !IsClearingCache && !IsLoadingCacheUsage && (CacheDiskBytes > 0 || CacheMemoryBytes > 0);
    public string ClearCacheButtonText => AppLangResources.Get(IsClearingCache
        ? AppLangResourceKind.SettingsCacheClearing
        : AppLangResourceKind.SettingsCacheClear);

    /// <summary>Selected disk cache limit in MiB (string value for <c>arc:Select</c>, e.g. <c>"512"</c>).</summary>
    public string ImageCacheMaxMb
    {
        get
        {
            var current = _settings.Current.Cache.ImageCacheMaxMb;
            var best = CacheLimitMbOptions.OrderBy(v => Math.Abs(v - current)).First();
            return best.ToString(CultureInfo.InvariantCulture);
        }
        set
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb)) return;
            var clamped = Math.Clamp(mb, CacheSettings.MinImageCacheMaxMb, CacheSettings.MaxImageCacheMaxMb);
            if (clamped == _settings.Current.Cache.ImageCacheMaxMb) return;
            if (_imageCache is not null)
            {
                _ = ApplyCacheLimitAsync(clamped);
            }
            else
            {
                _settings.Update(s => s.Cache.ImageCacheMaxMb = clamped);
            }
            OnPropertyChanged();
        }
    }

    /// <summary>The tag of the current language, for example <c>zh-CN</c>.</summary>
    public string Language
    {
        get
        {
            var saved = _settings.Current.Appearance.Language;
            return LanguageTag.TryParse(saved, out var tag) ? tag.ToString() : ArcLanguage.Current.ToString();
        }
        set
        {
            if (string.IsNullOrEmpty(value) || value == Language || !LanguageTag.TryParse(value, out var tag))
            {
                return;
            }
            ArcLanguage.Set(tag);
            _settings.Update(s => s.Appearance.Language = tag.ToString());
            CloseActions = BuildCloseActions();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseAction));
            OnPropertyChanged(nameof(ClearCacheButtonText));
            _ = RefreshCacheUsageAsync();
        }
    }

    public bool LaunchAtLogin
    {
        get => _settings.Current.Startup.LaunchAtLogin;
        set
        {
            if (value == LaunchAtLogin)
            {
                return;
            }
            _settings.Update(s => s.Startup.LaunchAtLogin = value);
            if (_autoStart.IsSupported)
            {
                _autoStart.SetEnabled(value);
            }
            OnPropertyChanged();
        }
    }

    public bool StartInTray
    {
        get => _settings.Current.Startup.StartInTray;
        set
        {
            if (value == StartInTray)
            {
                return;
            }
            _settings.Update(s => s.Startup.StartInTray = value);
            OnPropertyChanged();
        }
    }

    public bool RestoreItemsOnStartup
    {
        get => _settings.Current.Terminal.RestoreItemsOnStartup;
        set
        {
            if (value == RestoreItemsOnStartup)
            {
                return;
            }
            _settings.Update(s => s.Terminal.RestoreItemsOnStartup = value);
            OnPropertyChanged();
        }
    }

    public bool ResumeAgentsOnRestart
    {
        get => _settings.Current.Terminal.ResumeAgentsOnRestart;
        set
        {
            if (value == ResumeAgentsOnRestart)
            {
                return;
            }
            _settings.Update(s => s.Terminal.ResumeAgentsOnRestart = value);
            OnPropertyChanged();
        }
    }

    public bool TrayEnabled
    {
        get => _settings.Current.Tray.Enabled;
        set
        {
            if (value == TrayEnabled)
            {
                return;
            }
            _settings.Update(s => s.Tray.Enabled = value);
            OnPropertyChanged();
        }
    }

    public bool CloseToTray
    {
        get => _settings.Current.Tray.EffectiveCloseAction() == TrayCloseActions.MinimizeToTray;
        set
        {
            if (value == CloseToTray)
            {
                return;
            }
            _settings.Update(s =>
            {
                s.Tray.CloseToTray = value;
                s.Tray.CloseAction = value ? TrayCloseActions.MinimizeToTray : TrayCloseActions.Quit;
            });
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseAction));
        }
    }

    public string CloseAction
    {
        get => _settings.Current.Tray.EffectiveCloseAction();
        set
        {
            if (value is not (TrayCloseActions.Ask or TrayCloseActions.MinimizeToTray or TrayCloseActions.Quit)
                || value == CloseAction)
            {
                return;
            }
            _settings.Update(s =>
            {
                s.Tray.CloseAction = value;
                s.Tray.CloseToTray = value == TrayCloseActions.MinimizeToTray;
            });
            OnPropertyChanged();
            OnPropertyChanged(nameof(CloseToTray));
        }
    }

    private static IReadOnlyList<SelectOption> BuildCloseActions() =>
    [
        new SelectOption(TrayCloseActions.Ask, AppLangResources.Get(AppLangResourceKind.SettingsTrayCloseAsk)),
        new SelectOption(TrayCloseActions.MinimizeToTray, AppLangResources.Get(AppLangResourceKind.SettingsTrayCloseMinimize)),
        new SelectOption(TrayCloseActions.Quit, AppLangResources.Get(AppLangResourceKind.SettingsTrayCloseQuit)),
    ];

    private static IReadOnlyList<SelectOption> BuildCacheLimits() =>
    [
        .. CacheLimitMbOptions.Select(mb => new SelectOption(
            mb.ToString(CultureInfo.InvariantCulture),
            mb >= 1024 ? $"{mb / 1024} GB" : $"{mb} MB")),
    ];

    partial void OnCacheUsageDetailChanged(string value) => OnPropertyChanged(nameof(HasCacheDetail));
    partial void OnCacheNoticeChanged(string? value) => OnPropertyChanged(nameof(HasCacheNotice));
    partial void OnCacheDiskBytesChanged(long value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnCacheMemoryBytesChanged(long value) => OnPropertyChanged(nameof(CanClearCache));
    partial void OnIsLoadingCacheUsageChanged(bool value) => OnPropertyChanged(nameof(CanClearCache));

    partial void OnIsClearingCacheChanged(bool value)
    {
        OnPropertyChanged(nameof(CanClearCache));
        OnPropertyChanged(nameof(ClearCacheButtonText));
    }

    partial void OnIsBackupBusyChanged(bool value) => OnPropertyChanged(nameof(CanManageBackup));
    partial void OnBackupNoticeChanged(string? value) => OnPropertyChanged(nameof(HasBackupNotice));
    partial void OnBackupErrorChanged(string? value) => OnPropertyChanged(nameof(HasBackupError));
    partial void OnPendingLocalPathsTextChanged(string value) => OnPropertyChanged(nameof(HasPendingLocalPaths));
    partial void OnPendingDeviceIdsTextChanged(string value) => OnPropertyChanged(nameof(HasPendingDeviceIds));
    partial void OnPendingReauthSummaryTextChanged(string value) => OnPropertyChanged(nameof(HasPendingReauth));
    partial void OnSelectedRestoreModeChanged(string value) => OnPropertyChanged(nameof(IsOverwriteRestoreMode));

    [RelayCommand]
    public async Task ExportBackupAsync()
    {
        if (_backupService is null || _pickers is null || IsBackupBusy) return;
        var suggested = $"octopus-backup-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        var path = await _pickers.SaveFileAsync(
            suggested,
            title: "Export Configuration Backup",
            defaultExtension: "zip",
            filters: [("Octopus Backup (*.zip)", ["*.zip"])]).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(path)) return;
        await ExportBackupToPathAsync(path).ConfigureAwait(false);
    }

    public async Task ExportBackupToPathAsync(string destinationPath)
    {
        if (_backupService is null || IsBackupBusy) return;
        await OnUiAsync(() =>
        {
            IsBackupBusy = true;
            BackupError = null;
            BackupNotice = null;
        }).ConfigureAwait(false);

        try
        {
            var result = await _backupService.ExportBackupAsync(destinationPath).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (!result.Success)
                {
                    BackupError = result.Error ?? "Failed to export backup.";
                    return;
                }
                var counts = result.Manifest?.Counts ?? new BackupSectionCounts();
                BackupNotice = $"Backup exported to {result.FilePath} ({FormatCountsSummary(counts)}; secrets and session histories excluded).";
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsBackupBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public async Task SelectBackupForImportAsync()
    {
        if (_backupService is null || _pickers is null || IsBackupBusy) return;
        var path = await _pickers.PickFileAsync(null).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(path)) return;
        await InspectBackupFileAsync(path).ConfigureAwait(false);
    }

    public async Task InspectBackupFileAsync(string archivePath)
    {
        if (_backupService is null || IsBackupBusy) return;
        await OnUiAsync(() =>
        {
            IsBackupBusy = true;
            BackupError = null;
            BackupNotice = null;
            HasPostRestoreChecklist = false;
            PostRestoreChecklist.Clear();
        }).ConfigureAwait(false);

        try
        {
            var inspection = await _backupService.InspectBackupAsync(archivePath).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (!inspection.IsValid)
                {
                    ClearPendingBackupLocked();
                    BackupError = inspection.ValidationError ?? "Invalid or corrupted backup archive.";
                    return;
                }

                PendingBackupPath = archivePath;
                HasPendingBackup = true;
                var createdText = inspection.CreatedAtUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "unknown";
                var deviceSuffix = string.IsNullOrWhiteSpace(inspection.SourceDeviceName) ? "" : $" • Source: {inspection.SourceDeviceName}";
                PendingBackupMetaText = $"Schema v{inspection.SchemaVersion} • Created {createdText}{deviceSuffix}";
                PendingBackupCountsText = FormatCountsSummary(inspection.Counts);
                PendingLocalPathsText = inspection.MachineLocalPaths.Count == 0
                    ? ""
                    : $"{inspection.MachineLocalPaths.Count} machine-local path(s) flagged for review: "
                      + string.Join(", ", inspection.MachineLocalPaths.Take(4).Select(p => p.Path))
                      + (inspection.MachineLocalPaths.Count > 4 ? $" (+{inspection.MachineLocalPaths.Count - 4} more)" : "");
                PendingDeviceIdsText = inspection.DeviceIds.Count == 0
                    ? ""
                    : $"{inspection.DeviceIds.Count} remote/SSH device reference(s): "
                      + string.Join(", ", inspection.DeviceIds.Select(d => d.DeviceKey).Distinct(StringComparer.Ordinal).Take(5));
                PendingReauthSummaryText = inspection.ReauthorizationItems.Count == 0
                    ? ""
                    : $"{inspection.ReauthorizationItems.Count} item(s) require re-authorization after restore (API keys, account logins, SSH/remote hosts, or connector tokens).";
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsBackupBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public async Task ConfirmRestoreAsync()
    {
        if (_backupService is null || IsBackupBusy || string.IsNullOrWhiteSpace(PendingBackupPath)) return;
        var archivePath = PendingBackupPath;
        var mode = string.Equals(SelectedRestoreMode, RestoreModeOverwrite, StringComparison.Ordinal)
            ? BackupRestoreMode.Overwrite
            : BackupRestoreMode.Merge;

        await OnUiAsync(() =>
        {
            IsBackupBusy = true;
            BackupError = null;
            BackupNotice = null;
        }).ConfigureAwait(false);

        try
        {
            var result = await _backupService.RestoreBackupAsync(archivePath, mode).ConfigureAwait(false);
            if (result.Success)
            {
                _agentCatalog?.Reload();
            }

            await OnUiAsync(() =>
            {
                if (!result.Success)
                {
                    BackupError = result.Error ?? "Failed to restore backup.";
                    return;
                }

                if (LanguageTag.TryParse(_settings.Current.Appearance.Language, out var tag))
                {
                    ArcLanguage.Set(tag);
                }
                CloseActions = BuildCloseActions();
                NotifyRestoredSettingsChanged();

                ClearPendingBackupLocked();
                PostRestoreChecklist.Clear();
                foreach (var item in result.ReauthorizationItems)
                {
                    PostRestoreChecklist.Add(new BackupReauthChecklistItem(item));
                }
                HasPostRestoreChecklist = PostRestoreChecklist.Count > 0;
                PostRestoreSummary = $"Restored in {(mode == BackupRestoreMode.Overwrite ? "Overwrite" : "Merge")} mode ({FormatCountsSummary(result.RestoredCounts)}).";
                BackupNotice = PostRestoreChecklist.Count > 0
                    ? $"{PostRestoreSummary} Complete the re-authorization checklist below."
                    : PostRestoreSummary;
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsBackupBusy = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public void CancelImport()
    {
        ClearPendingBackupLocked();
        BackupError = null;
    }

    partial void OnIsExportingTeamConfigChanged(bool value) => OnPropertyChanged(nameof(CanExportTeamConfig));
    partial void OnPendingTeamExportWarningsTextChanged(string value) => OnPropertyChanged(nameof(HasPendingTeamExportWarnings));

    [RelayCommand]
    public async Task PreviewTeamConfigExportAsync()
    {
        if (_teamConfig is null || IsExportingTeamConfig) return;
        var project = _projects?.Current;
        if (project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            BackupError = AppLangResources.Get(AppLangResourceKind.TeamConfigExportNoLocalProject);
            return;
        }

        IsExportingTeamConfig = true;
        BackupError = null;
        BackupNotice = null;
        try
        {
            var preview = await _teamConfig.PreviewExportAsync(project).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                PendingTeamExportPath = preview.TargetPath;
                PendingTeamExportCountsText = AppLangResources.Format(
                    AppLangResourceKind.TeamConfigExportCountsSummary,
                    preview.AgentDefaultCount,
                    preview.McpServerCount,
                    preview.RunConfigCount);
                PendingTeamExportWarningsText = preview.Warnings.Count > 0
                    ? string.Join('\n', preview.Warnings.Select(w => "• " + w.Message))
                    : "";
                PendingTeamExportJson = preview.PreviewJson;
                HasPendingTeamExport = true;
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsExportingTeamConfig = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public async Task ConfirmTeamConfigExportAsync()
    {
        if (_teamConfig is null || IsExportingTeamConfig) return;
        var project = _projects?.Current;
        if (project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            BackupError = AppLangResources.Get(AppLangResourceKind.TeamConfigExportNoLocalProject);
            return;
        }

        IsExportingTeamConfig = true;
        BackupError = null;
        BackupNotice = null;
        try
        {
            var result = await _teamConfig.ExportAsync(project).ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                if (!result.Success)
                {
                    BackupError = result.Error ?? "Failed to write .octopus/team.json.";
                    return;
                }
                HasPendingTeamExport = false;
                PendingTeamExportPath = "";
                PendingTeamExportCountsText = "";
                PendingTeamExportWarningsText = "";
                PendingTeamExportJson = "";
                BackupNotice = AppLangResources.Format(AppLangResourceKind.TeamConfigExportSuccess, result.TargetPath);
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsExportingTeamConfig = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public void CancelTeamConfigExport()
    {
        HasPendingTeamExport = false;
        PendingTeamExportPath = "";
        PendingTeamExportCountsText = "";
        PendingTeamExportWarningsText = "";
        PendingTeamExportJson = "";
    }

    [RelayCommand]
    public void DismissPostRestoreChecklist()
    {
        PostRestoreChecklist.Clear();
        HasPostRestoreChecklist = false;
        PostRestoreSummary = "";
    }

    private void ClearPendingBackupLocked()
    {
        PendingBackupPath = null;
        HasPendingBackup = false;
        PendingBackupMetaText = "";
        PendingBackupCountsText = "";
        PendingLocalPathsText = "";
        PendingDeviceIdsText = "";
        PendingReauthSummaryText = "";
    }

    private void NotifyRestoredSettingsChanged()
    {
        OnPropertyChanged(nameof(Language));
        OnPropertyChanged(nameof(LaunchAtLogin));
        OnPropertyChanged(nameof(StartInTray));
        OnPropertyChanged(nameof(RestoreItemsOnStartup));
        OnPropertyChanged(nameof(ResumeAgentsOnRestart));
        OnPropertyChanged(nameof(TrayEnabled));
        OnPropertyChanged(nameof(CloseToTray));
        OnPropertyChanged(nameof(CloseAction));
        OnPropertyChanged(nameof(ImageCacheMaxMb));
        OnPropertyChanged(nameof(ClearCacheButtonText));
    }

    private static string FormatCountsSummary(BackupSectionCounts counts)
    {
        var parts = new List<string>
        {
            $"{counts.Projects} projects",
            $"{counts.Providers} providers",
            $"{counts.Accounts} accounts",
            $"{counts.Bots} bots",
            $"{counts.BotGroups} bot groups",
            $"{counts.Sandboxes} sandboxes",
            $"{counts.Plugins} plugins",
            $"{counts.AgentDefinitions} custom agents",
            $"{counts.McpServers + counts.AcpMcpServers} MCP servers",
        };
        return string.Join(", ", parts);
    }

    [RelayCommand]
    public Task RefreshCacheUsageAsync()
    {
        if (_refreshTask is { IsCompleted: false } inflight) return inflight;
        var task = RefreshCacheUsageCoreAsync();
        _refreshTask = task;
        return task;
    }

    private async Task RefreshCacheUsageCoreAsync()
    {
        IsLoadingCacheUsage = true;
        try
        {
            if (_imageCache is null)
            {
                var limitBytes = _settings.Current.Cache.ImageCacheMaxMb * 1024L * 1024;
                await OnUiAsync(() => ApplyUsageSnapshot(new DesktopCacheUsage(0, 0, 0, limitBytes))).ConfigureAwait(false);
                return;
            }
            var usage = await _imageCache.GetUsageAsync().ConfigureAwait(false);
            await OnUiAsync(() => ApplyUsageSnapshot(usage)).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsLoadingCacheUsage = false).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public async Task ClearCacheAsync()
    {
        if (IsClearingCache || _imageCache is null) return;
        IsClearingCache = true;
        CacheNotice = null;
        try
        {
            await _imageCache.ClearCacheAsync().ConfigureAwait(false);
            var usage = await _imageCache.GetUsageAsync().ConfigureAwait(false);
            await OnUiAsync(() =>
            {
                ApplyUsageSnapshot(usage);
                CacheNotice = AppLangResources.Get(AppLangResourceKind.SettingsCacheCleared);
            }).ConfigureAwait(false);
        }
        finally
        {
            await OnUiAsync(() => IsClearingCache = false).ConfigureAwait(false);
        }
    }

    private async Task ApplyCacheLimitAsync(int maxMb)
    {
        if (_imageCache is null) return;
        await _imageCache.SetMaxDiskCacheMbAsync(maxMb).ConfigureAwait(false);
        var usage = await _imageCache.GetUsageAsync().ConfigureAwait(false);
        await OnUiAsync(() => ApplyUsageSnapshot(usage)).ConfigureAwait(false);
    }

    private void ApplyUsageSnapshot(DesktopCacheUsage usage)
    {
        CacheDiskBytes = usage.TotalDiskBytes;
        CacheMemoryBytes = usage.MemoryBytes;
        CacheUsageSummary = AppLangResources.Format(
            AppLangResourceKind.SettingsCacheUsageSummary,
            RemoteMarkdownImageUri.FormatBytes(usage.TotalDiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.MaxDiskBytes));
        CacheUsageDetail = AppLangResources.Format(
            AppLangResourceKind.SettingsCacheUsageDetail,
            RemoteMarkdownImageUri.FormatBytes(usage.MarkdownImageDiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.RemoteFileDiskBytes),
            RemoteMarkdownImageUri.FormatBytes(usage.MemoryBytes));
    }

    private static Task OnUiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }
}
