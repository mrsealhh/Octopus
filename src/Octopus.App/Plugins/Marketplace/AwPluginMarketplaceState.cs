using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using AwA.Arc;
using AwAUI.Platform;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Plugins.Live;
using Octopus.App.Runtime;
using Octopus.Core;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Manifests;
using Octopus.Plugins.Marketplace;
using Octopus.Plugins.Packages;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Plugins.Skills;
using Octopus.Plugins.Themes;
using Octopus.Storage;

namespace Octopus.App.Plugins.Marketplace;

/// <summary>One clickable category pill in the marketplace workspace filter bar.</summary>
public sealed record AwMarketplaceCategoryChip(
    string Key,
    string Label,
    int Count,
    bool IsSelected);

/// <summary>One declared or granted permission item rendered in a plugin's detail view.</summary>
public sealed record AwMarketplacePermissionItem(
    string Key,
    string Title,
    string RiskLabel,
    BadgeVariant RiskVariant,
    PermissionRisk Risk,
    string? Reason,
    bool IsOptional,
    bool IsGranted,
    bool CanToggle,
    PermissionRequest? Request);

/// <summary>One editable configuration field declared under <c>contributes.configuration</c>.</summary>
public sealed record AwMarketplaceConfigFieldItem(
    ConfigurationProperty Property,
    string Key,
    string Label,
    string? Description,
    ConfigurationType Type,
    IReadOnlyList<SelectOption> Options,
    bool BoolValue,
    double NumberValue,
    string StringValue,
    IReadOnlyList<string> ListValue,
    string? Error);

/// <summary>One summary row of what an installed plugin contributes (tabs, themes, commands, etc.).</summary>
public sealed record AwMarketplaceContributionItem(string Kind, string Names);

/// <summary>One AI coding agent target directory shown in the Plugin Authoring Skill installer modal.</summary>
public sealed record AwMarketplaceSkillTargetItem(
    string TargetId,
    string DisplayName,
    string ClientsNote,
    string ResolvedPath,
    bool IsCustom,
    bool IsSelected,
    string StatusLabel,
    BadgeVariant StatusVariant);

/// <summary>
/// Permission-review request presented before installing or upgrading a plugin that declares permissions
/// or escalates permissions relative to the currently installed version.
/// </summary>
public sealed record PluginInstallConsentRequest(
    string PluginId,
    string PluginName,
    string Version,
    string? PreviousVersion,
    bool IsUpgrade,
    bool IsPermissionEscalation,
    PermissionRisk HighestRisk,
    IReadOnlyList<AwMarketplacePermissionItem> RequestedPermissions,
    IReadOnlyList<AwMarketplacePermissionItem> NewlyAddedPermissions,
    PluginInstallConsent ConsentPlan);

/// <summary>
/// Unified view snapshot for a plugin from the local catalog, the remote marketplace, or both merged together.
/// </summary>
public sealed record AwMarketplacePluginItem(
    string Id,
    string Name,
    string Description,
    string Author,
    bool AuthorVerified,
    string Category,
    string CategoryLabel,
    string? IconName,
    string? InstalledVersion,
    string? LatestVersion,
    PluginSource? Source,
    bool IsBuiltin,
    bool IsInstalled,
    bool IsFromMarketplace,
    bool IsEnabled,
    bool CanToggle,
    bool CanUninstall,
    bool CanUpgrade,
    bool CanInstall,
    bool HasValidSha256,
    bool Featured,
    long Downloads,
    string DownloadsLabel,
    long PackageSize,
    string StatsSummary,
    string MetaSummary,
    DateTime? UpdatedAt,
    string? License,
    string? Homepage,
    string? Changelog,
    string? ReadmeMd,
    IReadOnlyList<string> Tags,
    PermissionRisk Risk,
    string RiskLabel,
    string RiskShortLabel,
    BadgeVariant RiskVariant,
    string StateLabel,
    BadgeVariant StateVariant,
    bool ShowStateBadge,
    bool ProvidesThemes,
    string? InstallLocation,
    string? LastError,
    string? Issues,
    IReadOnlyList<AwMarketplacePermissionItem> Permissions,
    IReadOnlyList<AwMarketplaceContributionItem> Contributions,
    IReadOnlyList<AwMarketplaceConfigFieldItem> ConfigFields,
    string CapabilitiesSummary,
    bool IsBusy)
{
    public string DisplayVersion =>
        !string.IsNullOrWhiteSpace(LatestVersion)
            ? $"v{LatestVersion}"
            : !string.IsNullOrWhiteSpace(InstalledVersion)
                ? $"v{InstalledVersion}"
                : "";

    public string AuthorLabel => AuthorVerified && !string.IsNullOrWhiteSpace(Author)
        ? $"{Author} ✓"
        : Author;

    public string IdentitySummary
    {
        get
        {
            var parts = new List<string> { Id };
            if (!string.IsNullOrWhiteSpace(Author))
            {
                parts.Add(Author);
            }

            if (!string.IsNullOrWhiteSpace(DisplayVersion))
            {
                parts.Add(DisplayVersion);
            }

            return string.Join(" · ", parts);
        }
    }

    public string Initials
    {
        get
        {
            var source = !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : Id;
            return source.Length == 0 ? "P" : source[..1].ToUpperInvariant();
        }
    }
}

/// <summary>
/// Full state and async action coordinator for the AwAUI Plugin Marketplace sidebar and workspace.
/// Backed by real <see cref="AwPluginRuntimeHost"/>, <see cref="PluginManager"/>, <see cref="IPluginCatalog"/>,
/// <see cref="IPluginStateStore"/>, <see cref="PluginMarketplaceClient"/>, <see cref="PluginInstaller"/>,
/// <see cref="PluginSkillInstaller"/>, <see cref="AwThemeService"/>, <see cref="ISettingsStore"/>, and <see cref="IAppPaths"/>.
/// </summary>
public sealed class AwPluginMarketplaceState : IDisposable
{
    public const string BuiltinDefaultUiKey = "__octopus_default__";
    public const string FollowUiTerminalKey = "__follow_ui__";
    public const string BuiltinDefaultTerminalKey = "__default__";
    public const int DefaultPageSize = 24;

    private static readonly (string Key, string Zh, string En)[] CategoryDefinitions =
    [
        ("all", "全部分类", "All"),
        ("channel", "频道", "Channels"),
        ("agent", "智能体", "Agents"),
        ("tool", "工具", "Utilities"),
        ("viewer", "查看器 / 编辑器", "Editors & Views"),
        ("terminal", "终端", "Terminal"),
        ("theme", "主题", "Themes"),
        ("workflow", "工作流", "Workflow"),
    ];

    private readonly AwPluginRuntimeHost? _runtimeHost;
    private readonly PluginManager? _manager;
    private readonly IPluginCatalog? _catalog;
    private readonly IPluginStateStore? _stateStore;
    private readonly AwThemeService? _themeService;
    private readonly ISettingsStore? _settings;
    private readonly IAppPaths? _appPaths;
    private readonly PluginPaths? _pluginPaths;
    private readonly AwPlatformServices? _platformServices;
    private readonly PluginMarketplaceClient _marketplaceClient;
    private readonly PluginInstaller? _installer;
    private readonly PluginSkillInstaller _skillInstaller;
    private readonly PluginConfigStore? _configStore;
    private readonly Func<string?>? _currentProjectRootProvider;

    private readonly List<MarketplaceCatalogEntry> _remoteEntries = [];
    private readonly ConcurrentDictionary<string, MarketplacePluginDetail> _detailCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _busyPluginIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _configErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _customSkillPaths = [];
    private readonly Dictionary<string, bool> _skillTargetSelection = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _consentGate = new();

    private CancellationTokenSource? _catalogRequestCts;
    private CancellationTokenSource? _detailRequestCts;
    private TaskCompletionSource<bool>? _pendingConsentTcs;
    private PluginInstallConsentRequest? _pendingInstallConsent;
    private int _catalogRequestEpoch;
    private int _marketPage = 1;
    private int _marketTotal;
    private bool _loadedRemoteOnce;
    private bool _disposed;

    private string _filterTab = "all";
    private string _searchQuery = "";
    private string _selectedCategory = "all";
    private string _sortOrder = "popular";
    private string? _selectedPluginId;
    private string _lightUiTheme = BuiltinDefaultUiKey;
    private string _darkUiTheme = BuiltinDefaultUiKey;
    private string _lightTerminalTheme = FollowUiTerminalKey;
    private string _darkTerminalTheme = FollowUiTerminalKey;
    private string? _themeProblem;

    private string _skillScopeKey = "global";
    private string _customSkillPath = "";

    private IReadOnlyList<AwMarketplacePluginItem> _allInstalled = [];
    private IReadOnlyList<AwMarketplacePluginItem> _filteredInstalled = [];
    private IReadOnlyList<AwMarketplacePluginItem> _allMarketplace = [];
    private IReadOnlyList<AwMarketplacePluginItem> _filteredMarketplace = [];
    private IReadOnlyList<AwMarketplacePluginItem> _featuredPlugins = [];
    private IReadOnlyList<AwMarketplaceCategoryChip> _categoryChips = [];
    private IReadOnlyList<SelectOption> _lightUiThemeOptions = [];
    private IReadOnlyList<SelectOption> _darkUiThemeOptions = [];
    private IReadOnlyList<SelectOption> _lightTerminalThemeOptions = [];
    private IReadOnlyList<SelectOption> _darkTerminalThemeOptions = [];
    private IReadOnlyList<AwMarketplaceSkillTargetItem> _skillTargets = [];

    public AwPluginMarketplaceState(
        AwPluginRuntimeHost? runtimeHost = null,
        PluginManager? manager = null,
        IPluginCatalog? catalog = null,
        IPluginStateStore? stateStore = null,
        AwThemeService? themeService = null,
        ISettingsStore? settings = null,
        IAppPaths? appPaths = null,
        AwPlatformServices? platformServices = null,
        PluginMarketplaceClient? marketplaceClient = null,
        PluginInstaller? installer = null,
        PluginSkillInstaller? skillInstaller = null,
        PluginConfigStore? configStore = null,
        Func<string?>? currentProjectRootProvider = null)
    {
        _runtimeHost = runtimeHost ?? ResolveFromHost<AwPluginRuntimeHost>();
        _manager = manager ?? _runtimeHost?.Manager ?? ResolveFromHost<PluginManager>();
        _catalog = catalog ?? _runtimeHost?.Catalog ?? ResolveFromHost<IPluginCatalog>();
        _stateStore = stateStore ?? _runtimeHost?.StateStore ?? ResolveFromHost<IPluginStateStore>();
        _themeService = themeService ?? _runtimeHost?.ThemeService ?? ResolveFromHost<AwThemeService>();
        _settings = settings ?? ResolveFromHost<ISettingsStore>();
        _appPaths = appPaths ?? ResolveFromHost<IAppPaths>();
        _platformServices = platformServices ?? ResolveFromHost<AwPlatformServices>();
        _currentProjectRootProvider = currentProjectRootProvider;

        _pluginPaths = _runtimeHost?.Paths
            ?? _manager?.Paths
            ?? (_appPaths is not null ? new PluginPaths(_appPaths) : null);

        _configStore = configStore
            ?? _runtimeHost?.ConfigStore
            ?? (_pluginPaths is not null ? new PluginConfigStore(_pluginPaths) : null);

        _marketplaceClient = marketplaceClient ?? new PluginMarketplaceClient();
        _installer = installer ?? (_pluginPaths is not null ? new PluginInstaller(_pluginPaths, _runtimeHost?.HostInfo) : null);
        _skillInstaller = skillInstaller ?? new PluginSkillInstaller(ResolveBuiltinSkillDirectory(), userHomeDirectory: ResolveUserHomeDirectory());

        _catalog?.Changed += OnExternalStoreChanged;
        _stateStore?.Changed += OnExternalStoreChanged;
        _manager?.HostChanged += OnHostChanged;

        if (_runtimeHost?.Themes is { } themesHost)
        {
            themesHost.Changed += OnThemesChanged;
        }

        AppLangResources.LanguageChanged += OnLanguageChanged;

        RebuildThemeChoices();
        RebuildSnapshots();
        RebuildSkillTargets();
    }

