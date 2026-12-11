using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Projects;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Relay;
using TKCode.Arc;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Scheme A root dashboard: four bottom tabs (Activity inbox, Bots, Computers, Me / Account center).
/// Aggregates cross-host waiting/working sessions into Activity and cross-host Bots with multi-chat session management into Bots.
/// </summary>
public sealed partial class HostsViewModel : ObservableObject, IDisposable
{
    public const int TabActivity = 0;
    public const int TabBots = 1;
    public const int TabHosts = 2;
    public const int TabAccount = 3;

    public const int RecentTabWorking = 0;
    public const int RecentTabCompleted = 1;
    public const int CollapsedPendingApprovalsCount = 3;
    public const int CollapsedRecentlyCompletedCount = 5;
    public const int MaxRecentlyCompletedCount = 20;
    private static readonly TimeSpan RecentlyCompletedWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan ResolvedConfirmationDuration = TimeSpan.FromSeconds(3);

    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private readonly List<RemoteHost> _watchedHosts = [];
    private readonly List<RemoteProject> _watchedProjects = [];
    private readonly List<RemoteSession> _watchedSessions = [];
    private readonly Dictionary<RemoteHost, HostRowViewModel> _hostRows = [];
    private readonly Dictionary<RemoteSession, ActivitySessionRowViewModel> _activityRows = [];
    private readonly Dictionary<RemoteSession, RecentCompletedSessionRowViewModel> _recentCompletedRows = [];
    private readonly Dictionary<RemoteHost, DeviceSwitcherRowViewModel> _deviceSwitcherRows = [];
    private readonly Dictionary<string, WorkspaceQuickChipViewModel> _quickChips = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _approvalObservedAt = new(StringComparer.Ordinal);
    private readonly HashSet<string> _telemetryShownApprovals = new(StringComparer.Ordinal);
    private string? _activeWorkspaceHostId;
    private int _lastTelemetryTab;
    private RemotePendingApproval? _lastResolvedApproval;
    private int _resolvedBannerToken;
    private bool _userPickedRecentTab;
    private CoWorkIntegrationStatus? _walletStatus;
    private bool _walletLoadedOnce;
    private int _walletRefreshing;
    private bool _disposed;

    public HostsViewModel(IRemoteWorkspace workspace, IAccountSession account, INavigator navigator, Action<Uri>? openBrowser = null, MobileUpdater? updater = null, int initialTab = TabActivity, bool canGoBack = false)
    {
        Updater = updater ?? MobileUpdater.Unsupported;
        Updater.PropertyChanged += OnUpdaterChanged;
        _workspace = workspace;
        _account = account;
        _navigator = navigator;
        _openBrowser = openBrowser ?? (_ => { });
        ShowBack = canGoBack;
        SelectedTab = initialTab;
        _lastTelemetryTab = initialTab;
        MobileActivityTelemetry.RecordColdStartLandingTab(initialTab);
        IsSignedIn = account.IsSignedIn;
        Bots = new BotsTabViewModel(workspace, navigator);
        Account = new AccountPageViewModel(workspace, account, navigator, openBrowser, Updater);
        QuickSearch = new QuickSearchViewModel(workspace, navigator);
        QuickDispatch = new QuickDispatchViewModel(workspace, navigator);
        Bots.SummaryChanged += OnBotsSummaryChanged;
        MobileHost.Voice.Changed += OnVoiceChanged;
        workspace.Hosts.CollectionChanged += OnHostsChanged;
        workspace.OtherDevices.CollectionChanged += OnOtherDevicesChanged;
        workspace.ResumingChanged += OnResumingChanged;
        workspace.CloudChanged += OnCloudChanged;
        workspace.WalletChanged += OnWalletChanged;
        _walletStatus = workspace.CachedCoWorkStatus;
        if (_walletStatus is not null) _walletLoadedOnce = true;
        MobileDiagnostics.PendingNoticeChanged += OnDiagnosticsNoticeChanged;
        MobileDiagnostics.CollectionEnabledChanged += OnDiagnosticsConsentChanged;
        MobileSessionReadStore.Current.Changed += OnReadStoreChanged;
        IsResuming = workspace.IsResuming;
        SyncCrashNotice(MobileDiagnostics.PendingNotice);
        RebuildAll();
        RebuildOtherDevices();
        _ = RefreshPendingApprovalsAsync();
    }

    /// <summary>The app's updater: the "Me" tab's update row binds to it.</summary>
    public MobileUpdater Updater { get; }

    /// <summary>True when this dashboard page was pushed on top of Bot Home and should show a back button.</summary>
    public bool ShowBack { get; }

    [RelayCommand]
    private void Back() => _navigator.Back();

    /// <summary>Cross-host Bots tab state (accordion session cards, 1-tap approvals, New Bot &amp; Link Import sheets).</summary>
    public BotsTabViewModel Bots { get; }

    /// <summary>Account / Me tab state hosted inside the 4-tab shell.</summary>
    public AccountPageViewModel Account { get; }

    /// <summary>Cross-host Global Quick Search sheet state (hosts, groups, projects, sessions, bots).</summary>
    public QuickSearchViewModel QuickSearch { get; }

    /// <summary>Global Quick Dispatch sheet state (floating FAB on Activity tab, Phase 2).</summary>
    public QuickDispatchViewModel QuickDispatch { get; }

    /// <summary>Unresolved ACP permission / plan approvals surfaced inline in the Activity attention card (sorted by risk &amp; wait time).</summary>
    public ObservableCollection<InboxApprovalCardViewModel> PendingApprovals { get; } = [];

    /// <summary>Top-3 collapsed (or full when expanded) slice of <see cref="PendingApprovals"/> shown in the Activity inbox (§3.2).</summary>
    public ObservableCollection<InboxApprovalCardViewModel> VisiblePendingApprovals { get; } = [];

    /// <summary>Waiting/error sessions that do not already have an inline approval card, avoiding duplicate entries.</summary>
    public ObservableCollection<ActivitySessionRowViewModel> AttentionOnlySessions { get; } = [];

    /// <summary>C-class Bot NeedsYou decision cards unified into Activity as the single actionable surface (§2 &amp; §9).</summary>
    public ObservableCollection<InboxBotDecisionCardViewModel> PendingBotWorkItems { get; } = [];

    /// <summary>D-class disconnect alerts synthesized when an offline host still has running sessions (§6).</summary>
    public ObservableCollection<DisconnectedHostAlertViewModel> DisconnectedHostAlerts { get; } = [];

    /// <summary>Today's 1–3 Bot follow-up summary items shown in Tab 1 Activity (Phase 3 §4.5).</summary>
    public ObservableCollection<BotCalendarTaskCardViewModel> TodayFollowUps { get; } = [];

    /// <summary>1-tap project quick chips displayed directly inside the Octopus Cloud Hero Card.</summary>
    public ObservableCollection<WorkspaceQuickChipViewModel> CloudProjectChips { get; } = [];

    /// <summary>1-tap project &amp; group quick chips shown on the active Desktop workspace hero card.</summary>
    public ObservableCollection<WorkspaceQuickChipViewModel> WorkspaceQuickChips { get; } = [];

    /// <summary>Online paired Desktop computers selectable inside the Device Switcher sheet.</summary>
    public ObservableCollection<DeviceSwitcherRowViewModel> DeviceSwitcherRows { get; } = [];

    public bool HasPendingApprovals => PendingApprovals.Count > 0;
    public bool HasAttentionOnlySessions => AttentionOnlySessions.Count > 0;
    public bool HasPendingBotWorkItems => PendingBotWorkItems.Count > 0;
    public bool HasDisconnectedHostAlerts => DisconnectedHostAlerts.Count > 0;
    public bool HasTodayFollowUps => TodayFollowUps.Count > 0;
    public int HiddenPendingApprovalsCount => Math.Max(0, PendingApprovals.Count - CollapsedPendingApprovalsCount);
    public bool HasHiddenPendingApprovals => HiddenPendingApprovalsCount > 0;
    public int TotalAttentionBannerCount => PendingApprovals.Count + AttentionOnlySessions.Count + PendingBotWorkItems.Count + DisconnectedHostAlerts.Count;
    public bool HasAnyAttention => TotalAttentionBannerCount > 0;
    public string AttentionBannerTitle => MobileLangResources.Format(MobileLangResourceKind.DevicesAttentionBanner, TotalAttentionBannerCount);
    public bool HasOfflineHostsSummary => OfflineLocal.Count > 0;
    public string OfflineHostsSummaryText => MobileLangResources.Format(MobileLangResourceKind.InboxOfflineHostsSummary, OfflineLocal.Count);
    public bool ShowActivityNoDevices => IsEmpty;
    public bool ShowActivityAllClear => !IsEmpty && !HasAnyAttention && !HasRecentActivityModule;
    public bool HasCloudProjectChips => CloudProjectChips.Count > 0;
    public bool HasWorkspaceQuickChips => WorkspaceQuickChips.Count > 0;
    public string DevicesSummarySubtitle => MobileLangResources.Format(MobileLangResourceKind.DevicesSubtitle, Online.Count, _workspace.Hosts.Count);

