using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Projects;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using TKCode.Arc;

namespace Octopus.Mobile.Hosts;

/// <summary>One tappable inline approval option button on an <see cref="InboxApprovalCardViewModel"/>.</summary>
public sealed partial class InboxApprovalOptionViewModel : ObservableObject
{
    private readonly Func<RemoteApprovalOption, Task> _choose;

    public InboxApprovalOptionViewModel(RemoteApprovalOption option, Func<RemoteApprovalOption, Task> choose)
    {
        Option = option;
        _choose = choose;
    }

    public RemoteApprovalOption Option { get; }
    public string Label => Option.Label;
    public string? Kind => Option.Kind;
    public bool IsAllow => Option.IsAllow;
    public bool IsReject => Option.IsReject;

    [RelayCommand]
    private Task ChooseAsync() => _choose(Option);
}

/// <summary>One cross-host unresolved ACP approval card rendered inline in the Activity inbox for 1-tap approval.</summary>
public sealed partial class InboxApprovalCardViewModel : ObservableObject
{
    private readonly Func<RemotePendingApproval, string, Task> _respond;
    private readonly Action<RemotePendingApproval> _openSession;

    public InboxApprovalCardViewModel(
        RemotePendingApproval approval,
        Func<RemotePendingApproval, string, Task> respond,
        Action<RemotePendingApproval> openSession,
        DateTimeOffset? firstObservedAt = null)
    {
        Approval = approval;
        _respond = respond;
        _openSession = openSession;
        HasExactCreatedAt = approval.CreatedAtMs is > 0;
        FirstObservedAt = HasExactCreatedAt
            ? DateTimeOffset.FromUnixTimeMilliseconds(approval.CreatedAtMs!.Value)
            : (firstObservedAt ?? DateTimeOffset.UtcNow);

        string? rawBranch = null;
        string? defaultBranch = null;
        var session = approval.Host.Projects
            .SelectMany(p => p.Sessions)
            .FirstOrDefault(s => string.Equals(s.Id, approval.ItemId, StringComparison.Ordinal));
        if (session is not null)
        {
            defaultBranch = session.Project.DefaultBranch;
            rawBranch = !string.IsNullOrWhiteSpace(session.WorkspaceBranch)
                ? session.WorkspaceBranch
                : defaultBranch;
            var shortBranch = ProjectWorkspace.FormatShortBranchName(rawBranch);
            BranchName = string.IsNullOrEmpty(shortBranch) ? null : shortBranch;
            OriginText = SessionRowViewModel.OriginOf(session);
        }

        IsCloudIsolatedBranch = approval.Host.IsCloud && !ApprovalRiskClassifier.IsOnDefaultBranch(rawBranch, defaultBranch);
        var heuristic = ApprovalRiskClassifier.Classify(
            approval.Title,
            approval.Detail,
            approval.Warning,
            approval.Host.IsCloud,
            rawBranch,
            defaultBranch,
            approval.Kind);
        Risk = ApprovalRiskClassifier.CombineWithProtocolRisk(heuristic, approval.Risk);

        var filteredOptions = Risk.ShouldHideAllowAlways
            ? approval.Options.Where(o => !string.Equals(o.Kind, "allow_always", StringComparison.OrdinalIgnoreCase)).ToList()
            : approval.Options.ToList();
        if (filteredOptions.Count == 0) filteredOptions = [.. approval.Options];
        Options = [.. filteredOptions.Select(o => new InboxApprovalOptionViewModel(o, ChooseOptionAsync))];

        IsHostOnline = approval.Host.IsOnline;
        WaitingDurationText = FormatWaitingDuration(FirstObservedAt, DateTimeOffset.UtcNow, HasExactCreatedAt);
    }

    public RemotePendingApproval Approval { get; }
    public string Key => $"{Approval.Host.Id}\0{Approval.ItemId}\0{Approval.EntryId}";
    public string Title => Approval.Title;
    public string ContextLine => $"{Approval.ProjectName} · {Approval.SessionTitle} · {Approval.Host.Name}";
    public string ExecutionHostName => Approval.Host.Name;
    public bool ExecutionIsCloud => Approval.Host.IsCloud;
    public Geometry ExecutionHostIcon => ExecutionIsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public string? BranchName { get; }
    public bool HasBranch => !string.IsNullOrWhiteSpace(BranchName);
    public string? OriginText { get; }
    public bool HasOrigin => !string.IsNullOrWhiteSpace(OriginText);
    public string ProjectSessionLine => $"{Approval.ProjectName} · {Approval.SessionTitle}";
    public string KindBadge => MobileLangResources.Get(
        string.Equals(Approval.Kind, "plan", StringComparison.OrdinalIgnoreCase)
            ? MobileLangResourceKind.InboxApprovalPlanBadge
            : MobileLangResourceKind.InboxApprovalPermBadge);
    public string? Detail => Approval.Detail;
    public bool HasDetail => !string.IsNullOrWhiteSpace(Approval.Detail);
    public string? Summary => Approval.Summary;
    public bool HasSummary => !string.IsNullOrWhiteSpace(Approval.Summary);
    public bool HasExactCreatedAt { get; }