    /// <summary>Creates a marketplace state wired directly to the live desktop <see cref="AwWorkbenchRuntime"/>.</summary>
    public static AwPluginMarketplaceState FromRuntime(AwWorkbenchRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return new AwPluginMarketplaceState(
            runtimeHost: runtime.PluginHost,
            themeService: runtime.ThemeService,
            settings: runtime.Settings,
            platformServices: runtime.PlatformServices,
            currentProjectRootProvider: () => runtime.ProjectService.Current?.Path);
    }

    public event EventHandler? Changed;

    public int Revision { get; private set; }

    public int PageSize { get; set; } = DefaultPageSize;

    public bool IsLoading { get; private set; }

    public bool IsLoadingMore { get; private set; }

    public bool HasMoreMarketItems { get; private set; }

    public bool HasLoadedRemoteOnce => _loadedRemoteOnce;

    public string? MarketError { get; private set; }

    public bool HasMarketError => !string.IsNullOrWhiteSpace(MarketError);

    public string? NoticeMessage { get; private set; }

    public AlertTone NoticeTone { get; private set; } = AlertTone.Info;

    public bool HasNotice => !string.IsNullOrWhiteSpace(NoticeMessage);

    public bool IsDetailLoading { get; private set; }

    /// <summary>
    /// Optional programmatic permission consent hook invoked before committing a staged install or upgrade
    /// that requests permissions or escalates permissions relative to the installed version.
    /// When unset, an inline consent review request is published via <see cref="PendingInstallConsent"/>.
    /// </summary>
    public Func<PluginInstallConsentRequest, Task<bool>>? ConfirmInstallConsentAsync { get; set; }

    public PluginInstallConsentRequest? PendingInstallConsent => Volatile.Read(ref _pendingInstallConsent);

    public bool HasPendingInstallConsent => PendingInstallConsent is not null;

    public void ApprovePendingInstallConsent() => ResolvePendingInstallConsent(approved: true);

    public void CancelPendingInstallConsent() => ResolvePendingInstallConsent(approved: false);

    public string FilterTab
    {
        get => _filterTab;
        set
        {
            var normalized = NormalizeFilterTab(value);
            if (string.Equals(_filterTab, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _filterTab = normalized;
            NotifyChanged();
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            var next = value ?? "";
            if (string.Equals(_searchQuery, next, StringComparison.Ordinal))
            {
                return;
            }

            _searchQuery = next;
            RebuildSnapshots();
            NotifyChanged();
        }
    }

    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            var normalized = NormalizeCategoryKey(value);
            if (string.Equals(_selectedCategory, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _selectedCategory = normalized;
            RebuildSnapshots();
            NotifyChanged();
            if (_loadedRemoteOnce)
            {
                _ = LoadCatalogAsync();
            }
        }
    }

    public string SortOrder
    {
        get => _sortOrder;
        set
        {
            var normalized = NormalizeSortOrder(value);
            if (string.Equals(_sortOrder, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _sortOrder = normalized;
            RebuildSnapshots();
            NotifyChanged();
            if (_loadedRemoteOnce)
            {
                _ = LoadCatalogAsync();
            }
        }
    }

    public string? SelectedPluginId
    {
        get => _selectedPluginId;
        set => SelectPlugin(value);
    }

    public AwMarketplacePluginItem? SelectedPlugin
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_selectedPluginId))
            {
                return null;
            }

            var match = _allMarketplace.FirstOrDefault(p => string.Equals(p.Id, _selectedPluginId, StringComparison.OrdinalIgnoreCase))
                ?? _allInstalled.FirstOrDefault(p => string.Equals(p.Id, _selectedPluginId, StringComparison.OrdinalIgnoreCase));
            return match;
        }
    }

    public bool HasSelectedPlugin => SelectedPlugin is not null;

    public int InstalledCount => _allInstalled.Count;

    public int MarketTotalCount => Math.Max(_marketTotal, _allMarketplace.Count);

    public int UpgradeCount => _allMarketplace.Count(static p => p.CanUpgrade);

    public bool HasUpgrades => UpgradeCount > 0;

    public bool ShowInstalledSection =>
        (_filterTab is "all" or "installed") && _filteredInstalled.Count > 0;

    public bool ShowInstalledEmpty =>
        _filterTab == "installed" && _filteredInstalled.Count == 0;

    public bool ShowMarketplaceSection =>
        _filterTab is "all" or "marketplace";