    [ObservableProperty] public partial bool IsAttentionExpanded { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApprovalsExpandToggleText))]
    public partial bool IsApprovalsShowAll { get; set; }

    public string ApprovalsExpandToggleText => IsApprovalsShowAll
        ? MobileLangResources.Get(MobileLangResourceKind.InboxShowLess)
        : MobileLangResources.Format(MobileLangResourceKind.InboxShowMoreCount, HiddenPendingApprovalsCount);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResolvedConfirmation))]
    public partial string? ResolvedConfirmationText { get; private set; }

    public bool HasResolvedConfirmation => !string.IsNullOrWhiteSpace(ResolvedConfirmationText);

    [RelayCommand]
    private void ToggleAttentionExpanded() => IsAttentionExpanded = !IsAttentionExpanded;

    [RelayCommand]
    private void ToggleShowAllApprovals()
    {
        IsApprovalsShowAll = !IsApprovalsShowAll;
        SyncVisiblePendingApprovals();
    }

    [RelayCommand]
    private void SelectHostsTab() => SelectedTab = TabHosts;

    [RelayCommand]
    private void OpenBotCalendar() => _navigator.ShowBotCalendar();

    [RelayCommand]
    private void DispatchTask()
    {
        QuickDispatch.RefreshTargets();
        if (QuickDispatch.HasTargets)
        {
            QuickDispatch.OpenCommand.Execute(null);
            return;
        }
        SelectedTab = TabHosts;
    }

    [RelayCommand]
    private void OpenResolvedSession()
    {
        var target = _lastResolvedApproval;
        ResolvedConfirmationText = null;
        _lastResolvedApproval = null;
        if (target is not null) OpenApprovalSession(target);
    }

    /// <summary>Switches to Activity, expands the attention card, and highlights the matching approval card (for notification deep-links).</summary>
    public bool HighlightApprovalCard(string hostId, string? itemId, string? entryId)
    {
        SelectedTab = TabActivity;
        IsAttentionExpanded = true;
        var matched = false;
        foreach (var card in PendingApprovals)
        {
            var isMatch = string.Equals(card.Approval.Host.Id, hostId, StringComparison.Ordinal)
                && (string.IsNullOrWhiteSpace(itemId) || string.Equals(card.Approval.ItemId, itemId, StringComparison.Ordinal))
                && (string.IsNullOrWhiteSpace(entryId) || string.Equals(card.Approval.EntryId, entryId, StringComparison.Ordinal));
            card.IsHighlighted = isMatch;
            if (isMatch)
            {
                card.FromPushDeepLink = true;
                matched = true;
            }
        }
        if (matched && !IsApprovalsShowAll && !VisiblePendingApprovals.Any(c => c.IsHighlighted))
        {
            IsApprovalsShowAll = true;
            SyncVisiblePendingApprovals();
        }
        return matched;
    }

    // ---- Cross-host "In Progress / Recently Completed" compact module (#197) ----

    /// <summary>Deduplicated 7-day completed/errored sessions across online paired hosts (top 5 collapsed, up to 20 expanded).</summary>
    public ObservableCollection<RecentCompletedSessionRowViewModel> RecentlyCompletedSessions { get; } = [];

    [ObservableProperty] public partial bool IsRecentActivityExpanded { get; set; } = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecentWorkingTab), nameof(IsRecentCompletedTab), nameof(ShowRecentWorkingList), nameof(ShowRecentWorkingEmpty), nameof(ShowRecentCompletedList), nameof(ShowRecentCompletedEmpty), nameof(ShowMarkAllReadAction))]
    public partial int SelectedRecentTab { get; set; } = RecentTabWorking;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecentCompletedExpandToggleText))]
    public partial bool IsRecentCompletedShowAll { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRecentActivityModule), nameof(HasRecentlyCompleted), nameof(CanExpandRecentlyCompleted), nameof(RecentCompletedTabLabel), nameof(RecentCompletedExpandToggleText), nameof(ShowRecentCompletedList), nameof(ShowRecentCompletedEmpty))]
    public partial int TotalRecentlyCompletedCount { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnreadCompleted), nameof(UnreadCompletedBadgeText), nameof(ShowMarkAllReadAction))]
    public partial int UnreadCompletedCount { get; private set; }

    public bool HasRecentActivityModule => WorkingSessions.Count > 0 || TotalRecentlyCompletedCount > 0;
    public bool HasRecentlyCompleted => TotalRecentlyCompletedCount > 0;
    public bool IsRecentWorkingTab => SelectedRecentTab == RecentTabWorking;
    public bool IsRecentCompletedTab => SelectedRecentTab == RecentTabCompleted;
    public bool ShowRecentWorkingList => IsRecentWorkingTab && WorkingSessions.Count > 0;
    public bool ShowRecentWorkingEmpty => IsRecentWorkingTab && WorkingSessions.Count == 0;
    public bool ShowRecentCompletedList => IsRecentCompletedTab && RecentlyCompletedSessions.Count > 0;
    public bool ShowRecentCompletedEmpty => IsRecentCompletedTab && RecentlyCompletedSessions.Count == 0;
    public bool CanExpandRecentlyCompleted => TotalRecentlyCompletedCount > CollapsedRecentlyCompletedCount;
    public bool HasUnreadCompleted => UnreadCompletedCount > 0;
    public bool ShowMarkAllReadAction => IsRecentCompletedTab && HasUnreadCompleted;
    public string RecentWorkingTabLabel => $"{MobileLangResources.Get(MobileLangResourceKind.RecentActivityWorkingTab)} {WorkingSessions.Count}";
    public string RecentCompletedTabLabel => $"{MobileLangResources.Get(MobileLangResourceKind.RecentActivityCompletedTab)} {TotalRecentlyCompletedCount}";
    public string UnreadCompletedBadgeText => MobileLangResources.Format(MobileLangResourceKind.RecentActivityUnreadBadge, UnreadCompletedCount);
    public string RecentCompletedExpandToggleText => IsRecentCompletedShowAll
        ? MobileLangResources.Get(MobileLangResourceKind.RecentActivityShowLess)
        : MobileLangResources.Format(MobileLangResourceKind.RecentActivityShowMore, TotalRecentlyCompletedCount);

    [RelayCommand]
    private void ToggleRecentActivityExpanded() => IsRecentActivityExpanded = !IsRecentActivityExpanded;

    [RelayCommand]
    private void SelectRecentWorkingTab()
    {
        _userPickedRecentTab = true;
        SelectedRecentTab = RecentTabWorking;
    }

    [RelayCommand]
    private void SelectRecentCompletedTab()
    {
        _userPickedRecentTab = true;
        SelectedRecentTab = RecentTabCompleted;
    }

    [RelayCommand]
    private void ToggleRecentCompletedShowAll()
    {
        IsRecentCompletedShowAll = !IsRecentCompletedShowAll;
        RebuildActivity(updateWorkspace: false);
    }

    [RelayCommand]
    private void MarkAllCompletedRead() => MobileSessionReadStore.Current.MarkAllRead();

    /// <summary>Refreshes relative timestamps and 7-day window membership when the page returns to view.</summary>
    public void RefreshRelativeTimes(DateTimeOffset? now = null)
    {
        if (_disposed) return;
        var current = now ?? DateTimeOffset.UtcNow;
        RebuildActivity(updateWorkspace: false, now: current);
        foreach (var row in RecentlyCompletedSessions)
        {
            row.RefreshRelativeTime(current);
        }
        foreach (var card in PendingApprovals)
        {
            card.RefreshRuntimeState(current);
        }
    }

    private void OnReadStoreChanged()
    {
        if (_disposed) return;
        void Apply()
        {
            if (_disposed) return;
            var now = DateTimeOffset.UtcNow;
            RebuildActivity(updateWorkspace: false, now: now);
        }
        if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    private void OpenRecentCompletedSession(RemoteSession session)
    {
        MobileSessionReadStore.Current.MarkRead(session.Project.Host.Id, session.Id);
        _navigator.ShowSession(session);
    }

    [ObservableProperty] public partial RemoteHost? ActiveWorkspaceHost { get; private set; }
    [ObservableProperty] public partial bool IsDeviceSwitcherOpen { get; set; }
    public bool HasActiveWorkspaceHost => ActiveWorkspaceHost is not null;
    public bool CanSwitchDevices => DeviceSwitcherRows.Count > 1;
    public bool ActiveWorkspaceHostIsCloud => ActiveWorkspaceHost?.IsCloud == true;
    public Geometry ActiveWorkspaceHostIcon => ActiveWorkspaceHostIsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public string ActiveWorkspaceHostName => ActiveWorkspaceHost?.Name ?? "";
    public string ActiveWorkspaceHostInitial => ActiveWorkspaceHost?.Name.Trim() is { Length: > 0 } n
        ? char.ToUpperInvariant(n[0]).ToString()
        : "O";
    public string ActiveWorkspaceHostSubtitle => ActiveWorkspaceHost is { } h
        ? $"{(h.IsCloud ? MobileLangResources.Get(MobileLangResourceKind.CloudBadge) : LinkNameOf(h.Link))} · {MobileLangResources.Format(MobileLangResourceKind.ProjectCount, h.Projects.Count)}"
        : "";
    public bool ShowSearchAction => IsActivityTab || IsHostsTab;

    /// <summary>Active bottom tab: 0 = Activity, 1 = Bots, 2 = Computers, 3 = Me.</summary>
    [ObservableProperty] public partial int SelectedTab { get; set; } = TabActivity;

    public bool IsActivityTab => SelectedTab == TabActivity;
    public bool IsBotsTab => SelectedTab == TabBots;
    public bool IsHostsTab => SelectedTab == TabHosts;
    public bool IsAccountTab => SelectedTab == TabAccount;

    /// <summary>Shows the dismissible update reminder banner on Activity, Bots &amp; Computers tabs; Me tab has its own full section.</summary>
    public bool ShowUpdateBanner => Updater.IsBannerVisible && !IsAccountTab;

    public string CurrentTabTitle => SelectedTab switch
    {
        TabBots => MobileLangResources.Get(MobileLangResourceKind.TabBots),
        TabHosts => MobileLangResources.Get(MobileLangResourceKind.TabHosts),
        TabAccount => MobileLangResources.Get(MobileLangResourceKind.TabMe),
        _ => MobileLangResources.Get(MobileLangResourceKind.TabActivity),
    };

    /// <summary>"Bots", with a pending count while any Bot work item or chat needs attention.</summary>
    public string BotsTabLabel => Bots.TotalNeedsCount > 0
        ? MobileLangResources.Format(MobileLangResourceKind.TabBotsBadge, Bots.TotalNeedsCount)
        : MobileLangResources.Get(MobileLangResourceKind.TabBots);

    /// <summary>"Me", with a dot while a newer version waits in the update row.</summary>
    public string MeTabLabel => Updater.HasNews
        ? MobileLangResources.Get(MobileLangResourceKind.TabMeUpdate)
        : MobileLangResources.Get(MobileLangResourceKind.TabMe);

    public string CurrentTabSubtitle => SelectedTab switch
    {
        TabHosts => DevicesSummarySubtitle,
        TabAccount => Account.AccountHostSummary,
        _ => "",
    };

    public bool HasCurrentTabSubtitle => !string.IsNullOrEmpty(CurrentTabSubtitle);

    /// <summary>Count of Bot work items waiting for user input across all hosts (never duplicated in AttentionSessions).</summary>
    private int PendingBotWorkItemCount => _workspace.Hosts
        .SelectMany(h => h.Bots)
        .Sum(b => b.Items.Count(i => i.IsNeedsYou));

    /// <summary>Deduplicated count for the Activity tab badge: waiting/error sessions + Bot NeedsYou work items.</summary>
    public int ActivityTabBadgeCount => AttentionSessions.Count + PendingBotWorkItemCount;

    public string ActivityTabLabel => ActivityTabBadgeCount > 0
        ? MobileLangResources.Format(MobileLangResourceKind.TabActivityBadge, ActivityTabBadgeCount)
        : MobileLangResources.Get(MobileLangResourceKind.TabActivity);

    /// <summary>Native badge text for <c>arc:GlassTab</c> on the Activity tab (null hides, "99+" caps).</summary>
    public string? ActivityTabBadge => ActivityTabBadgeCount > 0
        ? (ActivityTabBadgeCount > 99 ? "99+" : ActivityTabBadgeCount.ToString())
        : null;

    /// <summary>Native badge text for <c>arc:GlassTab</c> on the Bots tab.</summary>
    public string? BotsTabBadge => Bots.TotalNeedsCount > 0
        ? (Bots.TotalNeedsCount > 99 ? "99+" : Bots.TotalNeedsCount.ToString())
        : null;

    /// <summary>Numeric badge count for <c>arc:LiquidTabBarItem</c> on the Bots tab (0 hides).</summary>
    public int BotsTabBadgeCount => Bots.TotalNeedsCount;

    /// <summary>Dot badge (<c>""</c>) for <c>arc:GlassTab</c> on the Me tab when an update is available.</summary>
    public string? MeTabBadge => Updater.HasNews ? "" : null;

    /// <summary>Numeric badge count for <c>arc:LiquidTabBarItem</c> on the Me tab (1 while an update waits).</summary>
    public int MeTabBadgeCount => Updater.HasNews ? 1 : 0;

    /// <summary>Contextual icon for Scheme A's detached floating glass FAB beside the bottom <c>GlassTabBar</c>.</summary>
    public Geometry HomeFabIcon => SelectedTab switch
    {
        TabBots => ArcIcons.Plus,
        TabHosts => ArcIcons.Plus,
        TabAccount => ArcIcons.ChartBar,
        _ => ArcIcons.Search,
    };

    /// <summary>Contextual accessible name for Scheme A's detached floating glass FAB.</summary>
    public string HomeFabAutomationName => SelectedTab switch
    {
        TabBots => MobileLangResources.Get(MobileLangResourceKind.BotsNewButton),
        TabHosts => MobileLangResources.Get(MobileLangResourceKind.AddHost),
        TabAccount => MobileLangResources.Get(MobileLangResourceKind.UsageTitle),
        _ => MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
    };

    [RelayCommand]
    private void RunHomeFab()
    {
        switch (SelectedTab)
        {
            case TabBots:
                if (Bots.OpenNewBotCommand.CanExecute(null)) Bots.OpenNewBotCommand.Execute(null);
                break;
            case TabHosts:
                if (AddHostCommand.CanExecute(null)) AddHostCommand.Execute(null);
                break;
            case TabAccount:
                if (OpenUsageCommand.CanExecute(null)) OpenUsageCommand.Execute(null);
                break;
            default:
                if (OpenQuickSearchCommand.CanExecute(null)) OpenQuickSearchCommand.Execute(null);
                break;
        }
    }

    public ObservableCollection<ActivitySessionRowViewModel> AttentionSessions { get; } = [];
    public ObservableCollection<ActivitySessionRowViewModel> WorkingSessions { get; } = [];
    public ObservableCollection<HostRowViewModel> Online { get; } = [];
    public ObservableCollection<HostRowViewModel> OnlineLocal { get; } = [];
    public ObservableCollection<HostRowViewModel> Offline { get; } = [];
    public ObservableCollection<HostRowViewModel> OfflineLocal { get; } = [];
    public ObservableCollection<HostRowViewModel> Unpaired { get; } = [];
    /// <summary>The account's phones, this one too: named under "Other devices", never opened.</summary>
    public ObservableCollection<AccountDeviceRowViewModel> OtherDevices { get; } = [];

    [ObservableProperty] public partial bool HasAttention { get; private set; }
    [ObservableProperty] public partial bool HasWorking { get; private set; }
    [ObservableProperty] public partial bool HasOnline { get; private set; }
    [ObservableProperty] public partial bool HasOnlineLocal { get; private set; }
    [ObservableProperty] public partial bool HasOffline { get; private set; }
    [ObservableProperty] public partial bool HasOfflineLocal { get; private set; }
    [ObservableProperty] public partial bool HasUnpaired { get; private set; }
    public string OnlineLocalCountText => OnlineLocal.Count.ToString();
    [ObservableProperty] public partial bool IsEmpty { get; private set; }
    [ObservableProperty] public partial bool HasOtherDevices { get; private set; }
    /// <summary>"Other devices" is folded open; it starts folded.</summary>
    [ObservableProperty] public partial bool IsOtherDevicesOpen { get; set; }
    /// <summary>The account sheet (its name and "Sign out") is showing.</summary>
    [ObservableProperty] public partial bool IsAccountOpen { get; set; }
    /// <summary>The sheet of a phone used without an account ("Sign in", "Leave local network mode") is showing.</summary>
    [ObservableProperty] public partial bool IsLocalOpen { get; set; }
    /// <summary>Confirmation dialog before hibernating/stopping the running cloud computer.</summary>
    [ObservableProperty] public partial bool IsStopCloudConfirmOpen { get; set; }
    /// <summary>Confirmation dialog before permanently deleting the signed-in account.</summary>
    [ObservableProperty] public partial bool IsDeleteAccountConfirmOpen { get; set; }
    /// <summary>True while <c>DELETE /v1/me</c> is in flight.</summary>
    [ObservableProperty] public partial bool IsDeletingAccount { get; private set; }
    /// <summary>Error shown if permanent account deletion failed.</summary>
    [ObservableProperty] public partial string? DeleteAccountErrorText { get; private set; }

    public bool HasDeleteAccountError => !string.IsNullOrEmpty(DeleteAccountErrorText);
    public bool CanConfirmDeleteAccount => !IsDeletingAccount;
    public string DeleteAccountConfirmActionText => MobileLangResources.Get(
        IsDeletingAccount ? MobileLangResourceKind.DeleteAccountDeleting : MobileLangResourceKind.DeleteAccountConfirmAction);

    partial void OnIsDeletingAccountChanged(bool value)
    {
        OnPropertyChanged(nameof(CanConfirmDeleteAccount));
        OnPropertyChanged(nameof(DeleteAccountConfirmActionText));
        ConfirmDeleteAccountCommand.NotifyCanExecuteChanged();
    }

    partial void OnDeleteAccountErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasDeleteAccountError));
    /// <summary>True while background-to-foreground connection probe and snapshot recovery runs asynchronously.</summary>
    [ObservableProperty] public partial bool IsResuming { get; private set; }
    [ObservableProperty] public partial bool ShowCrashNotice { get; set; }
    [ObservableProperty] public partial AlertTone CrashNoticeTone { get; private set; } = AlertTone.Danger;
    [ObservableProperty] public partial string CrashNoticeTitle { get; private set; } = "";
    [ObservableProperty] public partial string CrashNoticeSubtitle { get; private set; } = "";
    [ObservableProperty] public partial bool IsCloudBusy { get; private set; }
    [ObservableProperty] public partial string? CloudErrorText { get; private set; }
    [ObservableProperty] public partial bool IsCloudCoWorkRequired { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasApprovalError))]
    public partial string? ApprovalErrorText { get; private set; }
    public bool HasApprovalError => !string.IsNullOrWhiteSpace(ApprovalErrorText);

    // Cloud Port Preview sheet (wires existing IRemoteWorkspace.CreateCloudPreviewAsync into mobile UI)
    [ObservableProperty] public partial bool IsCloudPreviewOpen { get; set; }
    [ObservableProperty] public partial string CloudPreviewPortText { get; set; } = "3000";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CloudPreviewCreateButtonText))]
    public partial bool IsCreatingCloudPreview { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCloudPreviewError))]
    public partial string? CloudPreviewError { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCloudPreviewResult), nameof(CloudPreviewReadyText), nameof(CloudPreviewUrl))]
    public partial MobileCloudPreview? CloudPreviewResult { get; private set; }

    public bool HasCloudPreviewError => !string.IsNullOrWhiteSpace(CloudPreviewError);
    public bool HasCloudPreviewResult => CloudPreviewResult is not null;
    public string CloudPreviewUrl => CloudPreviewResult?.Url ?? "";
    public string CloudPreviewReadyText => CloudPreviewResult is { } r
        ? MobileLangResources.Format(MobileLangResourceKind.CloudPortPreviewReady, r.Port)
        : "";
    public string CloudPreviewCreateButtonText => MobileLangResources.Get(
        IsCreatingCloudPreview ? MobileLangResourceKind.CloudPortPreviewCreating : MobileLangResourceKind.CloudPortPreviewCreate);

    public bool IsCloudEnabled => IsSignedIn && _workspace.IsCloudEnabled;
    public MobileCloudMachine? CloudMachine => IsCloudEnabled ? _workspace.CloudMachine : null;
    public bool HasCloudMachine => CloudMachine is not null;
    public bool ShowCloudProvisionCard => IsCloudEnabled && !HasCloudMachine;
    public bool ShowCloudHeroCard => IsCloudEnabled && HasCloudMachine;
    public bool ShowMeCloudCard => IsCloudEnabled;
    public bool HasCloudError => !string.IsNullOrEmpty(CloudErrorText);
    public bool IsCloudRunning => CloudMachine is { State: "running" };
    public string CloudPrimaryButtonText => MobileLangResources.Get(
        IsCloudRunning ? MobileLangResourceKind.DevicesAllProjects : MobileLangResourceKind.DevicesWakeCloud);

    public string CloudDiskUsageText => CloudMachine is { } m
        ? $"{FormatCloudBytes(m.DiskPeakBytes)} / {FormatCloudBytes(m.DiskLimitBytes)}"
        : "";
    public double CloudDiskPercent => CloudMachine is { DiskLimitBytes: > 0 } m
        ? Math.Clamp(m.DiskPeakBytes * 100.0 / m.DiskLimitBytes, 0, 100)
        : 0;
    public string CloudTrafficUsageText => CloudMachine is { } m
        ? $"{FormatCloudBytes(m.TotalTrafficBytes)} / {FormatCloudBytes(m.TrafficLimitBytes)}"
        : "";
    public double CloudTrafficPercent => CloudMachine is { TrafficLimitBytes: > 0 } m
        ? Math.Clamp(m.TotalTrafficBytes * 100.0 / m.TrafficLimitBytes, 0, 100)
        : 0;
    public bool IsCloudHibernated => CloudMachine is { State: "hibernated" };
    public bool IsCloudTransitioning => CloudMachine is { State: "provisioning" or "starting" or "stopping" };
    public bool CanStartCloud => !IsCloudBusy && IsCloudHibernated;
    public bool CanStopCloud => !IsCloudBusy && IsCloudRunning;
    public bool CanOpenCloudWorkspace => !IsCloudBusy && HasCloudMachine && !IsCloudTransitioning && CloudMachine?.State is not ("suspended" or "failed");

    public string CloudMachineName => CloudMachine?.Name ?? MobileLangResources.Get(MobileLangResourceKind.CloudFreeTitle);

    public string CloudProvisionButtonText => MobileLangResources.Get(
        IsCloudBusy ? MobileLangResourceKind.CloudProvisioning : MobileLangResourceKind.CloudProvisionButton);

    public string CloudStateText => CloudMachine?.State switch
    {
        "running" => MobileLangResources.Get(MobileLangResourceKind.CloudStateRunning),
        "hibernated" => MobileLangResources.Get(MobileLangResourceKind.CloudStateHibernated),
        "starting" => MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting),
        "provisioning" => MobileLangResources.Get(MobileLangResourceKind.CloudStateProvisioning),
        "stopping" => MobileLangResources.Get(MobileLangResourceKind.CloudStateStopping),
        "suspended" => MobileLangResources.Get(MobileLangResourceKind.CloudStateSuspended),
        "failed" => MobileLangResources.Get(MobileLangResourceKind.CloudStateFailed),
        _ => CloudMachine?.State ?? "",
    };

    public string CloudStageText => IsCloudTransitioning && !string.IsNullOrWhiteSpace(CloudMachine?.Stage)
        ? FormatCloudStage(CloudMachine!.Stage)
        : "";

    public bool HasCloudStageText => CloudStageText.Length > 0;

    public string CloudSpecText => CloudMachine is { } m
        ? $"{m.CpuMilli / 1000.0:0.#} vCPU · {m.MemoryMb / 1024.0:0.#} GB RAM · {m.DiskGb} GB · {m.TrafficGb} GB/mo"
        : MobileLangResources.Get(MobileLangResourceKind.CloudFreeSpec);

    public string CloudUsageText => CloudMachine is { } m
        ? MobileLangResources.Format(
            MobileLangResourceKind.CloudUsageSummary,
            FormatCloudBytes(m.TotalTrafficBytes),
            FormatCloudBytes(m.TrafficLimitBytes),
            FormatCloudBytes(m.DiskPeakBytes),
            FormatCloudBytes(m.DiskLimitBytes))
        : "";

    partial void OnIsCloudBusyChanged(bool value) => NotifyCloudDerived();
    partial void OnCloudErrorTextChanged(string? value)
    {
        if (string.IsNullOrEmpty(value)) IsCloudCoWorkRequired = false;
        OnPropertyChanged(nameof(HasCloudError));
    }

    private void OnCloudChanged()
    {
        NotifyCloudDerived();
        RebuildHosts(updateWorkspace: true);
    }

    private void NotifyCloudDerived()
    {
        OnPropertyChanged(nameof(IsCloudEnabled));
        OnPropertyChanged(nameof(CloudMachine));
        OnPropertyChanged(nameof(HasCloudMachine));
        OnPropertyChanged(nameof(ShowCloudProvisionCard));
        OnPropertyChanged(nameof(ShowCloudHeroCard));
        OnPropertyChanged(nameof(ShowMeCloudCard));
        OnPropertyChanged(nameof(IsCloudRunning));
        OnPropertyChanged(nameof(IsCloudHibernated));
        OnPropertyChanged(nameof(IsCloudTransitioning));
        OnPropertyChanged(nameof(CanStartCloud));
        OnPropertyChanged(nameof(CanStopCloud));
        OnPropertyChanged(nameof(CanOpenCloudWorkspace));
        OnPropertyChanged(nameof(CloudMachineName));
        OnPropertyChanged(nameof(CloudProvisionButtonText));
        OnPropertyChanged(nameof(CloudPrimaryButtonText));
        OnPropertyChanged(nameof(CloudStateText));
        OnPropertyChanged(nameof(CloudStageText));
        OnPropertyChanged(nameof(HasCloudStageText));
        OnPropertyChanged(nameof(CloudSpecText));
        OnPropertyChanged(nameof(CloudUsageText));
        OnPropertyChanged(nameof(CloudDiskUsageText));
        OnPropertyChanged(nameof(CloudDiskPercent));
        OnPropertyChanged(nameof(CloudTrafficUsageText));
        OnPropertyChanged(nameof(CloudTrafficPercent));
    }

    internal static string FormatCloudStage(string? stage) => stage switch
    {
        "scheduling" => MobileLangResources.Get(MobileLangResourceKind.CloudStageScheduling),
        "starting_container" => MobileLangResources.Get(MobileLangResourceKind.CloudStageStartingContainer),
        "waiting_host" => MobileLangResources.Get(MobileLangResourceKind.CloudStageWaitingHost),
        "stopping_container" => MobileLangResources.Get(MobileLangResourceKind.CloudStageStoppingContainer),
        _ => MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting),
    };

    private static string FormatCloudBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.#} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.##} GB";
    }

    partial void OnShowCrashNoticeChanged(bool value)
    {
        if (!value && MobileDiagnostics.PendingNotice is not null)
        {
            MobileDiagnostics.DismissPendingNotice();
        }
    }

    public bool IsActivityAllClear => HasHosts && !HasAttention && !HasWorking;
    public bool HasHosts => !IsEmpty;
    public int AttentionCount => AttentionSessions.Count;

    /// <summary>Fixed for the page's life: signing in or out replaces the page.</summary>
    public bool IsSignedIn { get; }
    public bool IsSignedOut => !IsSignedIn;

    public bool ShowMeWalletCard => IsSignedIn && (_walletStatus is null || _walletStatus.Enabled);
    public bool IsWalletActive => _walletStatus is { Bound: true, Status: "active" };
    public bool IsWalletReauth => _walletStatus is { Bound: true } s && !string.Equals(s.Status, "active", StringComparison.OrdinalIgnoreCase);

    public string WalletBalanceDisplay => _walletStatus is { Bound: true, Status: "active", Wallet: { } w }
        ? MobileWalletAmountOptionViewModel.FormatBalance(w.Currency, w.AvailableBalance)
        : "—";

    public string WalletMeSubtitle
    {
        get
        {
            if (!_walletLoadedOnce && _walletStatus is null)
            {
                return MobileLangResources.Get(MobileLangResourceKind.WalletMeSubtitleLoading);
            }
            if (_walletStatus is { Bound: true, Status: "active" } s)
            {
                var team = !string.IsNullOrWhiteSpace(s.SelectedTeamName)
                    ? s.SelectedTeamName
                    : (s.CoWorkDisplayName ?? s.CoWorkEmail ?? "CoWork");
                return MobileLangResources.Format(MobileLangResourceKind.WalletMeSubtitleBound, team);
            }
            if (IsWalletReauth)
            {
                return MobileLangResources.Get(MobileLangResourceKind.WalletMeSubtitleReauth);
            }
            return MobileLangResources.Get(MobileLangResourceKind.WalletMeSubtitleUnbound);
        }
    }

    public string WalletMeActionText => MobileLangResources.Get(
        IsWalletActive && MobileHost.SupportsExternalTopUp
            ? MobileLangResourceKind.WalletTopUpAction
            : MobileLangResourceKind.WalletMeViewAction);
    public string AccountName => IsSignedIn
        ? _account.Name ?? MobileLangResources.Get(MobileLangResourceKind.Account)
        : MobileLangResources.Get(MobileLangResourceKind.NotSignedIn);
    public string AccountInitial
    {
        get
        {
            var name = _account.Name?.Trim();
            return string.IsNullOrEmpty(name) ? "O" : char.ToUpperInvariant(name[0]).ToString();
        }
    }

    public string? ActiveServerUrl => !string.IsNullOrWhiteSpace(_account.Server) ? _account.Server : _account.OfficialServer;
    public string ServerHostDisplay => WelcomeViewModel.FormatHost(ActiveServerUrl) ?? "octoterm.si";
    public string AccountHostSummary => MobileLangResources.Format(MobileLangResourceKind.MeHostSummary, ServerHostDisplay, Online.Count);
    public string AccountStatusBadge => MobileLangResources.Get(IsSignedIn ? MobileLangResourceKind.MeStatusOnline : MobileLangResourceKind.MeStatusLocal);
    public string UpgradeBannerHint => WelcomeViewModel.FormatHost(_account.OfficialServer) is { Length: > 0 } host
        ? MobileLangResources.Format(MobileLangResourceKind.UpgradeBannerHint, host)
        : MobileLangResources.Get(MobileLangResourceKind.UpgradeBannerHintGeneric);
    public string SignInButtonText => WelcomeViewModel.FormatHost(_account.OfficialServer) is { Length: > 0 } host
        ? MobileLangResources.Format(MobileLangResourceKind.SignInWithOfficial, host)
        : MobileLangResources.Get(MobileLangResourceKind.SignInStart);

    public Uri? AccountWebUri
    {
        get
        {
            if (!IsSignedIn || string.IsNullOrWhiteSpace(ActiveServerUrl)) return null;
            var raw = ActiveServerUrl.Trim();
            if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
            return Uri.TryCreate(raw.TrimEnd('/') + "/account", UriKind.Absolute, out var uri) ? uri : null;
        }
    }

    public Uri? CoWorkBindUri
    {
        get
        {
            if (string.IsNullOrWhiteSpace(ActiveServerUrl)) return null;
            var raw = ActiveServerUrl.Trim();
            if (!raw.Contains("://", StringComparison.Ordinal)) raw = "https://" + raw;
            return Uri.TryCreate(raw.TrimEnd('/') + "/account?view=settings", UriKind.Absolute, out var uri) ? uri : null;
        }
    }

    public bool HasAccountWeb => AccountWebUri is not null;

    /// <summary>What an empty list says: nothing of the account has remote access on, or nothing was added yet.</summary>
    public string EmptyText => MobileLangResources.Get(IsSignedIn ? MobileLangResourceKind.HostsEmpty : MobileLangResourceKind.HostsEmptyLocal);

    partial void OnSelectedTabChanged(int value)
    {
        MobileActivityTelemetry.RecordTabSwitch(_lastTelemetryTab, value);
        _lastTelemetryTab = value;
        OnPropertyChanged(nameof(IsActivityTab));
        OnPropertyChanged(nameof(IsBotsTab));
        OnPropertyChanged(nameof(IsHostsTab));
        OnPropertyChanged(nameof(IsAccountTab));
        OnPropertyChanged(nameof(ShowSearchAction));
        OnPropertyChanged(nameof(CurrentTabTitle));
        OnPropertyChanged(nameof(CurrentTabSubtitle));
        OnPropertyChanged(nameof(HasCurrentTabSubtitle));
        OnPropertyChanged(nameof(ShowUpdateBanner));
        OnPropertyChanged(nameof(HomeFabIcon));
        OnPropertyChanged(nameof(HomeFabAutomationName));
        if (value == TabAccount && IsSignedIn)
        {
            _ = RefreshWalletQuietlyAsync();
            _ = Account.RefreshWalletQuietlyAsync();
        }
    }

    partial void OnActiveWorkspaceHostChanged(RemoteHost? value)
    {
        OnPropertyChanged(nameof(HasActiveWorkspaceHost));
        OnPropertyChanged(nameof(ActiveWorkspaceHostName));
        OnPropertyChanged(nameof(ActiveWorkspaceHostInitial));
        OnPropertyChanged(nameof(ActiveWorkspaceHostSubtitle));
    }

    partial void OnIsEmptyChanged(bool value)
    {
        OnPropertyChanged(nameof(HasHosts));
        OnPropertyChanged(nameof(IsActivityAllClear));
        OnPropertyChanged(nameof(ShowActivityNoDevices));
        OnPropertyChanged(nameof(ShowActivityAllClear));
    }

    /// <summary>The header row of the folded section: its name and how many devices are in it.</summary>
    public string OtherDevicesTitle => MobileLangResources.Format(MobileLangResourceKind.OtherDevicesTitle, OtherDevices.Count);

    partial void OnHasAttentionChanged(bool value) => OnPropertyChanged(nameof(IsActivityAllClear));
    partial void OnHasWorkingChanged(bool value) => OnPropertyChanged(nameof(IsActivityAllClear));

    [RelayCommand]
    private void SelectTab(int tab) => SelectedTab = tab;

    [RelayCommand]
    private void SelectAccountTab() => SelectedTab = TabAccount;

    [RelayCommand]
    private void ToggleOtherDevices() => IsOtherDevicesOpen = !IsOtherDevicesOpen;

    [RelayCommand]
    private void OpenAccount()
    {
        if (_account.IsSignedIn) IsAccountOpen = true;
        else IsLocalOpen = true;
    }

    /// <summary>A computer by its address or pairing link: also one the account does not know.</summary>
    [RelayCommand]
    private void AddHost() => _navigator.ShowAddHost();

    [RelayCommand]
    private void SignIn()
    {
        IsLocalOpen = false;
        _navigator.ShowSignIn();
    }

    [RelayCommand]
    private void OpenCustomServer() => _navigator.ShowCustomServer();

    public BadgeTone DiagnosticsBadgeTone => MobileDiagnostics.IsCollectionEnabled ? BadgeTone.Success : BadgeTone.Neutral;
    public string DiagnosticsBadgeText => MobileLangResources.Get(
        MobileDiagnostics.IsCollectionEnabled ? MobileLangResourceKind.DiagnosticsStatusOn : MobileLangResourceKind.DiagnosticsStatusOff);

    /// <summary>Some voice engine could work on this phone: the "Voice input" row shows.</summary>
    public bool IsVoiceSupported => MobileHost.Voice.IsSupported;

    /// <summary>The engine voice input uses now, under the row.</summary>
    public string VoiceEngineName => Voice.VoiceService.NameOf(MobileHost.Voice.Settings.Engine);

    [RelayCommand]
    private void OpenVoiceSettings() => _navigator.ShowVoiceSettings();

    [RelayCommand]
    private void OpenSettings() => _navigator.ShowSettings();

    [RelayCommand]
    private void OpenDiagnostics() => _navigator.ShowDiagnostics();

    [RelayCommand]
    private void OpenQuickSearch() => QuickSearch.Open();

    [RelayCommand]
    private void OpenDeviceSwitcher()
    {
        if (DeviceSwitcherRows.Count > 1) IsDeviceSwitcherOpen = true;
        else if (ActiveWorkspaceHost is { } host) _navigator.ShowHost(host);
    }

    [RelayCommand]
    private void OpenActiveWorkspace()
    {
        if (ActiveWorkspaceHost is { } host) _navigator.ShowHost(host);
    }

    [RelayCommand]
    private void OpenUsage() => _navigator.ShowUsage(ActiveWorkspaceHost);

    [RelayCommand]
    private void OpenTunnels() => _navigator.ShowTunnels(ActiveWorkspaceHost);

    [RelayCommand]
    private void OpenDesktopSettings() => _navigator.ShowDesktopSettings(ActiveWorkspaceHost);

    [RelayCommand]
    private async Task ProvisionCloudAsync()
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            await _workspace.ProvisionCloudAsync();
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    [RelayCommand]
    private async Task StartCloudAsync()
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            var host = await _workspace.WakeCloudAsync();
            if (host is not null && host.IsOnline && host.IsPaired)
            {
                _navigator.ShowHost(host);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    [RelayCommand]
    private void RequestStopCloud()
    {
        if (!CanStopCloud) return;
        IsStopCloudConfirmOpen = true;
    }

    [RelayCommand]
    private async Task StopCloudAsync()
    {
        IsStopCloudConfirmOpen = false;
        if (IsCloudBusy || CloudMachine is not { Id.Length: > 0 } m) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            await _workspace.StopCloudAsync(m.Id);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    [RelayCommand]
    private async Task OpenCloudWorkspaceAsync()
    {
        if (IsCloudBusy || CloudMachine is not { } m) return;
        var existing = !string.IsNullOrWhiteSpace(m.DeviceId)
            ? _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, m.DeviceId, StringComparison.Ordinal))
            : null;
        if (existing is { IsOnline: true, IsPaired: true })
        {
            _navigator.ShowHost(existing);
            return;
        }

        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            var ready = existing is { IsOnline: true }
                ? await _workspace.ConnectCloudHostAsync(existing)
                : await _workspace.WakeCloudAsync(existing);
            if (ready is not null)
            {
                _navigator.ShowHost(ready);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    private void WakeAndOpenCloudHost(RemoteHost host) => _ = WakeAndOpenCloudHostCoreAsync(host);

    private async Task WakeAndOpenCloudHostCoreAsync(RemoteHost host)
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            var ready = await _workspace.WakeCloudAsync(host);
            if (ready is not null) _navigator.ShowHost(ready);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    private void ConnectAndOpenCloudHost(RemoteHost host) => _ = ConnectAndOpenCloudHostCoreAsync(host);

    private async Task ConnectAndOpenCloudHostCoreAsync(RemoteHost host)
    {
        if (IsCloudBusy) return;
        IsCloudBusy = true;
        CloudErrorText = null;
        try
        {
            var ready = await _workspace.ConnectCloudHostAsync(host);
            if (ready is not null && ready.IsPaired)
            {
                _navigator.ShowHost(ready);
            }
        }
        catch (Octopus.Remote.Security.HandshakeException)
        {
            // Cloud host disabled auto-trust: fall back to access password / pairing flow.
            GetIn(host);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            SetCloudError(e);
        }
        finally
        {
            IsCloudBusy = false;
        }
    }

    private void SetCloudError(Exception e)
    {
        var coworkRequired = e.Message.Contains("cowork_required", StringComparison.OrdinalIgnoreCase);
        IsCloudCoWorkRequired = coworkRequired;
        CloudErrorText = coworkRequired
            ? MobileLangResources.Get(MobileLangResourceKind.CloudCoWorkRequired)
            : MobileLangResources.Format(MobileLangResourceKind.CloudActionFailed, e.Message);
    }

    internal void ShowCloudError(string message)
    {
        IsCloudCoWorkRequired = message.Contains("cowork_required", StringComparison.OrdinalIgnoreCase);
        CloudErrorText = message;
    }

    [RelayCommand]
    private void OpenCoWorkBindPage()
    {
        if (CoWorkBindUri is { } uri) _openBrowser(uri);
    }

    [RelayCommand]
    private void OpenWallet() => _navigator.ShowWallet();

    private void OnWalletChanged()
    {
        if (_disposed) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            _walletStatus = _workspace.CachedCoWorkStatus;
            _walletLoadedOnce = true;
            NotifyWalletProperties();
        });
    }

    public async Task RefreshWalletQuietlyAsync()
    {
        if (_disposed || !IsSignedIn) return;
        if (Interlocked.Exchange(ref _walletRefreshing, 1) != 0) return;
        try
        {
            var status = await _workspace.GetCoWorkStatusAsync().ConfigureAwait(false);
            if (_disposed) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                _walletStatus = status;
                _walletLoadedOnce = true;
                NotifyWalletProperties();
            });
        }
        catch (Exception)
        {
            if (!_disposed)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed) return;
                    _walletLoadedOnce = true;
                    NotifyWalletProperties();
                });
            }
        }
        finally
        {
            Volatile.Write(ref _walletRefreshing, 0);
        }
    }

    private void NotifyWalletProperties()
    {
        OnPropertyChanged(nameof(ShowMeWalletCard));
        OnPropertyChanged(nameof(IsWalletActive));
        OnPropertyChanged(nameof(IsWalletReauth));
        OnPropertyChanged(nameof(WalletBalanceDisplay));
        OnPropertyChanged(nameof(WalletMeSubtitle));
        OnPropertyChanged(nameof(WalletMeActionText));
    }

    [RelayCommand]
    private void OpenCloudPreview()
    {
        if (!IsCloudRunning) return;
        CloudPreviewError = null;
        CloudPreviewResult = null;
        IsCloudPreviewOpen = true;
    }

    [RelayCommand]
    private void PickCloudPreviewPort(string? port)
    {
        if (!string.IsNullOrWhiteSpace(port)) CloudPreviewPortText = port;
    }

    [RelayCommand]
    private async Task CreateCloudPreviewAsync()
    {
        if (IsCreatingCloudPreview || CloudMachine is not { } m) return;
        if (!int.TryParse(CloudPreviewPortText?.Trim(), out var port) || port < 1 || port > 65535)
        {
            CloudPreviewError = MobileLangResources.Get(MobileLangResourceKind.CloudPortPreviewInvalid);
            return;
        }
        IsCreatingCloudPreview = true;
        CloudPreviewError = null;
        try
        {
            var result = await _workspace.CreateCloudPreviewAsync(m.Id, port);
            if (result is null)
            {
                CloudPreviewError = MobileLangResources.Format(MobileLangResourceKind.CloudActionFailed, "empty response");
                return;
            }
            CloudPreviewResult = result;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            CloudPreviewError = MobileLangResources.Format(MobileLangResourceKind.CloudActionFailed, e.Message);
        }
        finally
        {
            IsCreatingCloudPreview = false;
        }
    }

    [RelayCommand]
    private void OpenCloudPreviewUrl()
    {
        if (CloudPreviewResult is { } r && Uri.TryCreate(r.Url, UriKind.Absolute, out var uri))
        {
            _openBrowser(uri);
        }
    }

    public void SelectActiveWorkspaceHost(RemoteHost host)
    {
        IsDeviceSwitcherOpen = false;
        if (!host.IsOnline && host.IsCloudHibernated)
        {
            WakeAndOpenCloudHost(host);
            return;
        }
        if (host.IsOnline && !host.IsPaired && host.IsCloud)
        {
            ConnectAndOpenCloudHost(host);
            return;
        }
        _activeWorkspaceHostId = host.Id;
        RebuildActiveWorkspace();
    }

    [RelayCommand]
    private void DismissCrashNotice() => MobileDiagnostics.DismissPendingNotice();

    private void OnVoiceChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(VoiceEngineName)));

    [RelayCommand]
    private void OpenAccountWeb()
    {
        if (AccountWebUri is { } uri) _openBrowser(uri);
    }

    [RelayCommand]
    private void RequestDeleteAccount()
    {
        IsAccountOpen = false;
        DeleteAccountErrorText = null;
        IsDeleteAccountConfirmOpen = true;
    }

    [RelayCommand(CanExecute = nameof(CanConfirmDeleteAccount))]
    private async Task ConfirmDeleteAccountAsync()
    {
        if (IsDeletingAccount) return;
        IsDeletingAccount = true;
        DeleteAccountErrorText = null;
        try
        {
            await _account.DeleteAccountAsync();
            IsDeleteAccountConfirmOpen = false;
        }
        catch (IOException e)
        {
            DeleteAccountErrorText = MobileLangResources.Format(MobileLangResourceKind.DeleteAccountFailed, e.Message);
        }
        finally
        {
            IsDeletingAccount = false;
        }
    }

    /// <summary>Back to the welcome page. The computers stay paired.</summary>
    [RelayCommand]
    private void LeaveLocal()
    {
        IsLocalOpen = false;
        _account.LeaveLocalOnly();
    }

    /// <summary>Reads the account's computers again; the page asks while it is showing.</summary>
    public async Task RefreshAsync()
    {
        await _workspace.RefreshAsync();
        await RefreshPendingApprovalsAsync();
        if (IsAccountTab && IsSignedIn)
        {
            _ = RefreshWalletQuietlyAsync();
        }
    }

    /// <summary>Fetches unresolved ACP permission/plan approvals across online paired hosts for inline Activity inbox cards.</summary>
    public async Task RefreshPendingApprovalsAsync()
    {
        if (_disposed || MobileHost.IsBackgrounded) return;
        var now = DateTimeOffset.UtcNow;
        var onlineHosts = _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired && _workspace.SupportsAcpInbox(h)).ToList();
        var onlineHostIds = onlineHosts.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);

        // Preserve cards belonging to hosts that temporarily went offline so they render dimmed with disabled buttons (§5).
        var existingOfflineCards = PendingApprovals
            .Where(c => !c.Approval.Host.IsOnline && _workspace.Hosts.Any(h => string.Equals(h.Id, c.Approval.Host.Id, StringComparison.Ordinal)))
            .ToList();
        foreach (var offlineCard in existingOfflineCards)
        {
            offlineCard.RefreshRuntimeState(now);
        }

        List<RemotePendingApproval> incoming = [];
        if (onlineHosts.Count > 0)
        {
            var results = await Task.WhenAll(onlineHosts.Select(h => _workspace.ListPendingApprovalsAsync(h)));
            if (_disposed) return;
            incoming = results.SelectMany(list => list).ToList();
        }

        var existingByKey = PendingApprovals.ToDictionary(c => c.Key, StringComparer.Ordinal);
        List<InboxApprovalCardViewModel> next = [with(capacity: incoming.Count + existingOfflineCards.Count)];
        foreach (var approval in incoming)
        {
            var key = $"{approval.Host.Id}\0{approval.ItemId}\0{approval.EntryId}";
            if (!_approvalObservedAt.TryGetValue(key, out var observedAt))
            {
                observedAt = now;
                _approvalObservedAt[key] = observedAt;
            }
            if (existingByKey.TryGetValue(key, out var existing))
            {
                existing.RefreshRuntimeState(now);
                next.Add(existing);
            }
            else
            {
                var card = new InboxApprovalCardViewModel(approval, RespondPendingApprovalAsync, OpenApprovalSession, observedAt);
                if (_telemetryShownApprovals.Add(key))
                {
                    MobileActivityTelemetry.RecordInboxCardShown(approval.Kind, card.RiskLevel, card.ExecutionIsCloud);
                }
                next.Add(card);
            }
        }
        foreach (var offlineCard in existingOfflineCards)
        {
            if (!onlineHostIds.Contains(offlineCard.Approval.Host.Id))
            {
                next.Add(offlineCard);
            }
        }

        // Spec §3.1: Risk High -> Med -> Low, then oldest waiting first, then non-Cloud before Cloud isolated branch.
        next.Sort(static (a, b) =>
        {
            var riskCmp = b.RiskLevel.CompareTo(a.RiskLevel);
            if (riskCmp != 0) return riskCmp;
            var waitCmp = a.FirstObservedAt.CompareTo(b.FirstObservedAt);
            if (waitCmp != 0) return waitCmp;
            return a.IsCloudIsolatedBranch.CompareTo(b.IsCloudIsolatedBranch);
        });

        var activeKeys = next.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var staleKey in _approvalObservedAt.Keys.Where(k => !activeKeys.Contains(k)).ToList())
        {
            _approvalObservedAt.Remove(staleKey);
            _telemetryShownApprovals.Remove(staleKey);
        }

        MobileCollectionSync.SyncByReference(PendingApprovals, next);
        SyncAttentionBanner();
    }

    private async Task RespondPendingApprovalAsync(RemotePendingApproval approval, string optionId)
    {
        var key = $"{approval.Host.Id}\0{approval.ItemId}\0{approval.EntryId}";
        var matchingCard = PendingApprovals.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.Ordinal));
        var chosenOption = approval.Options.FirstOrDefault(o => string.Equals(o.Id, optionId, StringComparison.Ordinal));
        var optionKind = chosenOption?.Kind ?? matchingCard?.LastChosenOptionKind ?? optionId;
        var waitMs = matchingCard is not null
            ? (long)Math.Max(0, (DateTimeOffset.UtcNow - matchingCard.FirstObservedAt).TotalMilliseconds)
            : 0L;
        var fromPush = matchingCard?.FromPushDeepLink == true;
        ApprovalErrorText = null;
        try
        {
            await _workspace.RespondPendingApprovalAsync(approval, optionId);
            MobileActivityTelemetry.RecordInboxCardResolved(
                approval.Kind,
                optionKind,
                waitMs,
                fromPush,
                $"{approval.Host.Id}\0{approval.ItemId}");
            for (var i = PendingApprovals.Count - 1; i >= 0; i--)
            {
                if (string.Equals(PendingApprovals[i].Key, key, StringComparison.Ordinal))
                {
                    PendingApprovals.RemoveAt(i);
                }
            }
            _approvalObservedAt.Remove(key);
            _telemetryShownApprovals.Remove(key);
            ShowResolvedConfirmation(approval, chosenOption?.IsReject == true);
            RebuildActivity();
            SyncAttentionBanner();
        }
        catch (IOException e)
        {
            var raw = e.Message ?? "";
            if (IsStaleApprovalError(raw))
            {
                MobileActivityTelemetry.RecordInboxCardStale(approval.Kind);
                if (matchingCard is not null)
                {
                    matchingCard.IsStale = true;
                    matchingCard.ErrorText = MobileLangResources.Get(MobileLangResourceKind.InboxApprovalAlreadyHandled);
                }
                _ = RemoveStaleApprovalLaterAsync(key);
                return;
            }
            var message = string.IsNullOrWhiteSpace(raw)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : raw;
            ApprovalErrorText = message;
            foreach (var card in PendingApprovals)
            {
                if (string.Equals(card.Key, key, StringComparison.Ordinal))
                {
                    card.ErrorText = message;
                }
            }
        }
    }

    private static bool IsStaleApprovalError(string message) =>
        message.Contains("not found", StringComparison.OrdinalIgnoreCase)
        || message.Contains("expired", StringComparison.OrdinalIgnoreCase)
        || message.Contains("already", StringComparison.OrdinalIgnoreCase)
        || message.Contains("stale", StringComparison.OrdinalIgnoreCase)
        || message.Contains("404", StringComparison.OrdinalIgnoreCase);

    private async Task RemoveStaleApprovalLaterAsync(string key)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_disposed) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var removed = false;
            for (var i = PendingApprovals.Count - 1; i >= 0; i--)
            {
                if (string.Equals(PendingApprovals[i].Key, key, StringComparison.Ordinal))
                {
                    PendingApprovals.RemoveAt(i);
                    removed = true;
                }
            }
            if (removed)
            {
                _approvalObservedAt.Remove(key);
                _telemetryShownApprovals.Remove(key);
                SyncAttentionBanner();
            }
        });
    }

    private void ShowResolvedConfirmation(RemotePendingApproval approval, bool isReject)
    {
        _lastResolvedApproval = approval;
        ResolvedConfirmationText = MobileLangResources.Format(
            isReject ? MobileLangResourceKind.InboxApprovalResolvedRejected : MobileLangResourceKind.InboxApprovalResolvedAllowed,
            approval.Title);
        var token = ++_resolvedBannerToken;
        _ = ClearResolvedConfirmationLaterAsync(token);
    }

    private async Task ClearResolvedConfirmationLaterAsync(int token)
    {
        try
        {
            await Task.Delay(ResolvedConfirmationDuration);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_disposed || token != _resolvedBannerToken) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || token != _resolvedBannerToken) return;
            ResolvedConfirmationText = null;
            _lastResolvedApproval = null;
        });
    }

    private async Task ResolveInboxBotWorkItemAsync(RemoteBot bot, RemoteBotWorkItem item, string? chosenOption)
    {
        try
        {
            await _workspace.ResolveBotWorkItemAsync(bot, item, chosenOption);
            MobileActivityTelemetry.RecordInboxCardResolved("bot_decision", chosenOption ?? "choose", 0, fromPush: false);
            Bots.Rebuild();
            SyncAttentionBanner();
        }
        catch (IOException ex)
        {
            ApprovalErrorText = string.IsNullOrWhiteSpace(ex.Message)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : ex.Message;
        }
    }

    private void OpenApprovalSession(RemotePendingApproval approval)
    {
        MobileActivityTelemetry.NoteSessionOpened($"{approval.Host.Id}\0{approval.ItemId}");
        var session = approval.Host.Projects
            .FirstOrDefault(p => p.Id == approval.ProjectId)?
            .Sessions.FirstOrDefault(s => s.Id == approval.ItemId);
        if (session is not null) _navigator.ShowSession(session);
        else _navigator.ShowHost(approval.Host);
    }

    [RelayCommand]
    private void SignOut()
    {
        IsAccountOpen = false;
        _account.SignOut();
    }

    public void Dispose()
    {
        _disposed = true;
        _workspace.Hosts.CollectionChanged -= OnHostsChanged;
        _workspace.OtherDevices.CollectionChanged -= OnOtherDevicesChanged;
        _workspace.ResumingChanged -= OnResumingChanged;
        _workspace.CloudChanged -= OnCloudChanged;
        _workspace.WalletChanged -= OnWalletChanged;
        MobileDiagnostics.PendingNoticeChanged -= OnDiagnosticsNoticeChanged;
        MobileDiagnostics.CollectionEnabledChanged -= OnDiagnosticsConsentChanged;
        MobileSessionReadStore.Current.Changed -= OnReadStoreChanged;
        Updater.PropertyChanged -= OnUpdaterChanged;
        Bots.SummaryChanged -= OnBotsSummaryChanged;
        MobileHost.Voice.Changed -= OnVoiceChanged;
        Bots.Dispose();
        Account.Dispose();
        QuickDispatch.Dispose();
        UnwatchAll();
        ClearRows();
    }

    private void OnDiagnosticsConsentChanged(bool _) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(DiagnosticsBadgeTone));
            OnPropertyChanged(nameof(DiagnosticsBadgeText));
        });

    private void OnDiagnosticsNoticeChanged(PendingCrashNotice? notice)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) SyncCrashNotice(notice);
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => SyncCrashNotice(notice));
    }

    private void SyncCrashNotice(PendingCrashNotice? notice)
    {
        if (notice is null)
        {
            ShowCrashNotice = false;
            CrashNoticeTitle = "";
            CrashNoticeSubtitle = "";
            return;
        }
        ShowCrashNotice = true;
        CrashNoticeTone = notice.IsRecovered ? AlertTone.Warning : AlertTone.Danger;
        CrashNoticeTitle = MobileLangResources.Get(
            notice.IsRecovered
                ? MobileLangResourceKind.DiagnosticsBannerRecoveredTitle
                : MobileLangResourceKind.DiagnosticsBannerCrashTitle);
        CrashNoticeSubtitle = $"{notice.ReportId} · {notice.Summary}";
    }

    private void OnResumingChanged(bool resuming) => IsResuming = resuming;

    private void OnBotsSummaryChanged()
    {
        SyncAttentionBanner();
        OnPropertyChanged(nameof(BotsTabLabel));
        OnPropertyChanged(nameof(BotsTabBadge));
        OnPropertyChanged(nameof(BotsTabBadgeCount));
        OnPropertyChanged(nameof(ActivityTabLabel));
        OnPropertyChanged(nameof(ActivityTabBadge));
        OnPropertyChanged(nameof(ActivityTabBadgeCount));
    }

    private void OnHostsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildAll();

    private void OnOtherDevicesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildOtherDevices();

    private void RebuildOtherDevices()
    {
        OtherDevices.Clear();
        foreach (var device in _workspace.OtherDevices) OtherDevices.Add(new AccountDeviceRowViewModel(device));
        HasOtherDevices = OtherDevices.Count > 0;
        OnPropertyChanged(nameof(OtherDevicesTitle));
    }

    private void OnUpdaterChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MobileUpdater.HasNews) or nameof(MobileUpdater.State))
        {
            OnPropertyChanged(nameof(MeTabLabel));
            OnPropertyChanged(nameof(MeTabBadge));
            OnPropertyChanged(nameof(MeTabBadgeCount));
        }
        if (e.PropertyName is nameof(MobileUpdater.IsBannerVisible) or nameof(MobileUpdater.State)) OnPropertyChanged(nameof(ShowUpdateBanner));
    }

    private void OnActivityStructureChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UnwatchAll();
        WatchAll();
        RebuildActivity();
    }

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RemoteHost.Link) or nameof(RemoteHost.IsPaired) or nameof(RemoteHost.AcceptsPassword)
            or nameof(RemoteHost.IsCloud) or nameof(RemoteHost.CloudState) or nameof(RemoteHost.CloudStage))
        {
            RebuildAll();
        }
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RemoteSession.Activity)
            or nameof(RemoteSession.LastCompletedAt)
            or nameof(RemoteSession.LastOutcome)
            or nameof(RemoteSession.ExecutionHostId))
        {
            RebuildActivity();
        }
    }

    private void RebuildAll()
    {
        UnwatchAll();
        WatchAll();
        RebuildHosts(updateWorkspace: false);
        RebuildActivity(updateWorkspace: false);
        RebuildActiveWorkspace();
    }

    private void WatchAll()
    {
        foreach (var host in _workspace.Hosts)
        {
            host.PropertyChanged += OnHostChanged;
            host.Projects.CollectionChanged += OnActivityStructureChanged;
            _watchedHosts.Add(host);
            foreach (var project in host.Projects)
            {
                project.Sessions.CollectionChanged += OnActivityStructureChanged;
                _watchedProjects.Add(project);
                foreach (var session in project.Sessions)
                {
                    session.PropertyChanged += OnSessionChanged;
                    _watchedSessions.Add(session);
                }
            }
        }
    }

    private void UnwatchAll()
    {
        foreach (var host in _watchedHosts)
        {
            host.PropertyChanged -= OnHostChanged;
            host.Projects.CollectionChanged -= OnActivityStructureChanged;
        }
        foreach (var project in _watchedProjects) project.Sessions.CollectionChanged -= OnActivityStructureChanged;
        foreach (var session in _watchedSessions) session.PropertyChanged -= OnSessionChanged;
        _watchedHosts.Clear();
        _watchedProjects.Clear();
        _watchedSessions.Clear();
    }

    private void OpenHostRow(RemoteHost host)
    {
        // Offline desktop hosts are informational only, whereas a hibernated Octopus Cloud host wakes on tap.
        if (!host.IsOnline)
        {
            if (host.IsCloudHibernated) WakeAndOpenCloudHost(host);
            return;
        }
        if (host.IsPaired) _navigator.ShowHost(host);
        else if (host.IsCloud) ConnectAndOpenCloudHost(host);
        else GetIn(host);
    }

    private void RebuildHosts(bool updateWorkspace = true)
    {
        var nextOnline = new List<HostRowViewModel>();
        var nextOnlineLocal = new List<HostRowViewModel>();
        var nextOffline = new List<HostRowViewModel>();
        var nextOfflineLocal = new List<HostRowViewModel>();
        var nextUnpaired = new List<HostRowViewModel>();
        var seen = new HashSet<RemoteHost>();
        var hideCloudFromLocalLists = ShowCloudHeroCard;
        foreach (var host in _workspace.Hosts)
        {
            seen.Add(host);
            if (!_hostRows.TryGetValue(host, out var row))
            {
                row = new HostRowViewModel(host, OpenHostRow, OpenHostProject);
                _hostRows[host] = row;
            }
            var isHeroCloud = hideCloudFromLocalLists && host.IsCloud;
            if (!host.IsOnline)
            {
                nextOffline.Add(row);
                if (!isHeroCloud) nextOfflineLocal.Add(row);
            }
            else if (host.IsPaired)
            {
                nextOnline.Add(row);
                if (!isHeroCloud) nextOnlineLocal.Add(row);
            }
            else
            {
                nextUnpaired.Add(row);
            }
        }
        MobileCollectionSync.SyncByReference(Online, nextOnline);
        MobileCollectionSync.SyncByReference(OnlineLocal, nextOnlineLocal);
        MobileCollectionSync.SyncByReference(Offline, nextOffline);
        MobileCollectionSync.SyncByReference(OfflineLocal, nextOfflineLocal);
        MobileCollectionSync.SyncByReference(Unpaired, nextUnpaired);
        foreach (var host in _hostRows.Keys.Where(h => !seen.Contains(h)).ToList())
        {
            _hostRows[host].Dispose();
            _hostRows.Remove(host);
        }
        HasOnline = Online.Count > 0;
        HasOnlineLocal = OnlineLocal.Count > 0;
        HasOffline = Offline.Count > 0;
        HasOfflineLocal = OfflineLocal.Count > 0;
        HasUnpaired = Unpaired.Count > 0;
        IsEmpty = _workspace.Hosts.Count == 0;
        OnPropertyChanged(nameof(OnlineLocalCountText));
        OnPropertyChanged(nameof(DevicesSummarySubtitle));
        OnPropertyChanged(nameof(AccountHostSummary));
        OnPropertyChanged(nameof(CanSwitchDevices));
        RebuildCloudProjectChips();
        if (updateWorkspace) RebuildActiveWorkspace();
    }

    private void RebuildCloudProjectChips()
    {
        var cloudHost = _workspace.Hosts.FirstOrDefault(h => h.IsCloud && h.IsOnline && h.IsPaired);
        List<WorkspaceQuickChipViewModel> next = [];
        if (cloudHost is not null)
        {
            var count = 0;
            foreach (var project in cloudHost.Projects)
            {
                if (count++ >= 8) break;
                var active = project.Sessions.Count(s => s.Activity != SessionActivity.Idle);
                var p = project;
                var h = cloudHost;
                next.Add(new WorkspaceQuickChipViewModel(
                    $"cloud\0{p.Id}",
                    p.Name,
                    p.Color,
                    active,
                    isGroup: false,
                    () => OpenHostProject(h, p)));
            }
        }
        CloudProjectChips.Clear();
        foreach (var chip in next) CloudProjectChips.Add(chip);
        OnPropertyChanged(nameof(HasCloudProjectChips));
    }

    private void OpenHostProject(RemoteHost host, RemoteProject project)
    {
        if (_navigator is MobileShell shell) shell.ShowHost(host, initialProjectGroupKey: null, initialExpandedProjectId: project.Id);
        else _navigator.ShowHost(host);
    }

    private void RebuildActiveWorkspace()
    {
        var onlineHosts = _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired).ToList();
        var switcherHosts = _workspace.Hosts
            .Where(h => (h.IsOnline && h.IsPaired) || (h.IsCloud && (h.IsOnline || h.IsCloudHibernated || h.IsCloudTransitioning)))
            .ToList();
        var chosen = !string.IsNullOrWhiteSpace(_activeWorkspaceHostId)
            ? onlineHosts.FirstOrDefault(h => string.Equals(h.Id, _activeWorkspaceHostId, StringComparison.Ordinal))
            : null;
        chosen ??= onlineHosts.FirstOrDefault();
        _activeWorkspaceHostId = chosen?.Id;
        ActiveWorkspaceHost = chosen;
        OnPropertyChanged(nameof(ActiveWorkspaceHostIsCloud));
        OnPropertyChanged(nameof(ActiveWorkspaceHostIcon));
        OnPropertyChanged(nameof(ActiveWorkspaceHostSubtitle));

        List<DeviceSwitcherRowViewModel> nextSwitchers = [with(capacity: switcherHosts.Count)];
        var seenSwitchers = new HashSet<RemoteHost>();
        foreach (var h in switcherHosts)
        {
            seenSwitchers.Add(h);
            var isSelected = ReferenceEquals(h, chosen);
            if (!_deviceSwitcherRows.TryGetValue(h, out var row))
            {
                row = new DeviceSwitcherRowViewModel(h, isSelected, SelectActiveWorkspaceHost);
                _deviceSwitcherRows[h] = row;
            }
            else
            {
                row.Update(isSelected);
            }
            nextSwitchers.Add(row);
        }
        MobileCollectionSync.SyncByReference(DeviceSwitcherRows, nextSwitchers);
        OnPropertyChanged(nameof(CanSwitchDevices));
        foreach (var host in _deviceSwitcherRows.Keys.Where(h => !seenSwitchers.Contains(h)).ToList())
        {
            _deviceSwitcherRows.Remove(host);
        }

        var nextChips = new List<WorkspaceQuickChipViewModel>();
        HashSet<string> seenChips = [with(StringComparer.Ordinal)];
        if (chosen is not null)
        {
            foreach (var group in chosen.ProjectGroups)
            {
                var key = $"{chosen.Id}\0G\0{group.Id}";
                seenChips.Add(key);
                var activeCount = 0;
                foreach (var p in chosen.Projects)
                {
                    if (!string.Equals(p.GroupId, group.Id, StringComparison.Ordinal)) continue;
                    foreach (var s in p.Sessions)
                    {
                        if (s.Activity != SessionActivity.Idle) activeCount++;
                    }
                }
                var color = string.IsNullOrWhiteSpace(group.Color) ? ProjectGroupEditorViewModel.Palette[0] : group.Color;
                if (!_quickChips.TryGetValue(key, out var chip))
                {
                    var targetHost = chosen;
                    var groupId = group.Id;
                    chip = new WorkspaceQuickChipViewModel(key, group.Name, color, activeCount, isGroup: true, () => OpenHostGroup(targetHost, groupId));
                    _quickChips[key] = chip;
                }
                else
                {
                    chip.Update(group.Name, color, activeCount);
                }
                nextChips.Add(chip);
            }
            var shownProjects = 0;
            foreach (var project in chosen.Projects)
            {
                if (shownProjects++ >= 8) break;
                var key = $"{chosen.Id}\0P\0{project.Id}";
                seenChips.Add(key);
                var activeCount = 0;
                foreach (var s in project.Sessions)
                {
                    if (s.Activity != SessionActivity.Idle) activeCount++;
                }
                if (!_quickChips.TryGetValue(key, out var chip))
                {
                    var p = project;
                    chip = new WorkspaceQuickChipViewModel(key, p.Name, p.Color, activeCount, isGroup: false, () => _navigator.ShowProjectHub(p));
                    _quickChips[key] = chip;
                }
                else
                {
                    chip.Update(project.Name, project.Color, activeCount);
                }
                nextChips.Add(chip);
            }
        }
        MobileCollectionSync.SyncByReference(WorkspaceQuickChips, nextChips);
        foreach (var key in _quickChips.Keys.Where(k => !seenChips.Contains(k)).ToList())
        {
            _quickChips.Remove(key);
        }
        OnPropertyChanged(nameof(HasWorkspaceQuickChips));
    }

    private void OpenHostGroup(RemoteHost host, string groupId)
    {
        if (_navigator is MobileShell shell) shell.ShowHost(host, groupId);
        else _navigator.ShowHost(host);
    }

    private static string LinkNameOf(HostLink link) => MobileLangResources.Get(link switch
    {
        HostLink.Lan => MobileLangResourceKind.LinkLan,
        HostLink.Relay => MobileLangResourceKind.LinkRelay,
        _ => MobileLangResourceKind.LinkOffline,
    });

    // A computer of the account that is not paired: its access password when it takes one, else the six digits.
    private void GetIn(RemoteHost host)
    {
        if (host.AcceptsPassword) _navigator.ShowAccessPassword(host);
        else _navigator.ShowPairing(host);
    }

    private void RebuildActivity(bool updateWorkspace = true, DateTimeOffset? now = null)
    {
        var currentNow = now ?? DateTimeOffset.UtcNow;
        var nextAttention = new List<ActivitySessionRowViewModel>();
        var workingCandidates = new Dictionary<string, RemoteSession>(StringComparer.Ordinal);
        var completedCandidates = new Dictionary<string, RemoteSession>(StringComparer.Ordinal);
        var seenActivity = new HashSet<RemoteSession>();
        var seenCompleted = new HashSet<RemoteSession>();

        foreach (var host in _workspace.Hosts)
        {
            if (!host.IsPaired || !host.IsOnline) continue;
            foreach (var project in host.Projects)
            {
                foreach (var session in project.Sessions)
                {
                    if (session.Activity is SessionActivity.Waiting or SessionActivity.Error)
                    {
                        seenActivity.Add(session);
                        nextAttention.Add(GetOrCreateActivityRow(session));
                    }
                    else if (session.Activity == SessionActivity.Working)
                    {
                        PreferCanonicalSession(workingCandidates, session);
                    }

                    if (session.Activity is not (SessionActivity.Working or SessionActivity.Waiting)
                        && session.LastCompletedAt is { } completedAt
                        && session.LastOutcome != SessionOutcome.Cancelled
                        && currentNow - completedAt <= RecentlyCompletedWindow)
                    {
                        PreferCanonicalSession(completedCandidates, session);
                    }
                }
            }
        }

        // Order working sessions newest-first (by max timestamp, falling back to host order).
        var orderedWorking = MobileSessionOrder.OrderSessions([.. workingCandidates.Values], MobileSessionSortOrder.NewestFirst);
        var nextWorking = new List<ActivitySessionRowViewModel>(orderedWorking.Count);
        foreach (var session in orderedWorking)
        {
            seenActivity.Add(session);
            nextWorking.Add(GetOrCreateActivityRow(session));
        }

        // Order recently completed sessions by LastCompletedAt descending, capped at 20 (top 5 when collapsed).
        var orderedCompleted = completedCandidates.Values
            .OrderByDescending(s => s.LastCompletedAt!.Value)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .Take(MaxRecentlyCompletedCount)
            .ToList();

        var unreadCount = 0;
        foreach (var s in orderedCompleted)
        {
            if (MobileSessionReadStore.Current.IsUnread(s.Project.Host.Id, s.Id, s.LastCompletedAt))
            {
                unreadCount++;
            }
        }

        var visibleLimit = IsRecentCompletedShowAll ? MaxRecentlyCompletedCount : CollapsedRecentlyCompletedCount;
        var nextCompleted = new List<RecentCompletedSessionRowViewModel>(Math.Min(orderedCompleted.Count, visibleLimit));
        for (var i = 0; i < orderedCompleted.Count && i < visibleLimit; i++)
        {
            var session = orderedCompleted[i];
            seenCompleted.Add(session);
            var row = GetOrCreateRecentCompletedRow(session);
            row.RefreshState(currentNow);
            nextCompleted.Add(row);
        }

        MobileCollectionSync.SyncByReference(AttentionSessions, nextAttention);
        MobileCollectionSync.SyncByReference(WorkingSessions, nextWorking);
        MobileCollectionSync.SyncByReference(RecentlyCompletedSessions, nextCompleted);

        foreach (var session in _activityRows.Keys.Where(s => !seenActivity.Contains(s)).ToList())
        {
            _activityRows[session].Dispose();
            _activityRows.Remove(session);
        }
        foreach (var session in _recentCompletedRows.Keys.Where(s => !seenCompleted.Contains(s)).ToList())
        {
            _recentCompletedRows[session].Dispose();
            _recentCompletedRows.Remove(session);
        }

        HasAttention = AttentionSessions.Count > 0;
        HasWorking = WorkingSessions.Count > 0;
        TotalRecentlyCompletedCount = orderedCompleted.Count;
        UnreadCompletedCount = unreadCount;

        // Smart default tab until the user manually taps a tab: Working if any are running, else Recently Completed.
        if (!_userPickedRecentTab)
        {
            SelectedRecentTab = WorkingSessions.Count > 0 ? RecentTabWorking : RecentTabCompleted;
        }

        OnPropertyChanged(nameof(AttentionCount));
        OnPropertyChanged(nameof(ActivityTabLabel));
        OnPropertyChanged(nameof(ActivityTabBadge));
        OnPropertyChanged(nameof(ActivityTabBadgeCount));
        OnPropertyChanged(nameof(IsActivityAllClear));
        OnPropertyChanged(nameof(HasRecentActivityModule));
        OnPropertyChanged(nameof(RecentWorkingTabLabel));
        OnPropertyChanged(nameof(RecentCompletedTabLabel));
        OnPropertyChanged(nameof(ShowRecentWorkingList));
        OnPropertyChanged(nameof(ShowRecentWorkingEmpty));
        OnPropertyChanged(nameof(ShowRecentCompletedList));
        OnPropertyChanged(nameof(ShowRecentCompletedEmpty));
        OnPropertyChanged(nameof(ShowMarkAllReadAction));
        SyncAttentionBanner();
        RebuildCloudProjectChips();
        if (updateWorkspace) RebuildActiveWorkspace();
    }

    /// <summary>Deduplicates cross-host mirrors sharing the same <see cref="RemoteSession.Id"/>, preferring the non-remote execution host (<c>!IsExecutedRemotely</c>).</summary>
    private static void PreferCanonicalSession(Dictionary<string, RemoteSession> map, RemoteSession candidate)
    {
        if (!map.TryGetValue(candidate.Id, out var existing))
        {
            map[candidate.Id] = candidate;
            return;
        }
        if (existing.IsExecutedRemotely && !candidate.IsExecutedRemotely)
        {
            map[candidate.Id] = candidate;
            return;
        }
        if (existing.IsExecutedRemotely == candidate.IsExecutedRemotely
            && candidate.LastCompletedAt is { } candTs
            && (existing.LastCompletedAt is null || candTs > existing.LastCompletedAt.Value))
        {
            map[candidate.Id] = candidate;
        }
    }

    private RecentCompletedSessionRowViewModel GetOrCreateRecentCompletedRow(RemoteSession session)
    {
        if (!_recentCompletedRows.TryGetValue(session, out var row))
        {
            row = new RecentCompletedSessionRowViewModel(session, OpenRecentCompletedSession);
            _recentCompletedRows[session] = row;
        }
        return row;
    }

    private void SyncAttentionBanner()
    {
        var approvedSessionKeys = PendingApprovals
            .Select(a => $"{a.Approval.Host.Id}\0{a.Approval.ItemId}")
            .ToHashSet(StringComparer.Ordinal);
        var nextOnly = AttentionSessions
            .Where(row => !approvedSessionKeys.Contains($"{row.Session.Project.Host.Id}\0{row.Session.Id}"))
            .ToList();
        MobileCollectionSync.SyncByReference(AttentionOnlySessions, nextOnly);

        // C-class: Bot NeedsYou decisions unified into Activity.
        List<InboxBotDecisionCardViewModel> nextBotItems = [];
        foreach (var host in _workspace.Hosts)
        {
            foreach (var bot in host.Bots)
            {
                foreach (var item in bot.Items.Where(i => i.IsNeedsYou))
                {
                    var capturedBot = bot;
                    nextBotItems.Add(new InboxBotDecisionCardViewModel(
                        capturedBot,
                        item,
                        ResolveInboxBotWorkItemAsync,
                        b => _navigator.ShowBot(b, BotDetailTab.Home)));
                }
            }
        }
        MobileCollectionSync.SyncByReference(PendingBotWorkItems, nextBotItems);

        // D-class: Disconnect alerts for offline hosts that still have Working sessions (§6).
        List<DisconnectedHostAlertViewModel> nextDisconnects = [];
        foreach (var host in _workspace.Hosts)
        {
            if (host.IsOnline) continue;
            var workingCount = host.Projects.SelectMany(p => p.Sessions).Count(s => s.Activity == SessionActivity.Working);
            if (workingCount > 0)
            {
                nextDisconnects.Add(new DisconnectedHostAlertViewModel(host, workingCount, RefreshAsync));
            }
        }
        MobileCollectionSync.SyncByReference(DisconnectedHostAlerts, nextDisconnects);

        var nextFollowUps = BotCalendarViewModel.BuildTodayDigest(
            _workspace,
            b => _navigator.ShowBot(b, BotDetailTab.Home));
        MobileCollectionSync.SyncByReference(TodayFollowUps, nextFollowUps);

        SyncVisiblePendingApprovals();

        OnPropertyChanged(nameof(HasPendingApprovals));
        OnPropertyChanged(nameof(HasAttentionOnlySessions));
        OnPropertyChanged(nameof(HasPendingBotWorkItems));
        OnPropertyChanged(nameof(HasDisconnectedHostAlerts));
        OnPropertyChanged(nameof(HasTodayFollowUps));
        OnPropertyChanged(nameof(HiddenPendingApprovalsCount));
        OnPropertyChanged(nameof(HasHiddenPendingApprovals));
        OnPropertyChanged(nameof(ApprovalsExpandToggleText));
        OnPropertyChanged(nameof(TotalAttentionBannerCount));
        OnPropertyChanged(nameof(HasAnyAttention));
        OnPropertyChanged(nameof(AttentionBannerTitle));
        OnPropertyChanged(nameof(HasOfflineHostsSummary));
        OnPropertyChanged(nameof(OfflineHostsSummaryText));
        OnPropertyChanged(nameof(ShowActivityNoDevices));
        OnPropertyChanged(nameof(ShowActivityAllClear));
        OnPropertyChanged(nameof(ActivityTabLabel));
        OnPropertyChanged(nameof(ActivityTabBadge));
        OnPropertyChanged(nameof(ActivityTabBadgeCount));
    }

    private void SyncVisiblePendingApprovals()
    {
        var slice = IsApprovalsShowAll || PendingApprovals.Count <= CollapsedPendingApprovalsCount
            ? PendingApprovals.ToList()
            : PendingApprovals.Take(CollapsedPendingApprovalsCount).ToList();
        MobileCollectionSync.SyncByReference(VisiblePendingApprovals, slice);
    }

    private ActivitySessionRowViewModel GetOrCreateActivityRow(RemoteSession session)
    {
        if (!_activityRows.TryGetValue(session, out var row))
        {
            row = new ActivitySessionRowViewModel(session, _navigator.ShowSession);
            _activityRows[session] = row;
        }
        return row;
    }

    private void ClearRows()
    {
        foreach (var row in _hostRows.Values) row.Dispose();
        foreach (var row in _activityRows.Values) row.Dispose();
        foreach (var row in _recentCompletedRows.Values) row.Dispose();
        _hostRows.Clear();
        _activityRows.Clear();
        _recentCompletedRows.Clear();
        _deviceSwitcherRows.Clear();
        _quickChips.Clear();
        Online.Clear();
        OnlineLocal.Clear();
        Offline.Clear();
        OfflineLocal.Clear();
        Unpaired.Clear();
        AttentionSessions.Clear();
        AttentionOnlySessions.Clear();
        WorkingSessions.Clear();
        RecentlyCompletedSessions.Clear();
        CloudProjectChips.Clear();
        DeviceSwitcherRows.Clear();
        WorkspaceQuickChips.Clear();
    }
}

