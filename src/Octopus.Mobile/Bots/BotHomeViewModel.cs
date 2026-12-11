using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Mobile.Account;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;

namespace Octopus.Mobile.Bots;

/// <summary>One Bot row inside the Scheme B floating Left Drawer.</summary>
public sealed partial class BotHomeDrawerItemViewModel : ObservableObject
{
    private readonly Action<RemoteBot> _select;

    public BotHomeDrawerItemViewModel(RemoteBot bot, bool isActive, Action<RemoteBot> select, bool? isDefault = null)
    {
        Bot = bot;
        IsActive = isActive;
        _select = select;
        Name = bot.Name;
        Initial = bot.Name.Length > 0 ? bot.Name[..1].ToUpperInvariant() : "B";
        UsesAppLogo = bot.UsesAppLogo;
        IsDefault = isDefault ?? bot.UsesAppLogo;
        AvatarBrush = BotUiHelpers.ParseBrush(bot.Color, RemoteBot.DefaultOctopusColor);
        HostName = bot.Host.Name;
        IsHostOnline = bot.Host.IsOnline;
        var needs = bot.NeedsAttentionCount;
        HasBadge = needs > 0;
        BadgeText = needs > 99 ? "99+" : needs.ToString();
        IsWorking = bot.Host.IsOnline && bot.IsWorking;
    }

    public RemoteBot Bot { get; }
    public string Name { get; }
    public string Initial { get; }
    public bool UsesAppLogo { get; }
    public bool IsDefault { get; }
    public IBrush AvatarBrush { get; }
    public string HostName { get; }
    public bool IsHostOnline { get; }
    public bool HasBadge { get; }
    public string BadgeText { get; }
    public bool IsWorking { get; }

    [ObservableProperty] public partial bool IsActive { get; set; }

    [RelayCommand]
    private void Select() => _select(Bot);
}