    // Phase 1 Risk Heuristic (§4)
    public ApprovalRiskAssessment Risk { get; }
    public ApprovalRiskLevel RiskLevel => Risk.Level;
    public bool IsHighRisk => Risk.IsHigh;
    public bool IsMediumRisk => Risk.IsMedium;
    public bool IsLowRisk => Risk.IsLow;
    public bool IsCloudIsolatedBranch { get; }
    public string RiskBadgeText => Risk.BadgeText;
    public string RiskReasonText => Risk.ReasonText;
    public bool ShowHighRiskNoAlwaysHint => Risk.ShouldHideAllowAlways && Approval.Options.Any(o => string.Equals(o.Kind, "allow_always", StringComparison.OrdinalIgnoreCase));

    // Wait duration (§6 — first-observed timestamp until protocol adds created_at in Phase 2)
    public DateTimeOffset FirstObservedAt { get; }
    [ObservableProperty] public partial string WaitingDurationText { get; private set; } = "";

    // Collapsible 1-line detail (§4)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailMaxLines), nameof(DetailToggleText))]
    public partial bool IsDetailExpanded { get; set; }
    public int DetailMaxLines => IsDetailExpanded ? 0 : 1;
    public string DetailToggleText => MobileLangResources.Get(
        IsDetailExpanded ? MobileLangResourceKind.InboxDetailCollapse : MobileLangResourceKind.InboxDetailExpand);

    // Tappable risk reason disclosure (§4)
    [ObservableProperty] public partial bool IsRiskReasonOpen { get; set; }