/// <summary>One cross-host session row in the "Recently Completed" tab of the Mobile Home module (#197).</summary>
public sealed partial class RecentCompletedSessionRowViewModel : ObservableObject, IDisposable
{
    private readonly Action<RemoteSession> _open;

    public RecentCompletedSessionRowViewModel(RemoteSession session, Action<RemoteSession> open)
    {
        Session = session;
        _open = open;
        var agent = session.AgentId is null ? null : session.Project.Host.Agents.FirstOrDefault(a => a.Id == session.AgentId);
        IsAgent = session.Kind == SessionKind.Agent;
        AgentId = session.AgentId;
        AgentName = agent?.Name ?? session.AgentId;
        Initial = agent?.Initial ?? (IsAgent ? "A" : "");
        Tint = agent is not null && Color.TryParse(agent.Color, out var color) ? new SolidColorBrush(color) : null;
        RefreshState(DateTimeOffset.UtcNow);
        session.PropertyChanged += OnSessionChanged;
    }

    public RemoteSession Session { get; }
    public bool IsAgent { get; }
    public bool IsTerminal => !IsAgent;
    public string? AgentId { get; }
    public string? AgentName { get; }
    public string Initial { get; }
    public IBrush? Tint { get; }
    public string Title => Session.Title;
    public string HostName => Session.IsExecutedRemotely ? Session.ExecutionHostName! : Session.Project.Host.Name;
    public bool HostIsCloud => Session.IsExecutedRemotely ? Session.ExecutionHostIsCloud : Session.Project.Host.IsCloud;
    public Geometry HostIcon => HostIsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public string ProjectBranchLabel
    {
        get
        {
            var shortBranch = ProjectWorkspace.FormatShortBranchName(Session.WorkspaceBranch);
            return string.IsNullOrEmpty(shortBranch)
                ? Session.Project.Name
                : $"{Session.Project.Name} / {shortBranch}";
        }
    }
    public bool IsErrorOutcome => Session.LastOutcome == SessionOutcome.Error || Session.Activity == SessionActivity.Error;
    public bool IsCompletedOutcome => !IsErrorOutcome;
    public string OutcomeText => MobileLangResources.Get(
        IsErrorOutcome ? MobileLangResourceKind.StatusError : MobileLangResourceKind.RecentActivityOutcomeCompleted);

