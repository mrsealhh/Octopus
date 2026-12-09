using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Usage;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings;

public sealed partial class RemoteAgentRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly Func<string, string?, Task> _onModelSave;
    private readonly bool _ready;

    public RemoteAgentRowViewModel(
        HostAgentSettingMessage model,
        Func<string, bool, Task> onToggle,
        Func<string, string?, Task> onModelSave)
    {
        Model = model;
        _onToggle = onToggle;
        _onModelSave = onModelSave;
        _isEnabled = model.Enabled;
        _defaultModelText = model.DefaultModel ?? "";
        _ready = true;
    }

    public HostAgentSettingMessage Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public bool Installed => Model.Installed;
    public bool SupportsAcp => Model.SupportsAcp;
    public string VersionBadge => !Model.Installed
        ? SettingsText.Get("未安装", "Not installed")
        : !string.IsNullOrWhiteSpace(Model.Version) ? $"v{Model.Version}" : SettingsText.Get("已安装", "Installed");
    public BadgeTone VersionTone => Model.Installed ? BadgeTone.Neutral : BadgeTone.Warning;
    public string ModelPlaceholder => SettingsText.Get("跟随全局默认", "Follow global default");
    public string SaveModelLabel => SettingsText.Get("保存", "Save");

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private string _defaultModelText = "";

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready)
        {
            _ = _onToggle(Model.Id, value);
        }
    }

    [RelayCommand]
    private Task SaveModelAsync() => _onModelSave(Model.Id, DefaultModelText);
}

public sealed partial class RemoteProviderRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly Func<string, bool, Task> _onToggleTunnel;
    private readonly bool _ready;

    public RemoteProviderRowViewModel(
        HostProviderSummaryMessage model,
        Func<string, bool, Task> onToggle,
        Func<string, bool, Task> onToggleTunnel)
    {
        Model = model;
        _onToggle = onToggle;
        _onToggleTunnel = onToggleTunnel;
        _isEnabled = model.Enabled;
        _allowRemoteTunnel = model.AllowRemoteTunnel;
        _ready = true;
    }

    public HostProviderSummaryMessage Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Protocol => Model.Protocol;
    public string Subtitle => string.IsNullOrWhiteSpace(Model.BaseUrl)
        ? SettingsText.Get($"{Model.ModelCount} 个模型", $"{Model.ModelCount} models")
        : $"{Model.BaseUrl} · " + SettingsText.Get($"{Model.ModelCount} 个模型", $"{Model.ModelCount} models");
    public string SecretBadge => Model.HasSecret
        ? SettingsText.Get("密钥就绪", "Key ready")
        : SettingsText.Get("未设密钥", "No key");
    public BadgeTone SecretTone => Model.HasSecret ? BadgeTone.Success : BadgeTone.Warning;
    public bool IsCoWork => CoWorkProviderIds.IsCoWorkProvider(Model.Id);
    public bool CanToggleTunnel => !IsCoWork;
    public string TunnelButtonText => AllowRemoteTunnel
        ? SettingsText.Get("允许远端隧道", "Tunnel On")
        : SettingsText.Get("关闭远端隧道", "Tunnel Off");

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TunnelButtonText))]
    private bool _allowRemoteTunnel;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready)
        {
            _ = _onToggle(Model.Id, value);
        }
    }

    [RelayCommand]
    private Task ToggleTunnelAsync()
    {
        var next = !AllowRemoteTunnel;
        AllowRemoteTunnel = next;
        return _onToggleTunnel(Model.Id, next);
    }
}

public sealed partial class RemoteMcpRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly bool _ready;

    public RemoteMcpRowViewModel(HostMcpServerMessage model, Func<string, bool, Task> onToggle)
    {
        Model = model;
        _onToggle = onToggle;
        _isEnabled = model.Enabled;
        _ready = true;
    }

    public HostMcpServerMessage Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Transport => Model.Transport.ToUpperInvariant();
    public string TargetText => string.Equals(Model.Transport, McpTransportKinds.Stdio, StringComparison.OrdinalIgnoreCase)
        ? string.Join(' ', new[] { Model.Command ?? "" }.Concat(Model.Args)).Trim()
        : (Model.Url ?? "");
    public string AssignBadge => string.Equals(Model.AssignMode, McpAssignModes.Selected, StringComparison.OrdinalIgnoreCase) && Model.AssignedAgentIds.Count > 0
        ? string.Join(", ", Model.AssignedAgentIds)
        : SettingsText.Get("全部智能体", "All agents");

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready)
        {
            _ = _onToggle(Model.Id, value);
        }
    }
}

public sealed partial class RemoteSshHostRowViewModel : ObservableObject
{
    private readonly Func<string, Task<SshHostTestResultMessage?>> _onTest;

    public RemoteSshHostRowViewModel(SshHostMessage model, Func<string, Task<SshHostTestResultMessage?>> onTest)
    {
        Model = model;
        _onTest = onTest;
    }

    public SshHostMessage Model { get; }
    public string Alias => Model.Alias;
    public string Protocol => Model.Protocol.ToUpperInvariant();
    public string AddressText
    {
        get
        {
            var user = string.IsNullOrWhiteSpace(Model.User) ? "" : $"{Model.User}@";
            var host = string.IsNullOrWhiteSpace(Model.HostName) ? Model.Alias : Model.HostName;
            var port = Model.Port is { } p ? $":{p}" : "";
            return $"{user}{host}{port}";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTestStatus))]
    private string? _testStatus;

    [ObservableProperty]
    private bool _isTesting;

    public bool HasTestStatus => !string.IsNullOrWhiteSpace(TestStatus);
    public string TestButtonLabel => SettingsText.Get("测试连接", "Test");

    [RelayCommand]
    private async Task TestAsync()
    {
        if (IsTesting) return;
        IsTesting = true;
        TestStatus = SettingsText.Get("正在测试…", "Testing…");
        try
        {
            var res = await _onTest(Model.Alias);
            if (res is null)
            {
                TestStatus = SettingsText.Get("主机不支持 SSH 测试", "Host does not support SSH testing");
            }
            else
            {
                var outcome = res.Outcome switch
                {
                    "connected" => SettingsText.Get("✓ 连通成功", "✓ Connected"),
                    "authNeeded" => SettingsText.Get("需要认证", "Auth needed"),
                    "moshMissing" => SettingsText.Get("缺少 mosh-server", "mosh-server missing"),
                    _ => SettingsText.Get("连接失败", "Failed"),
                };
                TestStatus = string.IsNullOrWhiteSpace(res.Detail) ? outcome : $"{outcome} · {res.Detail}";
            }
        }
        finally
        {
            IsTesting = false;
        }
    }
}

public sealed partial class RemotePluginRowViewModel : ObservableObject
{
    private readonly Func<string, bool, Task> _onToggle;
    private readonly bool _ready;

    public RemotePluginRowViewModel(HostPluginSummaryMessage model, Func<string, bool, Task> onToggle)
    {
        Model = model;
        _onToggle = onToggle;
        _isEnabled = model.Enabled;
        _ready = true;
    }

