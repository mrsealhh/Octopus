using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Settings.About;
using Octopus.App.Settings.Agents;
using Octopus.App.Settings.Appearance;
using Octopus.App.Settings.Budget;
using Octopus.App.Settings.Experiments;
using Octopus.App.Settings.General;
using Octopus.App.Settings.Mcp;
using Octopus.App.Settings.Providers;
using Octopus.App.Settings.Sandboxes;
using Octopus.App.Settings.Shortcuts;
using Octopus.App.Settings.Skills;
using Octopus.App.Settings.Ssh;
using Octopus.App.Settings.Terminal;
using Octopus.App.Settings.Wallet;
using Octopus.App.Settings.Workspaces;
using Octopus.App.Shell;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings;

/// <summary>One navigation group in the redesigned settings sidebar (either bound to the target device or fixed to this client/account).</summary>
public sealed record SettingsNavGroup(
    string Header,
    bool IsDeviceScoped,
    IReadOnlyList<SettingsSectionViewModel> Sections);

/// <summary>The settings shell: the device switcher, dual-domain navigation groups, context bar, and active page.</summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly Dictionary<string, SettingsSectionViewModel> _sectionsByKey;
    private readonly ISettingsStore? _settings;
    private readonly RemoteClientRuntime? _remoteRuntime;
    private readonly CloudAutoStartService? _cloud;
    private readonly IProjectService? _projects;
    private readonly IModelProviderService? _localProviders;
    private readonly Remote.RemoteHostSettingsBridge? _remoteHostSettingsBridge;
    private string _selectedDeviceKey = SettingsDeviceOption.LocalKey;

    [ObservableProperty]
    private SettingsSectionViewModel _selected;

    [ObservableProperty]
    private SettingsDeviceOption _selectedDevice = null!;

    [ObservableProperty]
    private bool _isDevicePickerOpen;

    [ObservableProperty]
    private string _searchQuery = "";

    [ObservableProperty]
    private IReadOnlyList<SettingsSearchResult> _searchResults = [];

    [ObservableProperty]
    private bool _isSyncFromLocalOpen;

    [ObservableProperty]
    private bool _syncProvidersChecked = true;

    [ObservableProperty]
    private bool _syncMcpChecked = true;

    [ObservableProperty]
    private bool _syncAgentDefaultsChecked;

    [ObservableProperty]
    private bool _isExecutingSync;

    public SettingsViewModel(IServiceProvider services)
        : this(services, remoteClientOverride: null)
    {
    }

    internal SettingsViewModel(IServiceProvider services, Func<string, RemoteHostClient?>? remoteClientOverride)
    {
        _settings = services.GetService<ISettingsStore>();
        _remoteRuntime = services.GetService<RemoteClientRuntime>();
        _cloud = services.GetService<CloudAutoStartService>();
        _projects = services.GetService<IProjectService>();
        _localProviders = services.GetService<IModelProviderService>();
        _remoteHostSettingsBridge = services.GetService<Remote.RemoteHostSettingsBridge>();

        // 1. Device-scoped sections (13 pages across 3 groups)
        DeviceAi =
        [
            new("agents", LucideIconKind.Bot, AppLangResourceKind.SettingsNavAgents, () => ActivatorUtilities.CreateInstance<AgentsSettingsViewModel>(services), isDeviceScoped: true),
            new("providers", LucideIconKind.Plug, AppLangResourceKind.SettingsNavProviders, () => ActivatorUtilities.CreateInstance<ProvidersSettingsViewModel>(services), isDeviceScoped: true),
            new("mcp", LucideIconKind.Blocks, () => Plugins.PluginText.Get("MCP 服务", "MCP Servers"), () => ActivatorUtilities.CreateInstance<McpSettingsViewModel>(services), isDeviceScoped: true),
            new("skills", LucideIconKind.Sparkles, () => Plugins.PluginText.Get("技能与记忆", "Skills & Memory"), () => ActivatorUtilities.CreateInstance<SkillsSettingsViewModel>(services), isDeviceScoped: true),
            new("budget", LucideIconKind.ShieldAlert, () => Plugins.PluginText.Get("用量预算", "Usage Budget"), () => ActivatorUtilities.CreateInstance<BudgetSettingsViewModel>(services), isDeviceScoped: true),
        ];
        DeviceEnvironment =
        [
            new("workspace-cleanup", LucideIconKind.FolderGit2, AppLangResourceKind.SettingsNavWorkspaces, () => ActivatorUtilities.CreateInstance<WorkspaceCleanupSettingsViewModel>(services), isDeviceScoped: true),
            new("sandboxes", LucideIconKind.Box, AppLangResourceKind.SettingsNavSandboxes, () => ActivatorUtilities.CreateInstance<SandboxesSettingsViewModel>(services), isDeviceScoped: true),
            new("terminal", LucideIconKind.SquareTerminal, AppLangResourceKind.SettingsNavTerminal, () => ActivatorUtilities.CreateInstance<TerminalSettingsViewModel>(services), isDeviceScoped: true),
            new("ssh", LucideIconKind.Server, AppLangResourceKind.SettingsNavSsh, () => ActivatorUtilities.CreateInstance<SshSettingsViewModel>(services), isDeviceScoped: true),
            new("plugins", LucideIconKind.Puzzle, () => Plugins.PluginText.Get("插件", "Plugins"), () => ActivatorUtilities.CreateInstance<Plugins.Settings.PluginsSettingsViewModel>(services), isDeviceScoped: true),
        ];
        DeviceSystem =
        [
            new("general", LucideIconKind.SlidersHorizontal, AppLangResourceKind.SettingsNavGeneral, () => ActivatorUtilities.CreateInstance<GeneralSettingsViewModel>(services), isDeviceScoped: true),
            new("remote", LucideIconKind.MonitorSmartphone, AppLangResourceKind.SettingsNavRemote, () => ActivatorUtilities.CreateInstance<Remote.RemoteAccessSettingsViewModel>(services), isDeviceScoped: true),
            new("about", LucideIconKind.Info, AppLangResourceKind.SettingsNavAbout, () => ActivatorUtilities.CreateInstance<AboutSettingsViewModel>(services), isDeviceScoped: true),
        ];

        // 2. Client-local & Account-global sections (6 pages across 2 groups — never depend on selected remote host)
        ClientInterface =
        [
            new("appearance", LucideIconKind.Palette, AppLangResourceKind.SettingsNavAppearance, () => ActivatorUtilities.CreateInstance<AppearanceSettingsViewModel>(services, ActivatorUtilities.CreateInstance<LayoutCustomizerViewModel>(services)), isDeviceScoped: false),
            new("shortcuts", LucideIconKind.Keyboard, AppLangResourceKind.SettingsNavShortcuts, () => ActivatorUtilities.CreateInstance<ShortcutsViewModel>(services), isDeviceScoped: false),
            new("experiments", LucideIconKind.FlaskConical, AppLangResourceKind.SettingsNavExperiments, () => ActivatorUtilities.CreateInstance<ExperimentsSettingsViewModel>(services), isDeviceScoped: false),
        ];
        AccountAndLinks =
        [
            new("account-devices", LucideIconKind.User, AppLangResourceKind.SettingsNavAccountDevices, () => ActivatorUtilities.CreateInstance<Remote.AccountDevicesSettingsViewModel>(services), isDeviceScoped: false),
            new("wallet", LucideIconKind.Wallet, () => SettingsText.Get("钱包", "Wallet"), () => ActivatorUtilities.CreateInstance<WalletSettingsViewModel>(services), isDeviceScoped: false),
            new("remote-hosts", LucideIconKind.Monitor, AppLangResourceKind.SettingsNavRemoteHosts, () => ActivatorUtilities.CreateInstance<Remote.RemoteHostsSettingsViewModel>(services), isDeviceScoped: false),
        ];

        _sectionsByKey = All.ToDictionary(s => s.Key, StringComparer.Ordinal);
        foreach (var section in All)
        {
            section.SelectCommand = SelectCommand;
        }

        _selected = DeviceAi[0];
        _selected.IsSelected = true;

        RemoteSettings = new RemoteDeviceSettingsViewModel(
            _remoteRuntime,
            _cloud,
            _settings,
            _localProviders,
            switchToLocal: SwitchToLocalDevice,
            openLocalTerminal: () =>
            {
                SwitchToLocalDevice();
                Show("terminal");
            },
            openSyncFromLocal: OpenSyncFromLocal,
            clientOverride: remoteClientOverride);
        RemoteSettings.StateChanged += OnRemoteSettingsStateChanged;

        // Explicit "Configure host" entry point takes priority; otherwise follow active remote/cloud host in the sidebar.
        if (_remoteHostSettingsBridge?.TakePending() is { Length: > 0 } pendingHostId)
        {
            _selectedDeviceKey = SettingsDeviceOption.RemoteKey(pendingHostId);
        }
        else if (_projects is not null)
        {
            var (kind, target) = DeviceKeys.Parse(_projects.ActiveDeviceKey);
            if (kind == ProjectLocationKind.Remote && !string.IsNullOrWhiteSpace(target))
            {
                _selectedDeviceKey = SettingsDeviceOption.RemoteKey(target);
            }
        }

        RebuildDevices();

        _remoteHostSettingsBridge?.HostRequested += OnRemoteHostSettingsRequested;

        if (_remoteRuntime is not null)
        {
            _remoteRuntime.StateChanged += OnRemoteRuntimeChanged;
            _remoteRuntime.Hosts.Changed += OnRemoteHostsChanged;
        }
        if (_cloud is not null)
        {
            _cloud.Changed += OnCloudChanged;
            _cloud.RefreshIfStale(TimeSpan.FromSeconds(15));
        }
        _settings?.Changed += OnLocalSettingsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
    }

    /// <summary>Raised when a search result is clicked/activated so the view can navigate and scroll to the target option.</summary>
    public event EventHandler<SettingsSearchResult>? SearchTargetActivated;

    /// <summary>Raised when the navigation group headers change (e.g. target device switched or UI language changed).</summary>
    public event EventHandler? NavigationChanged;

    public RemoteDeviceSettingsViewModel RemoteSettings { get; }

    public ObservableCollection<SettingsDeviceOption> Devices { get; } = [];

    public bool HasMultipleDevices => Devices.Count > 1;

    public bool IsRemoteDeviceSelected => SelectedDevice is { IsLocal: false };

    public bool IsCurrentSectionDeviceScoped => Selected.IsDeviceScoped;

    public bool ShowRemoteContextBar => IsRemoteDeviceSelected && IsCurrentSectionDeviceScoped;

    public bool ShowGlobalScopeNotice => IsRemoteDeviceSelected && !IsCurrentSectionDeviceScoped;

    public bool ShowLocalContextBar => !IsRemoteDeviceSelected;

    public bool CanSyncFromLocal => ShowRemoteContextBar && SelectedDevice is { IsOnline: true } && RemoteSettings.IsLoaded;

    public bool IsSyncBusy => RemoteSettings.IsLoading || RemoteSettings.IsSaving;

    public string ContextDeviceBadgeText => SelectedDevice switch
    {
        { IsLocal: true } => SettingsText.Get("本机", "Local"),
        { IsCloud: true, IsOnline: true } => SettingsText.Get("云主机", "Cloud"),
        { IsCloud: true } => SettingsText.Get("云主机 · 离线", "Cloud · Offline"),
        { IsOnline: true } => SettingsText.Get("远端设备", "Remote"),
        _ => SettingsText.Get("远端离线", "Offline"),
    };

    public BadgeTone ContextDeviceBadgeTone => SelectedDevice?.StatusBadgeTone ?? BadgeTone.Info;

    public string ContextBreadcrumbText => IsCurrentSectionDeviceScoped
        ? $"{SelectedDevice.Name}  /  {Selected.Title}"
        : Selected.Title;

    public string ContextSyncText => RemoteSettings.IsSaving
        ? SettingsText.Get($"正在同步到 {SelectedDevice.Name}…", $"Syncing to {SelectedDevice.Name}…")
        : RemoteSettings.IsLoading
            ? SettingsText.Get("正在加载配置…", "Loading settings…")
            : !string.IsNullOrWhiteSpace(RemoteSettings.StatusBanner)
                ? RemoteSettings.StatusBanner!
                : SelectedDevice.IsOnline
                    ? SettingsText.Get("实时远程同步", "Live RPC")
                    : SelectedDevice.StatusBadge;

    public string GlobalScopeBadgeText => ClientInterface.Contains(Selected)
        ? SettingsText.Get("仅本机客户端", "This Client Only")
        : SettingsText.Get("账号全局", "Account-wide");

    public string GlobalScopeNoticeText => SettingsText.Get(
        $"「{Selected.Title}」属于{GlobalScopeBadgeText}，修改不会影响远端设备 {SelectedDevice.Name}。",
        $"\"{Selected.Title}\" is {GlobalScopeBadgeText} and does not affect remote device {SelectedDevice.Name}.");

    public string ReturnToRemoteLabel => SettingsText.Get($"返回 {SelectedDevice.Name} 配置", $"Back to {SelectedDevice.Name}");
    public string SwitchToLocalLabel => SettingsText.Get("切回本机", "Back to Local");
    public string SyncFromLocalButtonLabel => SettingsText.Get("从本机同步配置", "Push from Local");
    public string RefreshRemoteLabel => SettingsText.Get("刷新", "Refresh");
    public string DevicePickerTitle => SettingsText.Get("选择要配置的设备", "Select target device");
    public string DevicePickerFootnote => SettingsText.Get(
        "仅运行 Octopus 宿主的设备支持远程配置（SSH 主机请在「SSH 主机」页管理）。",
        "Only devices running Octopus Host support remote settings (manage SSH hosts in the SSH Hosts section).");
    public string ManageRemoteHostsLabel => SettingsText.Get("管理与配对更多远端主机 →", "Manage & pair remote hosts →");

    public string SyncModalTitle => SettingsText.Get(
        $"从本机推送配置到「{SelectedDevice.Name}」",
        $"Push settings from this computer to \"{SelectedDevice.Name}\"");
    public string SyncModalSubtitle => SettingsText.Get(
        "选择要推送的配置模块，API 密钥将通过端到端加密通道直接写入目标机密钥库。",
        "Choose which settings to push. API keys travel over the end-to-end encrypted channel into the target host's secret store.");
    public string SyncProvidersOptionLabel => SettingsText.Get(
        $"模型提供商与密钥（本机 {LocalCustomProviderCount} 个自定义提供商）",
        $"Model providers & keys ({LocalCustomProviderCount} custom providers on this computer)");
    public string SyncMcpOptionLabel => SettingsText.Get(
        $"MCP 服务清单（本机 {LocalMcpCount} 个服务）",
        $"MCP servers ({LocalMcpCount} servers on this computer)");
    public string SyncAgentsOptionLabel => SettingsText.Get(
        "智能体默认策略（打开方式 / 权限 / 默认模型 / ACP / 协作开关）",
        "Agent defaults (surface, permission, default model, ACP & collaboration switches)");
    public string SyncPushConfirmLabel => IsExecutingSync
        ? SettingsText.Get("正在推送…", "Pushing…")
        : SettingsText.Get("立即推送到目标设备", "Push to Target Device");
    public string CancelLabel => SettingsText.Get("取消", "Cancel");

    public int LocalCustomProviderCount => _localProviders?.ListProviders().Count(p => !CoWorkProviderIds.IsCoWorkProvider(p.Id)) ?? 0;
    public int LocalMcpCount => _settings?.Current.Agents.McpServers.Count ?? 0;

    public bool IsSearching => !string.IsNullOrWhiteSpace(SearchQuery);

    public bool HasSearchResults => SearchResults.Count > 0;

    public bool ShowNoSearchResults => IsSearching && SearchResults.Count == 0;

    public string SearchPlaceholder => SettingsText.Get("搜索设置…", "Search settings…");

    public string SearchNoResultsTitle => SettingsText.Get("没有找到匹配的设置", "No matching settings");

    public string SearchNoResultsHint => SettingsText.Get("试试更换中英文关键词", "Try another Chinese or English keyword");

    public string SearchClearLabel => SettingsText.Get("清空搜索", "Clear search");

    public string SearchResultCountText => SettingsText.Get(
        $"{SearchResults.Count} 个匹配项",
        SearchResults.Count == 1 ? "1 match" : $"{SearchResults.Count} matches");

    public IReadOnlyList<SettingsSectionViewModel> DeviceAi { get; }
    public IReadOnlyList<SettingsSectionViewModel> DeviceEnvironment { get; }
    public IReadOnlyList<SettingsSectionViewModel> DeviceSystem { get; }
    public IReadOnlyList<SettingsSectionViewModel> ClientInterface { get; }
    public IReadOnlyList<SettingsSectionViewModel> AccountAndLinks { get; }

    public IEnumerable<SettingsSectionViewModel> All =>
        DeviceAi.Concat(DeviceEnvironment).Concat(DeviceSystem).Concat(ClientInterface).Concat(AccountAndLinks);

    /// <summary>The dual-domain navigation groups in order: 3 target-device groups followed by 2 client/account groups.</summary>
    public IReadOnlyList<SettingsNavGroup> Groups
    {
        get
        {
            var deviceSuffix = IsRemoteDeviceSelected ? $" · {SelectedDevice.Name}" : "";
            var clientSuffix = IsRemoteDeviceSelected ? SettingsText.Get(" · 仅本机", " · Local") : "";
            var accountSuffix = IsRemoteDeviceSelected ? SettingsText.Get(" · 全局", " · Global") : "";
            // Plugin management for this computer lives in the main-shell plugin marketplace workspace; the settings
            // page is the only place that manages plugins on a remote host, so the nav entry only appears there.
            var environment = IsRemoteDeviceSelected
                ? DeviceEnvironment
                : DeviceEnvironment.Where(s => s.Key != "plugins").ToArray();
            return
            [
                new(AppLangResources.Get(AppLangResourceKind.SettingsGroupAi) + deviceSuffix, true, DeviceAi),
                new(SettingsText.Get("环境与运维", "Environment") + deviceSuffix, true, environment),
                new(SettingsText.Get("系统与宿主", "System & Host") + deviceSuffix, true, DeviceSystem),
                new(SettingsText.Get("此客户端界面", "Client Interface") + clientSuffix, false, ClientInterface),
                new(SettingsText.Get("账号与互联", "Account & Hosts") + accountSuffix, false, AccountAndLinks),
            ];
        }
    }

    /// <summary>The open section's key, for the sidebar's selection; setting it opens that section.</summary>
    public string SelectedKey
    {
        get => Selected.Key;
        set
        {
            if (value != Selected.Key) Show(value);
        }
    }

    /// <summary>The open page's view model: returns <see cref="RemoteSettings"/> for remote device-scoped pages, or the local page view model.</summary>
    public object Page => IsRemoteDeviceSelected && Selected.IsDeviceScoped ? RemoteSettings : Selected.Page;

    /// <summary>Opens the section with this key; an unknown key opens the agents page.</summary>
    public void Show(string? key)
    {
        if (_remoteHostSettingsBridge?.TakePending() is { Length: > 0 } pendingHostId)
        {
            SelectDeviceByKey(SettingsDeviceOption.RemoteKey(pendingHostId));
        }
        var resolved = key switch
        {
            "workspaces" => "workspace-cleanup",
            "remote-host-settings" => "agents",
            // The workbench layout customizer is embedded in the appearance page since the two were merged.
            "workbench-layout" => "appearance",
            _ => key,
        };
        Selected = All.FirstOrDefault(s => s.Key == resolved) ?? DeviceAi[0];
    }

    private void OnRemoteHostSettingsRequested(object? sender, string hostId)
    {
        UiContext.Run(() =>
        {
            SelectDeviceByKey(SettingsDeviceOption.RemoteKey(hostId));
            if (!Selected.IsDeviceScoped)
            {
                Show("agents");
            }
        });
    }

    /// <summary>Switches the target device being configured in Settings by device key (<c>local</c> or <c>remote:&lt;hostId&gt;</c>).</summary>
    public void SelectDeviceByKey(string key)
    {
        var match = Devices.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.Ordinal))
            ?? Devices.First();
        SelectDeviceOption(match);
    }

    public void RefreshDevices() => RebuildDevices();

    [RelayCommand]
    private void Select(SettingsSectionViewModel? section)
    {
        if (section is not null)
        {
            Selected = section;
        }
    }

    [RelayCommand]
    private void ToggleDevicePicker() => IsDevicePickerOpen = !IsDevicePickerOpen;

    [RelayCommand]
    private void SwitchToLocalDevice()
    {
        SelectDeviceByKey(SettingsDeviceOption.LocalKey);
    }

    [RelayCommand]
    private void ReturnToRemoteDeviceSection()
    {
        if (!Selected.IsDeviceScoped)
        {
            Show("agents");
        }
    }

    [RelayCommand]
    private void OpenRemoteHosts()
    {
        IsDevicePickerOpen = false;
        Show("remote-hosts");
    }

    [RelayCommand]
    private void OpenSyncFromLocal()
    {
        if (!CanSyncFromLocal) return;
        OnPropertyChanged(nameof(SyncModalTitle));
        OnPropertyChanged(nameof(SyncProvidersOptionLabel));
        OnPropertyChanged(nameof(SyncMcpOptionLabel));
        OnPropertyChanged(nameof(SyncAgentsOptionLabel));
        IsSyncFromLocalOpen = true;
    }

    [RelayCommand]
    private void CloseSyncFromLocal() => IsSyncFromLocalOpen = false;

    [RelayCommand]
    private async Task ExecuteSyncFromLocalAsync()
    {
        if (IsExecutingSync) return;
        IsExecutingSync = true;
        OnPropertyChanged(nameof(SyncPushConfirmLabel));
        try
        {
            await RemoteSettings.PushFromLocalAsync(SyncProvidersChecked, SyncMcpChecked, SyncAgentDefaultsChecked);
            IsSyncFromLocalOpen = false;
        }
        finally
        {
            IsExecutingSync = false;
            OnPropertyChanged(nameof(SyncPushConfirmLabel));
        }
    }

    [RelayCommand]
    public void ClearSearch() => SearchQuery = "";

    [RelayCommand]
    public void ActivateSearchResult(SettingsSearchResult? result)
    {
        if (result is null)
        {
            return;
        }
        Show(result.SectionKey);
        SearchTargetActivated?.Invoke(this, result);
    }

    partial void OnSearchQueryChanged(string value) => UpdateSearchResults();

    private void UpdateSearchResults()
    {
        SearchResults = SettingsSearchCatalog.Search(SearchQuery, _sectionsByKey, result => ActivateSearchResult(result));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(HasSearchResults));
        OnPropertyChanged(nameof(ShowNoSearchResults));
        OnPropertyChanged(nameof(SearchResultCountText));
    }

    partial void OnSelectedChanged(SettingsSectionViewModel? oldValue, SettingsSectionViewModel newValue)
    {
        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }
        newValue.IsSelected = true;
        SyncRemoteTarget();
        NotifyContextProperties();
        OnPropertyChanged(nameof(Page));
        OnPropertyChanged(nameof(SelectedKey));
    }

    private void SelectDeviceOption(SettingsDeviceOption option)
    {
        IsDevicePickerOpen = false;
        _selectedDeviceKey = option.Key;
        foreach (var d in Devices)
        {
            d.IsSelected = ReferenceEquals(d, option);
        }
        SelectedDevice = option;
        if (!IsRemoteDeviceSelected && Selected.Key == "plugins")
        {
            Show("ssh");
        }
        SyncRemoteTarget();
        NotifyContextProperties();
        OnPropertyChanged(nameof(Page));
        NavigationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SyncRemoteTarget()
    {
        if (IsRemoteDeviceSelected && Selected.IsDeviceScoped)
        {
            RemoteSettings.SetTarget(SelectedDevice, Selected.Key);
        }
        else if (!IsRemoteDeviceSelected)
        {
            RemoteSettings.SetTarget(null, Selected.Key);
        }
    }

    private void RebuildDevices()
    {
        var list = new List<SettingsDeviceOption>();

        // 1. Local computer
        var localName = string.IsNullOrWhiteSpace(_settings?.Current.Remote.DeviceName)
            ? Environment.MachineName
            : _settings!.Current.Remote.DeviceName!.Trim();
        list.Add(new SettingsDeviceOption(
            key: SettingsDeviceOption.LocalKey,
            hostId: null,
            kind: SettingsDeviceKind.Local,
            name: localName,
            subtitle: SettingsText.Get("本机桌面", "This Computer"),
            statusBadge: SettingsText.Get("本机", "Local"),
            isOnline: true,
            isConnecting: false,
            isHibernated: false,
            cloudMachineId: null,
            select: SelectDeviceOption));

        // 2. Octopus Cloud host (even if hibernated or before first pairing)
        var addedIds = new HashSet<string>(StringComparer.Ordinal);
        var cloudMachine = _cloud?.Machine;
        if (cloudMachine is { DeviceId.Length: > 0 } cm)
        {
            addedIds.Add(cm.DeviceId);
            var connState = _remoteRuntime?.StateOf(cm.DeviceId) ?? RemoteHostState.Disconnected;
            var isOnline = connState == RemoteHostState.Connected;
            var isConnecting = connState == RemoteHostState.Connecting || cm.State is "starting" or "provisioning" or "stopping";
            var isHibernated = !isOnline && !isConnecting && cm.State == "hibernated";
            var subtitle = isOnline
                ? SettingsText.Get("Octopus Cloud · 运行中", "Octopus Cloud · Running")
                : isConnecting
                    ? SettingsText.Get("Octopus Cloud · 启动中", "Octopus Cloud · Starting")
                    : isHibernated
                        ? SettingsText.Get("Octopus Cloud · 已休眠", "Octopus Cloud · Hibernated")
                        : SettingsText.Get("Octopus Cloud · 离线", "Octopus Cloud · Offline");
            var badge = isOnline
                ? "Cloud"
                : isConnecting
                    ? SettingsText.Get("唤醒中", "Waking")
                    : isHibernated
                        ? SettingsText.Get("已休眠", "Hibernated")
                        : SettingsText.Get("离线", "Offline");
            list.Add(new SettingsDeviceOption(
                key: SettingsDeviceOption.RemoteKey(cm.DeviceId),
                hostId: cm.DeviceId,
                kind: SettingsDeviceKind.Cloud,
                name: string.IsNullOrWhiteSpace(cm.Name) ? "Octopus Cloud" : cm.Name,
                subtitle: subtitle,
                statusBadge: badge,
                isOnline: isOnline,
                isConnecting: isConnecting,
                isHibernated: isHibernated,
                cloudMachineId: cm.Id,
                select: SelectDeviceOption));
        }

        // 3. Paired remote Octopus hosts (excluding SSH hosts, which do not run Octopus Host)
        if (_remoteRuntime is not null)
        {
            foreach (var peer in _remoteRuntime.Hosts.Peers.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!addedIds.Add(peer.Id)) continue;
                var isCloudPeer = _remoteRuntime.IsCloudHost(peer.Id);
                var connState = _remoteRuntime.StateOf(peer.Id);
                var isOnline = connState == RemoteHostState.Connected;
                var isConnecting = connState == RemoteHostState.Connecting;
                var throughRelay = _remoteRuntime.IsThroughRelay(peer.Id);
                var subtitle = isOnline
                    ? (throughRelay ? SettingsText.Get("中继在线", "Online via Relay") : SettingsText.Get("局域网直连", "Online via LAN"))
                    : isConnecting
                        ? SettingsText.Get("正在连接…", "Connecting…")
                        : SettingsText.Get("离线", "Offline");
                var badge = isCloudPeer
                    ? (isOnline ? "Cloud" : SettingsText.Get("离线", "Offline"))
                    : isOnline
                        ? SettingsText.Get("远端", "Remote")
                        : isConnecting
                            ? SettingsText.Get("连接中", "Connecting")
                            : SettingsText.Get("离线", "Offline");
                list.Add(new SettingsDeviceOption(
                    key: SettingsDeviceOption.RemoteKey(peer.Id),
                    hostId: peer.Id,
                    kind: isCloudPeer ? SettingsDeviceKind.Cloud : SettingsDeviceKind.Peer,
                    name: peer.Name,
                    subtitle: subtitle,
                    statusBadge: badge,
                    isOnline: isOnline,
                    isConnecting: isConnecting,
                    isHibernated: false,
                    cloudMachineId: null,
                    select: SelectDeviceOption));
            }
        }

        Devices.Clear();
        foreach (var item in list)
        {
            Devices.Add(item);
        }

        var active = Devices.FirstOrDefault(d => string.Equals(d.Key, _selectedDeviceKey, StringComparison.Ordinal))
            ?? Devices[0];
        _selectedDeviceKey = active.Key;
        active.IsSelected = true;
        SelectedDevice = active;

        OnPropertyChanged(nameof(HasMultipleDevices));
        SyncRemoteTarget();
        NotifyContextProperties();
        OnPropertyChanged(nameof(Page));
        NavigationChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifyContextProperties()
    {
        OnPropertyChanged(nameof(IsRemoteDeviceSelected));
        OnPropertyChanged(nameof(IsCurrentSectionDeviceScoped));
        OnPropertyChanged(nameof(ShowRemoteContextBar));
        OnPropertyChanged(nameof(ShowGlobalScopeNotice));
        OnPropertyChanged(nameof(ShowLocalContextBar));
        OnPropertyChanged(nameof(CanSyncFromLocal));
        OnPropertyChanged(nameof(IsSyncBusy));
        OnPropertyChanged(nameof(ContextDeviceBadgeText));
        OnPropertyChanged(nameof(ContextDeviceBadgeTone));
        OnPropertyChanged(nameof(ContextBreadcrumbText));
        OnPropertyChanged(nameof(ContextSyncText));
        OnPropertyChanged(nameof(GlobalScopeBadgeText));
        OnPropertyChanged(nameof(GlobalScopeNoticeText));
        OnPropertyChanged(nameof(ReturnToRemoteLabel));
        OnPropertyChanged(nameof(SyncModalTitle));
    }

    private void OnRemoteSettingsStateChanged() => UiContext.Run(() =>
    {
        OnPropertyChanged(nameof(CanSyncFromLocal));
        OnPropertyChanged(nameof(IsSyncBusy));
        OnPropertyChanged(nameof(ContextSyncText));
    });

    private void OnRemoteRuntimeChanged(string hostId) => UiContext.Run(RebuildDevices);
    private void OnRemoteHostsChanged() => UiContext.Run(RebuildDevices);
    private void OnCloudChanged() => UiContext.Run(RebuildDevices);
    private void OnLocalSettingsChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        var localName = string.IsNullOrWhiteSpace(_settings?.Current.Remote.DeviceName)
            ? Environment.MachineName
            : _settings!.Current.Remote.DeviceName!.Trim();
        var currentLocal = Devices.FirstOrDefault(d => d.IsLocal);
        if (currentLocal is not null && !string.Equals(currentLocal.Name, localName, StringComparison.Ordinal))
        {
            RebuildDevices();
        }
    });

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        foreach (var section in All)
        {
            section.RefreshTitle();
        }
        RebuildDevices();
        OnPropertyChanged(nameof(SearchPlaceholder));
        OnPropertyChanged(nameof(SearchNoResultsTitle));
        OnPropertyChanged(nameof(SearchNoResultsHint));
        OnPropertyChanged(nameof(SearchClearLabel));
        OnPropertyChanged(nameof(SwitchToLocalLabel));
        OnPropertyChanged(nameof(SyncFromLocalButtonLabel));
        OnPropertyChanged(nameof(RefreshRemoteLabel));
        OnPropertyChanged(nameof(DevicePickerTitle));
        OnPropertyChanged(nameof(DevicePickerFootnote));
        OnPropertyChanged(nameof(ManageRemoteHostsLabel));
        OnPropertyChanged(nameof(SyncModalSubtitle));
        OnPropertyChanged(nameof(CancelLabel));
        if (IsSearching)
        {
            UpdateSearchResults();
        }
        else
        {
            OnPropertyChanged(nameof(SearchResultCountText));
        }
    }

    public void Dispose()
    {
        _remoteHostSettingsBridge?.HostRequested -= OnRemoteHostSettingsRequested;
        ArcLanguage.Changed -= OnLanguageChanged;
        if (_remoteRuntime is not null)
        {
            _remoteRuntime.StateChanged -= OnRemoteRuntimeChanged;
            _remoteRuntime.Hosts.Changed -= OnRemoteHostsChanged;
        }
        _cloud?.Changed -= OnCloudChanged;
        _settings?.Changed -= OnLocalSettingsChanged;
        RemoteSettings.StateChanged -= OnRemoteSettingsStateChanged;
        RemoteSettings.Dispose();

        foreach (var section in All.Where(s => s.IsPageCreated))
        {
            switch (section.Page)
            {
                case AgentsSettingsViewModel agents:
                    agents.FlushPending();
                    break;
                case WorkspaceCleanupSettingsViewModel workspaces:
                    workspaces.FlushPending();
                    break;
                case TerminalSettingsViewModel terminal:
                    terminal.FlushPending();
                    break;
            }
            section.DisposePage();
        }
    }
}