    [ObservableProperty] public partial bool IsUnread { get; private set; }
    [ObservableProperty] public partial string RelativeTimeText { get; private set; } = "";

    public void RefreshState(DateTimeOffset now)
    {
        IsUnread = MobileSessionReadStore.Current.IsUnread(Session.Project.Host.Id, Session.Id, Session.LastCompletedAt);
        RefreshRelativeTime(now);
    }

    public void RefreshRelativeTime(DateTimeOffset now)
    {
        RelativeTimeText = Session.LastCompletedAt is { } ts ? FormatRelativeTime(ts, now) : "";
    }

    public static string FormatRelativeTime(DateTimeOffset completedAt, DateTimeOffset now)
    {
        var ago = now - completedAt;
        if (ago < TimeSpan.FromMinutes(1)) return MobileLangResources.Get(MobileLangResourceKind.RecentActivityTimeJustNow);
        if (ago < TimeSpan.FromHours(1)) return MobileLangResources.Format(MobileLangResourceKind.RecentActivityTimeMinutes, (int)ago.TotalMinutes);
        if (ago < TimeSpan.FromDays(1)) return MobileLangResources.Format(MobileLangResourceKind.RecentActivityTimeHours, (int)ago.TotalHours);
        return MobileLangResources.Format(MobileLangResourceKind.RecentActivityTimeDays, Math.Max(1, (int)ago.TotalDays));
    }