    public bool ShowFeaturedSection =>
        _featuredPlugins.Count > 0
        && string.Equals(_selectedCategory, "all", StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrWhiteSpace(_searchQuery);

    public bool HasActiveFilters =>
        !string.Equals(_selectedCategory, "all", StringComparison.OrdinalIgnoreCase)
        || !string.IsNullOrWhiteSpace(_searchQuery);

    public IReadOnlyList<AwMarketplacePluginItem> InstalledPlugins => _allInstalled;

    public IReadOnlyList<AwMarketplacePluginItem> FilteredInstalledPlugins => _filteredInstalled;

    public IReadOnlyList<AwMarketplacePluginItem> MarketplacePlugins => _allMarketplace;

    public IReadOnlyList<AwMarketplacePluginItem> FilteredMarketplacePlugins => _filteredMarketplace;

    public IReadOnlyList<AwMarketplacePluginItem> FeaturedPlugins => _featuredPlugins;

    public IReadOnlyList<AwMarketplaceCategoryChip> CategoryChips => _categoryChips;

    public IReadOnlyList<SelectOption> SortOptions =>
    [
        new("popular", Bi("按热度排序", "Popular")),
        new("recent", Bi("按最新排序", "Recently updated")),
        new("name", Bi("按名称排序", "Name A-Z")),
    ];

    public string MarketCountLabel => _marketTotal > _filteredMarketplace.Count
        ? Bi($"已显示 {_filteredMarketplace.Count} / {_marketTotal} 项", $"{_filteredMarketplace.Count} / {_marketTotal} plugins")
        : Bi($"共 {_filteredMarketplace.Count} 项", $"{_filteredMarketplace.Count} plugins");

    // ── Color Themes (4 live selections) ──────────────────────────────────────

    public bool HasThemes => _lightUiThemeOptions.Count > 1 || _darkUiThemeOptions.Count > 1;

    public IReadOnlyList<SelectOption> LightUiThemeOptions => _lightUiThemeOptions;

    public IReadOnlyList<SelectOption> DarkUiThemeOptions => _darkUiThemeOptions;

    public IReadOnlyList<SelectOption> LightTerminalThemeOptions => _lightTerminalThemeOptions;

    public IReadOnlyList<SelectOption> DarkTerminalThemeOptions => _darkTerminalThemeOptions;

    public string? ThemeProblem => _themeProblem;

    public bool HasThemeProblem => !string.IsNullOrWhiteSpace(_themeProblem);

    public string LightUiTheme
    {
        get => _lightUiTheme;
        set
        {
            var next = value ?? "";
            if (string.Equals(_lightUiTheme, next, StringComparison.Ordinal))
            {
                return;
            }

            _lightUiTheme = next;
            ApplyUiThemeSelection(ThemeAppearance.Light, next);
            NotifyChanged();
        }
    }

    public string DarkUiTheme
    {
        get => _darkUiTheme;
        set
        {
            var next = value ?? "";
            if (string.Equals(_darkUiTheme, next, StringComparison.Ordinal))
            {
                return;
            }

            _darkUiTheme = next;
            ApplyUiThemeSelection(ThemeAppearance.Dark, next);
            NotifyChanged();
        }
    }

    public string LightTerminalTheme
    {
        get => _lightTerminalTheme;
        set
        {
            var next = value ?? "";
            if (string.Equals(_lightTerminalTheme, next, StringComparison.Ordinal))
            {
                return;
            }

            _lightTerminalTheme = next;
            ApplyTerminalThemeSelection(ThemeAppearance.Light, next);
            NotifyChanged();
        }
    }

    public string DarkTerminalTheme
    {
        get => _darkTerminalTheme;
        set
        {
            var next = value ?? "";
            if (string.Equals(_darkTerminalTheme, next, StringComparison.Ordinal))
            {
                return;
            }

            _darkTerminalTheme = next;
            ApplyTerminalThemeSelection(ThemeAppearance.Dark, next);
            NotifyChanged();
        }
    }

    // ── Skill Authoring Modal State ───────────────────────────────────────────

    public bool IsSkillModalOpen { get; private set; }

    public bool IsSkillInstalling { get; private set; }

    public string? SkillInstallSummary { get; private set; }

    public bool HasSkillSummary => !string.IsNullOrWhiteSpace(SkillInstallSummary);

    public bool HasCurrentProject => !string.IsNullOrWhiteSpace(_currentProjectRootProvider?.Invoke());

    public string SkillScopeKey
    {
        get => _skillScopeKey;
        set
        {
            var next = string.Equals(value, "project", StringComparison.OrdinalIgnoreCase) && HasCurrentProject
                ? "project"
                : "global";
            if (string.Equals(_skillScopeKey, next, StringComparison.Ordinal))
            {
                return;
            }

            _skillScopeKey = next;
            RebuildSkillTargets();
            NotifyChanged();
        }
    }

    public string CustomSkillPath
    {
        get => _customSkillPath;
        set
        {
            var next = value ?? "";
            if (string.Equals(_customSkillPath, next, StringComparison.Ordinal))
            {
                return;
            }

            _customSkillPath = next;
            NotifyChanged();
        }
    }

    public IReadOnlyList<AwMarketplaceSkillTargetItem> SkillTargets => _skillTargets;

    public int SelectedSkillTargetCount => _skillTargets.Count(static t => t.IsSelected);

    // ── Catalog Loading & Filtering ───────────────────────────────────────────

    public void EnsureLoaded()
    {
        if (!_loadedRemoteOnce && !IsLoading)
        {
            _ = LoadCatalogAsync();
        }
    }

    public void RefreshInstalled()
    {
        _catalog?.Refresh();
        _manager?.SyncHosts();
        RebuildThemeChoices();
        RebuildSnapshots();
        NotifyChanged();
    }

    public Task LoadCatalogAsync(CancellationToken cancellationToken = default) =>
        FetchMarketplacePageAsync(page: 1, append: false, cancellationToken);

    public Task LoadMoreAsync(CancellationToken cancellationToken = default) =>
        FetchMarketplacePageAsync(page: _marketPage + 1, append: true, cancellationToken);

    public void SelectPlugin(string? pluginId)
    {
        var normalized = string.IsNullOrWhiteSpace(pluginId) ? null : pluginId.Trim();
        if (string.Equals(_selectedPluginId, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _selectedPluginId = normalized;
        NotifyChanged();

        if (normalized is not null
            && _remoteEntries.Any(e => string.Equals(e.Plugin.Id, normalized, StringComparison.OrdinalIgnoreCase))
            && !_detailCache.ContainsKey(normalized))
        {
            _ = FetchPluginDetailAsync(normalized);
        }
    }

    public void ClearSelection() => SelectPlugin(null);

    public void ResetFilters()
    {
        var hadRemoteDiff = !string.Equals(_selectedCategory, "all", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(_searchQuery);
        _searchQuery = "";
        _selectedCategory = "all";
        RebuildSnapshots();
        NotifyChanged();

        if (hadRemoteDiff && _loadedRemoteOnce)
        {
            _ = LoadCatalogAsync();
        }
    }

    public void DismissNotice()
    {
        if (NoticeMessage is null)
        {
            return;
        }

        NoticeMessage = null;
        NotifyChanged();
    }

    // ── Plugin Install / Update / Uninstall / Enable / Reload ─────────────────

    public Task InstallPluginAsync(
        string id,
        CancellationToken cancellationToken = default,
        bool autoApproveConsent = false) =>
        InstallOrUpdateFromMarketplaceAsync(id, isUpdateHint: false, cancellationToken, autoApproveConsent);

    public Task UpdatePluginAsync(
        string id,
        CancellationToken cancellationToken = default,
        bool autoApproveConsent = false) =>
        InstallOrUpdateFromMarketplaceAsync(id, isUpdateHint: true, cancellationToken, autoApproveConsent);

    public async Task UninstallPluginAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        var displayName = FindPluginName(id);
        _busyPluginIds[id] = 0;
        NotifyChanged();
        try
        {
            if (_runtimeHost is not null)
            {
                await _runtimeHost.SetPluginEnabledAsync(id, enabled: false, cancellationToken).ConfigureAwait(false);
            }
            else if (_manager is not null)
            {
                await _manager.SetEnabledAsync(id, enabled: false).ConfigureAwait(false);
            }

            _installer?.Uninstall(id, removeData: true);
            _stateStore?.Update(d => d.Plugins.Remove(id));
            _catalog?.Refresh();
            _manager?.SyncHosts();
            _runtimeHost?.Themes.Apply();

            if (string.Equals(_selectedPluginId, id, StringComparison.OrdinalIgnoreCase)
                && !_remoteEntries.Any(e => string.Equals(e.Plugin.Id, id, StringComparison.OrdinalIgnoreCase)))
            {
                _selectedPluginId = null;
            }

            SetNotice(Bi($"已卸载 {displayName}。", $"{displayName} was uninstalled."), AlertTone.Success);
            RebuildThemeChoices();
            RebuildSnapshots();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetNotice(Bi($"卸载失败：{ex.Message}", $"Uninstall failed: {ex.Message}"), AlertTone.Danger);
        }
        finally
        {
            _busyPluginIds.TryRemove(id, out _);
            NotifyChanged();
        }
    }

    public async Task TogglePluginEnabledAsync(string id, bool? enabled = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        var current = _allInstalled.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        var targetEnabled = enabled ?? !(current?.IsEnabled ?? false);

        _busyPluginIds[id] = 0;
        NotifyChanged();
        try
        {
            if (_runtimeHost is not null)
            {
                await _runtimeHost.SetPluginEnabledAsync(id, targetEnabled, cancellationToken).ConfigureAwait(false);
            }
            else if (_manager is not null)
            {
                await _manager.SetEnabledAsync(id, targetEnabled).ConfigureAwait(false);
            }
            else if (_stateStore is not null)
            {
                _stateStore.Update(doc =>
                {
                    if (!doc.Plugins.TryGetValue(id, out var rec))
                    {
                        rec = new PluginRecord();
                        doc.Plugins[id] = rec;
                    }

                    rec.Enabled = targetEnabled;
                });
                _catalog?.Refresh();
            }

            RebuildThemeChoices();
            RebuildSnapshots();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetNotice(Bi($"切换插件状态失败：{ex.Message}", $"Could not update plugin state: {ex.Message}"), AlertTone.Danger);
        }
        finally
        {
            _busyPluginIds.TryRemove(id, out _);
            NotifyChanged();
        }
    }

    public async Task ReloadPluginAsync(string id, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(id) || _manager is null)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _busyPluginIds[id] = 0;
        NotifyChanged();
        try
        {
            await _manager.ReloadAsync(id).ConfigureAwait(false);
            _runtimeHost?.Themes.Apply();
            RebuildThemeChoices();
            RebuildSnapshots();
            SetNotice(Bi($"已重新加载 {FindPluginName(id)}。", $"Reloaded {FindPluginName(id)}."), AlertTone.Info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetNotice(Bi($"重新加载失败：{ex.Message}", $"Reload failed: {ex.Message}"), AlertTone.Danger);
        }
        finally
        {
            _busyPluginIds.TryRemove(id, out _);
            NotifyChanged();
        }
    }

    public async Task<bool> PickAndInstallFromFileAsync(
        Func<Task<string?>>? customPicker = null,
        CancellationToken cancellationToken = default)
    {
        string? path = null;
        if (customPicker is not null)
        {
            path = await customPicker().ConfigureAwait(false);
        }
        else if (_platformServices?.StoragePicker is { IsSupported: true } picker)
        {
            var picked = await picker.OpenFileAsync(
                new FilePickerOptions
                {
                    Title = Bi("选择插件包", "Choose a plugin package"),
                    FileTypes =
                    {
                        new FilePickerFileType(Bi("插件包", "Plugin package"))
                        {
                            Patterns = { "*.octoplugin", "*.zip", "*.octopus-plugin" },
                        },
                    },
                },
                cancellationToken).ConfigureAwait(false);
            path = picked?.Path;
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        return await InstallFromFileAsync(path, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> InstallFromFileAsync(
        string path,
        CancellationToken cancellationToken = default,
        bool autoApproveConsent = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (_installer is null)
        {
            SetNotice(Bi("当前运行环境不支持安装本地插件包。", "Local package installation is unavailable in this environment."), AlertTone.Warning);
            NotifyChanged();
            return false;
        }

        StagedPlugin staged;
        try
        {
            staged = await Task.Run(() => _installer.Stage(path), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PluginPackageException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            SetNotice(Bi($"无法读取插件包：{ex.Message}", $"Could not read package: {ex.Message}"), AlertTone.Danger);
            NotifyChanged();
            return false;
        }

        if (!staged.CanInstall || staged.Manifest is not { } manifest)
        {
            _installer.Discard(staged);
            if (staged.IncompatibilityReason is { } incompatible)
            {
                SetNotice(Bi($"插件与当前插件引擎不兼容：{incompatible}", $"Incompatible plugin: {incompatible}"), AlertTone.Danger);
            }
            else
            {
                var detail = string.Join("; ", staged.Result.Errors.Select(static i => i.ToString()));
                SetNotice(Bi($"插件包无效：{detail}", $"Invalid package: {detail}"), AlertTone.Danger);
            }

            NotifyChanged();
            return false;
        }

        var id = manifest.Id;
        _busyPluginIds[id] = 0;
        NotifyChanged();
        try
        {
            var committed = await CommitStagedInstallAsync(staged, cancellationToken, autoApproveConsent).ConfigureAwait(false);
            if (!committed)
            {
                SetNotice(
                    Bi($"已取消安装 {manifest.Name}。", $"Cancelled installing {manifest.Name}."),
                    AlertTone.Info);
                return false;
            }

            var verb = staged.IsUpgrade ? Bi("升级", "Upgraded") : Bi("安装", "Installed");
            SetNotice(
                Bi($"已{verb} {manifest.Name} v{manifest.Version}。", $"{verb} {manifest.Name} v{manifest.Version}."),
                AlertTone.Success);
            RebuildThemeChoices();
            RebuildSnapshots();
            return true;
        }
        catch (Exception ex) when (ex is PluginPackageException or IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            _installer.Discard(staged);
            SetNotice(Bi($"安装失败：{ex.Message}", $"Install failed: {ex.Message}"), AlertTone.Danger);
            return false;
        }
        finally
        {
            _busyPluginIds.TryRemove(id, out _);
            NotifyChanged();
        }
    }

    // ── Permissions & Configuration Editing ───────────────────────────────────

    public void SetPermissionGranted(string pluginId, PermissionRequest request, bool granted)
    {
        if (_stateStore is null || _catalog is null)
        {
            return;
        }

        var package = _catalog.Find(pluginId);
        if (package?.Manifest is not { } manifest)
        {
            return;
        }

        _stateStore.Update(doc =>
        {
            var record = doc.Find(pluginId)
                ?? (doc.Plugins[pluginId] = new PluginRecord
                {
                    Enabled = package.Status == PluginStatus.Enabled,
                    Source = package.Source,
                    Version = manifest.Version,
                });
            PluginGrants.SetGrant(record, manifest, request, granted, package.Source);
        });

        RebuildSnapshots();
        NotifyChanged();
    }

    public void SetConfigBool(string pluginId, string key, bool value) =>
        WriteConfigValue(pluginId, key, JsonValue.Create(value));

    public void SetConfigNumber(string pluginId, string key, double value) =>
        WriteConfigValue(pluginId, key, double.IsFinite(value) ? JsonValue.Create(value) : JsonValue.Create(0.0));

    public void SetConfigString(string pluginId, string key, string value)
    {
        var package = _catalog?.Find(pluginId);
        var prop = package?.Manifest?.Contributes.Configuration.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.Ordinal));
        JsonNode? node = prop?.Type == ConfigurationType.Command && string.IsNullOrWhiteSpace(value)
            ? null
            : JsonValue.Create(value);
        WriteConfigValue(pluginId, key, node);
    }

    public void SetConfigList(string pluginId, string key, IReadOnlyList<string> values)
    {
        var arr = new JsonArray();
        foreach (var item in values)
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                arr.Add((JsonNode)JsonValue.Create(item.Trim()));
            }
        }

        WriteConfigValue(pluginId, key, arr);
    }

    public string GetPluginLogText(string pluginId)
    {
        var host = _manager?.Find(pluginId);
        if (host is null || host.Log.Count == 0)
        {
            return Bi("还没有日志。", "Nothing logged yet.");
        }

        return string.Join(
            "\n",
            host.Log.TakeLast(300).Select(static l => $"{l.Time:HH:mm:ss} {l.Level.ToString().ToUpperInvariant(),-5} {l.Text}"));
    }

    // ── Helper Actions (Folder, Web Marketplace, Authoring Skill) ─────────────

    public void OpenPluginsFolder() => _ = OpenPluginsFolderAsync();

    public Task OpenPluginsFolderAsync(CancellationToken cancellationToken = default)
    {
        var dir = _pluginPaths?.PluginsDirectory
            ?? (_appPaths is not null ? Path.Combine(_appPaths.DataDirectory, "plugins") : null);
        if (string.IsNullOrWhiteSpace(dir))
        {
            return Task.CompletedTask;
        }

        return OpenDirectoryAsync(dir, cancellationToken);
    }

    public void OpenPluginDataFolder(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || _pluginPaths is null)
        {
            return;
        }

        _ = OpenDirectoryAsync(_pluginPaths.FilesDirectoryOf(pluginId));
    }

    public void OpenWebMarketplace() => _ = OpenWebMarketplaceAsync();

    public Task OpenWebMarketplaceAsync(CancellationToken cancellationToken = default) =>
        OpenExternalUrlAsync($"{ActiveServerEndpoint().ServerUrl}/plugins", cancellationToken);

    public async Task OpenExternalUrlAsync(string? url, CancellationToken cancellationToken = default)
    {
        if (!MarketplaceEndpointPolicy.TryValidateExternalUrl(url, out var uri, trustedServerUrl: ConfiguredRelayUrl()) || uri is null)
        {
            return;
        }

        if (_platformServices?.Launcher is { IsSupported: true } launcher)
        {
            await launcher.LaunchUriAsync(uri, cancellationToken).ConfigureAwait(false);
            return;
        }

        TryShellOpen(uri.AbsoluteUri);
    }

    public void OpenSkillModal()
    {
        SkillInstallSummary = null;
        RebuildSkillTargets();
        IsSkillModalOpen = true;
        NotifyChanged();
    }

    public void CloseSkillModal()
    {
        if (!IsSkillModalOpen)
        {
            return;
        }

        IsSkillModalOpen = false;
        NotifyChanged();
    }

    public void ToggleSkillTarget(string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        var existing = _skillTargets.FirstOrDefault(t => string.Equals(t.TargetId, targetId, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            return;
        }

        _skillTargetSelection[targetId] = !existing.IsSelected;
        RebuildSkillTargets();
        NotifyChanged();
    }

    public void AddCustomSkillTarget(string rawPath)
    {
        var trimmed = rawPath.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        var resolved = _skillInstaller.ResolveTargetPath(trimmed, CurrentSkillScope(), _currentProjectRootProvider?.Invoke());
        if (!_customSkillPaths.Contains(resolved, StringComparer.OrdinalIgnoreCase))
        {
            _customSkillPaths.Add(resolved);
        }

        _skillTargetSelection[resolved] = true;
        _customSkillPath = "";
        RebuildSkillTargets();
        NotifyChanged();
    }

    public void ResetSkillDefaults()
    {
        _customSkillPaths.Clear();
        _skillTargetSelection.Clear();
        SkillInstallSummary = null;
        RebuildSkillTargets();
        NotifyChanged();
    }

    public async Task<SkillInstallBatchResult?> InstallPluginAuthoringSkillAsync(
        IReadOnlyList<string>? targetIds = null,
        SkillInstallScope? scope = null,
        CancellationToken cancellationToken = default)
    {
        var selected = targetIds is { Count: > 0 }
            ? targetIds
            : _skillTargets.Where(static t => t.IsSelected).Select(static t => t.TargetId).ToList();
        if (selected.Count == 0)
        {
            SetNotice(Bi("请至少勾选一个目标 Agent 目录。", "Select at least one target Agent directory."), AlertTone.Warning);
            NotifyChanged();
            return null;
        }

        IsSkillInstalling = true;
        NotifyChanged();
        try
        {
            var (serverUrl, isConfigured) = ActiveServerEndpoint();
            var effectiveScope = scope ?? CurrentSkillScope();
            var result = await _skillInstaller.InstallOverwriteAsync(
                selected,
                effectiveScope,
                projectRoot: _currentProjectRootProvider?.Invoke(),
                serverBaseUrl: serverUrl,
                cancellationToken: cancellationToken,
                trustConfiguredServer: isConfigured).ConfigureAwait(false);

            var lines = result.Results.Select(r =>
            {
                if (!r.Succeeded)
                {
                    return $"✕ {r.TargetPath}: {r.Error}";
                }

                var verb = r.PreviousVersion is null
                    ? Bi("已安装", "installed")
                    : Bi($"已覆盖旧版 v{r.PreviousVersion}", $"overwrote v{r.PreviousVersion}");
                return $"✓ {r.TargetPath} ({verb} → v{r.InstalledVersion})";
            });
            SkillInstallSummary = string.Join("\n", lines);
            RebuildSkillTargets();

            var srcLabel = string.Equals(result.Source, "server", StringComparison.OrdinalIgnoreCase)
                ? Bi("在线最新", "server latest")
                : Bi("本地内置", "built-in");
            SetNotice(
                Bi(
                    $"已覆盖安装 octopus-plugin Skill v{result.SkillVersion}（{srcLabel}）至 {result.SucceededCount}/{result.Results.Count} 个 Agent 目录。",
                    $"Installed octopus-plugin Skill v{result.SkillVersion} ({srcLabel}) to {result.SucceededCount}/{result.Results.Count} agent directories."),
                result.FailedCount == 0 ? AlertTone.Success : AlertTone.Warning);
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            SetNotice(Bi($"安装 Skill 失败：{ex.Message}", $"Skill install failed: {ex.Message}"), AlertTone.Danger);
            return null;
        }
        finally
        {
            IsSkillInstalling = false;
            NotifyChanged();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelAndDispose(ref _catalogRequestCts);
        CancelAndDispose(ref _detailRequestCts);

        TaskCompletionSource<bool>? pendingConsent;
        lock (_consentGate)
        {
            pendingConsent = _pendingConsentTcs;
            _pendingConsentTcs = null;
            _pendingInstallConsent = null;
        }

        pendingConsent?.TrySetResult(false);

        _catalog?.Changed -= OnExternalStoreChanged;
        _stateStore?.Changed -= OnExternalStoreChanged;
        _manager?.HostChanged -= OnHostChanged;

        if (_runtimeHost?.Themes is { } themesHost)
        {
            themesHost.Changed -= OnThemesChanged;
        }

        AppLangResources.LanguageChanged -= OnLanguageChanged;
    }

    // ── Private Implementation ────────────────────────────────────────────────

    private async Task FetchMarketplacePageAsync(int page, bool append, CancellationToken cancellationToken)
    {
        if (append && (IsLoading || IsLoadingMore || !HasMoreMarketItems))
        {
            return;
        }

        // Always refresh local installed catalog immediately so local plugins are visible even offline.
        RebuildThemeChoices();
        RebuildSnapshots();

        _loadedRemoteOnce = true;
        var epoch = Interlocked.Increment(ref _catalogRequestEpoch);
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previous = Interlocked.Exchange(ref _catalogRequestCts, linkedCts);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            previous.Dispose();
        }

        var ct = linkedCts.Token;
        if (append)
        {
            IsLoadingMore = true;
        }
        else
        {
            IsLoading = true;
            IsLoadingMore = false;
        }

        MarketError = null;
        NotifyChanged();

        try
        {
            var (serverUrl, isConfigured) = ActiveServerEndpoint();
            var query = string.IsNullOrWhiteSpace(_searchQuery) ? null : _searchQuery.Trim();
            var serverCategory = ToServerCategory(_selectedCategory);
            var serverSort = ToServerSort(_sortOrder);

            var catalogPage = await _marketplaceClient.SearchAsync(
                serverUrl,
                query: query,
                category: serverCategory,
                sort: serverSort,
                apiVersion: PluginApi.CurrentVersion,
                cancellationToken: ct,
                trustConfiguredServer: isConfigured,
                engineVersion: PluginApi.CurrentEngineVersion.ToString(),
                page: page,
                pageSize: PageSize).ConfigureAwait(false);

            if (epoch != Volatile.Read(ref _catalogRequestEpoch) || ct.IsCancellationRequested)
            {
                return;
            }

            if (!append)
            {
                _remoteEntries.Clear();
            }

            var seen = new HashSet<string>(_remoteEntries.Select(static e => e.Plugin.Id), StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var entry in catalogPage.Items)
            {
                if (seen.Add(entry.Plugin.Id))
                {
                    _remoteEntries.Add(entry);
                    added++;
                }
            }

            _marketPage = catalogPage.Page > 0 ? catalogPage.Page : page;
            _marketTotal = catalogPage.Total > 0 ? catalogPage.Total : _remoteEntries.Count;
            var effectivePageSize = catalogPage.PageSize > 0 ? catalogPage.PageSize : PageSize;
            var reachedEndByCount = catalogPage.Total > 0 && _remoteEntries.Count >= catalogPage.Total;
            var reachedEndByPage = catalogPage.Total > 0 && (_marketPage * effectivePageSize) >= catalogPage.Total;
            HasMoreMarketItems = catalogPage.Items.Count > 0
                && !reachedEndByCount
                && !reachedEndByPage
                && (!append || added > 0);

            RebuildSnapshots();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || epoch != Volatile.Read(ref _catalogRequestEpoch))
        {
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or InvalidOperationException)
        {
            if (epoch != Volatile.Read(ref _catalogRequestEpoch))
            {
                return;
            }

            var serverUrl = ActiveServerEndpoint().ServerUrl;
            MarketError = Bi(
                $"无法连接插件市场（{serverUrl}）：{ex.Message}",
                $"Could not reach marketplace ({serverUrl}): {ex.Message}");
        }
        finally
        {
            if (epoch == Volatile.Read(ref _catalogRequestEpoch))
            {
                IsLoading = false;
                IsLoadingMore = false;
                NotifyChanged();
            }
        }
    }

    private async Task FetchPluginDetailAsync(string pluginId)
    {
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _detailRequestCts, cts);
        if (prev is not null)
        {
            try
            {
                prev.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            prev.Dispose();
        }

        IsDetailLoading = true;
        NotifyChanged();
        try
        {
            var (serverUrl, isConfigured) = ActiveServerEndpoint();
            var detail = await _marketplaceClient.GetDetailAsync(
                serverUrl,
                pluginId,
                cts.Token,
                trustConfiguredServer: isConfigured).ConfigureAwait(false);
            if (detail is not null && !cts.IsCancellationRequested)
            {
                _detailCache[pluginId] = detail;
                RebuildSnapshots();
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidDataException or InvalidOperationException)
        {
        }
        finally
        {
            IsDetailLoading = false;
            NotifyChanged();
        }
    }

    private async Task InstallOrUpdateFromMarketplaceAsync(
        string id,
        bool isUpdateHint,
        CancellationToken cancellationToken,
        bool autoApproveConsent = false)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        var entry = _remoteEntries.FirstOrDefault(e => string.Equals(e.Plugin.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            SetNotice(Bi("未在市场目录中找到该插件。", "Plugin was not found in the marketplace catalog."), AlertTone.Warning);
            NotifyChanged();
            return;
        }

        if (_installer is null)
        {
            SetNotice(Bi("当前运行环境不支持安装插件包。", "Plugin installation is unavailable in this environment."), AlertTone.Warning);
            NotifyChanged();
            return;
        }

        if (!MarketplaceEndpointPolicy.IsValidSha256(entry.Latest.Sha256))
        {
            SetNotice(
                Bi("缺少有效的 SHA-256 校验元数据，已禁用安装。", "Install disabled: missing valid SHA-256 checksum."),
                AlertTone.Danger);
            NotifyChanged();
            return;
        }

        _busyPluginIds[id] = 0;
        NotifyChanged();
        string? tempFile = null;
        try
        {
            var (serverUrl, isConfigured) = ActiveServerEndpoint();
            tempFile = await _marketplaceClient.DownloadVerifiedAsync(
                serverUrl,
                entry.Latest,
                cancellationToken,
                trustConfiguredServer: isConfigured).ConfigureAwait(false);

            var staged = await Task.Run(() => _installer.Stage(tempFile), cancellationToken).ConfigureAwait(false);
            if (!staged.CanInstall || staged.Manifest is not { } manifest)
            {
                _installer.Discard(staged);
                var reason = staged.IncompatibilityReason
                    ?? string.Join("; ", staged.Result.Errors.Select(static i => i.ToString()));
                throw new PluginPackageException(reason);
            }

            if (!string.Equals(manifest.Id, entry.Plugin.Id, StringComparison.OrdinalIgnoreCase))
            {
                _installer.Discard(staged);
                throw new PluginPackageException(Bi(
                    $"安装包 ID（{manifest.Id}）与市场条目（{entry.Plugin.Id}）不一致。",
                    $"Package id ({manifest.Id}) does not match marketplace entry ({entry.Plugin.Id})."));
            }

            var committed = await CommitStagedInstallAsync(staged, cancellationToken, autoApproveConsent).ConfigureAwait(false);
            if (!committed)
            {
                SetNotice(
                    Bi($"已取消安装 {manifest.Name}。", $"Cancelled installing {manifest.Name}."),
                    AlertTone.Info);
                return;
            }

            var verb = (staged.IsUpgrade || isUpdateHint) ? Bi("升级", "Upgraded") : Bi("安装", "Installed");
            SetNotice(
                Bi($"已{verb}并启用 {manifest.Name} v{manifest.Version}。", $"{verb} and enabled {manifest.Name} v{manifest.Version}."),
                AlertTone.Success);
            RebuildThemeChoices();
            RebuildSnapshots();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or InvalidOperationException or PluginPackageException or UnauthorizedAccessException)
        {
            SetNotice(Bi($"从市场安装失败：{ex.Message}", $"Marketplace install failed: {ex.Message}"), AlertTone.Danger);
        }
        finally
        {
            _busyPluginIds.TryRemove(id, out _);
            if (tempFile is not null)
            {
                try
                {
                    if (File.Exists(tempFile))
                    {
                        File.Delete(tempFile);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            NotifyChanged();
        }
    }

    private async Task<bool> CommitStagedInstallAsync(
        StagedPlugin staged,
        CancellationToken cancellationToken,
        bool autoApproveConsent = false)
    {
        var manifest = staged.Manifest ?? throw new InvalidOperationException("Staged package has no manifest.");
        var existingRecord = _stateStore?.Current.Find(manifest.Id);
        var consent = PluginGrants.PlanInstall(manifest, existingRecord, staged.IsUpgrade, staged.InstalledManifest);

        if (!autoApproveConsent && BuildInstallConsentRequest(staged, manifest, existingRecord, consent) is { } consentRequest)
        {
            var approved = await RequestInstallConsentAsync(consentRequest, cancellationToken).ConfigureAwait(false);
            if (!approved)
            {
                _installer!.Discard(staged);
                return false;
            }
        }

        if (_runtimeHost is not null)
        {
            await _runtimeHost.SetPluginEnabledAsync(manifest.Id, enabled: false, cancellationToken).ConfigureAwait(false);
        }
        else if (_manager is not null)
        {
            await _manager.SetEnabledAsync(manifest.Id, enabled: false).ConfigureAwait(false);
        }

        await Task.Run(() => _installer!.Install(staged), cancellationToken).ConfigureAwait(false);

        _stateStore?.Update(doc =>
        {
            var record = doc.Find(manifest.Id) ?? (doc.Plugins[manifest.Id] = new PluginRecord { InstalledAt = DateTimeOffset.Now });
            record.Source = PluginSource.File;
            record.Version = manifest.Version;
            record.Enabled = true;
            PluginGrants.ApplyInstallGrants(record, consent);
        });

        _catalog?.Refresh();
        if (_runtimeHost is not null)
        {
            await _runtimeHost.SetPluginEnabledAsync(manifest.Id, enabled: true, cancellationToken).ConfigureAwait(false);
        }
        else if (_manager is not null)
        {
            await _manager.SetEnabledAsync(manifest.Id, enabled: true).ConfigureAwait(false);
        }

        return true;
    }

    private static PluginInstallConsentRequest? BuildInstallConsentRequest(
        StagedPlugin staged,
        PluginManifest manifest,
        PluginRecord? existingRecord,
        PluginInstallConsent consent)
    {
        if (manifest.Permissions.Requests.Count == 0)
        {
            return null;
        }

        var language = AppLangResources.CurrentLanguage;
        var isZh = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        var requestedItems = new List<AwMarketplacePermissionItem>(manifest.Permissions.Requests.Count);
        var newlyAddedItems = new List<AwMarketplacePermissionItem>();

        var priorGrants = consent.IsVerifiedUpgrade && staged.InstalledManifest is not null && existingRecord is not null
            ? new PluginGrants(staged.InstalledManifest, existingRecord, builtin: false, PluginSource.File)
            : null;

        foreach (var req in manifest.Permissions.Requests)
        {
            var detailSuffix = req.Details.Count > 0 ? $" ({string.Join(", ", req.Details)})" : "";
            var reason = req.Localized?.Pick(language, "reason") ?? req.Reason;
            var item = new AwMarketplacePermissionItem(
                Key: req.Key,
                Title: req.Key + detailSuffix,
                RiskLabel: FormatRisk(req.Risk, isZh),
                RiskVariant: RiskToBadgeVariant(req.Risk),
                Risk: req.Risk,
                Reason: reason,
                IsOptional: req.Optional,
                IsGranted: !req.Optional || consent.PreservedOptional.Any(p => ReferenceEquals(p, req)),
                CanToggle: false,
                Request: req);
            requestedItems.Add(item);

            if (priorGrants is not null && staged.InstalledManifest is { } prevManifest)
            {
                var coveredByPriorManifest = prevManifest.Permissions.Requests.Any(prev =>
                    PluginGrants.Covers(PluginGrants.FromRequest(prev), req));
                var alreadyGranted = priorGrants.IsGranted(req);
                if (!coveredByPriorManifest || (!req.Optional && !alreadyGranted))
                {
                    newlyAddedItems.Add(item);
                }
            }
            else
            {
                newlyAddedItems.Add(item);
            }
        }

        // Verified upgrades with no new or escalated permissions do not need an extra consent prompt.
        if (consent.IsVerifiedUpgrade && newlyAddedItems.Count == 0)
        {
            return null;
        }

        var highestRisk = requestedItems.Max(static p => p.Risk);
        return new PluginInstallConsentRequest(
            PluginId: manifest.Id,
            PluginName: manifest.NameFor(language),
            Version: manifest.Version,
            PreviousVersion: staged.InstalledManifest?.Version,
            IsUpgrade: staged.IsUpgrade,
            IsPermissionEscalation: staged.IsUpgrade && newlyAddedItems.Count > 0,
            HighestRisk: highestRisk,
            RequestedPermissions: requestedItems,
            NewlyAddedPermissions: newlyAddedItems,
            ConsentPlan: consent);
    }

    private async Task<bool> RequestInstallConsentAsync(
        PluginInstallConsentRequest request,
        CancellationToken cancellationToken)
    {
        if (ConfirmInstallConsentAsync is { } callback)
        {
            return await callback(request).ConfigureAwait(false);
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool>? previous;
        lock (_consentGate)
        {
            previous = _pendingConsentTcs;
            _pendingConsentTcs = tcs;
            _pendingInstallConsent = request;
        }

        previous?.TrySetResult(false);
        NotifyChanged();

        using var reg = cancellationToken.Register(() => ResolvePendingInstallConsent(approved: false));
        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_consentGate)
            {
                if (ReferenceEquals(_pendingConsentTcs, tcs))
                {
                    _pendingConsentTcs = null;
                    _pendingInstallConsent = null;
                }
            }

            NotifyChanged();
        }
    }

    private void ResolvePendingInstallConsent(bool approved)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_consentGate)
        {
            tcs = _pendingConsentTcs;
            _pendingConsentTcs = null;
            _pendingInstallConsent = null;
        }

        tcs?.TrySetResult(approved);
        NotifyChanged();
    }

    private void WriteConfigValue(string pluginId, string key, JsonNode? value)
    {
        if (_configStore is null || _catalog?.Find(pluginId)?.Manifest is not { } manifest)
        {
            return;
        }

        var errKey = $"{pluginId}:{key}";
        try
        {
            _configStore.Set(manifest, key, value, byUser: true);
            _configErrors.TryRemove(errKey, out _);
        }
        catch (Exception ex) when (ex is PluginApiException or IOException or UnauthorizedAccessException)
        {
            _configErrors[errKey] = ex.Message;
        }

        RebuildSnapshots();
        NotifyChanged();
    }

    private void RebuildThemeChoices()
    {
        var available = CollectAvailableThemes();

        var lightUi = new List<SelectOption> { new(BuiltinDefaultUiKey, Bi("Octopus 默认", "Octopus default")) };
        foreach (var opt in available.Where(static o => o.Appearance == ThemeAppearance.Light))
        {
            lightUi.Add(new SelectOption(opt.Key, opt.Label));
        }

        var darkUi = new List<SelectOption> { new(BuiltinDefaultUiKey, Bi("Octopus 默认", "Octopus default")) };
        foreach (var opt in available.Where(static o => o.Appearance == ThemeAppearance.Dark))
        {
            darkUi.Add(new SelectOption(opt.Key, opt.Label));
        }

        var lightTerm = BuildTerminalOptions(available, ThemeAppearance.Light);
        var darkTerm = BuildTerminalOptions(available, ThemeAppearance.Dark);

        _lightUiThemeOptions = lightUi;
        _darkUiThemeOptions = darkUi;
        _lightTerminalThemeOptions = lightTerm;
        _darkTerminalThemeOptions = darkTerm;

        var choice = _runtimeHost?.Themes.Choice ?? _stateStore?.Current.Themes;
        _lightUiTheme = ResolveValidOptionValue(choice?.Light, lightUi, BuiltinDefaultUiKey);
        _darkUiTheme = ResolveValidOptionValue(choice?.Dark, darkUi, BuiltinDefaultUiKey);
        _lightTerminalTheme = ResolveValidOptionValue(choice?.TerminalLight, lightTerm, FollowUiTerminalKey);
        _darkTerminalTheme = ResolveValidOptionValue(choice?.TerminalDark, darkTerm, FollowUiTerminalKey);
        _themeProblem = _runtimeHost?.Themes.Problem;
    }

    private static string ResolveValidOptionValue(string? stored, IReadOnlyList<SelectOption> options, string fallback) =>
        !string.IsNullOrWhiteSpace(stored) && options.Any(o => string.Equals(o.Value, stored, StringComparison.Ordinal))
            ? stored
            : fallback;

    private static IReadOnlyList<SelectOption> BuildTerminalOptions(
        IReadOnlyList<AwPluginThemeOption> available,
        ThemeAppearance preferredAppearance)
    {
        var options = new List<SelectOption>
        {
            new(FollowUiTerminalKey, Bi("跟随全局外观主题", "Follow UI theme")),
            new(BuiltinDefaultTerminalKey, Bi("Octopus 默认终端配色", "Octopus default terminal")),
        };

        foreach (var opt in available.Where(o => o.Appearance == preferredAppearance))
        {
            options.Add(new SelectOption(opt.Key, opt.Label));
        }

        var oppositeSuffix = preferredAppearance == ThemeAppearance.Light
            ? Bi("（深色）", " (Dark)")
            : Bi("（浅色）", " (Light)");
        foreach (var opt in available.Where(o => o.Appearance != preferredAppearance))
        {
            options.Add(new SelectOption(opt.Key, opt.Label + oppositeSuffix));
        }

        return options;
    }

    private IReadOnlyList<AwPluginThemeOption> CollectAvailableThemes()
    {
        if (_runtimeHost?.Themes is { } hostThemes)
        {
            return hostThemes.Available;
        }

        var list = new List<AwPluginThemeOption>();
        if (_catalog is null)
        {
            return list;
        }

        var language = AppLangResources.CurrentLanguage;
        foreach (var package in _catalog.Packages.Where(static p => p.Status == PluginStatus.Enabled && p.Manifest is not null))
        {
            foreach (var theme in package.Manifest!.Contributes.Themes)
            {
                var path = Path.Combine(package.Directory, theme.Path);
                list.Add(new AwPluginThemeOption(
                    Key: $"{package.Id}/{theme.Id}",
                    PluginId: package.Id,
                    Label: theme.Localized.Pick(language, "label") ?? theme.Label,
                    Appearance: theme.Appearance,
                    Load: () => ThemeReader.ReadFile(path).Theme));
            }
        }

        return list;
    }

    private void ApplyUiThemeSelection(ThemeAppearance appearance, string value)
    {
        var key = string.IsNullOrWhiteSpace(value) || string.Equals(value, BuiltinDefaultUiKey, StringComparison.Ordinal)
            ? null
            : value;
        if (_runtimeHost?.Themes is { } themesHost)
        {
            themesHost.Choose(appearance, key);
            _themeProblem = themesHost.Problem;
            return;
        }

        _stateStore?.Update(doc =>
        {
            if (appearance == ThemeAppearance.Light)
            {
                doc.Themes.Light = key;
            }
            else
            {
                doc.Themes.Dark = key;
            }
        });

        ApplyStandaloneComposedThemes();
    }

    private void ApplyTerminalThemeSelection(ThemeAppearance appearance, string value)
    {
        var key = string.IsNullOrWhiteSpace(value) || string.Equals(value, FollowUiTerminalKey, StringComparison.Ordinal)
            ? null
            : value;
        _stateStore?.Update(doc =>
        {
            if (appearance == ThemeAppearance.Light)
            {
                doc.Themes.TerminalLight = key;
            }
            else
            {
                doc.Themes.TerminalDark = key;
            }
        });

        if (_runtimeHost?.Themes is { } themesHost)
        {
            themesHost.Apply();
            _themeProblem = themesHost.Problem;
        }
        else
        {
            _themeService?.ApplyCurrent();
        }
    }

    private void ApplyStandaloneComposedThemes()
    {
        if (_themeService is null)
        {
            return;
        }

        var available = CollectAvailableThemes();
        ThemeDefinition? Load(string? key) =>
            string.IsNullOrWhiteSpace(key) || string.Equals(key, BuiltinDefaultUiKey, StringComparison.Ordinal)
                ? null
                : available.FirstOrDefault(o => string.Equals(o.Key, key, StringComparison.Ordinal))?.Load();

        var lightDef = Load(_lightUiTheme);
        var darkDef = Load(_darkUiTheme);
        var light = lightDef is not null ? ThemeComposer.Compose(ThemeAppearance.Light, lightDef, UserAppearance.FollowTheme, []) : null;
        var dark = darkDef is not null ? ThemeComposer.Compose(ThemeAppearance.Dark, darkDef, UserAppearance.FollowTheme, []) : null;

        var refused = new[] { light, dark }.Where(static c => c is not null && !c.IsAcceptable).ToList();
        if (refused.Count > 0)
        {
            _themeProblem = string.Join(
                "; ",
                refused.SelectMany(static c => c!.Problems.Where(static p => p.Blocking))
                    .Select(static p => $"{p.Foreground} on {p.Background} is {p.Ratio}:1 (minimum {p.Required}:1)"));
            return;
        }

        _themeProblem = null;
        _themeService.SetPluginComposedThemes(light, dark);
    }

    private void RebuildSnapshots()
    {
        var language = AppLangResources.CurrentLanguage;
        var isZh = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var stateDoc = _stateStore?.Current;

        var installedPackages = new Dictionary<string, PluginPackage>(StringComparer.OrdinalIgnoreCase);
        var installedItems = new List<AwMarketplacePluginItem>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_catalog is not null)
        {
            foreach (var pkg in _catalog.Packages)
            {
                if (pkg.Status == PluginStatus.Shadowed || !seenIds.Add(pkg.Id))
                {
                    continue;
                }

                installedPackages[pkg.Id] = pkg;
                var remoteMatch = _remoteEntries.FirstOrDefault(e => string.Equals(e.Plugin.Id, pkg.Id, StringComparison.OrdinalIgnoreCase));
                installedItems.Add(BuildInstalledItem(pkg, stateDoc?.Find(pkg.Id), remoteMatch, language, isZh));
            }
        }

        if (stateDoc is not null)
        {
            foreach (var (id, record) in stateDoc.Plugins)
            {
                if (!seenIds.Add(id))
                {
                    continue;
                }

                var remoteMatch = _remoteEntries.FirstOrDefault(e => string.Equals(e.Plugin.Id, id, StringComparison.OrdinalIgnoreCase));
                installedItems.Add(BuildStateOnlyItem(id, record, remoteMatch, isZh));
            }
        }

        installedItems.Sort(static (a, b) =>
        {
            var builtinCmp = b.IsBuiltin.CompareTo(a.IsBuiltin);
            return builtinCmp != 0 ? builtinCmp : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });
        _allInstalled = installedItems;

        var query = _searchQuery.Trim();
        _filteredInstalled = string.IsNullOrWhiteSpace(query)
            ? installedItems
            : installedItems.Where(p => MatchesQuery(p, query)).ToList();

        var marketplaceItems = new List<AwMarketplacePluginItem>(_remoteEntries.Count);
        foreach (var entry in _remoteEntries)
        {
            installedPackages.TryGetValue(entry.Plugin.Id, out var installedPkg);
            var record = stateDoc?.Find(entry.Plugin.Id);
            marketplaceItems.Add(BuildMarketplaceItem(entry, installedPkg, record, language, isZh));
        }

        _allMarketplace = marketplaceItems;

        var chips = new List<AwMarketplaceCategoryChip>(CategoryDefinitions.Length);
        foreach (var (key, zh, en) in CategoryDefinitions)
        {
            var count = key == "all"
                ? marketplaceItems.Count
                : marketplaceItems.Count(p => string.Equals(p.Category, key, StringComparison.OrdinalIgnoreCase));
            chips.Add(new AwMarketplaceCategoryChip(
                key,
                isZh ? zh : en,
                count,
                string.Equals(_selectedCategory, key, StringComparison.OrdinalIgnoreCase)));
        }

        _categoryChips = chips;

        IEnumerable<AwMarketplacePluginItem> filteredMarket = marketplaceItems;
        if (!string.Equals(_selectedCategory, "all", StringComparison.OrdinalIgnoreCase))
        {
            filteredMarket = filteredMarket.Where(p => string.Equals(p.Category, _selectedCategory, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            filteredMarket = filteredMarket.Where(p => MatchesQuery(p, query));
        }

        var orderedMarket = _sortOrder switch
        {
            "recent" => filteredMarket.OrderByDescending(static p => p.UpdatedAt ?? DateTime.MinValue)
                .ThenByDescending(static p => p.Downloads)
                .ToList(),
            "name" => filteredMarket.OrderBy(static p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            _ => filteredMarket.OrderByDescending(static p => p.Downloads)
                .ThenBy(static p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList(),
        };
        _filteredMarketplace = orderedMarket;

        var explicitFeatured = orderedMarket.Where(static p => p.Featured).Take(2).ToList();
        _featuredPlugins = explicitFeatured.Count > 0 ? explicitFeatured : orderedMarket.Take(2).ToList();
    }

    private AwMarketplacePluginItem BuildInstalledItem(
        PluginPackage package,
        PluginRecord? record,
        MarketplaceCatalogEntry? remoteMatch,
        string language,
        bool isZh)
    {
        var manifest = package.Manifest;
        var name = manifest?.NameFor(language) ?? package.Id;
        var description = manifest?.DescriptionFor(language) ?? "";
        var installedVersion = manifest?.Version ?? record?.Version;
        var latestVersion = remoteMatch?.Latest.Version;
        var canUpgrade = latestVersion is not null
            && installedVersion is not null
            && !string.Equals(installedVersion, latestVersion, StringComparison.OrdinalIgnoreCase);

        var enabled = package.Status == PluginStatus.Enabled && (record?.Enabled ?? true);
        var host = _manager?.Find(package.Id);
        var (stateLabel, stateVariant, showState) = ResolveRuntimeState(package, host);

        var grants = manifest is not null
            ? new PluginGrants(manifest, record, package.Source == PluginSource.Builtin, package.Source)
            : null;
        var permissions = BuildInstalledPermissions(manifest, grants, language);
        var contributions = manifest is not null ? BuildContributions(manifest.Contributes, language) : [];
        var configFields = manifest is not null ? BuildConfigFields(manifest, language) : [];
        var category = InferInstalledCategory(manifest, remoteMatch?.Plugin.Category);
        var risk = permissions.Count == 0
            ? PermissionRisk.Low
            : permissions.Max(static p => p.Risk);

        _detailCache.TryGetValue(package.Id, out var detail);
        var author = remoteMatch?.Plugin.PublisherSlug
            ?? manifest?.Publisher
            ?? (package.Source == PluginSource.Builtin ? "octopus" : "");

        return new AwMarketplacePluginItem(
            Id: package.Id,
            Name: name,
            Description: description,
            Author: author,
            AuthorVerified: remoteMatch?.Plugin.PublisherVerified ?? package.Source == PluginSource.Builtin,
            Category: category,
            CategoryLabel: FormatCategory(category, isZh),
            IconName: manifest?.Icon ?? remoteMatch?.Plugin.Icon,
            InstalledVersion: installedVersion,
            LatestVersion: latestVersion,
            Source: package.Source,
            IsBuiltin: package.Source == PluginSource.Builtin,
            IsInstalled: true,
            IsFromMarketplace: remoteMatch is not null,
            IsEnabled: enabled,
            CanToggle: package.Status is PluginStatus.Enabled or PluginStatus.Disabled,
            CanUninstall: package.Source == PluginSource.File,
            CanUpgrade: canUpgrade,
            CanInstall: canUpgrade && remoteMatch is not null && MarketplaceEndpointPolicy.IsValidSha256(remoteMatch.Latest.Sha256),
            HasValidSha256: remoteMatch is null || MarketplaceEndpointPolicy.IsValidSha256(remoteMatch.Latest.Sha256),
            Featured: remoteMatch?.Plugin.Featured ?? false,
            Downloads: remoteMatch?.Plugin.Downloads ?? 0,
            DownloadsLabel: FormatDownloads(remoteMatch?.Plugin.Downloads ?? 0),
            PackageSize: remoteMatch?.Latest.PackageSize ?? 0,
            StatsSummary: remoteMatch is not null
                ? $"{FormatDownloads(remoteMatch.Plugin.Downloads)} · {FormatSize(remoteMatch.Latest.PackageSize)}"
                : "—",
            MetaSummary: remoteMatch is not null
                ? $"{remoteMatch.Plugin.UpdatedAt.ToLocalTime():yyyy-MM-dd} · {(string.IsNullOrWhiteSpace(remoteMatch.Plugin.License) ? "—" : remoteMatch.Plugin.License)}"
                : (package.Source == PluginSource.Builtin ? Bi("内置插件", "Built-in") : Bi("本地安装", "Local")),
            UpdatedAt: remoteMatch?.Plugin.UpdatedAt,
            License: remoteMatch?.Plugin.License,
            Homepage: remoteMatch?.Plugin.Homepage,
            Changelog: remoteMatch?.Latest.Changelog?.Trim(),
            ReadmeMd: detail?.ReadmeMd,
            Tags: remoteMatch?.Plugin.Tags ?? [],
            Risk: risk,
            RiskLabel: FormatRisk(risk, isZh),
            RiskShortLabel: permissions.Count == 0 && risk == PermissionRisk.Low ? Bi("零权限", "0 perms") : FormatRisk(risk, isZh),
            RiskVariant: RiskToBadgeVariant(risk),
            StateLabel: stateLabel,
            StateVariant: stateVariant,
            ShowStateBadge: showState,
            ProvidesThemes: (manifest?.Contributes.Themes.Count ?? 0) > 0,
            InstallLocation: package.Directory,
            LastError: host?.State == PluginHostState.Running ? null : host?.LastError,
            Issues: package.Issues.Count > 0 ? string.Join("\n", package.Issues.Select(static i => i.ToString())) : null,
            Permissions: permissions,
            Contributions: contributions,
            ConfigFields: configFields,
            CapabilitiesSummary: string.Join(" ", contributions.Select(static c => $"{c.Kind} {c.Names}")),
            IsBusy: _busyPluginIds.ContainsKey(package.Id));
    }

    private AwMarketplacePluginItem BuildStateOnlyItem(
        string id,
        PluginRecord record,
        MarketplaceCatalogEntry? remoteMatch,
        bool isZh)
    {
        var perms = record.Grants.Select(kv => new AwMarketplacePermissionItem(
            Key: kv.Key,
            Title: kv.Key,
            RiskLabel: FormatRisk(PermissionRisk.Low, isZh),
            RiskVariant: BadgeVariant.Secondary,
            Risk: PermissionRisk.Low,
            Reason: kv.Value,
            IsOptional: false,
            IsGranted: true,
            CanToggle: false,
            Request: null)).ToList();

        var latestVersion = remoteMatch?.Latest.Version;
        var canUpgrade = latestVersion is not null
            && !string.IsNullOrWhiteSpace(record.Version)
            && !string.Equals(record.Version, latestVersion, StringComparison.OrdinalIgnoreCase);
        var category = NormalizeCategoryKey(remoteMatch?.Plugin.Category ?? "tool");

        return new AwMarketplacePluginItem(
            Id: id,
            Name: remoteMatch?.Plugin.Name ?? id,
            Description: remoteMatch?.Plugin.Description ?? "",
            Author: remoteMatch?.Plugin.PublisherSlug ?? "",
            AuthorVerified: remoteMatch?.Plugin.PublisherVerified ?? false,
            Category: category,
            CategoryLabel: FormatCategory(category, isZh),
            IconName: remoteMatch?.Plugin.Icon,
            InstalledVersion: record.Version,
            LatestVersion: latestVersion,
            Source: record.Source,
            IsBuiltin: record.Source == PluginSource.Builtin,
            IsInstalled: true,
            IsFromMarketplace: remoteMatch is not null,
            IsEnabled: record.Enabled,
            CanToggle: true,
            CanUninstall: record.Source == PluginSource.File,
            CanUpgrade: canUpgrade,
            CanInstall: canUpgrade && remoteMatch is not null && MarketplaceEndpointPolicy.IsValidSha256(remoteMatch.Latest.Sha256),
            HasValidSha256: remoteMatch is null || MarketplaceEndpointPolicy.IsValidSha256(remoteMatch.Latest.Sha256),
            Featured: remoteMatch?.Plugin.Featured ?? false,
            Downloads: remoteMatch?.Plugin.Downloads ?? 0,
            DownloadsLabel: FormatDownloads(remoteMatch?.Plugin.Downloads ?? 0),
            PackageSize: remoteMatch?.Latest.PackageSize ?? 0,
            StatsSummary: "—",
            MetaSummary: "—",
            UpdatedAt: remoteMatch?.Plugin.UpdatedAt,
            License: remoteMatch?.Plugin.License,
            Homepage: remoteMatch?.Plugin.Homepage,
            Changelog: remoteMatch?.Latest.Changelog?.Trim(),
            ReadmeMd: null,
            Tags: remoteMatch?.Plugin.Tags ?? [],
            Risk: PermissionRisk.Low,
            RiskLabel: FormatRisk(PermissionRisk.Low, isZh),
            RiskShortLabel: FormatRisk(PermissionRisk.Low, isZh),
            RiskVariant: BadgeVariant.Success,
            StateLabel: record.Enabled ? Bi("已启用", "Enabled") : Bi("已停用", "Disabled"),
            StateVariant: record.Enabled ? BadgeVariant.Success : BadgeVariant.Secondary,
            ShowStateBadge: true,
            ProvidesThemes: false,
            InstallLocation: null,
            LastError: null,
            Issues: null,
            Permissions: perms,
            Contributions: [],
            ConfigFields: [],
            CapabilitiesSummary: "",
            IsBusy: _busyPluginIds.ContainsKey(id));
    }

    private AwMarketplacePluginItem BuildMarketplaceItem(
        MarketplaceCatalogEntry entry,
        PluginPackage? installedPkg,
        PluginRecord? record,
        string language,
        bool isZh)
    {
        var plugin = entry.Plugin;
        var latest = entry.Latest;
        var name = isZh && !string.IsNullOrWhiteSpace(plugin.LocalizedNameZh) ? plugin.LocalizedNameZh : plugin.Name;
        var description = isZh && !string.IsNullOrWhiteSpace(plugin.LocalizedDescriptionZh) ? plugin.LocalizedDescriptionZh : plugin.Description;
        var category = NormalizeCategoryKey(plugin.Category);
        var effectiveRisk = PermissionRiskCatalog.EffectiveRisk(latest.RiskLevel, latest.Permissions);
        var hasValidSha = MarketplaceEndpointPolicy.IsValidSha256(latest.Sha256);

        var installedVersion = installedPkg?.Manifest?.Version ?? record?.Version;
        var isInstalled = installedPkg is not null;
        var canUpgrade = isInstalled
            && !string.IsNullOrWhiteSpace(installedVersion)
            && !string.Equals(installedVersion, latest.Version, StringComparison.OrdinalIgnoreCase);

        _detailCache.TryGetValue(plugin.Id, out var detail);
        var manifest = installedPkg?.Manifest;
        var grants = manifest is not null
            ? new PluginGrants(manifest, record, installedPkg!.Source == PluginSource.Builtin, installedPkg.Source)
            : null;

        var permissions = manifest is not null
            ? BuildInstalledPermissions(manifest, grants, language)
            : latest.Permissions.Select(p => new AwMarketplacePermissionItem(
                Key: p,
                Title: p,
                RiskLabel: FormatRisk(effectiveRisk, isZh),
                RiskVariant: RiskToBadgeVariant(effectiveRisk),
                Risk: effectiveRisk,
                Reason: null,
                IsOptional: false,
                IsGranted: false,
                CanToggle: false,
                Request: null)).ToList();

        var contributions = manifest is not null ? BuildContributions(manifest.Contributes, language) : [];
        var configFields = manifest is not null ? BuildConfigFields(manifest, language) : [];
        var host = installedPkg is not null ? _manager?.Find(plugin.Id) : null;
        var (stateLabel, stateVariant, showState) = installedPkg is not null
            ? ResolveRuntimeState(installedPkg, host)
            : ("", BadgeVariant.Secondary, false);

        return new AwMarketplacePluginItem(
            Id: plugin.Id,
            Name: name,
            Description: description,
            Author: plugin.PublisherSlug,
            AuthorVerified: plugin.PublisherVerified,
            Category: category,
            CategoryLabel: FormatCategory(category, isZh),
            IconName: manifest?.Icon ?? plugin.Icon,
            InstalledVersion: installedVersion,
            LatestVersion: latest.Version,
            Source: installedPkg?.Source,
            IsBuiltin: installedPkg?.Source == PluginSource.Builtin,
            IsInstalled: isInstalled,
            IsFromMarketplace: true,
            IsEnabled: installedPkg is not null && installedPkg.Status == PluginStatus.Enabled && (record?.Enabled ?? true),
            CanToggle: installedPkg is not null && installedPkg.Status is PluginStatus.Enabled or PluginStatus.Disabled,
            CanUninstall: installedPkg?.Source == PluginSource.File,
            CanUpgrade: canUpgrade,
            CanInstall: hasValidSha && (!isInstalled || canUpgrade),
            HasValidSha256: hasValidSha,
            Featured: plugin.Featured,
            Downloads: plugin.Downloads,
            DownloadsLabel: FormatDownloads(plugin.Downloads),
            PackageSize: latest.PackageSize,
            StatsSummary: $"{FormatDownloads(plugin.Downloads)} · {FormatSize(latest.PackageSize)}",
            MetaSummary: $"{plugin.UpdatedAt.ToLocalTime():yyyy-MM-dd} · {(string.IsNullOrWhiteSpace(plugin.License) ? "—" : plugin.License)}",
            UpdatedAt: plugin.UpdatedAt,
            License: plugin.License,
            Homepage: string.IsNullOrWhiteSpace(plugin.Homepage) ? null : plugin.Homepage.Trim(),
            Changelog: string.IsNullOrWhiteSpace(latest.Changelog) ? null : latest.Changelog.Trim(),
            ReadmeMd: detail?.ReadmeMd,
            Tags: plugin.Tags,
            Risk: effectiveRisk,
            RiskLabel: FormatRisk(effectiveRisk, isZh),
            RiskShortLabel: latest.Permissions.Count == 0 && effectiveRisk == PermissionRisk.Low
                ? Bi("零权限", "0 perms")
                : FormatRisk(effectiveRisk, isZh),
            RiskVariant: RiskToBadgeVariant(effectiveRisk),
            StateLabel: stateLabel,
            StateVariant: stateVariant,
            ShowStateBadge: showState,
            ProvidesThemes: (manifest?.Contributes.Themes.Count ?? 0) > 0,
            InstallLocation: installedPkg?.Directory,
            LastError: host?.State == PluginHostState.Running ? null : host?.LastError,
            Issues: installedPkg is { Issues.Count: > 0 }
                ? string.Join("\n", installedPkg.Issues.Select(static i => i.ToString()))
                : null,
            Permissions: permissions,
            Contributions: contributions,
            ConfigFields: configFields,
            CapabilitiesSummary: string.Join(" ", plugin.Tags) + " " + string.Join(" ", contributions.Select(static c => c.Names)),
            IsBusy: _busyPluginIds.ContainsKey(plugin.Id));
    }

    private IReadOnlyList<AwMarketplacePermissionItem> BuildInstalledPermissions(
        PluginManifest? manifest,
        PluginGrants? grants,
        string language)
    {
        if (manifest is null || manifest.Permissions.Requests.Count == 0)
        {
            return [];
        }

        var isZh = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var list = new List<AwMarketplacePermissionItem>(manifest.Permissions.Requests.Count);
        foreach (var req in manifest.Permissions.Requests)
        {
            var detailSuffix = req.Details.Count > 0 ? $" ({string.Join(", ", req.Details)})" : "";
            var reason = req.Localized?.Pick(language, "reason") ?? req.Reason;
            var isGranted = grants?.IsGranted(req) ?? false;
            var canToggle = !(grants?.IsImpliedByAnotherGrant(req) ?? false);
            list.Add(new AwMarketplacePermissionItem(
                Key: req.Key,
                Title: req.Key + detailSuffix,
                RiskLabel: FormatRisk(req.Risk, isZh),
                RiskVariant: RiskToBadgeVariant(req.Risk),
                Risk: req.Risk,
                Reason: reason,
                IsOptional: req.Optional,
                IsGranted: isGranted,
                CanToggle: canToggle,
                Request: req));
        }

        return list;
    }

    private IReadOnlyList<AwMarketplaceConfigFieldItem> BuildConfigFields(PluginManifest manifest, string language)
    {
        if (_configStore is null || manifest.Contributes.Configuration.Count == 0)
        {
            return [];
        }

        var fields = new List<AwMarketplaceConfigFieldItem>();
        foreach (var prop in manifest.Contributes.Configuration)
        {
            if (prop.Type == ConfigurationType.Secret)
            {
                continue;
            }

            var label = prop.Localized.Pick(language, "label") ?? prop.Label;
            var description = prop.Localized.Pick(language, "description") ?? prop.Description;
            var raw = prop.Type == ConfigurationType.Command
                ? _configStore.GetUserValue(manifest, prop.Key)
                : _configStore.Get(manifest, prop.Key);

            var boolVal = raw is JsonValue bv && bv.TryGetValue<bool>(out var b) && b;
            var numVal = raw is JsonValue nv && nv.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : 0.0;
            var strVal = raw is JsonValue sv && sv.TryGetValue<string>(out var s)
                ? s
                : (prop.Type == ConfigurationType.Enum ? prop.Options.FirstOrDefault() ?? "" : "");
            var listVal = raw is JsonArray arr
                ? arr.Select(static i => i?.ToString() ?? "").Where(static x => x.Length > 0).ToList()
                : [];
            var options = prop.Type == ConfigurationType.Enum
                ? prop.Options.Select(o => new SelectOption(o, prop.Localized.Pick(language, $"option.{o}") ?? o)).ToList()
                : [];
            _configErrors.TryGetValue($"{manifest.Id}:{prop.Key}", out var err);

            fields.Add(new AwMarketplaceConfigFieldItem(
                Property: prop,
                Key: prop.Key,
                Label: label,
                Description: description,
                Type: prop.Type,
                Options: options,
                BoolValue: boolVal,
                NumberValue: numVal,
                StringValue: strVal,
                ListValue: listVal,
                Error: err));
        }

        return fields;
    }

    private static IReadOnlyList<AwMarketplaceContributionItem> BuildContributions(PluginContributions c, string language)
    {
        var items = new List<AwMarketplaceContributionItem>();
        void Add(string zh, string en, IEnumerable<string> names)
        {
            var list = names.Where(static n => !string.IsNullOrWhiteSpace(n)).ToList();
            if (list.Count == 0)
            {
                return;
            }

            var shown = string.Join("、", list.Take(4))
                + (list.Count > 4 ? Bi($" 等 {list.Count} 项", $" and {list.Count - 4} more") : "");
            items.Add(new AwMarketplaceContributionItem(Bi(zh, en), shown));
        }

        Add("标签", "Tabs", c.Views.Select(v => v.Localized.Pick(language, "title") ?? v.Title));
        Add("打开方式", "Editors", c.Editors.Select(e => e.Localized.Pick(language, "title") ?? e.Title));
        Add("指示器", "Indicators", c.Indicators.Select(i => i.Localized.Pick(language, "title") ?? i.Title ?? i.Id));
        Add("用量", "Usage", c.UsageProviders.Select(static u => u.Agent));
        Add("命令", "Commands", c.Commands.Select(m => m.Localized.Pick(language, "title") ?? m.Title));
        Add("主题", "Themes", c.Themes.Select(t => t.Localized.Pick(language, "label") ?? t.Label));
        Add("面板", "Panels", c.Panels.Select(p => p.Localized.Pick(language, "title") ?? p.Title ?? p.Id));
        Add("斜杠命令", "Slash commands", c.SlashCommands.Select(static s => "/" + s.Name));
        return items;
    }

    private void RebuildSkillTargets()
    {
        var scope = CurrentSkillScope();
        var projectRoot = _currentProjectRootProvider?.Invoke();
        var isZh = IsChinese;
        var statuses = _skillInstaller.InspectTargets(scope, projectRoot);
        var list = new List<AwMarketplaceSkillTargetItem>(statuses.Count + _customSkillPaths.Count);

        foreach (var status in statuses)
        {
            var selected = _skillTargetSelection.TryGetValue(status.Spec.Id, out var prev)
                ? prev
                : status.Spec.DefaultSelected;
            _skillTargetSelection[status.Spec.Id] = selected;
            var (statusLabel, statusVariant) = FormatSkillTargetStatus(status.AgentRootDetected, status.InstalledVersion);
            list.Add(new AwMarketplaceSkillTargetItem(
                TargetId: status.Spec.Id,
                DisplayName: isZh ? status.Spec.DisplayNameZh : status.Spec.DisplayName,
                ClientsNote: isZh ? status.Spec.ClientsNoteZh : status.Spec.ClientsNote,
                ResolvedPath: status.ResolvedPath,
                IsCustom: false,
                IsSelected: selected,
                StatusLabel: statusLabel,
                StatusVariant: statusVariant));
        }

        foreach (var custom in _customSkillPaths)
        {
            var resolved = _skillInstaller.ResolveTargetPath(custom, scope, projectRoot);
            var selected = _skillTargetSelection.TryGetValue(custom, out var prev) ? prev : true;
            var installedVer = PluginSkillInstaller.ReadInstalledVersion(resolved);
            var (statusLabel, statusVariant) = FormatSkillTargetStatus(Directory.Exists(resolved), installedVer);
            list.Add(new AwMarketplaceSkillTargetItem(
                TargetId: custom,
                DisplayName: Bi("自定义 Agent 目录", "Custom Agent Folder"),
                ClientsNote: Bi("用户手动添加的 Skills 目录", "User-added custom skills path"),
                ResolvedPath: resolved,
                IsCustom: true,
                IsSelected: selected,
                StatusLabel: statusLabel,
                StatusVariant: statusVariant));
        }

        _skillTargets = list;
    }

    private static (string Label, BadgeVariant Variant) FormatSkillTargetStatus(bool detected, string? installedVersion)
    {
        if (!string.IsNullOrWhiteSpace(installedVersion))
        {
            return (Bi($"v{installedVersion} · 将覆盖", $"v{installedVersion} · overwrite"), BadgeVariant.Warning);
        }

        if (detected)
        {
            return (Bi("已探测", "Detected"), BadgeVariant.Accent);
        }

        return (Bi("新建目录", "New folder"), BadgeVariant.Secondary);
    }

    private SkillInstallScope CurrentSkillScope() =>
        string.Equals(_skillScopeKey, "project", StringComparison.OrdinalIgnoreCase) && HasCurrentProject
            ? SkillInstallScope.ProjectLocal
            : SkillInstallScope.UserGlobal;

    private async Task OpenDirectoryAsync(string directory, CancellationToken cancellationToken = default)
    {
        try
        {
            Directory.CreateDirectory(directory);
            if (_platformServices is { StoragePicker.IsSupported: true, Launcher.IsSupported: true })
            {
                var folder = await _platformServices.StoragePicker.TryGetFolderFromPathAsync(directory, cancellationToken).ConfigureAwait(false);
                if (folder is not null)
                {
                    await _platformServices.Launcher.LaunchFolderAsync(folder, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }

            TryShellOpen(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetNotice(Bi($"无法打开目录：{ex.Message}", $"Could not open folder: {ex.Message}"), AlertTone.Warning);
            NotifyChanged();
        }
    }

    private static void TryShellOpen(string target)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
        }
    }

    private string? ConfiguredRelayUrl()
    {
        var configured = _settings?.Current.Remote.RelayUrl?.Trim().TrimEnd('/');
        return string.IsNullOrWhiteSpace(configured) ? null : configured;
    }

    private (string ServerUrl, bool IsConfiguredRelay) ActiveServerEndpoint()
    {
        if (ConfiguredRelayUrl() is { } configured)
        {
            return (configured, true);
        }

        return (ServiceEndpoints.OfficialServiceUrl ?? ServiceEndpoints.DefaultOfficialServiceUrl, false);
    }

    private string FindPluginName(string id) =>
        _allInstalled.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))?.Name
        ?? _allMarketplace.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))?.Name
        ?? id;

    private void SetNotice(string message, AlertTone tone)
    {
        NoticeMessage = message;
        NoticeTone = tone;
    }

    private void OnExternalStoreChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            RebuildThemeChoices();
            RebuildSnapshots();
            NotifyChangedCore();
        });
    }

    private void OnHostChanged(object? sender, PluginHost host) => OnExternalStoreChanged(sender, EventArgs.Empty);

    private void OnThemesChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            RebuildThemeChoices();
            NotifyChangedCore();
        });
    }

    private void OnLanguageChanged(object? sender, string _)
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            RebuildThemeChoices();
            RebuildSnapshots();
            RebuildSkillTargets();
            NotifyChangedCore();
        });
    }

    private void NotifyChanged()
    {
        if (_disposed)
        {
            return;
        }

        DispatchToUi(NotifyChangedCore);
    }

    private void NotifyChangedCore()
    {
        if (_disposed)
        {
            return;
        }

        Revision++;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void DispatchToUi(Action action)
    {
        if (_platformServices?.Dispatcher is { } dispatcher)
        {
            dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    private static bool MatchesQuery(AwMarketplacePluginItem plugin, string query) =>
        plugin.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
        || plugin.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
        || plugin.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
        || plugin.Author.Contains(query, StringComparison.OrdinalIgnoreCase)
        || plugin.CategoryLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
        || plugin.CapabilitiesSummary.Contains(query, StringComparison.OrdinalIgnoreCase)
        || plugin.Tags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static string NormalizeFilterTab(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "installed" => "installed",
        "marketplace" => "marketplace",
        _ => "all",
    };

    private static string NormalizeCategoryKey(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "channel" or "channels" => "channel",
        "agent" or "agents" => "agent",
        "tool" or "tools" or "utility" or "utilities" => "tool",
        "viewer" or "editor" or "editors" => "viewer",
        "terminal" => "terminal",
        "theme" or "themes" => "theme",
        "workflow" or "workflows" => "workflow",
        _ => "all",
    };

    private static string? ToServerCategory(string category) => NormalizeCategoryKey(category) switch
    {
        "all" => null,
        "channel" => "channels",
        "tool" => "utility",
        "viewer" => "editor",
        var other => other,
    };

    private static string NormalizeSortOrder(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "recent" or "updated" => "recent",
        "name" => "name",
        _ => "popular",
    };

    private static string ToServerSort(string sortOrder) => NormalizeSortOrder(sortOrder) switch
    {
        "recent" => "updated",
        "name" => "name",
        _ => "downloads",
    };

    private static string InferInstalledCategory(PluginManifest? manifest, string? remoteCategory)
    {
        if (!string.IsNullOrWhiteSpace(remoteCategory))
        {
            return NormalizeCategoryKey(remoteCategory);
        }

        if (manifest is null)
        {
            return "tool";
        }

        if (manifest.Contributes.Themes.Count > 0)
        {
            return "theme";
        }

        if (manifest.Contributes.Editors.Count > 0 || manifest.Contributes.Views.Count > 0)
        {
            return "viewer";
        }

        if (manifest.Permissions.Requests.Any(static r => r.Key == "channels"))
        {
            return "channel";
        }

        if (manifest.Contributes.UsageProviders.Count > 0 || manifest.Permissions.Requests.Any(static r => r.Key.StartsWith("agents.", StringComparison.Ordinal)))
        {
            return "agent";
        }

        if (manifest.Permissions.Requests.Any(static r => r.Key.StartsWith("terminal", StringComparison.Ordinal)))
        {
            return "terminal";
        }

        return "tool";
    }

    private static (string Label, BadgeVariant Variant, bool Show) ResolveRuntimeState(PluginPackage package, PluginHost? host)
    {
        var result = (package.Status, host?.State) switch
        {
            (PluginStatus.Invalid, _) => (Bi("清单有误", "Invalid"), BadgeVariant.Danger, true),
            (PluginStatus.Incompatible, _) => (Bi("版本不兼容", "Incompatible"), BadgeVariant.Warning, true),
            (PluginStatus.Disabled, _) => (Bi("已停用", "Disabled"), BadgeVariant.Secondary, false),
            (_, PluginHostState.Running) => (Bi("运行中", "Running"), BadgeVariant.Success, true),
            (_, PluginHostState.Activating) => (Bi("启动中", "Starting"), BadgeVariant.Accent, true),
            (_, PluginHostState.Crashed) => (Bi("重启中", "Restarting"), BadgeVariant.Warning, true),
            (_, PluginHostState.Stopped) => (Bi("已停止", "Stopped"), BadgeVariant.Danger, true),
            (_, PluginHostState.Failed) => (Bi("启动失败", "Failed"), BadgeVariant.Danger, true),
            _ when package.Source == PluginSource.Builtin => (Bi("内置", "Built-in"), BadgeVariant.Secondary, true),
            _ => (Bi("已安装", "Installed"), BadgeVariant.Secondary, false),
        };
        return result;
    }

    private static string FormatCategory(string category, bool isZh) => NormalizeCategoryKey(category) switch
    {
        "channel" => isZh ? "频道" : "Channels",
        "agent" => isZh ? "智能体" : "Agents",
        "viewer" => isZh ? "查看器 / 编辑器" : "Editors & Views",
        "terminal" => isZh ? "终端" : "Terminal",
        "theme" => isZh ? "主题" : "Themes",
        "workflow" => isZh ? "工作流" : "Workflow",
        _ => isZh ? "工具" : "Utilities",
    };

    private static string FormatRisk(PermissionRisk risk, bool isZh) => risk switch
    {
        PermissionRisk.High => isZh ? "高风险" : "High risk",
        PermissionRisk.Medium => isZh ? "中风险" : "Medium risk",
        _ => isZh ? "低风险" : "Low risk",
    };

    private static BadgeVariant RiskToBadgeVariant(PermissionRisk risk) => risk switch
    {
        PermissionRisk.High => BadgeVariant.Danger,
        PermissionRisk.Medium => BadgeVariant.Warning,
        _ => BadgeVariant.Success,
    };

    private static string FormatDownloads(long downloads) =>
        downloads >= 1000 ? $"{downloads / 1000.0:0.#}k" : downloads.ToString();

    private static string FormatSize(long bytes) => bytes switch
    {
        <= 0 => "—",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB",
    };

    private static string? ResolveBuiltinSkillDirectory()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "BuiltinSkills", PluginSkillInstaller.SkillName);
        if (Directory.Exists(beside))
        {
            return beside;
        }

        var bundle = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Resources", "BuiltinSkills", PluginSkillInstaller.SkillName));
        return Directory.Exists(bundle) ? bundle : null;
    }

    private static string? ResolveUserHomeDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? null : home;
    }

    private static T? ResolveFromHost<T>() where T : class =>
        AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<T>() : null;

    private static void CancelAndDispose(ref CancellationTokenSource? field)
    {
        var cts = Interlocked.Exchange(ref field, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        cts.Dispose();
    }

    public static bool IsChinese =>
        AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Bi(string zh, string en) => IsChinese ? zh : en;
}