    // Offline host & stale approval guardrails (§5)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHostOffline), nameof(CanAct))]
    public partial bool IsHostOnline { get; set; }
    public bool IsHostOffline => !IsHostOnline;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct))]
    public partial bool IsStale { get; set; }

    [ObservableProperty] public partial bool IsHighlighted { get; set; }
    public bool FromPushDeepLink { get; set; }
    public string? LastChosenOptionKind { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Warning), nameof(HasWarning), nameof(HasError))]
    public partial string? ErrorText { get; set; }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public string? Warning => !string.IsNullOrWhiteSpace(ErrorText) ? ErrorText : Approval.Warning;
    public bool HasWarning => !string.IsNullOrWhiteSpace(Warning);
    public IReadOnlyList<InboxApprovalOptionViewModel> Options { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAct))]
    public partial bool IsBusy { get; set; }

    public bool CanAct => IsHostOnline && !IsBusy && !IsStale;

    public void RefreshRuntimeState(DateTimeOffset now)
    {
        IsHostOnline = Approval.Host.IsOnline;
        WaitingDurationText = FormatWaitingDuration(FirstObservedAt, now, HasExactCreatedAt);
    }

    public static string FormatWaitingDuration(DateTimeOffset firstObservedAt, DateTimeOffset now, bool isExact = false)
    {
        var minutes = (int)Math.Floor((now - firstObservedAt).TotalMinutes);
        if (minutes < 1) return MobileLangResources.Get(MobileLangResourceKind.InboxWaitingJustNow);
        return MobileLangResources.Format(
            isExact ? MobileLangResourceKind.InboxWaitingExactMinutes : MobileLangResourceKind.InboxWaitingAtLeastMinutes,
            minutes);
    }

    [RelayCommand]
    private void ToggleDetailExpanded() => IsDetailExpanded = !IsDetailExpanded;

    [RelayCommand]
    private void ToggleRiskReason()
    {
        IsRiskReasonOpen = !IsRiskReasonOpen;
        if (IsRiskReasonOpen)
        {
            MobileActivityTelemetry.RecordRiskBadgeOpened(Risk.RuleId);
        }
    }

    private async Task ChooseOptionAsync(RemoteApprovalOption option)
    {
        if (!CanAct) return;
        IsBusy = true;
        ErrorText = null;
        LastChosenOptionKind = option.Kind;
        try
        {
            await _respond(Approval, option.Id);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenSession() => _openSession(Approval);
}

/// <summary>C-class Bot NeedsYou decision card unified into the Activity tab (single actionable surface, spec §2 &amp; §9).</summary>
public sealed partial class InboxBotDecisionCardViewModel : ObservableObject
{
    private readonly Action<RemoteBot> _openBot;

    public InboxBotDecisionCardViewModel(
        RemoteBot bot,
        RemoteBotWorkItem item,
        Func<RemoteBot, RemoteBotWorkItem, string?, Task> resolve,
        Action<RemoteBot> openBot)
    {
        Bot = bot;
        Item = item;
        _openBot = openBot;
        Key = $"{bot.Host.Id}\0{bot.Id}\0{item.Id}";
        BotName = bot.Name;
        HostName = bot.Host.Name;
        Title = !string.IsNullOrWhiteSpace(item.Question) ? item.Question! : item.Title;
        Subtitle = $"{bot.Name} · {bot.Host.Name}";
        IsHostOnline = bot.Host.IsOnline;
        Options = [.. item.Options.Select(opt => new BotWorkItemOptionViewModel(opt, chosen => resolve(bot, item, chosen)))];
    }

    public RemoteBot Bot { get; }
    public RemoteBotWorkItem Item { get; }
    public string Key { get; }
    public string BotName { get; }
    public string HostName { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public bool IsHostOnline { get; }
    public bool IsHostOffline => !IsHostOnline;
    public IReadOnlyList<BotWorkItemOptionViewModel> Options { get; }

    [RelayCommand]
    private void OpenBot() => _openBot(Bot);
}

/// <summary>D-class disconnect alert card synthesized when an offline host still has running sessions (spec §6).</summary>
public sealed partial class DisconnectedHostAlertViewModel : ObservableObject
{
    private readonly Func<Task> _reconnect;

    public DisconnectedHostAlertViewModel(RemoteHost host, int workingSessionCount, Func<Task> reconnect)
    {
        Host = host;
        WorkingSessionCount = workingSessionCount;
        _reconnect = reconnect;
        Title = MobileLangResources.Format(MobileLangResourceKind.InboxDisconnectAlertTitle, host.Name, workingSessionCount);
    }

    public RemoteHost Host { get; }
    public int WorkingSessionCount { get; }
    public string Title { get; }

    [RelayCommand]
    private Task ReconnectAsync() => _reconnect();
}

/// <summary>One quick-jump project or Desktop project group chip shown inside the root Workspace hero card.</summary>
public sealed partial class WorkspaceQuickChipViewModel : ObservableObject
{
    private readonly Action _open;
    private string? _colorHex;

    public WorkspaceQuickChipViewModel(string key, string label, string? colorHex, int activeCount, bool isGroup, Action open)
    {
        Key = key;
        IsGroup = isGroup;
        _open = open;
        Label = label;
        _colorHex = colorHex;
        HasColorDot = !string.IsNullOrWhiteSpace(colorHex);
        DotBrush = HasColorDot ? new SolidColorBrush(ProjectGroup2x2View.ParseGroupColor(colorHex)) : Brushes.Transparent;
        ActiveCount = activeCount;
    }

    public string Key { get; }
    [ObservableProperty] public partial string Label { get; private set; }
    [ObservableProperty] public partial bool HasColorDot { get; private set; }
    [ObservableProperty] public partial IBrush DotBrush { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveCount))]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int ActiveCount { get; private set; }
    public bool HasActiveCount => ActiveCount > 0;
    public string CountText => ActiveCount > 0 ? ActiveCount.ToString() : "";
    public bool IsGroup { get; }

    public void Update(string label, string? colorHex, int activeCount)
    {
        Label = label;
        if (!string.Equals(_colorHex, colorHex, StringComparison.Ordinal))
        {
            _colorHex = colorHex;
            HasColorDot = !string.IsNullOrWhiteSpace(colorHex);
            DotBrush = HasColorDot ? new SolidColorBrush(ProjectGroup2x2View.ParseGroupColor(colorHex)) : Brushes.Transparent;
        }
        ActiveCount = activeCount;
    }

    [RelayCommand]
    private void Open() => _open();
}