    [RelayCommand]
    private void Open() => _open(Session);

    public void Dispose() => Session.PropertyChanged -= OnSessionChanged;

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RemoteSession.Title):
                OnPropertyChanged(nameof(Title));
                break;
            case nameof(RemoteSession.WorkspaceBranch):
            case nameof(RemoteSession.ExecutionHostId):
            case nameof(RemoteSession.ExecutionHostName):
            case nameof(RemoteSession.ExecutionHostIsCloud):
                OnPropertyChanged(nameof(HostName));
                OnPropertyChanged(nameof(HostIsCloud));
                OnPropertyChanged(nameof(HostIcon));
                OnPropertyChanged(nameof(ProjectBranchLabel));
                break;
            case nameof(RemoteSession.Activity):
            case nameof(RemoteSession.LastCompletedAt):
            case nameof(RemoteSession.LastOutcome):
                OnPropertyChanged(nameof(IsErrorOutcome));
                OnPropertyChanged(nameof(IsCompletedOutcome));
                OnPropertyChanged(nameof(OutcomeText));
                RefreshState(DateTimeOffset.UtcNow);
                break;
        }
    }
}

/// <summary>One cross-host session row in the Scheme A Activity inbox: names the host, project/branch, preview and status.</summary>
public sealed partial class ActivitySessionRowViewModel : ObservableObject, IDisposable
{
    private readonly Action<RemoteSession> _open;