    public HostPluginSummaryMessage Model { get; }
    public string Id => Model.Id;
    public string Name => Model.Name;
    public string Version => string.IsNullOrWhiteSpace(Model.Version) ? "" : $"v{Model.Version}";
    public string Subtitle => string.IsNullOrWhiteSpace(Model.LastError)
        ? $"{Model.Id} · {Model.Source} · {Model.State}"
        : $"{Model.State} · {Model.LastError}";

    [ObservableProperty]
    private bool _isEnabled;

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready)
        {
            _ = _onToggle(Model.Id, value);
        }
    }
}

/// <summary>
/// Manages remote device &amp; Octopus Cloud settings over <c>host/settings/*</c>, adapting per section and host form factor
/// (Desktop vs Headless Cloud, Online vs Hibernated/Offline) with safety guardrails and push-from-local sync.
/// </summary>
public sealed partial class RemoteDeviceSettingsViewModel : ObservableObject, IDisposable
{
    private readonly RemoteClientRuntime? _remoteRuntime;
    private readonly CloudAutoStartService? _cloud;
    private readonly ISettingsStore? _localSettings;
    private readonly IModelProviderService? _localProviders;
    private readonly Action _switchToLocal;
    private readonly Action _openLocalTerminal;
    private readonly Action _openSyncFromLocal;
    private readonly Func<string, RemoteHostClient?>? _clientOverride;

    private HostSettingsSnapshotMessage? _lastSnapshot;
    private int _loadGeneration;
    private bool _applyingSnapshot;
    private bool _disposed;

    public RemoteDeviceSettingsViewModel(
        RemoteClientRuntime? remoteRuntime,
        CloudAutoStartService? cloud,
        ISettingsStore? localSettings,
        IModelProviderService? localProviders,
        Action switchToLocal,
        Action openLocalTerminal,
        Action openSyncFromLocal,
        Func<string, RemoteHostClient?>? clientOverride = null)
    {
        _remoteRuntime = remoteRuntime;
        _cloud = cloud;
        _localSettings = localSettings;
        _localProviders = localProviders;
        _switchToLocal = switchToLocal;
        _openLocalTerminal = openLocalTerminal;
        _openSyncFromLocal = openSyncFromLocal;
        _clientOverride = clientOverride;

        BuildOptions();
        ArcLanguage.Changed += OnLanguageChanged;
    }