/// <summary>One online paired computer selectable inside the root Device Switcher sheet.</summary>
public sealed partial class DeviceSwitcherRowViewModel : ObservableObject
{
    private readonly Action<RemoteHost> _select;
    private string _lastName;
    private string _lastSubtitle;

    public DeviceSwitcherRowViewModel(RemoteHost host, bool isSelected, Action<RemoteHost> select)
    {
        Host = host;
        IsSelected = isSelected;
        _select = select;
        _lastName = Name;
        _lastSubtitle = Subtitle;
    }

    public RemoteHost Host { get; }
    public string Name => Host.Name;
    public bool IsCloud => Host.IsCloud;
    public bool IsHibernated => Host.IsCloudHibernated;
    public bool IsTransitioning => Host.IsCloudTransitioning;
    public Geometry RowIcon => Host.IsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public bool ShowWakePill => Host.IsCloudHibernated;
    public string WakePillText => MobileLangResources.Get(MobileLangResourceKind.CloudWakeAction);
    public string Subtitle
    {
        get
        {
            if (Host.IsCloudTransitioning)
            {
                return !string.IsNullOrWhiteSpace(Host.CloudStage)
                    ? HostsViewModel.FormatCloudStage(Host.CloudStage)
                    : MobileLangResources.Get(Host.CloudState == "provisioning"
                        ? MobileLangResourceKind.CloudStateProvisioning
                        : MobileLangResourceKind.CloudStateStarting);
            }
            if (Host.IsCloudHibernated)
            {
                return MobileLangResources.Get(MobileLangResourceKind.CloudHibernatedHint);
            }
            var prefix = Host.IsCloud
                ? MobileLangResources.Get(MobileLangResourceKind.CloudBadge)
                : LinkName(Host.Link);
            return $"{prefix} · {MobileLangResources.Format(MobileLangResourceKind.ProjectCount, Host.Projects.Count)}";
        }
    }
    [ObservableProperty] public partial bool IsSelected { get; private set; }

    public void Update(bool isSelected)
    {
        IsSelected = isSelected;
        var name = Name;
        if (!string.Equals(_lastName, name, StringComparison.Ordinal))
        {
            _lastName = name;
            OnPropertyChanged(nameof(Name));
        }
        var subtitle = Subtitle;
        if (!string.Equals(_lastSubtitle, subtitle, StringComparison.Ordinal))
        {
            _lastSubtitle = subtitle;
            OnPropertyChanged(nameof(Subtitle));
        }
        OnPropertyChanged(nameof(IsCloud));
        OnPropertyChanged(nameof(IsHibernated));
        OnPropertyChanged(nameof(IsTransitioning));
        OnPropertyChanged(nameof(RowIcon));
        OnPropertyChanged(nameof(ShowWakePill));
    }

    [RelayCommand]
    private void Select() => _select(Host);

    private static string LinkName(HostLink link) => MobileLangResources.Get(link switch
    {
        HostLink.Lan => MobileLangResourceKind.LinkLan,
        HostLink.Relay => MobileLangResourceKind.LinkRelay,
        _ => MobileLangResourceKind.LinkOffline,
    });
}

/// <summary>One cross-host search result inside the Global Quick Search sheet.</summary>
public sealed partial class QuickSearchHitViewModel : ObservableObject
{
    private readonly Action _open;

    public QuickSearchHitViewModel(string category, string title, string subtitle, string badge, string? colorHex, Action open)
    {
        Category = category;
        Title = title;
        Subtitle = subtitle;
        Badge = badge;
        HasColorDot = !string.IsNullOrWhiteSpace(colorHex);
        DotBrush = HasColorDot ? new SolidColorBrush(ProjectGroup2x2View.ParseGroupColor(colorHex)) : Brushes.Transparent;
        _open = open;
    }

    public string Category { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string Badge { get; }
    public bool HasColorDot { get; }
    public IBrush DotBrush { get; }

    [RelayCommand]
    private void Open() => _open();
}

/// <summary>Instant cross-host Global Quick Search over paired hosts, Desktop project groups, projects, sessions, and bots.</summary>
public sealed partial class QuickSearchViewModel : ObservableObject
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;

    public QuickSearchViewModel(IRemoteWorkspace workspace, INavigator navigator)
    {
        _workspace = workspace;
        _navigator = navigator;
    }

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string Query { get; set; } = "";
    public ObservableCollection<QuickSearchHitViewModel> Results { get; } = [];
    public bool HasResults => Results.Count > 0;
    public bool IsEmpty => Results.Count == 0;