    public ActivitySessionRowViewModel(RemoteSession session, Action<RemoteSession> open)
    {
        Session = session;
        _open = open;
        var agent = session.AgentId is null ? null : session.Project.Host.Agents.FirstOrDefault(a => a.Id == session.AgentId);
        IsAgent = session.Kind == SessionKind.Agent;
        AgentId = session.AgentId;
        AgentName = agent?.Name ?? session.AgentId;
        Initial = agent?.Initial ?? (IsAgent ? "A" : "");
        Tint = agent is not null && Color.TryParse(agent.Color, out var color) ? new SolidColorBrush(color) : null;
        session.PropertyChanged += OnSessionChanged;
    }

    public RemoteSession Session { get; }
    public bool IsAgent { get; }
    public bool IsTerminal => !IsAgent;
    public string? AgentId { get; }
    public string? AgentName { get; }
    public string Initial { get; }
    public IBrush? Tint { get; }
    public string Title => Session.Title;
    public string HostName => Session.IsExecutedRemotely ? Session.ExecutionHostName! : Session.Project.Host.Name;
    public bool HostIsCloud => Session.IsExecutedRemotely ? Session.ExecutionHostIsCloud : Session.Project.Host.IsCloud;
    public Geometry HostIcon => HostIsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public string ProjectBranchLabel
    {
        get
        {
            var shortBranch = ProjectWorkspace.FormatShortBranchName(Session.WorkspaceBranch);
            return string.IsNullOrEmpty(shortBranch)
                ? Session.Project.Name
                : $"{Session.Project.Name} / {shortBranch}";
        }
    }
    public string? OriginText => SessionRowViewModel.OriginOf(Session);
    public bool HasOrigin => OriginText is not null;
    public string ContextLine => (Session.WorkspaceBranch is { Length: > 0 } branch
        ? $"{Session.Project.Name} ({branch}) · {HostName}"
        : $"{Session.Project.Name} · {HostName}")
        + (OriginText is { } origin ? $" · {origin}" : "");
    public string? Preview => Session.Preview;
    public bool HasPreview => !string.IsNullOrEmpty(Session.Preview);
    public string? WorkspaceTaskKey => Session.WorkspaceTaskKey;
    public bool HasWorkspaceTask => !string.IsNullOrEmpty(Session.WorkspaceTaskKey);
    public bool IsWaiting => Session.Activity == SessionActivity.Waiting;
    public bool IsWorking => Session.Activity == SessionActivity.Working;
    public bool IsError => Session.Activity == SessionActivity.Error;
    public bool HasStatus => Session.Activity != SessionActivity.Idle;
    public string StatusText => SessionRowViewModel.StatusOf(Session.Activity);