    public event Action? StateChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(DeviceName), nameof(DeviceSubtitle), nameof(IsCloud), nameof(IsHibernated),
        nameof(ShowWakeGate), nameof(ShowOfflineGate), nameof(ShowConnectedContent),
        nameof(WakeButtonLabel), nameof(OfflineGateTitle), nameof(OfflineGateBody))]
    private SettingsDeviceOption? _device;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsAgentsSection), nameof(IsProvidersSection), nameof(IsMcpSection),
        nameof(IsSkillsSection), nameof(IsBudgetSection), nameof(IsWorkspacesSection),
        nameof(IsSandboxesSection), nameof(IsTerminalSection), nameof(IsSshSection),
        nameof(IsPluginsSection), nameof(IsGeneralSection), nameof(IsRemoteAccessSection),
        nameof(IsAboutSection))]
    private string _activeSectionKey = "agents";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoading), nameof(ShowConnectedContent), nameof(ShowUnsupportedBanner))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLoading), nameof(ShowConnectedContent), nameof(ShowUnsupportedBanner))]
    private bool _isLoaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConnectedContent), nameof(ShowUnsupportedBanner))]
    private bool _isHostUnsupported;

    [ObservableProperty]
    private bool _isSaving;

    [ObservableProperty]
    private bool _isWakingOrConnecting;

    [ObservableProperty]
    private bool _isRunningCleanup;

    [ObservableProperty]
    private bool _isScanningAgents;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    private string? _errorMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusBanner))]
    private string? _statusBanner;

    // Host metadata
    [ObservableProperty] private string _hostDeviceName = "";
    [ObservableProperty] private string _hostAppVersion = "";
    [ObservableProperty] private string _hostPlatform = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDesktopOnlyGeneral))]
    private bool _isHeadless;
    [ObservableProperty] private string _hostDataDirectory = "";
    [ObservableProperty] private bool _hostLanEnabled;
    [ObservableProperty] private int _hostLanPort = 47600;
    [ObservableProperty] private bool _hostRelayHostEnabled;

    // Agents & ACP & Collab
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGuiDefault), nameof(IsTerminalDefault))]
    private string _defaultSurface = "gui";
    [ObservableProperty] private string _defaultPermission = "default";
    [ObservableProperty] private string _defaultModel = "";
    [ObservableProperty] private string _acpAdapterPolicy = "use_local_runners";
    [ObservableProperty] private bool _acpEnableFormElicitation = true;
    [ObservableProperty] private bool _acpEnableUrlElicitation = true;
    [ObservableProperty] private bool _acpEnableClientFileSystem;
    [ObservableProperty] private bool _acpEnableClientTerminal;
    [ObservableProperty] private bool _useSystemProxy;
    [ObservableProperty] private bool _collabEnabled = true;
    [ObservableProperty] private string _collabDefaultIsolation = "shared";
    [ObservableProperty] private bool _collabEnableTerminalBridge = true;
    [ObservableProperty] private bool _allowRemoteHosts = true;

    // Providers inline add form
    [ObservableProperty] private bool _isAddingProvider;
    [ObservableProperty] private string _newProviderName = "";
    [ObservableProperty] private string _newProviderProtocol = "anthropic";
    [ObservableProperty] private string _newProviderBaseUrl = "";
    [ObservableProperty] private string _newProviderApiKey = "";
    [ObservableProperty] private string _newProviderModels = "";

    // MCP inline add form
    [ObservableProperty] private bool _isAddingMcp;
    [ObservableProperty] private string _newMcpName = "";
    [ObservableProperty] private string _newMcpTransport = "stdio";
    [ObservableProperty] private string _newMcpCommand = "";
    [ObservableProperty] private string _newMcpUrl = "";

    // Budget
    [ObservableProperty] private bool _budgetEnabled;
    [ObservableProperty] private string _budgetDailyText = "";
    [ObservableProperty] private string _budgetWeeklyText = "";
    [ObservableProperty] private string _budgetMonthlyText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBudgetFallbackModel))]
    private string _budgetAction = UsageBudgetActions.PauseAllAgents;
    [ObservableProperty] private string _budgetFallbackModel = "";

    // Workspaces
    [ObservableProperty] private string _workspaceRootDirectory = "";
    [ObservableProperty] private bool _cleanupDeleteMerged;
    [ObservableProperty] private bool _cleanupDeleteMergedBranch = true;
    [ObservableProperty] private bool _cleanupDeleteUnchanged;
    [ObservableProperty] private bool _cleanupDeleteInactive;
    [ObservableProperty] private int _cleanupInactiveDays = 30;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunCleanup), nameof(CleanupSummaryLine))]
    private int _cleanupCandidateCount;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CleanupSummaryLine))]
    private string? _cleanupLastSummary;

    // Terminal (device-side)
    [ObservableProperty] private string _shellPath = "";
    [ObservableProperty] private int _scrollbackLines = 10000;
    [ObservableProperty] private bool _confirmMultilinePaste = true;
    [ObservableProperty] private bool _enableShellIntegration = true;

    // General & Updates
    [ObservableProperty] private bool _restoreItemsOnStartup = true;
    [ObservableProperty] private bool _resumeAgentsOnRestart = true;
    [ObservableProperty] private bool _launchAtLogin;
    [ObservableProperty] private bool _closeToTray;
    [ObservableProperty] private string _updateMode = "notify";
    [ObservableProperty] private string _updateChannel = "stable";
    [ObservableProperty] private string _updateDeferDays = "0";

    public ObservableCollection<RemoteAgentRowViewModel> Agents { get; } = [];
    public ObservableCollection<RemoteProviderRowViewModel> Providers { get; } = [];
    public ObservableCollection<RemoteMcpRowViewModel> McpServers { get; } = [];
    public ObservableCollection<RemoteSshHostRowViewModel> SshHosts { get; } = [];
    public ObservableCollection<RemotePluginRowViewModel> Plugins { get; } = [];

    [ObservableProperty] private IReadOnlyList<SelectOption> _permissionOptions = [];
    [ObservableProperty] private IReadOnlyList<SelectOption> _acpPolicyOptions = [];
    [ObservableProperty] private IReadOnlyList<SelectOption> _collabIsolationOptions = [];
    [ObservableProperty] private IReadOnlyList<SelectOption> _providerProtocolOptions = [];
    [ObservableProperty] private IReadOnlyList<SelectOption> _mcpTransportOptions = [];
    [ObservableProperty] private IReadOnlyList<SelectOption> _budgetActionOptions = [];
    [ObservableProperty] private IReadOnlyList<SelectOption> _updateModeOptions = [];
    [ObservableProperty] private IReadOnlyList<SelectOption> _updateChannelOptions = [];
    [ObservableProperty] private IReadOnlyList<SelectOption> _updateDeferOptions = [];

    // Section visibility
    public bool IsAgentsSection => ActiveSectionKey == "agents";
    public bool IsProvidersSection => ActiveSectionKey == "providers";
    public bool IsMcpSection => ActiveSectionKey == "mcp";
    public bool IsSkillsSection => ActiveSectionKey == "skills";
    public bool IsBudgetSection => ActiveSectionKey == "budget";
    public bool IsWorkspacesSection => ActiveSectionKey == "workspace-cleanup";
    public bool IsSandboxesSection => ActiveSectionKey == "sandboxes";
    public bool IsTerminalSection => ActiveSectionKey == "terminal";
    public bool IsSshSection => ActiveSectionKey == "ssh";
    public bool IsPluginsSection => ActiveSectionKey == "plugins";
    public bool IsGeneralSection => ActiveSectionKey == "general";
    public bool IsRemoteAccessSection => ActiveSectionKey == "remote";
    public bool IsAboutSection => ActiveSectionKey == "about";

    public string DeviceName => Device?.Name ?? "";
    public string DeviceSubtitle => Device?.Subtitle ?? "";
    public bool IsCloud => Device?.IsCloud == true;
    public bool IsHibernated => Device?.IsHibernated == true;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasStatusBanner => !string.IsNullOrWhiteSpace(StatusBanner);
    public bool IsGuiDefault => string.Equals(DefaultSurface, "gui", StringComparison.OrdinalIgnoreCase);
    public bool IsTerminalDefault => !IsGuiDefault;
    public bool ShowDesktopOnlyGeneral => !IsHeadless;
    public bool ShowBudgetFallbackModel => string.Equals(BudgetAction, UsageBudgetActions.FallbackModel, StringComparison.Ordinal);
    public bool CanRunCleanup => !IsRunningCleanup && CleanupCandidateCount > 0;

    public bool ShowWakeGate => Device is { IsCloud: true, IsOnline: false };
    public bool ShowOfflineGate => Device is { IsCloud: false, IsOnline: false };
    public bool ShowLoading => Device is { IsOnline: true } && IsLoading && !IsLoaded && !IsHostUnsupported;
    public bool ShowUnsupportedBanner => Device is { IsOnline: true } && IsHostUnsupported;
    public bool ShowConnectedContent => Device is { IsOnline: true } && IsLoaded && !IsHostUnsupported;

    public bool HasAgents => Agents.Count > 0;
    public bool HasProviders => Providers.Count > 0;
    public bool HasNoProviders => IsLoaded && Providers.Count == 0;
    public bool HasMcpServers => McpServers.Count > 0;
    public bool HasNoMcpServers => IsLoaded && McpServers.Count == 0;
    public bool HasSshHosts => SshHosts.Count > 0;
    public bool HasNoSshHosts => IsLoaded && SshHosts.Count == 0;
    public bool HasPlugins => Plugins.Count > 0;
    public bool HasNoPlugins => IsLoaded && Plugins.Count == 0;

    public string WakeButtonLabel => IsWakingOrConnecting
        ? SettingsText.Get("正在唤醒云主机…", "Waking Cloud…")
        : SettingsText.Get("一键唤醒并加载设置", "Wake Cloud & Load Settings");

    public string WakeStageText
    {
        get
        {
            var stage = _cloud?.ActiveWakeProgress?.Stage ?? _cloud?.Machine?.Stage;
            if (string.IsNullOrWhiteSpace(stage))
            {
                return SettingsText.Get(
                    "云主机在空闲后会自动休眠以节省资源。唤醒后即可实时查看和修改智能体、模型提供商、MCP 与工作区配置。",
                    "Your Octopus Cloud host hibernates when idle. Wake it to configure its agents, providers, MCP servers, and workspaces live.");
            }
            return stage switch
            {
                "scheduling" => SettingsText.Get("正在调度云主机容器节点…", "Scheduling Cloud container…"),
                "starting_container" => SettingsText.Get("正在启动云主机容器环境…", "Starting Cloud container…"),
                "waiting_host" => SettingsText.Get("正在等待无界面宿主连入中继…", "Waiting for headless host to come online…"),
                _ => SettingsText.Get("正在连接云主机…", "Connecting to Cloud host…"),
            };
        }
    }

    public string OfflineGateTitle => SettingsText.Get($"无法连接到 {DeviceName}", $"Unable to reach {DeviceName}");
    public string OfflineGateBody => SettingsText.Get(
        "该设备当前离线。远程查看和修改设置需要目标设备上的 Octopus 处于在线状态。",
        "This device is currently offline. Octopus on the target machine must be online to inspect or edit its settings.");

    public string CleanupSummaryLine => string.IsNullOrWhiteSpace(CleanupLastSummary)
        ? SettingsText.Get($"当前检测到 {CleanupCandidateCount} 个可安全清理的工作区", $"{CleanupCandidateCount} workspaces ready for safe cleanup")
        : SettingsText.Get($"当前检测到 {CleanupCandidateCount} 个候选 · 上次清理：{CleanupLastSummary}", $"{CleanupCandidateCount} candidates · Last run: {CleanupLastSummary}");

    public string HostLanStatusText => HostLanEnabled
        ? SettingsText.Get($"已开启（端口 {HostLanPort}）", $"Enabled (port {HostLanPort})")
        : SettingsText.Get("已关闭", "Disabled");

    public string HostRelayStatusText => HostRelayHostEnabled
        ? SettingsText.Get("已开启（中继在线）", "Enabled (Relay online)")
        : SettingsText.Get("已关闭", "Disabled");

    public string HostModeBadge => IsHeadless
        ? SettingsText.Get("无界面宿主 (Headless)", "Headless Host")
        : SettingsText.Get("桌面宿主 (Desktop)", "Desktop Host");

    // Localized labels for AXAML bindings
    public string SwitchBackLabel => SettingsText.Get("切回本机", "Back to This Computer");
    public string ReconnectLabel => SettingsText.Get("重新连接", "Reconnect");
    public string PushFromLocalLabel => SettingsText.Get("从本机推送配置", "Push from Local");
    public string RescanAgentsLabel => SettingsText.Get("重新扫描", "Rescan");
    public string SyncCoWorkLabel => SettingsText.Get("同步 CoWork", "Sync CoWork");
    public string AddProviderLabel => SettingsText.Get("+ 添加提供商", "+ Add Provider");
    public string AddMcpLabel => SettingsText.Get("+ 添加 MCP 服务", "+ Add MCP Server");
    public string SaveLabel => SettingsText.Get("保存", "Save");
    public string CancelLabel => SettingsText.Get("取消", "Cancel");
    public string RunCleanupLabel => SettingsText.Get("立即清理", "Clean Up Now");
    public string OpenLocalTerminalLabel => SettingsText.Get("去本机修改样式", "Edit Local Style");
    public string LoadingText => SettingsText.Get($"正在从 {DeviceName} 加载配置…", $"Loading settings from {DeviceName}…");
    public string UnsupportedTitle => SettingsText.Get("目标主机版本过旧", "Remote host needs an update");
    public string UnsupportedBody => SettingsText.Get(
        "当前连接的远端 Octopus 版本尚未提供远程设置接口 (host/settings/*)。请将目标设备升级到最新版本后再试。",
        "The connected remote Octopus host does not advertise remote settings support (host/settings/*). Please update Octopus on that device.");

    public void SetTarget(SettingsDeviceOption? device, string sectionKey)
    {
        var deviceChanged = !string.Equals(Device?.Key, device?.Key, StringComparison.Ordinal);
        var becameOnline = device is { IsOnline: true } && Device is { IsOnline: false };
        Device = device;
        ActiveSectionKey = sectionKey;
        OnPropertyChanged(nameof(WakeStageText));
        OnPropertyChanged(nameof(LoadingText));

        if (device is null || device.IsLocal)
        {
            _loadGeneration++;
            IsLoaded = false;
            IsLoading = false;
            IsHostUnsupported = false;
            ErrorMessage = null;
            StatusBanner = null;
            return;
        }

        if (deviceChanged)
        {
            _loadGeneration++;
            _lastSnapshot = null;
            IsLoaded = false;
            IsLoading = false;
            IsHostUnsupported = false;
            ErrorMessage = null;
            StatusBanner = null;
            IsAddingProvider = false;
            IsAddingMcp = false;
            ClearCollections();
        }

        if (device.IsOnline && (deviceChanged || becameOnline || (!IsLoaded && !IsLoading && !IsHostUnsupported)))
        {
            _ = LoadAsync();
        }
    }

    public async Task LoadAsync(bool rescanAgents = false)
    {
        if (_disposed || Device is not { HostId.Length: > 0, IsOnline: true } target) return;
        var client = ResolveClient(target.HostId);
        if (client is null)
        {
            return;
        }

        var generation = ++_loadGeneration;
        IsLoading = true;
        IsHostUnsupported = false;
        ErrorMessage = null;
        StateChanged?.Invoke();

        try
        {
            if (!client.SupportsHostSettings)
            {
                if (generation == _loadGeneration && !_disposed)
                {
                    IsHostUnsupported = true;
                    IsLoaded = false;
                }
                return;
            }

            if (rescanAgents)
            {
                IsScanningAgents = true;
                try
                {
                    await client.ListAgentsAsync(rescan: true).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best effort rescan before snapshot fetch.
                }
                finally
                {
                    UiContext.Run(() => IsScanningAgents = false);
                }
            }

            var snapshot = await client.GetHostSettingsAsync().ConfigureAwait(false);
            UiContext.Run(() =>
            {
                if (_disposed || generation != _loadGeneration || Device?.HostId != target.HostId) return;
                ApplySnapshot(snapshot);
                IsLoaded = true;
                StatusBanner = null;
                StateChanged?.Invoke();
            });
        }
        catch (RemoteException ex) when (ex.Code == RemoteProtocol.MethodNotFound)
        {
            UiContext.Run(() =>
            {
                if (_disposed || generation != _loadGeneration) return;
                IsHostUnsupported = true;
                IsLoaded = false;
                StateChanged?.Invoke();
            });
        }
        catch (Exception ex) when (ex is IOException or RemoteException or OperationCanceledException)
        {
            UiContext.Run(() =>
            {
                if (_disposed || generation != _loadGeneration) return;
                ErrorMessage = ex.Message;
                StateChanged?.Invoke();
            });
        }
        finally
        {
            UiContext.Run(() =>
            {
                if (generation == _loadGeneration)
                {
                    IsLoading = false;
                    StateChanged?.Invoke();
                }
            });
        }
    }

    public async Task<bool> ApplyUpdateAsync(UpdateHostSettingsMessage update, string? successToast = null)
    {
        if (_disposed || Device is not { HostId.Length: > 0, IsOnline: true } target) return false;
        var client = ResolveClient(target.HostId);
        if (client is null) return false;

        var generation = _loadGeneration;
        IsSaving = true;
        ErrorMessage = null;
        StateChanged?.Invoke();
        try
        {
            var updated = await client.UpdateHostSettingsAsync(update).ConfigureAwait(false);
            UiContext.Run(() =>
            {
                if (_disposed || generation != _loadGeneration || Device?.HostId != target.HostId) return;
                ApplySnapshot(updated);
                IsLoaded = true;
                StatusBanner = successToast ?? SettingsText.Get($"已同步到 {target.Name}", $"Synced to {target.Name}");
                StateChanged?.Invoke();
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or RemoteException or OperationCanceledException)
        {
            UiContext.Run(() =>
            {
                if (_disposed || generation != _loadGeneration) return;
                if (_lastSnapshot is not null) ApplySnapshot(_lastSnapshot);
                ErrorMessage = ex.Message;
                StateChanged?.Invoke();
            });
            return false;
        }
        finally
        {
            UiContext.Run(() =>
            {
                IsSaving = false;
                StateChanged?.Invoke();
            });
        }
    }

    /// <summary>Pushes selected local settings (providers, MCP servers, agent defaults) to the active remote device.</summary>
    public async Task<bool> PushFromLocalAsync(bool pushProviders, bool pushMcp, bool pushAgentDefaults)
    {
        if (Device is not { HostId.Length: > 0, IsOnline: true } target) return false;
        var update = new UpdateHostSettingsMessage();
        var pushed = new List<string>();

        if (pushProviders && _localProviders is not null)
        {
            var list = new List<HostProviderUpsertMessage>();
            foreach (var p in _localProviders.ListProviders())
            {
                if (CoWorkProviderIds.IsCoWorkProvider(p.Id)) continue;
                string? secret = null;
                try { secret = await _localProviders.ReadSecretAsync(p.Id).ConfigureAwait(false); }
                catch (Exception) { }

                list.Add(new HostProviderUpsertMessage
                {
                    Id = p.Id,
                    Name = p.Name,
                    Protocol = ProviderProtocolNames.ToConfigName(p.Protocol),
                    BaseUrl = p.BaseUrl,
                    Enabled = p.Enabled,
                    AllowRemoteTunnel = p.AllowRemoteTunnel,
                    ApiKey = secret,
                    AuthEnvPreference = p.AuthEnvPreference,
                    ModelIds = [.. p.Models.Select(m => m.Id)],
                });
            }
            if (list.Count > 0)
            {
                update.UpsertProviders = list;
                pushed.Add(SettingsText.Get($"{list.Count} 个模型提供商", $"{list.Count} providers"));
            }
        }

        if (pushMcp && _localSettings is not null)
        {
            var mcps = _localSettings.Current.Agents.McpServers;
            if (mcps.Count > 0)
            {
                update.UpsertMcpServers =
                [
                    .. mcps.Select(m => new HostMcpServerMessage
                    {
                        Id = m.Id,
                        Name = m.Name,
                        Description = m.Description,
                        Transport = m.Transport,
                        Command = m.Command,
                        Args = [.. m.Args],
                        Url = m.Url,
                        Enabled = m.Enabled,
                        AssignMode = m.AssignMode,
                        AssignedAgentIds = [.. m.AssignedAgentIds],
                    }),
                ];
                pushed.Add(SettingsText.Get($"{mcps.Count} 个 MCP 服务", $"{mcps.Count} MCP servers"));
            }
        }

        if (pushAgentDefaults && _localSettings is not null)
        {
            var a = _localSettings.Current.Agents;
            update.DefaultSurface = a.DefaultSurface == AgentSurface.Gui ? "gui" : "terminal";
            update.DefaultPermission = a.DefaultPermission;
            update.DefaultModel = a.DefaultModel;
            update.ClearDefaultModel = string.IsNullOrWhiteSpace(a.DefaultModel);
            update.AcpEnableFormElicitation = a.AcpEnableFormElicitation;
            update.AcpEnableUrlElicitation = a.AcpEnableUrlElicitation;
            update.CollabEnabled = a.Collab.Enabled;
            update.CollabEnableTerminalBridge = a.Collab.EnableTerminalBridge;
            pushed.Add(SettingsText.Get("智能体默认策略", "agent defaults"));
        }

        if (pushed.Count == 0)
        {
            StatusBanner = SettingsText.Get("本机没有可推送的配置项", "Nothing selected to push from this computer.");
            return false;
        }

        var summary = SettingsText.Get(
            $"已推送 {string.Join("、", pushed)} 到 {target.Name}",
            $"Pushed {string.Join(", ", pushed)} to {target.Name}");
        return await ApplyUpdateAsync(update, summary);
    }

    // ---- Commands ----

    [RelayCommand]
    private void SwitchToLocal() => _switchToLocal();

    [RelayCommand]
    private void OpenLocalTerminal() => _openLocalTerminal();

    [RelayCommand]
    private void OpenSyncFromLocal() => _openSyncFromLocal();

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(rescanAgents: false);

    [RelayCommand]
    private Task RescanAgentsAsync() => LoadAsync(rescanAgents: true);

    [RelayCommand]
    private void SelectGuiSurface()
    {
        if (DefaultSurface != "gui")
        {
            DefaultSurface = "gui";
        }
    }

    [RelayCommand]
    private void SelectTerminalSurface()
    {
        if (DefaultSurface != "terminal")
        {
            DefaultSurface = "terminal";
        }
    }

    [RelayCommand]
    private async Task WakeOrConnectAsync()
    {
        if (IsWakingOrConnecting || Device is not { HostId.Length: > 0 } target) return;
        IsWakingOrConnecting = true;
        ErrorMessage = null;
        OnPropertyChanged(nameof(WakeButtonLabel));
        try
        {
            if (target.IsCloud && _cloud is not null)
            {
                if (!string.IsNullOrWhiteSpace(target.CloudMachineId))
                {
                    await _cloud.WakeAndConnectAsync(target.CloudMachineId).ConfigureAwait(false);
                }
                else
                {
                    await _cloud.ConnectCloudHostAsync(target.HostId).ConfigureAwait(false);
                }
            }
            else if (_remoteRuntime is not null)
            {
                await _remoteRuntime.ConnectAsync(target.HostId).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or RemoteException or OperationCanceledException)
        {
            UiContext.Run(() => ErrorMessage = ex.Message);
        }
        finally
        {
            UiContext.Run(() =>
            {
                IsWakingOrConnecting = false;
                OnPropertyChanged(nameof(WakeButtonLabel));
                OnPropertyChanged(nameof(WakeStageText));
                if (Device is { IsOnline: true } && !IsLoaded)
                {
                    _ = LoadAsync();
                }
            });
        }
    }

    [RelayCommand]
    private Task SaveDefaultModelAsync() => ApplyUpdateAsync(new UpdateHostSettingsMessage
    {
        DefaultModel = string.IsNullOrWhiteSpace(DefaultModel) ? null : DefaultModel.Trim(),
        ClearDefaultModel = string.IsNullOrWhiteSpace(DefaultModel),
    });

    [RelayCommand]
    private Task SyncCoWorkAsync() => ApplyUpdateAsync(
        new UpdateHostSettingsMessage { SyncCoWorkProviders = true },
        SettingsText.Get($"已触发 {DeviceName} 的 CoWork 模型同步", $"Synced CoWork models on {DeviceName}"));

    [RelayCommand]
    private void ToggleAddProvider() => IsAddingProvider = !IsAddingProvider;

    [RelayCommand]
    private async Task SaveNewProviderAsync()
    {
        if (string.IsNullOrWhiteSpace(NewProviderName))
        {
            ErrorMessage = SettingsText.Get("请输入提供商名称", "Please enter a provider name.");
            return;
        }
        var models = NewProviderModels
            .Split([',', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ok = await ApplyUpdateAsync(new UpdateHostSettingsMessage
        {
            UpsertProviders =
            [
                new HostProviderUpsertMessage
                {
                    Name = NewProviderName.Trim(),
                    Protocol = NewProviderProtocol,
                    BaseUrl = NewProviderBaseUrl.Trim(),
                    ApiKey = string.IsNullOrWhiteSpace(NewProviderApiKey) ? null : NewProviderApiKey.Trim(),
                    Enabled = true,
                    AllowRemoteTunnel = false,
                    ModelIds = models,
                },
            ],
        }, SettingsText.Get($"已在 {DeviceName} 添加提供商「{NewProviderName.Trim()}」", $"Added provider '{NewProviderName.Trim()}' on {DeviceName}"));

        if (ok)
        {
            NewProviderName = "";
            NewProviderBaseUrl = "";
            NewProviderApiKey = "";
            NewProviderModels = "";
            IsAddingProvider = false;
        }
    }

    [RelayCommand]
    private void ToggleAddMcp() => IsAddingMcp = !IsAddingMcp;

    [RelayCommand]
    private async Task SaveNewMcpAsync()
    {
        if (string.IsNullOrWhiteSpace(NewMcpName))
        {
            ErrorMessage = SettingsText.Get("请输入 MCP 服务名称", "Please enter an MCP server name.");
            return;
        }
        var isStdio = string.Equals(NewMcpTransport, McpTransportKinds.Stdio, StringComparison.OrdinalIgnoreCase);
        var parts = isStdio
            ? NewMcpCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

        var ok = await ApplyUpdateAsync(new UpdateHostSettingsMessage
        {
            UpsertMcpServers =
            [
                new HostMcpServerMessage
                {
                    Name = NewMcpName.Trim(),
                    Transport = NewMcpTransport,
                    Command = parts.Length > 0 ? parts[0] : null,
                    Args = parts.Length > 1 ? [.. parts.Skip(1)] : [],
                    Url = isStdio ? null : NewMcpUrl.Trim(),
                    Enabled = true,
                    AssignMode = McpAssignModes.All,
                },
            ],
        }, SettingsText.Get($"已在 {DeviceName} 添加 MCP「{NewMcpName.Trim()}」", $"Added MCP server '{NewMcpName.Trim()}' on {DeviceName}"));

        if (ok)
        {
            NewMcpName = "";
            NewMcpCommand = "";
            NewMcpUrl = "";
            IsAddingMcp = false;
        }
    }

    [RelayCommand]
    private Task SaveBudgetAsync() => ApplyUpdateAsync(new UpdateHostSettingsMessage
    {
        Budget = new HostBudgetSettingsMessage
        {
            Enabled = BudgetEnabled,
            DailyLimitUsd = ParsePositiveDouble(BudgetDailyText),
            WeeklyLimitUsd = ParsePositiveDouble(BudgetWeeklyText),
            MonthlyLimitUsd = ParsePositiveDouble(BudgetMonthlyText),
            Action = BudgetAction,
            FallbackModelId = string.IsNullOrWhiteSpace(BudgetFallbackModel) ? null : BudgetFallbackModel.Trim(),
        },
    });

    [RelayCommand]
    private Task SaveWorkspaceRootAsync() => ApplyUpdateAsync(new UpdateHostSettingsMessage
    {
        WorkspaceRootDirectory = string.IsNullOrWhiteSpace(WorkspaceRootDirectory) ? null : WorkspaceRootDirectory.Trim(),
        ClearWorkspaceRootDirectory = string.IsNullOrWhiteSpace(WorkspaceRootDirectory),
    });

    [RelayCommand]
    private async Task RunCleanupNowAsync()
    {
        if (IsRunningCleanup || Device is not { HostId.Length: > 0, IsOnline: true } target) return;
        var client = ResolveClient(target.HostId);
        if (client is null) return;
        IsRunningCleanup = true;
        OnPropertyChanged(nameof(CanRunCleanup));
        try
        {
            var res = await client.RunWorkspaceCleanupAsync().ConfigureAwait(false);
            UiContext.Run(() => StatusBanner = res.Summary);
            await LoadAsync();
        }
        catch (Exception ex) when (ex is IOException or RemoteException)
        {
            UiContext.Run(() => ErrorMessage = ex.Message);
        }
        finally
        {
            UiContext.Run(() =>
            {
                IsRunningCleanup = false;
                OnPropertyChanged(nameof(CanRunCleanup));
            });
        }
    }

    [RelayCommand]
    private Task SaveShellAndScrollbackAsync() => ApplyUpdateAsync(new UpdateHostSettingsMessage
    {
        Shell = string.IsNullOrWhiteSpace(ShellPath) ? null : ShellPath.Trim(),
        ClearShell = string.IsNullOrWhiteSpace(ShellPath),
        ScrollbackLines = ScrollbackLines,
    });

    [RelayCommand]
    private Task SaveDeviceNameAsync() => ApplyUpdateAsync(
        new UpdateHostSettingsMessage { DeviceName = HostDeviceName.Trim() },
        SettingsText.Get("已更新远端设备名称", "Updated remote device name"));

    // ---- Reactive Toggle Handlers ----

    partial void OnDefaultSurfaceChanged(string value) => PushIfInteractive(new UpdateHostSettingsMessage { DefaultSurface = value });
    partial void OnDefaultPermissionChanged(string value) => PushIfInteractive(new UpdateHostSettingsMessage { DefaultPermission = value });
    partial void OnAcpAdapterPolicyChanged(string value) => PushIfInteractive(new UpdateHostSettingsMessage { AcpAdapterPolicy = value });
    partial void OnAcpEnableFormElicitationChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { AcpEnableFormElicitation = value });
    partial void OnAcpEnableUrlElicitationChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { AcpEnableUrlElicitation = value });
    partial void OnAcpEnableClientFileSystemChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { AcpEnableClientFileSystem = value });
    partial void OnAcpEnableClientTerminalChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { AcpEnableClientTerminal = value });
    partial void OnUseSystemProxyChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { UseSystemProxy = value });
    partial void OnCollabEnabledChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CollabEnabled = value });
    partial void OnCollabDefaultIsolationChanged(string value) => PushIfInteractive(new UpdateHostSettingsMessage { CollabDefaultIsolation = value });
    partial void OnCollabEnableTerminalBridgeChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CollabEnableTerminalBridge = value });
    partial void OnAllowRemoteHostsChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { AllowRemoteHosts = value });
    partial void OnBudgetEnabledChanged(bool value)
    {
        if (!_applyingSnapshot && !_disposed) _ = SaveBudgetAsync();
    }
    partial void OnBudgetActionChanged(string value)
    {
        if (!_applyingSnapshot && !_disposed) _ = SaveBudgetAsync();
    }
    partial void OnCleanupDeleteMergedChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteMerged = value });
    partial void OnCleanupDeleteMergedBranchChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteMergedBranch = value });
    partial void OnCleanupDeleteUnchangedChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteUnchanged = value });
    partial void OnCleanupDeleteInactiveChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CleanupDeleteInactive = value });
    partial void OnCleanupInactiveDaysChanged(int value) => PushIfInteractive(new UpdateHostSettingsMessage { CleanupInactiveDays = value });
    partial void OnConfirmMultilinePasteChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { ConfirmMultilinePaste = value });
    partial void OnEnableShellIntegrationChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { EnableShellIntegration = value });
    partial void OnRestoreItemsOnStartupChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { RestoreItemsOnStartup = value });
    partial void OnResumeAgentsOnRestartChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { ResumeAgentsOnRestart = value });
    partial void OnLaunchAtLoginChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { LaunchAtLogin = value });
    partial void OnCloseToTrayChanged(bool value) => PushIfInteractive(new UpdateHostSettingsMessage { CloseToTray = value });
    partial void OnUpdateModeChanged(string value) => PushIfInteractive(new UpdateHostSettingsMessage { UpdateMode = value });
    partial void OnUpdateChannelChanged(string value) => PushIfInteractive(new UpdateHostSettingsMessage { UpdateChannel = value });
    partial void OnUpdateDeferDaysChanged(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days))
        {
            PushIfInteractive(new UpdateHostSettingsMessage { UpdateDeferDays = days });
        }
    }

    private void PushIfInteractive(UpdateHostSettingsMessage update)
    {
        if (_applyingSnapshot || _disposed) return;
        _ = ApplyUpdateAsync(update);
    }

    private RemoteHostClient? ResolveClient(string hostId) =>
        _clientOverride?.Invoke(hostId) ?? _remoteRuntime?.ClientOf(hostId);

    private void ApplySnapshot(HostSettingsSnapshotMessage s)
    {
        _lastSnapshot = s;
        _applyingSnapshot = true;
        try
        {
            HostDeviceName = s.DeviceName ?? Device?.Name ?? "";
            HostAppVersion = string.IsNullOrWhiteSpace(s.AppVersion) ? "—" : s.AppVersion;
            HostPlatform = string.IsNullOrWhiteSpace(s.Platform) ? "—" : s.Platform;
            IsHeadless = s.IsHeadless;
            HostDataDirectory = string.IsNullOrWhiteSpace(s.DataDirectory) ? "—" : s.DataDirectory;
            HostLanEnabled = s.LanEnabled;
            HostLanPort = s.LanPort;
            HostRelayHostEnabled = s.RelayHostEnabled;

            DefaultSurface = string.Equals(s.DefaultSurface, "gui", StringComparison.OrdinalIgnoreCase) ? "gui" : "terminal";
            DefaultPermission = string.IsNullOrWhiteSpace(s.DefaultPermission) ? PermissionModes.Default : s.DefaultPermission;
            DefaultModel = s.DefaultModel ?? "";
            AcpAdapterPolicy = string.IsNullOrWhiteSpace(s.AcpAdapterPolicy) ? "use_local_runners" : s.AcpAdapterPolicy;
            AcpEnableFormElicitation = s.AcpEnableFormElicitation;
            AcpEnableUrlElicitation = s.AcpEnableUrlElicitation;
            AcpEnableClientFileSystem = s.AcpEnableClientFileSystem;
            AcpEnableClientTerminal = s.AcpEnableClientTerminal;
            UseSystemProxy = s.UseSystemProxy;
            CollabEnabled = s.CollabEnabled;
            CollabDefaultIsolation = string.IsNullOrWhiteSpace(s.CollabDefaultIsolation) ? "shared" : s.CollabDefaultIsolation;
            CollabEnableTerminalBridge = s.CollabEnableTerminalBridge;
            AllowRemoteHosts = s.AllowRemoteHosts;

            if (s.Budget is { } b)
            {
                BudgetEnabled = b.Enabled;
                BudgetDailyText = b.DailyLimitUsd?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
                BudgetWeeklyText = b.WeeklyLimitUsd?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
                BudgetMonthlyText = b.MonthlyLimitUsd?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
                BudgetAction = UsageBudgetActions.IsKnown(b.Action) ? b.Action : UsageBudgetActions.PauseAllAgents;
                BudgetFallbackModel = b.FallbackModelId ?? "";
            }

            WorkspaceRootDirectory = s.WorkspaceRootDirectory ?? "";
            CleanupDeleteMerged = s.CleanupDeleteMerged;
            CleanupDeleteMergedBranch = s.CleanupDeleteMergedBranch;
            CleanupDeleteUnchanged = s.CleanupDeleteUnchanged;
            CleanupDeleteInactive = s.CleanupDeleteInactive;
            CleanupInactiveDays = s.CleanupInactiveDays;
            CleanupCandidateCount = s.CleanupCandidateCount;
            CleanupLastSummary = s.CleanupLastSummary;

            ShellPath = s.Shell ?? "";
            ScrollbackLines = s.ScrollbackLines;
            ConfirmMultilinePaste = s.ConfirmMultilinePaste;
            EnableShellIntegration = s.EnableShellIntegration;

            RestoreItemsOnStartup = s.RestoreItemsOnStartup;
            ResumeAgentsOnRestart = s.ResumeAgentsOnRestart;
            LaunchAtLogin = s.LaunchAtLogin;
            CloseToTray = s.CloseToTray;
            UpdateMode = string.IsNullOrWhiteSpace(s.UpdateMode) ? "notify" : s.UpdateMode;
            UpdateChannel = string.IsNullOrWhiteSpace(s.UpdateChannel) ? "stable" : s.UpdateChannel;
            UpdateDeferDays = Octopus.Core.Updates.UpdateSettingValues.NormalizeDeferDays(s.UpdateDeferDays).ToString(CultureInfo.InvariantCulture);

            ClearCollections();
            foreach (var a in s.Agents)
            {
                Agents.Add(new RemoteAgentRowViewModel(
                    a,
                    (id, enabled) => ApplyUpdateAsync(new UpdateHostSettingsMessage { ToggleAgentId = id, ToggleAgentEnabled = enabled }),
                    (id, model) => ApplyUpdateAsync(new UpdateHostSettingsMessage { SetAgentModelId = id, SetAgentModelValue = model ?? "" })));
            }
            foreach (var p in s.Providers)
            {
                Providers.Add(new RemoteProviderRowViewModel(
                    p,
                    (id, enabled) => ApplyUpdateAsync(new UpdateHostSettingsMessage { ToggleProviderId = id, ToggleProviderEnabled = enabled }),
                    (id, tunnel) => ApplyUpdateAsync(new UpdateHostSettingsMessage { ToggleProviderTunnelId = id, ToggleProviderTunnelEnabled = tunnel })));
            }
            foreach (var m in s.McpServers)
            {
                McpServers.Add(new RemoteMcpRowViewModel(
                    m,
                    (id, enabled) => ApplyUpdateAsync(new UpdateHostSettingsMessage { ToggleMcpServerId = id, ToggleMcpServerEnabled = enabled })));
            }
            foreach (var ssh in s.SshHosts)
            {
                SshHosts.Add(new RemoteSshHostRowViewModel(ssh, TestSshHostAsync));
            }
            foreach (var pl in s.Plugins)
            {
                Plugins.Add(new RemotePluginRowViewModel(
                    pl,
                    (id, enabled) => ApplyUpdateAsync(new UpdateHostSettingsMessage { TogglePluginId = id, TogglePluginEnabled = enabled })));
            }
        }
        finally
        {
            _applyingSnapshot = false;
        }

        NotifyCollectionFlags();
        OnPropertyChanged(nameof(HostLanStatusText));
        OnPropertyChanged(nameof(HostRelayStatusText));
        OnPropertyChanged(nameof(HostModeBadge));
    }

    private async Task<SshHostTestResultMessage?> TestSshHostAsync(string alias)
    {
        if (Device is not { HostId.Length: > 0, IsOnline: true } target) return null;
        var client = ResolveClient(target.HostId);
        if (client is null) return null;
        try
        {
            return await client.TestSshHostAsync(alias).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void ClearCollections()
    {
        Agents.Clear();
        Providers.Clear();
        McpServers.Clear();
        SshHosts.Clear();
        Plugins.Clear();
        NotifyCollectionFlags();
    }

    private void NotifyCollectionFlags()
    {
        OnPropertyChanged(nameof(HasAgents));
        OnPropertyChanged(nameof(HasProviders));
        OnPropertyChanged(nameof(HasNoProviders));
        OnPropertyChanged(nameof(HasMcpServers));
        OnPropertyChanged(nameof(HasNoMcpServers));
        OnPropertyChanged(nameof(HasSshHosts));
        OnPropertyChanged(nameof(HasNoSshHosts));
        OnPropertyChanged(nameof(HasPlugins));
        OnPropertyChanged(nameof(HasNoPlugins));
    }

    private void BuildOptions()
    {
        PermissionOptions =
        [
            new SelectOption(PermissionModes.Default, SettingsText.Get("默认（询问）", "Default (Ask)")),
            new SelectOption(PermissionModes.AcceptEdits, SettingsText.Get("自动接受文件编辑", "Accept Edits")),
            new SelectOption(PermissionModes.Auto, SettingsText.Get("自动批准安全操作", "Auto Approve")),
            new SelectOption(PermissionModes.Full, SettingsText.Get("完全访问", "Full Access")),
        ];
        AcpPolicyOptions =
        [
            new SelectOption("use_local_runners", SettingsText.Get("本地优先，缺省回退 npx / uvx", "Local first, fallback to npx / uvx")),
            new SelectOption("native_only", SettingsText.Get("仅使用已安装原生二进制", "Native binaries only")),
            new SelectOption("managed_registry", SettingsText.Get("允许从官方 ACP 注册表拉取", "Allow managed ACP Registry")),
        ];
        CollabIsolationOptions =
        [
            new SelectOption("shared", SettingsText.Get("共享当前工作目录（默认）", "Share current directory (Default)")),
            new SelectOption("worktree", SettingsText.Get("独立 Git Worktree 隔离", "Isolated Git Worktree")),
            new SelectOption("read_only", SettingsText.Get("只读审计模式", "Read-only audit")),
        ];
        ProviderProtocolOptions =
        [
            new SelectOption(ProviderProtocolNames.Anthropic, "Anthropic Messages"),
            new SelectOption(ProviderProtocolNames.OpenAIResponses, "OpenAI Responses"),
            new SelectOption(ProviderProtocolNames.OpenAIChat, "OpenAI Chat"),
            new SelectOption(ProviderProtocolNames.Gemini, "Gemini"),
        ];
        McpTransportOptions =
        [
            new SelectOption(McpTransportKinds.Stdio, "stdio (CLI)"),
            new SelectOption(McpTransportKinds.Http, "HTTP"),
            new SelectOption(McpTransportKinds.Sse, "SSE"),
        ];
        BudgetActionOptions =
        [
            new SelectOption(UsageBudgetActions.PauseAllAgents, SettingsText.Get("暂停所有智能体", "Pause all agents")),
            new SelectOption(UsageBudgetActions.PauseBackgroundOnly, SettingsText.Get("仅暂停后台/委派智能体", "Pause background/delegated only")),
            new SelectOption(UsageBudgetActions.FallbackModel, SettingsText.Get("降级到便宜模型", "Downgrade to fallback model")),
            new SelectOption(UsageBudgetActions.WarnOnly, SettingsText.Get("仅警告提示", "Warn only")),
        ];
        UpdateModeOptions =
        [
            new SelectOption("auto", SettingsText.Get("自动下载并在退出时安装", "Download automatically")),
            new SelectOption("notify", SettingsText.Get("仅提醒", "Notify only")),
            new SelectOption("off", SettingsText.Get("关闭自动检查", "Manual only")),
        ];
        UpdateChannelOptions =
        [
            new SelectOption("stable", SettingsText.Get("正式版 (Stable)", "Stable")),
            new SelectOption("preview", SettingsText.Get("预览版 (Preview)", "Preview")),
        ];
        UpdateDeferOptions =
        [
            new SelectOption("0", SettingsText.Get("立即更新（不延迟）", "Immediately")),
            new SelectOption("3", SettingsText.Get("每 3 天", "Every 3 days")),
            new SelectOption("7", SettingsText.Get("每 7 天", "Every 7 days")),
            new SelectOption("14", SettingsText.Get("每 14 天", "Every 14 days")),
            new SelectOption("30", SettingsText.Get("每 30 天", "Every 30 days")),
        ];
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e)
    {
        BuildOptions();
        OnPropertyChanged(nameof(WakeButtonLabel));
        OnPropertyChanged(nameof(WakeStageText));
        OnPropertyChanged(nameof(OfflineGateTitle));
        OnPropertyChanged(nameof(OfflineGateBody));
        OnPropertyChanged(nameof(CleanupSummaryLine));
        OnPropertyChanged(nameof(HostLanStatusText));
        OnPropertyChanged(nameof(HostRelayStatusText));
        OnPropertyChanged(nameof(HostModeBadge));
        OnPropertyChanged(nameof(SwitchBackLabel));
        OnPropertyChanged(nameof(ReconnectLabel));
        OnPropertyChanged(nameof(PushFromLocalLabel));
        OnPropertyChanged(nameof(RescanAgentsLabel));
        OnPropertyChanged(nameof(SyncCoWorkLabel));
        OnPropertyChanged(nameof(AddProviderLabel));
        OnPropertyChanged(nameof(AddMcpLabel));
        OnPropertyChanged(nameof(SaveLabel));
        OnPropertyChanged(nameof(CancelLabel));
        OnPropertyChanged(nameof(RunCleanupLabel));
        OnPropertyChanged(nameof(OpenLocalTerminalLabel));
        OnPropertyChanged(nameof(LoadingText));
        OnPropertyChanged(nameof(UnsupportedTitle));
        OnPropertyChanged(nameof(UnsupportedBody));
    }

    private static double? ParsePositiveDouble(string text) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val > 0 ? val : null;

    public void Dispose()
    {
        _disposed = true;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