    partial void OnQueryChanged(string value) => Rebuild();

    public void Open()
    {
        Query = "";
        Rebuild();
        IsOpen = true;
    }

    [RelayCommand]
    private void Clear() => Query = "";

    public void Rebuild()
    {
        var q = Query.Trim();
        List<QuickSearchHitViewModel> hits = [with(capacity: 24)];
        const int maxTotal = 28;

        bool Matches(params string?[] fields)
        {
            if (q.Length == 0) return true;
            foreach (var f in fields)
            {
                if (!string.IsNullOrWhiteSpace(f) && f.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // 1. Sessions (prioritize waiting/working first when query is empty or matches)
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var project in host.Projects)
            {
                foreach (var session in project.Sessions)
                {
                    if (hits.Count >= maxTotal) break;
                    if (q.Length == 0 && session.Activity == SessionActivity.Idle) continue;
                    if (!Matches(session.Title, session.Preview, session.Detail, session.WorkspaceBranch, session.ExecutionHostName, session.OriginDevice, project.Name, host.Name)) continue;
                    var s = session;
                    var execHost = s.IsExecutedRemotely ? s.ExecutionHostName! : host.Name;
                    var branch = ProjectWorkspace.FormatShortBranchName(s.WorkspaceBranch);
                    var sub = string.IsNullOrEmpty(branch) ? $"{project.Name} · {execHost}" : $"{project.Name} / {branch} · {execHost}";
                    if (SessionRowViewModel.OriginOf(s) is { } origin) sub += $" · {origin}";
                    hits.Add(new QuickSearchHitViewModel(
                        MobileLangResources.Get(MobileLangResourceKind.GlobalSearchSessionsHeader),
                        s.Title,
                        sub,
                        MobileLangResources.Get(MobileLangResourceKind.GlobalSearchSessionsHeader),
                        project.Color,
                        () => { IsOpen = false; _navigator.ShowSession(s); }));
                }
            }
        }

        // 2. Projects
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var project in host.Projects)
            {
                if (hits.Count >= maxTotal) break;
                if (!Matches(project.Name, project.Path, project.DefaultBranch, host.Name)) continue;
                var p = project;
                hits.Add(new QuickSearchHitViewModel(
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchProjectsHeader),
                    p.Name,
                    $"{host.Name} · {p.Path}",
                    MobileLangResources.Get(MobileLangResourceKind.ProjectHubAction),
                    p.Color,
                    () => { IsOpen = false; _navigator.ShowProjectHub(p); }));
            }
        }

        // 3. Desktop Project Groups
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var group in host.ProjectGroups)
            {
                if (hits.Count >= maxTotal) break;
                if (!Matches(group.Name, host.Name)) continue;
                var h = host;
                var groupId = group.Id;
                hits.Add(new QuickSearchHitViewModel(
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchGroupsHeader),
                    group.Name,
                    host.Name,
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchGroupsHeader),
                    group.Color,
                    () =>
                    {
                        IsOpen = false;
                        if (_navigator is MobileShell shell) shell.ShowHost(h, groupId);
                        else _navigator.ShowHost(h);
                    }));
            }
        }

        // 4. Bots
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var bot in host.Bots)
            {
                if (hits.Count >= maxTotal) break;
                if (!Matches(bot.Name, bot.Slug, bot.SoulSummary, host.Name)) continue;
                var b = bot;
                hits.Add(new QuickSearchHitViewModel(
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchBotsHeader),
                    b.Name,
                    $"{host.Name} · @{b.Slug}",
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchBotsHeader),
                    b.Color,
                    () => { IsOpen = false; _navigator.ShowBot(b); }));
            }
        }

        // 5. Hosts
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            if (hits.Count >= maxTotal) break;
            if (!Matches(host.Name, host.Platform)) continue;
            var h = host;
            hits.Add(new QuickSearchHitViewModel(
                MobileLangResources.Get(MobileLangResourceKind.GlobalSearchHostsHeader),
                h.Name,
                MobileLangResources.Format(MobileLangResourceKind.ProjectCount, h.Projects.Count),
                MobileLangResources.Get(MobileLangResourceKind.GlobalSearchHostsHeader),
                null,
                () => { IsOpen = false; _navigator.ShowHost(h); }));
        }

        Results.Clear();
        foreach (var hit in hits) Results.Add(hit);
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(IsEmpty));
    }
}