    [RelayCommand]
    private void Open() => _open(Session);

    public void Dispose() => Session.PropertyChanged -= OnSessionChanged;

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RemoteSession.Title):
                OnPropertyChanged(nameof(Title));
                break;
            case nameof(RemoteSession.Preview):
                OnPropertyChanged(nameof(Preview));
                OnPropertyChanged(nameof(HasPreview));
                break;
            case nameof(RemoteSession.WorkspaceBranch):
            case nameof(RemoteSession.ParentItemId):
            case nameof(RemoteSession.OriginDevice):
            case nameof(RemoteSession.OriginDeviceId):
            case nameof(RemoteSession.OriginSession):
            case nameof(RemoteSession.ExecutionHostId):
            case nameof(RemoteSession.ExecutionHostName):
            case nameof(RemoteSession.ExecutionHostIsCloud):
                OnPropertyChanged(nameof(HostName));
                OnPropertyChanged(nameof(HostIsCloud));
                OnPropertyChanged(nameof(HostIcon));
                OnPropertyChanged(nameof(ProjectBranchLabel));
                OnPropertyChanged(nameof(OriginText));
                OnPropertyChanged(nameof(HasOrigin));
                OnPropertyChanged(nameof(ContextLine));
                break;
            case nameof(RemoteSession.WorkspaceTaskKey):
                OnPropertyChanged(nameof(WorkspaceTaskKey));
                OnPropertyChanged(nameof(HasWorkspaceTask));
                break;
            case nameof(RemoteSession.Activity):
                OnPropertyChanged(nameof(IsWaiting));
                OnPropertyChanged(nameof(IsWorking));
                OnPropertyChanged(nameof(IsError));
                OnPropertyChanged(nameof(HasStatus));
                OnPropertyChanged(nameof(StatusText));
                break;
            case null or "":
                OnPropertyChanged(string.Empty);
                break;
        }
    }
}