/// <summary>
/// Scheme B Liquid Glass root view model:
/// 1. Automatically provisions an Octopus Cloud computer after sign-in when the user does not have one yet.
/// 2. Automatically creates a default <c>Octopus</c> Bot using the app's logo (<c>Assets/logo.png</c>) as its avatar.
/// 3. Lands directly on the active Bot's Home conversation, with a floating glass top bar:
///    - Top-left button opens the floating rounded Left Drawer (User info + Cloud status + Bots + Global Menu).
///    - Top-right button opens the thumb-friendly segmented Bottom Sheet for Bot Settings.
/// </summary>
public sealed partial class BotHomeViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private readonly List<RemoteHost> _watchedHosts = [];
    private readonly List<RemoteBot> _watchedBots = [];
    private readonly HashSet<string> _autoDefaultBotAttemptedHosts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ensuredCloudHostDefaults = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ensuredFullPermissionBots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _upgradedTerminalBots = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();

    // Armed while the setup hero sits on the "start & connect" step without a session or an error, so a Cloud host that
    // never comes online surfaces a retryable error instead of an endless spinner.
    private CancellationTokenSource? _connectWatchdog;

    private CoWorkIntegrationStatus? _walletStatus;
    private bool _autoCloudProvisionAttempted;
    private bool _autoCloudWakeAttempted;
    private bool _userSelectedBot;
    private bool _bootstrapRunning;
    private bool _bootstrapAgain;
    private bool _initialSyncDone;
    private bool _walletLoadedOnce;
    private int _walletRefreshing;
    private bool _disposed;

    public BotHomeViewModel(
        IRemoteWorkspace workspace,
        IAccountSession account,
        INavigator navigator,
        Action<Uri>? openBrowser = null,
        RemoteBot? initialBot = null,
        bool isSecondaryWorkspace = false)
    {
        _workspace = workspace;
        _account = account;
        _navigator = navigator;
        _openBrowser = openBrowser ?? MobileHost.OpenBrowser;
        IsSecondaryWorkspace = isSecondaryWorkspace;

        Bots = new BotsTabViewModel(workspace, navigator);
        SettingsTabLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.BotHomeSettingsTabGeneral),
            MobileLangResources.Get(MobileLangResourceKind.BotHomeSettingsTabSessions),
            MobileLangResources.Get(MobileLangResourceKind.BotHomeSettingsTabConnectors),
        ];

        _walletStatus = workspace.CachedCoWorkStatus;
        if (_walletStatus is not null) _walletLoadedOnce = true;

        workspace.Hosts.CollectionChanged += OnHostsChanged;
        workspace.CloudChanged += OnCloudChanged;
        workspace.WalletChanged += OnWalletChanged;
        workspace.ResumingChanged += OnResumingChanged;
        IsResuming = workspace.IsResuming;

        EnsureTaskTemplatesInitialized();
        RebuildDirectory();
        if (initialBot is not null)
        {
            _userSelectedBot = true;
            SelectBot(initialBot);
        }
        else
        {
            SyncActiveBot(autoSelectIfMissing: true);
        }
        IsInitialSyncing = _account.IsSignedIn && ActiveHomeSession is null;
        UpdateCloudAndSetupState();
    }

    /// <summary>True when pushed as a single-Bot secondary workspace from the 4-tab Bots tab (3-tab labeled dock + Back button, no drawer).</summary>
    public bool IsSecondaryWorkspace { get; }

    /// <summary>True when hosted as the standalone Bot-first root page (legacy rollback/A-B mode).</summary>
    public bool IsRootWorkspace => !IsSecondaryWorkspace;

    [RelayCommand]
    private void GoBack() => _navigator.Back();

    /// <summary>How long the "start &amp; connect" step may run before the setup hero reports that the Cloud host did not come online.</summary>
    internal TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(75);

    /// <summary>Longer allowance used while the server still reports the Cloud machine as provisioning or starting.</summary>
    internal TimeSpan CloudStartingTimeout { get; set; } = TimeSpan.FromMinutes(3);

    /// <summary>Reused Bots tab view model backing New Bot &amp; Import Link sheets right from Bot Home.</summary>
    public BotsTabViewModel Bots { get; }

    public IReadOnlyList<string> SettingsTabLabels { get; }
    public ObservableCollection<BotHomeDrawerItemViewModel> DrawerBots { get; } = [];
    public ObservableCollection<BotGroupCardViewModel> DrawerGroups { get; } = [];

    /// <summary>Raised whenever the embedded Home conversation session changes (null when showing setup/empty hero).</summary>
    public event Action<RemoteSession?>? ActiveSessionChanged;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveBot), nameof(ActiveBotName), nameof(ActiveBotInitial), nameof(ActiveBotUsesAppLogo), nameof(ActiveBotAvatarBrush), nameof(HeaderSubtitle))]
    public partial RemoteBot? ActiveBot { get; private set; }

    [ObservableProperty] public partial RemoteSession? ActiveHomeSession { get; private set; }
    [ObservableProperty] public partial BotDetailViewModel? ActiveBotDetail { get; private set; }

    [ObservableProperty] public partial bool IsLeftDrawerOpen { get; set; }
    [ObservableProperty] public partial bool IsBotSettingsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsGeneralTab), nameof(IsSettingsSessionsTab), nameof(IsSettingsConnectorsTab))]
    public partial int SettingsTabIndex { get; set; }

    [ObservableProperty] public partial bool IsResuming { get; private set; }
    [ObservableProperty] public partial bool IsInitialSyncing { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncStageText), nameof(HeaderSubtitle))]
    public partial int SyncStage { get; private set; } // 0 = Syncing, 1 = Connecting, 2 = Loading conversation
    [ObservableProperty] public partial bool IsBootstrapping { get; private set; }
    [ObservableProperty] public partial bool ShowInitialLoadingView { get; private set; }
    [ObservableProperty] public partial bool ShowSetupHero { get; private set; }
    [ObservableProperty] public partial bool ShowEmptyNoBotCard { get; private set; }
    [ObservableProperty] public partial string? SetupErrorText { get; private set; }
    [ObservableProperty] public partial bool IsSetupCoWorkRequired { get; private set; }

    /// <summary>0 = Provision Cloud, 1 = Start &amp; connect Cloud, 2 = Create default Octopus Bot, 3 = Ready.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StepCloudDone), nameof(StepCloudActive), nameof(StepConnectDone), nameof(StepConnectActive), nameof(StepBotDone), nameof(StepBotActive))]
    public partial int SetupStep { get; private set; }

    [ObservableProperty] public partial int AttentionCount { get; private set; }
    [ObservableProperty] public partial int OnlineHostCount { get; private set; }
    [ObservableProperty] public partial int TotalHostCount { get; private set; }
    [ObservableProperty] public partial bool IsCloudActionBusy { get; private set; }

    public bool HasActiveBot => ActiveBot is not null;
    public bool HasActiveSession => ActiveHomeSession is not null;
    public bool HasSetupError => !string.IsNullOrWhiteSpace(SetupErrorText);
    public bool HasDrawerBots => DrawerBots.Count > 0;
    public bool HasDrawerGroups => DrawerGroups.Count > 0;
    public bool HasAttention => AttentionCount > 0;
    public string AttentionBadgeText => AttentionCount > 99 ? "99+" : AttentionCount.ToString();

    public bool StepCloudDone => SetupStep > 0;
    public bool StepCloudActive => SetupStep == 0 && !HasSetupError;
    public bool StepConnectDone => SetupStep > 1;
    public bool StepConnectActive => SetupStep == 1 && !HasSetupError;
    public bool StepBotDone => SetupStep > 2;
    public bool StepBotActive => SetupStep == 2 && !HasSetupError;

    public bool IsSettingsGeneralTab => SettingsTabIndex == 0;
    public bool IsSettingsSessionsTab => SettingsTabIndex == 1;
    public bool IsSettingsConnectorsTab => SettingsTabIndex == 2;

    public string ActiveBotName => ActiveBot?.Name ?? RemoteBot.DefaultOctopusName;
    public string ActiveBotInitial => ActiveBotName.Length > 0 ? ActiveBotName[..1].ToUpperInvariant() : "O";
    public bool ActiveBotUsesAppLogo => ActiveBot is null || ActiveBot.UsesAppLogo;
    public bool ShouldPreferFullAccessForActiveBot => ActiveBot is { } bot && (bot.Host.IsCloud || bot.UsesAppLogo);
    public IBrush ActiveBotAvatarBrush => BotUiHelpers.ParseBrush(ActiveBot?.Color, RemoteBot.DefaultOctopusColor);

    public string SyncStageText => SyncStage switch
    {
        1 => MobileLangResources.Get(MobileLangResourceKind.BotHomeLoadingConnecting),
        2 => MobileLangResources.Get(MobileLangResourceKind.BotHomeLoadingConversation),
        _ => MobileLangResources.Get(MobileLangResourceKind.BotHomeLoadingSyncing),
    };

    public bool IsHeaderStatusOnline => ActiveBot?.Host.IsOnline == true && !IsBootstrapping && !IsInitialSyncing;
    public bool IsHeaderStatusBusy => IsInitialSyncing || IsBootstrapping || IsCloudActionBusy || (_workspace.CloudMachine?.State is "provisioning" or "starting");

    public string HeaderSubtitle
    {
        get
        {
            if (IsBootstrapping && !HasActiveSession)
            {
                return SetupStep switch
                {
                    0 => MobileLangResources.Get(MobileLangResourceKind.BotHomeSetupStepCloud),
                    1 => MobileLangResources.Get(MobileLangResourceKind.BotHomeSetupStepConnect),
                    _ => MobileLangResources.Get(MobileLangResourceKind.BotHomeSetupStepBot),
                };
            }
            if ((IsInitialSyncing || IsResuming) && !HasActiveSession)
            {
                return SyncStageText;
            }
            if (ActiveBot is { } bot)
            {
                var agent = bot.Host.Agents.FirstOrDefault(a => string.Equals(a.Id, bot.AgentId, StringComparison.OrdinalIgnoreCase))?.Name ?? bot.AgentId;
                return !string.IsNullOrWhiteSpace(bot.DefaultModelId)
                    ? $"{bot.Host.Name} · {agent} · {bot.DefaultModelId}"
                    : $"{bot.Host.Name} · {agent}";
            }
            return MobileLangResources.Get(MobileLangResourceKind.CloudBadge);
        }
    }

    // ---- User & Cloud card inside Left Drawer ----
    public string AccountName => _account.IsSignedIn
        ? (_account.Name ?? MobileLangResources.Get(MobileLangResourceKind.Account))
        : MobileLangResources.Get(MobileLangResourceKind.NotSignedIn);

    public string AccountInitial
    {
        get
        {
            var name = _account.Name?.Trim();
            return string.IsNullOrEmpty(name) ? "O" : char.ToUpperInvariant(name[0]).ToString();
        }
    }

    public string AccountServerDisplay
    {
        get
        {
            var raw = !string.IsNullOrWhiteSpace(_account.Server) ? _account.Server : _account.OfficialServer;
            return WelcomeViewModel.FormatHost(raw) ?? "octoterm.si";
        }
    }

    public bool HasWalletBalance => _walletStatus is { Bound: true, Status: "active", Wallet: not null };

    public string WalletBalanceText => _walletStatus is { Bound: true, Status: "active", Wallet: { } w }
        ? MobileWalletAmountOptionViewModel.FormatBalance(w.Currency, w.AvailableBalance)
        : "";

    public bool ShowCloudStrip => _workspace.IsCloudEnabled || _workspace.CloudMachine is not null || _workspace.Hosts.Any(h => h.IsCloud);

    public string CloudDisplayName =>
        _workspace.CloudMachine?.Name
        ?? _workspace.Hosts.FirstOrDefault(h => h.IsCloud)?.Name
        ?? "Octopus Cloud";

    public bool IsCloudOnline =>
        _workspace.Hosts.Any(h => h.IsCloud && h.IsOnline)
        || string.Equals(_workspace.CloudMachine?.State, "running", StringComparison.OrdinalIgnoreCase);

    public string CloudStatusText
    {
        get
        {
            if (IsCloudOnline) return MobileLangResources.Get(MobileLangResourceKind.BotHomeCloudRunning);
            if (_workspace.CloudMachine?.State is "provisioning" or "starting" || IsCloudActionBusy)
                return MobileLangResources.Get(MobileLangResourceKind.BotHomeCloudStarting);
            if (_workspace.CloudMachine is not null || _workspace.Hosts.Any(h => h.IsCloud))
                return MobileLangResources.Get(MobileLangResourceKind.BotHomeCloudHibernated);
            return MobileLangResources.Get(MobileLangResourceKind.BotHomeCloudNotProvisioned);
        }
    }

    public string HostsSummaryText => TotalHostCount == 0
        ? MobileLangResources.Get(MobileLangResourceKind.BotHomeCloudNotProvisioned)
        : $"{OnlineHostCount}/{TotalHostCount}";

    partial void OnActiveHomeSessionChanged(RemoteSession? value)
    {
        if (value is not null)
        {
            IsInitialSyncing = false;
            _initialSyncDone = true;
        }
        OnPropertyChanged(nameof(HasActiveSession));
        UpdateCloudAndSetupState();
        ActiveSessionChanged?.Invoke(value);
    }

    partial void OnIsBootstrappingChanged(bool value)
    {
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(IsHeaderStatusOnline));
        OnPropertyChanged(nameof(IsHeaderStatusBusy));
    }

    partial void OnSetupStepChanged(int value) => OnPropertyChanged(nameof(HeaderSubtitle));
    partial void OnSetupErrorTextChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) IsSetupCoWorkRequired = false;
        OnPropertyChanged(nameof(HasSetupError));
    }

    /// <summary>Called when <see cref="BotHomePage"/> attaches or is revealed again on the navigation stack.</summary>
    public async Task StartAsync()
    {
        if (_disposed) return;
        _ = RefreshWalletIfNeededAsync();
        await RefreshAndEnsureBootstrapAsync();
    }

    public async Task RefreshAsync()
    {
        if (_disposed) return;
        await RefreshAndEnsureBootstrapAsync();
    }

    private async Task RefreshAndEnsureBootstrapAsync()
    {
        var isFirstSync = !_initialSyncDone;
        if (isFirstSync && ActiveHomeSession is null && _account.IsSignedIn)
        {
            SyncStage = 0;
            IsInitialSyncing = true;
            UpdateCloudAndSetupState();
        }

        try
        {
            // When a Cloud host or online paired host is already known locally, kick off connection/bootstrap
            // immediately in parallel with the relay device/cloud refresh instead of blocking serially behind HTTPS.
            var hasKnownHost = _workspace.Hosts.Any(h => h.IsCloud || (h.IsOnline && h.IsPaired));
            var earlyBootstrap = hasKnownHost && !_disposed ? EnsureDefaultCloudAndBotAsync() : null;

            try
            {
                await _workspace.RefreshAsync();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
            }

            if (!_disposed && ActiveHomeSession is null && IsInitialSyncing)
            {
                SyncStage = 1;
                UpdateCloudAndSetupState();
            }

            if (earlyBootstrap is not null)
            {
                await earlyBootstrap;
            }
            if (!_disposed)
            {
                if (ActiveHomeSession is null && IsInitialSyncing)
                {
                    SyncStage = 2;
                    UpdateCloudAndSetupState();
                }
                await EnsureDefaultCloudAndBotAsync();
            }
        }
        finally
        {
            if (!_disposed)
            {
                _initialSyncDone = true;
                IsInitialSyncing = false;
                UpdateCloudAndSetupState();
            }
        }
    }

    /// <summary>
    /// Idempotent post-login bootstrap:
    /// 1. Ensures the signed-in user has an Octopus Cloud machine (auto-provisions if Cloud is enabled and none exists).
    /// 2. Wakes/connects the Cloud machine if hibernated or not yet connected.
    /// 3. Ensures a default <c>Octopus</c> Bot (with app logo avatar) exists on the Cloud host (or fallback online host).
    /// 4. Opens the default Bot's Home conversation right inside <see cref="BotHomePage"/>.
    /// </summary>
    public async Task EnsureDefaultCloudAndBotAsync()
    {
        if (_disposed || !_account.IsSignedIn) return;
        if (_bootstrapRunning)
        {
            _bootstrapAgain = true;
            return;
        }

        _bootstrapRunning = true;
        try
        {
            do
            {
                _bootstrapAgain = false;
                await RunBootstrapPassAsync(_lifetime.Token);
            }
            while (!_disposed && _bootstrapAgain);
        }
        finally
        {
            _bootstrapRunning = false;
            IsBootstrapping = false;
            UpdateCloudAndSetupState();
        }
    }

    private async Task RunBootstrapPassAsync(CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested) return;

        // 1. Check whether user already has a Cloud machine.
        var cloudHost = _workspace.Hosts.FirstOrDefault(h => h.IsCloud);
        var cloudMachine = _workspace.CloudMachine;
        var hasCloud = cloudHost is not null || cloudMachine is not null;

        if (_workspace.IsCloudEnabled && !hasCloud && !_autoCloudProvisionAttempted)
        {
            _autoCloudProvisionAttempted = true;
            SetupErrorText = null;
            SetupStep = 0;
            IsBootstrapping = true;
            UpdateCloudAndSetupState();
            try
            {
                cloudMachine = await _workspace.ProvisionCloudAsync(cancellationToken: ct);
                cloudHost = _workspace.Hosts.FirstOrDefault(h => h.IsCloud);
                hasCloud = cloudHost is not null || cloudMachine is not null;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested) SetSetupError(e);
            }
        }

        if (_disposed || ct.IsCancellationRequested) return;

        // 2. If a Cloud machine exists and is hibernated or disconnected, wake/connect it automatically.
        cloudHost = _workspace.Hosts.FirstOrDefault(h => h.IsCloud);
        cloudMachine = _workspace.CloudMachine;
        var cloudNeedsWake = cloudHost is { IsCloudHibernated: true }
            || string.Equals(cloudMachine?.State, "hibernated", StringComparison.OrdinalIgnoreCase);
        var cloudIsStarting = cloudMachine?.State is "provisioning" or "starting"
            || cloudHost?.CloudState is "provisioning" or "starting";

        if (cloudNeedsWake && !_autoCloudWakeAttempted)
        {
            _autoCloudWakeAttempted = true;
            SetupErrorText = null;
            SetupStep = 1;
            IsBootstrapping = true;
            UpdateCloudAndSetupState();
            try
            {
                var woken = await _workspace.WakeCloudAsync(cloudHost, ct);
                if (woken is not null) cloudHost = woken;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested) SetSetupError(e);
            }
        }
        else if (cloudHost is { IsOnline: false } && !cloudNeedsWake && !cloudIsStarting && !_autoCloudWakeAttempted)
        {
            _autoCloudWakeAttempted = true;
            SetupStep = 1;
            IsBootstrapping = true;
            UpdateCloudAndSetupState();
            try
            {
                var connected = await _workspace.ConnectCloudHostAsync(cloudHost, ct);
                if (connected is not null) cloudHost = connected;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested) SetSetupError(e);
            }
        }
        else if (cloudIsStarting && ActiveHomeSession is null)
        {
            SetupStep = 1;
            IsBootstrapping = true;
            UpdateCloudAndSetupState();
            return;
        }

        if (_disposed || ct.IsCancellationRequested) return;

        // 3. Determine the target host for the default Octopus Bot:
        //    prefer an online Cloud host; fall back to any online Bots-capable host when Cloud is disabled.
        cloudHost = _workspace.Hosts.FirstOrDefault(h => h.IsCloud && h.IsOnline);
        var targetHost = (cloudHost is not null && _workspace.SupportsBots(cloudHost))
            ? cloudHost
            : (!_workspace.IsCloudEnabled
                ? _workspace.Hosts.FirstOrDefault(h => h.IsOnline && h.IsPaired && _workspace.SupportsBots(h))
                : null);

        if (targetHost is not null)
        {
            var botDefaults = _workspace.CloudDefaultBotConfig;

            var defaultBot = targetHost.Bots.FirstOrDefault(b => b.UsesAppLogo);
            if (defaultBot is null)
            {
                // Always verify the live bot list directly from the host before auto-creating the default Octopus Bot:
                // RemoteWorkspace.Sync marks IsOnline = true before its background LoadAsync finishes applying host.Bots.
                // Note: RemoteWorkspace.RefreshBotsAsync joins any in-flight LoadOnceAsync bots fetch without duplicating RPCs.
                var botsLoaded = await _workspace.RefreshBotsAsync(targetHost, ct);
                if (_disposed || ct.IsCancellationRequested) return;
                if (!botsLoaded)
                {
                    RebuildDirectory();
                    UpdateCloudAndSetupState();
                    return;
                }
                defaultBot = targetHost.Bots.FirstOrDefault(b => b.UsesAppLogo);
            }

            if (defaultBot is null && _autoDefaultBotAttemptedHosts.Add(targetHost.Id))
            {
                SetupErrorText = null;
                SetupStep = 2;
                IsBootstrapping = true;
                UpdateCloudAndSetupState();
                try
                {
                    // Ensure Cloud host defaults (GUI + Full permission) before creating a brand-new default Bot.
                    await EnsureHostDefaultsAsync(targetHost, botDefaults, ct);
                    var preferredAgent = !string.IsNullOrWhiteSpace(botDefaults.AgentId)
                        ? botDefaults.AgentId
                        : (targetHost.Agents.FirstOrDefault()?.Id ?? CloudDefaultBotConfigInfo.DefaultAgentId);
                    defaultBot = await _workspace.CreateBotAsync(
                        targetHost,
                        new CreateRemoteBotRequest(
                            Name: RemoteBot.DefaultOctopusName,
                            AgentId: preferredAgent,
                            Color: RemoteBot.DefaultOctopusColor,
                            TemplateId: RemoteBot.DefaultOctopusTemplateId,
                            Soul: MobileLangResources.Get(MobileLangResourceKind.BotHomeDefaultSoul),
                            Model: botDefaults.Model,
                            Surface: botDefaults.Surface),
                        ct);
                    defaultBot.Icon = RemoteBot.DefaultOctopusIcon;
                    if (string.IsNullOrWhiteSpace(defaultBot.DefaultModelId))
                    {
                        defaultBot.DefaultModelId = botDefaults.Model;
                    }
                }
                catch (Exception e) when (e is IOException or OperationCanceledException)
                {
                    if (!ct.IsCancellationRequested) SetSetupError(e);
                }
            }

            if (defaultBot is not null)
            {
                // Run non-blocking host/bot defaults reconciliation in the background so entering the Bot chat
                // does not stall behind extra host/settings/update + bot/update round-trips over the relay.
                _ = EnsureHostDefaultsAsync(targetHost, botDefaults, ct);
                _ = EnsureBotFullPermissionAsync(defaultBot, ct);
            }

            if (defaultBot is not null && !_userSelectedBot && (ActiveBot is null || !ActiveBot.UsesAppLogo))
            {
                await SelectBotCoreAsync(defaultBot, ct);
            }
        }

        // 4. Fallback: if we still don't have an active Bot, pick the best available Bot across all hosts.
        if (ActiveBot is null)
        {
            var preferred = PickPreferredBot();
            if (preferred is not null)
            {
                await SelectBotCoreAsync(preferred, ct);
            }
        }
        else if (ActiveHomeSession is null)
        {
            await EnsureActiveBotHomeSessionAsync(ActiveBot, ct);
        }

        if (ActiveHomeSession is not null)
        {
            SetupStep = 3;
            SetupErrorText = null;
        }

        RebuildDirectory();
        UpdateCloudAndSetupState();
    }

    private RemoteBot? PickPreferredBot()
    {
        var all = _workspace.Hosts.SelectMany(h => h.Bots).ToList();
        if (all.Count == 0) return null;
        return all.FirstOrDefault(b => b.Host.IsCloud && b.UsesAppLogo && b.Host.IsOnline)
            ?? all.FirstOrDefault(b => b.Host.IsCloud && b.UsesAppLogo)
            ?? all.FirstOrDefault(b => b.UsesAppLogo && b.Host.IsOnline)
            ?? all.FirstOrDefault(b => b.UsesAppLogo)
            ?? all.FirstOrDefault(b => b.Host.IsOnline)
            ?? all[0];
    }

    private void SyncActiveBot(bool autoSelectIfMissing)
    {
        // If current active Bot was deleted, detach it and pick another.
        if (ActiveBot is not null && !_workspace.Hosts.SelectMany(h => h.Bots).Contains(ActiveBot))
        {
            SetActiveBot(null);
            ActiveHomeSession = null;
        }

        if (ActiveBot is null && autoSelectIfMissing)
        {
            var preferred = PickPreferredBot();
            if (preferred is not null)
            {
                _ = SelectBotCoreAsync(preferred, _lifetime.Token);
            }
        }
    }

    private void SetActiveBot(RemoteBot? bot)
    {
        if (ReferenceEquals(ActiveBot, bot)) return;
        ActiveBotDetail?.Dispose();
        ActiveBotDetail = bot is null
            ? null
            : new BotDetailViewModel(bot, _workspace, _navigator, BotDetailTab.Settings, openChatInline: OpenBotChatInline);
        ActiveBot = bot;
        foreach (var row in DrawerBots)
        {
            row.IsActive = bot is not null && ReferenceEquals(row.Bot, bot);
        }
        OnActiveBotWorkspaceChanged(bot);
        OnPropertyChanged(nameof(IsHeaderStatusOnline));
    }

    private async Task SelectBotCoreAsync(RemoteBot bot, CancellationToken ct)
    {
        SetActiveBot(bot);
        await EnsureActiveBotHomeSessionAsync(bot, ct);
    }

    private async Task EnsureHostDefaultsAsync(RemoteHost host, CloudDefaultBotConfigInfo botDefaults, CancellationToken ct)
    {
        if (!host.IsCloud || !host.IsOnline || !_workspace.SupportsHostSettings(host)) return;
        if (!_ensuredCloudHostDefaults.Add(host.Id)) return;
        try
        {
            await _workspace.UpdateHostSettingsAsync(
                host,
                new UpdateHostSettingsMessage
                {
                    DefaultSurface = botDefaults.Surface,
                    DefaultAgentId = botDefaults.AgentId,
                    DefaultPermission = PermissionModes.Full,
                },
                ct);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            _ensuredCloudHostDefaults.Remove(host.Id);
        }
    }

    private async Task EnsureBotFullPermissionAsync(RemoteBot bot, CancellationToken ct)
    {
        if (!bot.Host.IsCloud || !bot.Host.IsOnline || !_workspace.SupportsBots(bot.Host)) return;
        if (string.Equals(bot.PermissionMode, BotGroupPermissionModes.Auto, StringComparison.OrdinalIgnoreCase)) return;
        if (!_ensuredFullPermissionBots.Add(bot.Id)) return;
        try
        {
            await _workspace.UpdateBotAsync(
                bot,
                permissionMode: BotGroupPermissionModes.Auto,
                cancellationToken: ct);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            _ensuredFullPermissionBots.Remove(bot.Id);
        }
    }

    private async Task EnsureActiveBotHomeSessionAsync(RemoteBot bot, CancellationToken ct)
    {
        var botDefaults = _workspace.CloudDefaultBotConfig;
        var preferGui = botDefaults.IsGui && (bot.Host.IsCloud || bot.UsesAppLogo);

        // Prefer a genuine GUI chat when available; fall back to Home Chat / first chat.
        var homeChat = (preferGui
                ? bot.Chats.FirstOrDefault(c => c.IsHome && c.IsGui)
                  ?? bot.Chats.FirstOrDefault(c => c.IsOpen && c.IsGui)
                  ?? bot.Chats.FirstOrDefault(c => c.IsGui)
                : null)
            ?? bot.Chats.FirstOrDefault(c => c.IsHome)
            ?? bot.Chats.FirstOrDefault(c => string.Equals(c.Id, bot.HomeChatId, StringComparison.Ordinal))
            ?? bot.Chats.FirstOrDefault();

        // If a Cloud Bot's existing Home chat was created as a terminal on an older Cloud host whose
        // default surface was still "terminal", switch the Cloud host's DefaultSurface to "gui" via
        // host.settings and open a fresh GUI chat so ConversationPage connects cleanly.
        if (preferGui
            && homeChat is { IsGui: false }
            && bot.Host.IsCloud
            && bot.Host.IsOnline
            && _workspace.SupportsBots(bot.Host)
            && _upgradedTerminalBots.Add(bot.Id))
        {
            await EnsureHostDefaultsAsync(bot.Host, botDefaults, ct);
            try
            {
                var guiChat = await _workspace.CreateBotChatAsync(
                    bot,
                    new CreateRemoteBotChatRequest(bot.AgentId, "Home Chat"),
                    ct);
                if (guiChat.IsGui)
                {
                    homeChat = guiChat;
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                _upgradedTerminalBots.Remove(bot.Id);
            }
        }

        if (homeChat is null)
        {
            if (bot.Host.IsOnline && _workspace.SupportsBots(bot.Host))
            {
                try
                {
                    await EnsureHostDefaultsAsync(bot.Host, botDefaults, ct);
                    homeChat = await _workspace.CreateBotChatAsync(bot, new CreateRemoteBotChatRequest(bot.AgentId, "Home Chat"), ct);
                }
                catch (Exception e) when (e is IOException or OperationCanceledException)
                {
                    if (!ct.IsCancellationRequested) SetSetupError(e);
                    return;
                }
            }
            else
            {
                return;
            }
        }

        if (!homeChat.IsOpen && bot.Host.IsOnline)
        {
            try
            {
                homeChat = await _workspace.OpenBotChatAsync(homeChat, ct);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                if (!ct.IsCancellationRequested) SetSetupError(e);
            }
        }

        if (_disposed || ct.IsCancellationRequested || !ReferenceEquals(ActiveBot, bot)) return;
        ActiveChat = homeChat;
        var session = homeChat.ToRemoteSession();
        if (!ReferenceEquals(ActiveHomeSession, session))
        {
            ActiveHomeSession = session;
        }
        SetupStep = 3;
        UpdateCloudAndSetupState();
    }

    private void UpdateCloudAndSetupState()
    {
        var hasSession = ActiveHomeSession is not null;
        var cloudPending = _workspace.CloudMachine?.State is "provisioning" or "starting"
            || _workspace.Hosts.Any(h => h.IsCloud && h.CloudState is "provisioning" or "starting");

        ShowSetupHero = !hasSession && (IsBootstrapping || cloudPending || HasSetupError || (_initialSyncDone && _workspace.IsCloudEnabled));
        ShowInitialLoadingView = !hasSession && !ShowSetupHero && (IsInitialSyncing || IsResuming);
        ShowEmptyNoBotCard = !hasSession && !ShowSetupHero && !ShowInitialLoadingView;
        UpdateConnectWatchdog(hasSession, cloudPending);

        OnPropertyChanged(nameof(ShowCloudStrip));
        OnPropertyChanged(nameof(CloudDisplayName));
        OnPropertyChanged(nameof(IsCloudOnline));
        OnPropertyChanged(nameof(CloudStatusText));
        OnPropertyChanged(nameof(HeaderSubtitle));
        OnPropertyChanged(nameof(IsHeaderStatusOnline));
        OnPropertyChanged(nameof(IsHeaderStatusBusy));
        OnPropertyChanged(nameof(HostsSummaryText));
    }

    private void UpdateConnectWatchdog(bool hasSession, bool cloudPending)
    {
        var waiting = !_disposed && !hasSession && ShowSetupHero && !HasSetupError && SetupStep == 1;
        if (!waiting)
        {
            CancelConnectWatchdog();
            return;
        }

        if (_connectWatchdog is not null) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _connectWatchdog = cts;
        _ = RunConnectWatchdogAsync(cts, cloudPending ? CloudStartingTimeout : ConnectTimeout);
    }

    private void CancelConnectWatchdog()
    {
        var cts = _connectWatchdog;
        if (cts is null) return;
        _connectWatchdog = null;
        try { cts.Cancel(); }
        finally { cts.Dispose(); }
    }

    private async Task RunConnectWatchdogAsync(CancellationTokenSource cts, TimeSpan timeout)
    {
        try
        {
            await Task.Delay(timeout, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Resumes on the UI context. A state change that cancelled or replaced this watchdog wins over the elapsed timer.
        if (_disposed || !ReferenceEquals(_connectWatchdog, cts)) return;
        _connectWatchdog = null;
        cts.Dispose();
        if (ActiveHomeSession is not null || HasSetupError) return;

        IsSetupCoWorkRequired = false;
        SetupErrorText = MobileLangResources.Get(MobileLangResourceKind.BotHomeSetupConnectTimeout);
        UpdateCloudAndSetupState();
    }

    private void SetSetupError(Exception ex)
    {
        var msg = ex.Message;
        IsSetupCoWorkRequired = msg.Contains("CoWork", StringComparison.OrdinalIgnoreCase);
        SetupErrorText = string.IsNullOrWhiteSpace(msg)
            ? MobileLangResources.Get(MobileLangResourceKind.BotHomeSetupSubtitle)
            : msg;
    }

    // ---- Commands ----

    [RelayCommand]
    private void ToggleLeftDrawer()
    {
        if (IsSecondaryWorkspace) return;
        if (!IsLeftDrawerOpen) IsBotSettingsOpen = false;
        IsLeftDrawerOpen = !IsLeftDrawerOpen;
    }

    [RelayCommand]
    private void CloseLeftDrawer() => IsLeftDrawerOpen = false;

    [RelayCommand]
    private void OpenBotSettings()
    {
        IsLeftDrawerOpen = false;
        IsBotSettingsOpen = false;
        if (ActiveBot is not null)
        {
            _navigator.ShowBot(ActiveBot, BotDetailTab.Settings);
        }
        else
        {
            _navigator.ShowDashboard(HostsViewModel.TabBots);
        }
    }

    [RelayCommand]
    private void CloseBotSettings() => IsBotSettingsOpen = false;

    [RelayCommand]
    private async Task RetrySetupAsync()
    {
        SetupErrorText = null;
        _autoCloudProvisionAttempted = false;
        _autoCloudWakeAttempted = false;
        _autoDefaultBotAttemptedHosts.Clear();
        await RefreshAndEnsureBootstrapAsync();
    }

    [RelayCommand]
    private void BindCoWork()
    {
        var raw = !string.IsNullOrWhiteSpace(_account.Server) ? _account.Server : _account.OfficialServer;
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
        if (Uri.TryCreate(raw.TrimEnd('/') + "/account?view=settings", UriKind.Absolute, out var uri))
        {
            _openBrowser(uri);
        }
    }

    [RelayCommand]
    private async Task ActOnCloudAsync()
    {
        if (IsCloudActionBusy) return;
        var cloudHost = _workspace.Hosts.FirstOrDefault(h => h.IsCloud);
        if (cloudHost is { IsOnline: true, IsPaired: true })
        {
            IsLeftDrawerOpen = false;
            _navigator.ShowHost(cloudHost);
            return;
        }

        IsCloudActionBusy = true;
        UpdateCloudAndSetupState();
        try
        {
            if (_workspace.CloudMachine is null && cloudHost is null)
            {
                await _workspace.ProvisionCloudAsync(cancellationToken: _lifetime.Token);
            }
            else
            {
                await _workspace.WakeCloudAsync(cloudHost, _lifetime.Token);
            }
            await EnsureDefaultCloudAndBotAsync();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetSetupError(e);
        }
        finally
        {
            IsCloudActionBusy = false;
            UpdateCloudAndSetupState();
        }
    }

    public void SelectBot(RemoteBot bot)
    {
        _userSelectedBot = true;
        IsLeftDrawerOpen = false;
        _ = SelectBotCoreAsync(bot, _lifetime.Token);
    }

    [RelayCommand]
    private void OpenActivityDashboard()
    {
        IsLeftDrawerOpen = false;
        _navigator.ShowDevices();
    }

    [RelayCommand]
    private void OpenHostsDashboard()
    {
        IsLeftDrawerOpen = false;
        _navigator.ShowDevices();
    }

    [RelayCommand]
    private void OpenWorkspaces()
    {
        IsLeftDrawerOpen = false;
        var target = ActiveBot?.Host is { IsOnline: true, IsPaired: true } botHost
            ? botHost
            : _workspace.Hosts.FirstOrDefault(h => h.IsOnline && h.IsPaired);
        if (target is not null) _navigator.ShowHost(target);
        else _navigator.ShowDevices();
    }

    [RelayCommand]
    private void PairHost()
    {
        IsLeftDrawerOpen = false;
        _navigator.ShowAddHost();
    }

    [RelayCommand]
    private void OpenSettings()
    {
        IsLeftDrawerOpen = false;
        _navigator.ShowSettings();
    }

    [RelayCommand]
    private void OpenWallet()
    {
        IsLeftDrawerOpen = false;
        _navigator.ShowWallet();
    }

    [RelayCommand]
    private void OpenAccount()
    {
        IsLeftDrawerOpen = false;
        _navigator.ShowAccount();
    }

    [RelayCommand]
    private void OpenNewBot()
    {
        IsLeftDrawerOpen = false;
        Bots.OpenNewBotCommand.Execute(null);
    }

    [RelayCommand]
    private void OpenImportBot()
    {
        IsLeftDrawerOpen = false;
        Bots.OpenImportBotCommand.Execute(null);
    }

    public void OpenBotImportLink(string uri)
    {
        IsLeftDrawerOpen = false;
        IsBotSettingsOpen = false;
        Bots.OpenImportBotCommand.Execute(null);
        Bots.ImportLink = uri;
    }

    // ---- Directory & subscriptions ----

    private void RebuildDirectory()
    {
        UnhookWatched();
        foreach (var host in _workspace.Hosts)
        {
            _watchedHosts.Add(host);
            host.PropertyChanged += OnHostOrBotPropertyChanged;
            host.Bots.CollectionChanged += OnHostCollectionChanged;
            host.BotGroups.CollectionChanged += OnHostCollectionChanged;
            host.Projects.CollectionChanged += OnHostCollectionChanged;
            foreach (var bot in host.Bots)
            {
                _watchedBots.Add(bot);
                bot.PropertyChanged += OnHostOrBotPropertyChanged;
                bot.Chats.CollectionChanged += OnHostCollectionChanged;
                bot.Items.CollectionChanged += OnHostCollectionChanged;
            }
        }

        OnlineHostCount = _workspace.Hosts.Count(h => h.IsOnline && h.IsPaired);
        TotalHostCount = _workspace.Hosts.Count;

        var waitingSessions = _workspace.Hosts
            .Where(h => h.IsOnline && h.IsPaired)
            .SelectMany(h => h.Projects)
            .SelectMany(p => p.Sessions)
            .Count(s => s.Activity is SessionActivity.Waiting or SessionActivity.Error);
        var botAttention = _workspace.Hosts.SelectMany(h => h.Bots).Sum(b => b.NeedsAttentionCount);
        AttentionCount = waitingSessions + botAttention;
        OnPropertyChanged(nameof(HasAttention));
        OnPropertyChanged(nameof(AttentionBadgeText));
        OnPropertyChanged(nameof(HostsSummaryText));
        OnPropertyChanged(nameof(HasActiveBotPendingTasks));
        OnPropertyChanged(nameof(HasActiveBotWaitingChat));
        OnPropertyChanged(nameof(ActiveBotPendingTasksCount));
        OnPropertyChanged(nameof(SessionsDockBadge));
        OnPropertyChanged(nameof(TasksDockBadge));

        var orderedRawBots = _workspace.Hosts
            .SelectMany(h => h.Bots)
            .OrderByDescending(b => b.UsesAppLogo)
            .ThenByDescending(b => b.Host.IsCloud)
            .ThenByDescending(b => b.Host.IsOnline)
            .ThenByDescending(b => b.NeedsAttentionCount)
            .ThenBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var primaryDefault = orderedRawBots.FirstOrDefault(b => b.UsesAppLogo);
        var orderedBots = orderedRawBots
            .Select(b => new BotHomeDrawerItemViewModel(
                b,
                ActiveBot is not null && ReferenceEquals(ActiveBot, b),
                SelectBot,
                isDefault: primaryDefault is not null && ReferenceEquals(b, primaryDefault)))
            .ToList();

        DrawerBots.Clear();
        foreach (var item in orderedBots) DrawerBots.Add(item);
        OnPropertyChanged(nameof(HasDrawerBots));

        var groups = _workspace.Hosts
            .SelectMany(h => h.BotGroups)
            .OrderByDescending(g => g.Host.IsOnline)
            .ThenBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new BotGroupCardViewModel(g, grp =>
            {
                IsLeftDrawerOpen = false;
                _navigator.ShowBotGroup(grp);
            }))
            .ToList();

        DrawerGroups.Clear();
        foreach (var grp in groups) DrawerGroups.Add(grp);
        OnPropertyChanged(nameof(HasDrawerGroups));
    }

    private void UnhookWatched()
    {
        foreach (var host in _watchedHosts)
        {
            host.PropertyChanged -= OnHostOrBotPropertyChanged;
            host.Bots.CollectionChanged -= OnHostCollectionChanged;
            host.BotGroups.CollectionChanged -= OnHostCollectionChanged;
            host.Projects.CollectionChanged -= OnHostCollectionChanged;
        }
        _watchedHosts.Clear();
        foreach (var bot in _watchedBots)
        {
            bot.PropertyChanged -= OnHostOrBotPropertyChanged;
            bot.Chats.CollectionChanged -= OnHostCollectionChanged;
            bot.Items.CollectionChanged -= OnHostCollectionChanged;
        }
        _watchedBots.Clear();
    }

    private void OnHostsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        EnsureTaskTemplatesInitialized();
        RebuildDirectory();
        SyncActiveBot(autoSelectIfMissing: true);
        IsInitialSyncing = _account.IsSignedIn && ActiveHomeSession is null;
        UpdateCloudAndSetupState();
        _ = EnsureDefaultCloudAndBotAsync();
    }

    private void OnHostCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        EnsureTaskTemplatesInitialized();
        RebuildDirectory();
        SyncActiveBot(autoSelectIfMissing: true);
        IsInitialSyncing = _account.IsSignedIn && ActiveHomeSession is null;
        UpdateCloudAndSetupState();
    }

    private void OnHostOrBotPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;
        if (sender is RemoteHost && e.PropertyName is nameof(RemoteHost.Link) or nameof(RemoteHost.CloudState) or nameof(RemoteHost.IsPaired))
        {
            RebuildDirectory();
            UpdateCloudAndSetupState();
            _ = EnsureDefaultCloudAndBotAsync();
            return;
        }
        if (sender is RemoteBot bot && ReferenceEquals(bot, ActiveBot))
        {
            OnPropertyChanged(nameof(ActiveBotName));
            OnPropertyChanged(nameof(ActiveBotInitial));
            OnPropertyChanged(nameof(ActiveBotUsesAppLogo));
            OnPropertyChanged(nameof(ActiveBotAvatarBrush));
            OnPropertyChanged(nameof(HeaderSubtitle));
            if (e.PropertyName is nameof(RemoteBot.HomeChatId) or nameof(RemoteBot.AgentId))
            {
                _ = EnsureActiveBotHomeSessionAsync(bot, _lifetime.Token);
            }
        }
    }

    private void OnCloudChanged()
    {
        if (_disposed) return;
        UpdateCloudAndSetupState();
        _ = EnsureDefaultCloudAndBotAsync();
    }

    private void OnWalletChanged()
    {
        if (_disposed) return;
        _walletStatus = _workspace.CachedCoWorkStatus;
        OnPropertyChanged(nameof(HasWalletBalance));
        OnPropertyChanged(nameof(WalletBalanceText));
    }

    private void OnResumingChanged(bool resuming)
    {
        if (_disposed) return;
        IsResuming = resuming;
    }

    private async Task RefreshWalletIfNeededAsync()
    {
        if (_disposed || !_account.IsSignedIn || _walletLoadedOnce) return;
        if (Interlocked.Exchange(ref _walletRefreshing, 1) == 1) return;
        try
        {
            var status = await _workspace.GetCoWorkStatusAsync(_lifetime.Token).ConfigureAwait(false);
            if (_disposed) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed) return;
                _walletStatus = status;
                _walletLoadedOnce = true;
                OnPropertyChanged(nameof(HasWalletBalance));
                OnPropertyChanged(nameof(WalletBalanceText));
            });
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
        }
        finally
        {
            Volatile.Write(ref _walletRefreshing, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelConnectWatchdog();
        try { _lifetime.Cancel(); }
        catch (ObjectDisposedException) { }
        _lifetime.Dispose();
        _workspace.Hosts.CollectionChanged -= OnHostsChanged;
        _workspace.CloudChanged -= OnCloudChanged;
        _workspace.WalletChanged -= OnWalletChanged;
        _workspace.ResumingChanged -= OnResumingChanged;
        UnhookWatched();
        if (ActiveBot is not null)
        {
            ActiveBotDetail?.Dispose();
            ActiveBotDetail = null;
        }
        Bots.Dispose();
    }
}