/// <summary>One computer in the list: how it is reached, how many sessions wait/fail/work, and 1-tap project quick chips.</summary>
public sealed partial class HostRowViewModel : ObservableObject, IDisposable
{
    private readonly Action<RemoteHost> _open;
    private readonly Action<RemoteHost, RemoteProject>? _openProject;
    private readonly List<RemoteProject> _projects = [];
    private readonly List<RemoteSession> _sessions = [];

    public HostRowViewModel(RemoteHost host, Action<RemoteHost> open, Action<RemoteHost, RemoteProject>? openProject = null)
    {
        Host = host;
        _open = open;
        _openProject = openProject;
        host.PropertyChanged += OnHostChanged;
        host.Projects.CollectionChanged += OnStructureChanged;
        Watch();
        RebuildProjectChips();
    }

    public ObservableCollection<WorkspaceQuickChipViewModel> ProjectChips { get; } = [];
    public bool HasProjectChips => Host.IsOnline && Host.IsPaired && ProjectChips.Count > 0;

    public RemoteHost Host { get; }
    public string Name => Host.Name;
    public bool IsCloud => Host.IsCloud;
    public bool IsCloudHibernated => Host.IsCloudHibernated;
    public bool IsCloudTransitioning => Host.IsCloudTransitioning;
    public bool IsOnline => Host.IsOnline;
    public bool IsPaired => Host.IsPaired;
    public bool IsLan => Host.Link == HostLink.Lan;
    /// <summary>Offline desktop hosts are drawn faded; hibernated/waking cloud hosts stay active and tappable.</summary>
    public bool IsDimmed => !Host.IsOnline && !Host.IsCloudHibernated && !Host.IsCloudTransitioning;
    public string LinkLabel => Host.IsCloud
        ? MobileLangResources.Get(MobileLangResourceKind.CloudBadge)
        : MobileLangResources.Get(Host.Link == HostLink.Lan ? MobileLangResourceKind.LinkLan : MobileLangResourceKind.LinkRelay);
    /// <summary>A paired, online host opens; an unpaired one connects/pairs; a hibernated cloud host wakes on tap.</summary>
    public bool CanOpen => Host.IsOnline || Host.IsCloudHibernated;
    public bool ShowChevron => Host.IsOnline && Host.IsPaired;
    public Geometry RowIcon => Host.IsCloud ? CloudGlyphGeometry : ArcIcons.Monitor;

    private static readonly Geometry CloudGlyphGeometry = Geometry.Parse("M17.5 19H9a7 7 0 1 1 6.71-9h1.79a4.5 4.5 0 1 1 0 9Z");

    public string Summary
    {
        get
        {
            if (Host.IsCloudTransitioning)
            {
                return !string.IsNullOrWhiteSpace(Host.CloudStage)
                    ? HostsViewModel.FormatCloudStage(Host.CloudStage)
                    : MobileLangResources.Get(Host.CloudState == "provisioning" ? MobileLangResourceKind.CloudStateProvisioning : MobileLangResourceKind.CloudStateStarting);
            }
            if (Host.IsCloudHibernated)
            {
                return MobileLangResources.Get(MobileLangResourceKind.CloudHibernatedHint);
            }
            if (!Host.IsOnline)
            {
                return Host.LastSeen is { } seen ? LastSeenText(seen, DateTimeOffset.Now) : MobileLangResources.Get(MobileLangResourceKind.LinkOffline);
            }
            var link = LinkLabel;
            return Host.IsPaired ? link + " · " + string.Format(MobileLangResources.Get(MobileLangResourceKind.ProjectCount), Host.Projects.Count)
                : Host.IsCloud ? link + " · " + MobileLangResources.Get(MobileLangResourceKind.CloudConnectAction)
                : Host.AcceptsPassword ? link + " · " + MobileLangResources.Get(MobileLangResourceKind.HostAccessByPassword)
                : link;
        }
    }

    private int Count(SessionActivity activity) => _sessions.Count(session => session.Activity == activity);

    public bool IsWaiting => Host.IsPaired && Count(SessionActivity.Waiting) > 0;
    public bool IsError => Host.IsPaired && !IsWaiting && Count(SessionActivity.Error) > 0;
    public bool IsWorking => (Host.IsPaired && !IsWaiting && !IsError && Count(SessionActivity.Working) > 0) || Host.IsCloudTransitioning;
    /// <summary>The pill says "Pair"/"Connect"/"Wake" for actionable unpaired or hibernated cloud hosts.</summary>
    public bool IsPairAction => (!Host.IsPaired && Host.IsOnline) || Host.IsCloudHibernated;
    /// <summary>Not paired, online, and it takes its access password: the pill has a lock.</summary>
    public bool IsPasswordAction => !Host.IsCloud && !Host.IsPaired && Host.IsOnline && Host.AcceptsPassword;
    public bool HasPill => IsWaiting || IsError || IsWorking || IsPairAction;
    public bool IsIdle => Host.IsOnline && Host.IsPaired && !HasPill;

    public string PillText =>
        Host.IsCloudTransitioning ? MobileLangResources.Get(Host.CloudState == "provisioning" ? MobileLangResourceKind.CloudStateProvisioning : MobileLangResourceKind.CloudStateStarting)
        : Host.IsCloudHibernated ? MobileLangResources.Get(MobileLangResourceKind.CloudWakeAction)
        : Host.IsCloud && !Host.IsPaired && Host.IsOnline ? MobileLangResources.Get(MobileLangResourceKind.CloudConnectAction)
        : IsPasswordAction ? MobileLangResources.Get(MobileLangResourceKind.AccessPasswordAction)
        : IsPairAction ? MobileLangResources.Get(MobileLangResourceKind.Pair)
        : IsWaiting ? string.Format(MobileLangResources.Get(MobileLangResourceKind.WaitingCount), Count(SessionActivity.Waiting))
        : IsError ? string.Format(MobileLangResources.Get(MobileLangResourceKind.ErrorCount), Count(SessionActivity.Error))
        : IsWorking ? string.Format(MobileLangResources.Get(MobileLangResourceKind.WorkingCount), Count(SessionActivity.Working))
        : "";

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open() => _open(Host);

    /// <summary>"Online just now", "Online 5 minutes ago", "Online 3 days ago"; the date when it is longer ago than a month.</summary>
    public static string LastSeenText(DateTimeOffset seen, DateTimeOffset now)
    {
        var ago = now - seen;
        if (ago < TimeSpan.FromMinutes(1)) return MobileLangResources.Get(MobileLangResourceKind.LastSeenJustNow);
        if (ago < TimeSpan.FromHours(1)) return MobileLangResources.Format(MobileLangResourceKind.LastSeenMinutes, (int)ago.TotalMinutes);
        if (ago < TimeSpan.FromDays(1)) return MobileLangResources.Format(MobileLangResourceKind.LastSeenHours, (int)ago.TotalHours);
        if (ago < TimeSpan.FromDays(31)) return MobileLangResources.Format(MobileLangResourceKind.LastSeenDays, (int)ago.TotalDays);
        return MobileLangResources.Format(MobileLangResourceKind.LastSeen, seen.LocalDateTime.ToString("yyyy-MM-dd"));
    }

    public void Dispose()
    {
        Host.PropertyChanged -= OnHostChanged;
        Host.Projects.CollectionChanged -= OnStructureChanged;
        Unwatch();
    }

    private void Watch()
    {
        foreach (var project in Host.Projects)
        {
            project.Sessions.CollectionChanged += OnStructureChanged;
            _projects.Add(project);
            foreach (var session in project.Sessions)
            {
                session.PropertyChanged += OnSessionChanged;
                _sessions.Add(session);
            }
        }
    }

    private void Unwatch()
    {
        foreach (var project in _projects) project.Sessions.CollectionChanged -= OnStructureChanged;
        foreach (var session in _sessions) session.PropertyChanged -= OnSessionChanged;
        _projects.Clear();
        _sessions.Clear();
    }

    private void RebuildProjectChips()
    {
        ProjectChips.Clear();
        if (Host.IsOnline && Host.IsPaired)
        {
            var shown = 0;
            foreach (var project in Host.Projects)
            {
                if (shown++ >= 8) break;
                var active = project.Sessions.Count(s => s.Activity != SessionActivity.Idle);
                var p = project;
                ProjectChips.Add(new WorkspaceQuickChipViewModel(
                    $"{Host.Id}\0{p.Id}",
                    p.Name,
                    p.Color,
                    active,
                    isGroup: false,
                    () =>
                    {
                        if (_openProject is not null) _openProject(Host, p);
                        else _open(Host);
                    }));
            }
        }
        OnPropertyChanged(nameof(HasProjectChips));
    }

    private void OnStructureChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Unwatch();
        Watch();
        RebuildProjectChips();
        OnPropertyChanged(string.Empty);
    }

    private void OnHostChanged(object? sender, PropertyChangedEventArgs e)
    {
        RebuildProjectChips();
        OnPropertyChanged(string.Empty);
        OpenCommand.NotifyCanExecuteChanged();
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Only session Activity affects the host row's Waiting/Error/Working pill counts; ignore high-frequency Preview/Title updates.
        if (!string.IsNullOrEmpty(e.PropertyName) && e.PropertyName != nameof(RemoteSession.Activity)) return;
        RebuildProjectChips();
        OnPropertyChanged(nameof(IsWaiting));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(HasPill));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(PillText));
    }
}

/// <summary>A phone of the account under "Other devices": its name, "This phone" for itself, and when it was online. Not opened.</summary>
public sealed class AccountDeviceRowViewModel(AccountDevice device)
{
    public AccountDevice Device { get; } = device;
    public string Name => Device.Name;
    public bool IsCurrent => Device.IsCurrent;
    public string Summary
    {
        get
        {
            var state = Device.IsCurrent ? MobileLangResources.Get(MobileLangResourceKind.ThisPhoneSummary)
                : Device.IsOnline ? MobileLangResources.Get(MobileLangResourceKind.HostsOnline)
                : Device.LastSeen is { } seen ? HostRowViewModel.LastSeenText(seen, DateTimeOffset.Now)
                : MobileLangResources.Get(MobileLangResourceKind.LinkOffline);
            return Device.Platform is { Length: > 0 } platform ? platform + " · " + state : state;
        }
    }
}
