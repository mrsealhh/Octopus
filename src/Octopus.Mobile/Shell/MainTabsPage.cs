using System.Text.Json;
using System.Text.Json.Serialization;
using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileTextArea = AwA.Arc.Mobile.TextArea;

namespace Octopus.Mobile.Shell;

/// <summary>Target kind selectable in Quick Dispatch.</summary>
public enum QuickDispatchTargetKind
{
    Bot,
    Project,
}

/// <summary>Selectable target (Project or Bot across paired hosts) in Quick Dispatch.</summary>
public sealed record QuickDispatchTarget(
    string Key,
    QuickDispatchTargetKind Kind,
    string Label,
    string HostId,
    string HostName,
    string TargetId,
    bool IsHostOnline,
    RemoteBot? Bot,
    RemoteProject? Project);

/// <summary>Persisted offline Quick Dispatch record stored in <c>quick-dispatch-outbox.json</c>.</summary>
public sealed class QuickDispatchOutboxRecord
{
    public string Id { get; set; } = string.Empty;
    public string TargetKey { get; set; } = string.Empty;
    public string TargetKind { get; set; } = "project";
    public string HostId { get; set; } = string.Empty;
    public string HostName { get; set; } = string.Empty;
    public string TargetId { get; set; } = string.Empty;
    public string TargetLabel { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public long CreatedAtMs { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
[JsonSerializable(typeof(List<QuickDispatchOutboxRecord>))]
internal sealed partial class QuickDispatchOutboxJsonContext : JsonSerializerContext;

/// <summary>
/// Four-tab primary mobile workspace screen (<c>Activity</c>, <c>Bots</c>, <c>Devices</c>, <c>Me</c>)
/// built on <see cref="Page"/>, <see cref="Tabbar"/>, <see cref="PullToRefresh"/>, <see cref="Sheet"/>,
/// and <see cref="ActionSheet"/>, including Quick Dispatch with target selector, quick prompt chips,
/// and a persisted offline Outbox (<c>quick-dispatch-outbox.json</c>).
/// </summary>
public sealed class MainTabsPage : Component
{
    public const string TabActivityId = "activity";
    public const string TabBotsId = "bots";
    public const string TabHostsId = "hosts";
    public const string TabAccountId = "account";
    public const string OutboxFileName = "quick-dispatch-outbox.json";

    private string _activeTabId = TabActivityId;
    private bool _searchOpen;
    private string _searchQuery = string.Empty;
    private bool _quickDispatchOpen;
    private string _quickDispatchPrompt = string.Empty;
    private string? _selectedTargetKey;
    private bool _dispatching;
    private string? _dispatchError;
    private string? _dispatchNotice;
    private bool _botsAddMenuOpen;
    private bool _isRefreshing;
    private IDisposable? _overlayBackSubscription;
    private readonly BotsTabView _botsTabView = new();
    private readonly List<QuickDispatchOutboxRecord> _outbox = [];

    public IRemoteWorkspace? Workspace { get; set; }
    public IAccountSession? Account { get; set; }
    public MobileUpdater? Updater { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }
    public string? OutboxDirectory { get; set; }

    public string ActiveTabId => _activeTabId;
    public bool IsSearchOpen => _searchOpen;
    public bool IsQuickDispatchOpen => _quickDispatchOpen;
    public string QuickDispatchDraft => _quickDispatchPrompt;
    public string? SelectedQuickDispatchTargetKey => _selectedTargetKey;
    public IReadOnlyList<QuickDispatchOutboxRecord> OutboxItems => _outbox;

    public void SelectTab(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId) || string.Equals(_activeTabId, tabId, StringComparison.Ordinal)) return;
        _activeTabId = tabId;
        if (IsMounted) Invalidate();
    }

    public void OpenQuickSearch()
    {
        _searchOpen = true;
        if (IsMounted) Invalidate();
    }

    public void OpenQuickDispatch(string? initialDraft = null)
    {
        if (!string.IsNullOrWhiteSpace(initialDraft))
        {
            _quickDispatchPrompt = initialDraft;
        }
        _dispatchError = null;
        _dispatchNotice = null;
        _quickDispatchOpen = true;
        if (IsMounted) Invalidate();
    }

    public void SelectQuickDispatchTarget(string targetKey)
    {
        _selectedTargetKey = targetKey;
        _dispatchError = null;
        if (IsMounted) Invalidate();
    }

    public void ApplyQuickPrompt(string promptText)
    {
        if (string.IsNullOrWhiteSpace(promptText)) return;
        _quickDispatchPrompt = promptText.Trim();
        _dispatchError = null;
        if (IsMounted) Invalidate();
    }

    public void ReloadOutbox()
    {
        _outbox.Clear();
        var path = ResolveOutboxPath();
        if (path is null || !File.Exists(path)) return;
        try
        {
            var json = File.ReadAllText(path);
            var records = JsonSerializer.Deserialize(json, QuickDispatchOutboxJsonContext.Default.ListQuickDispatchOutboxRecord);
            if (records is { Count: > 0 })
            {
                foreach (var rec in records)
                {
                    if (!string.IsNullOrWhiteSpace(rec.Prompt))
                    {
                        _outbox.Add(rec);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        if (IsMounted) Invalidate();
    }

    public IReadOnlyList<QuickDispatchTarget> BuildQuickDispatchTargets(IRemoteWorkspace workspace)
    {
        var targets = new List<QuickDispatchTarget>();
        var orderedHosts = workspace.Hosts
            .Where(static h => h.IsPaired)
            .OrderByDescending(static h => h.IsOnline)
            .ToList();

        foreach (var host in orderedHosts)
        {
            foreach (var bot in host.Bots)
            {
                targets.Add(new QuickDispatchTarget(
                    Key: $"bot:{host.Id}:{bot.Id}",
                    Kind: QuickDispatchTargetKind.Bot,
                    Label: bot.Name,
                    HostId: host.Id,
                    HostName: host.Name,
                    TargetId: bot.Id,
                    IsHostOnline: host.IsOnline,
                    Bot: bot,
                    Project: null));
            }
        }

        foreach (var host in orderedHosts)
        {
            foreach (var project in host.Projects)
            {
                targets.Add(new QuickDispatchTarget(
                    Key: $"proj:{host.Id}:{project.Id}",
                    Kind: QuickDispatchTargetKind.Project,
                    Label: project.Name,
                    HostId: host.Id,
                    HostName: host.Name,
                    TargetId: project.Id,
                    IsHostOnline: host.IsOnline,
                    Bot: null,
                    Project: project));
            }
        }

        return targets;
    }

    public async Task DispatchOrQueueAsync(CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        await DispatchQuickPromptAsync(workspace, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ResendOutboxItemAsync(string recordId, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var record = _outbox.FirstOrDefault(r => string.Equals(r.Id, recordId, StringComparison.Ordinal));
        if (record is null) return false;

        var host = workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, record.HostId, StringComparison.Ordinal));
        if (host is null || !host.IsOnline)
        {
            MobileUiDispatcher.Post(() =>
            {
                _dispatchError = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchOutboxHostOfflineHint);
                if (IsMounted) Invalidate();
            });
            return false;
        }

        try
        {
            RemoteSession? opened = null;
            if (string.Equals(record.TargetKind, "bot", StringComparison.OrdinalIgnoreCase))
            {
                var bot = host.Bots.FirstOrDefault(b => string.Equals(b.Id, record.TargetId, StringComparison.Ordinal));
                if (bot is null) return false;
                opened = await DispatchToBotAsync(workspace, bot, record.Prompt, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var project = host.Projects.FirstOrDefault(p => string.Equals(p.Id, record.TargetId, StringComparison.Ordinal));
                if (project is null) return false;
                opened = await DispatchToProjectAsync(workspace, project, record.Prompt, cancellationToken).ConfigureAwait(false);
            }

            _outbox.RemoveAll(r => string.Equals(r.Id, record.Id, StringComparison.Ordinal));
            SaveOutbox();
            MobileUiDispatcher.Post(() =>
            {
                _dispatchError = null;
                if (IsMounted) Invalidate();
                if (opened is not null)
                {
                    Navigator?.ShowSession(opened);
                }
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _dispatchError = ex.Message;
                if (IsMounted) Invalidate();
            });
            return false;
        }
    }

    public void DiscardOutboxItem(string recordId)
    {
        if (_outbox.RemoveAll(r => string.Equals(r.Id, recordId, StringComparison.Ordinal)) > 0)
        {
            SaveOutbox();
            if (IsMounted) Invalidate();
        }
    }

    protected override void OnMount()
    {
        ReloadOutbox();
        Workspace?.Changed += OnChanged;
        Account?.Changed += OnChanged;
        MobileHost.Notifications.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;

        _overlayBackSubscription = MobileBackNavigation.Register(MobileBackPriority.Overlay, HandleOverlayBack);
    }

    protected override void OnUnmount()
    {
        DetachBackNavigation();
        Workspace?.Changed -= OnChanged;
        Account?.Changed -= OnChanged;
        MobileHost.Notifications.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    internal void DetachBackNavigation()
    {
        _overlayBackSubscription?.Dispose();
        _overlayBackSubscription = null;
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    private bool HandleOverlayBack()
    {
        if (_searchOpen)
        {
            _searchOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        if (_quickDispatchOpen)
        {
            _quickDispatchOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        if (_botsAddMenuOpen)
        {
            _botsAddMenuOpen = false;
            if (IsMounted) Invalidate();
            return true;
        }
        return false;
    }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var account = Account ?? MobileHost.Account;
        var updater = Updater ?? MobileHost.Updater;

        var activityBadge = workspace.PendingApprovals.Count
            + workspace.Hosts.SelectMany(static h => h.Projects).SelectMany(static p => p.Sessions).Count(static s => s.Activity == SessionActivity.Waiting);
        var botsBadge = workspace.Hosts.SelectMany(static h => h.Bots).Count();
        var meBadge = updater.State == MobileUpdateState.Available ? 1 : 0;

        var (title, subtitle) = _activeTabId switch
        {
            TabBotsId => (MobileLangResources.Get(MobileLangResourceKind.TabBots), $"{botsBadge} bots"),
            TabHostsId => (MobileLangResources.Get(MobileLangResourceKind.TabHosts), $"{workspace.Hosts.Count(static h => h.IsOnline)} online"),
            TabAccountId => (MobileLangResources.Get(MobileLangResourceKind.TabMe), account.DisplayName),
            _ => (MobileLangResources.Get(MobileLangResourceKind.TabActivity), $"{workspace.PendingApprovals.Count} pending"),
        };

        var headerActions = new List<Node>();
        if (_activeTabId is TabActivityId or TabHostsId)
        {
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Search,
                Variant = IconButtonVariant.Tinted,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
                OnClick = _ => OpenQuickSearch(),
            });
        }
        if (_activeTabId == TabActivityId)
        {
            var notifBtn = new IconButton
            {
                Icon = ArcIcons.Bell,
                Variant = MobileHost.Notifications.UnreadCount > 0 ? IconButtonVariant.Filled : IconButtonVariant.Tinted,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications),
                OnClick = _ => Navigator?.ShowNotifications(),
            };
            var notifWrap = new Div { Children = [notifBtn] };
            notifWrap.Attributes["data-testid"] = "main-tabs-notifications-btn";
            headerActions.Add(notifWrap);

            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Mic,
                Variant = IconButtonVariant.Filled,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSheetTitle),
                OnClick = _ => OpenQuickDispatch(),
            });
        }
        else if (_activeTabId == TabBotsId)
        {
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Clock,
                Variant = IconButtonVariant.Tinted,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                OnClick = _ => Navigator?.ShowBotCalendar(),
            });
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Plus,
                Variant = IconButtonVariant.Filled,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.BotsAddMenuTitle),
                OnClick = ev =>
                {
                    _botsAddMenuOpen = true;
                    if (IsMounted) Invalidate();
                },
            });
        }
        else if (_activeTabId == TabHostsId)
        {
            headerActions.Add(new IconButton
            {
                Icon = ArcIcons.Plus,
                Variant = IconButtonVariant.Filled,
                AriaLabel = MobileLangResources.Get(MobileLangResourceKind.AddHost),
                OnClick = _ => Navigator?.ShowAddHost(),
            });
        }

        var header = new Div
        {
            Class = "mob-header",
            Children =
            [
                new Div
                {
                    Class = "mob-header-titles",
                    Children =
                    [
                        new Text(title) { Class = "mob-header-title" },
                        new Text(subtitle) { Class = "mob-header-subtitle" },
                    ],
                },
                new Div { Class = "mob-header-actions", Children = [.. headerActions] },
            ],
        };

        _botsTabView.Workspace = workspace;
        _botsTabView.Navigator = Navigator;

        Node tabBody = _activeTabId switch
        {
            TabBotsId => _botsTabView,
            TabHostsId => new DevicesTabView { Workspace = workspace, Navigator = Navigator },
            TabAccountId => new AccountTabView { Account = account, Workspace = workspace, Updater = updater, Navigator = Navigator },
            _ => new ActivityTabView { Workspace = workspace, Navigator = Navigator, OnOpenQuickDispatch = () => OpenQuickDispatch() },
        };

        var tabbar = new Tabbar
        {
            ActiveId = _activeTabId,
            ActiveIdChanged = id =>
            {
                _activeTabId = id;
                if (IsMounted) Invalidate();
            },
            Items =
            [
                new TabbarItem(TabActivityId, MobileLangResources.Get(MobileLangResourceKind.TabActivity), ArcIcons.Sparkles, activityBadge),
                new TabbarItem(TabBotsId, MobileLangResources.Get(MobileLangResourceKind.TabBots), ArcIcons.MessageSquare, botsBadge),
                new TabbarItem(TabHostsId, MobileLangResources.Get(MobileLangResourceKind.TabHosts), ArcIcons.Monitor),
                new TabbarItem(TabAccountId, MobileLangResources.Get(MobileLangResourceKind.TabMe), ArcIcons.User, meBadge),
            ],
        };

        var overlayNodes = new List<Node>();
        if (_searchOpen)
        {
            overlayNodes.Add(BuildSearchSheet(workspace));
        }
        if (_quickDispatchOpen)
        {
            overlayNodes.Add(BuildQuickDispatchSheet(workspace));
        }
        if (_botsAddMenuOpen)
        {
            overlayNodes.Add(new ActionSheet
            {
                Open = true,
                OpenChanged = open =>
                {
                    _botsAddMenuOpen = open;
                    if (IsMounted) Invalidate();
                },
                Title = MobileLangResources.Get(MobileLangResourceKind.BotsAddMenuTitle),
                CancelLabel = MobileLangResources.Get(MobileLangResourceKind.Cancel),
                Actions =
                [
                    new ActionSheetItem(MobileLangResources.Get(MobileLangResourceKind.BotsNewButton), ArcIcons.Plus, OnClick: () =>
                    {
                        _botsAddMenuOpen = false;
                        _botsTabView.OpenNewBotSheet();
                        if (IsMounted) Invalidate();
                    }),
                    new ActionSheetItem(MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle), ArcIcons.CalendarDays, OnClick: () =>
                    {
                        _botsAddMenuOpen = false;
                        Navigator?.ShowBotCalendar();
                    }),
                ],
            });
        }

        return new Page
        {
            Title = title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = header,
            Footer = tabbar,
            Overlay = overlayNodes.Count > 0 ? new Div { Children = [.. overlayNodes] } : null,
            Children =
            [
                new PullToRefresh
                {
                    IsRefreshing = _isRefreshing,
                    OnRefreshAsync = async () =>
                    {
                        _isRefreshing = true;
                        if (IsMounted) Invalidate();
                        try
                        {
                            await workspace.RefreshAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            MobileUiDispatcher.Post(() =>
                            {
                                _isRefreshing = false;
                                if (IsMounted) Invalidate();
                            });
                        }
                    },
                    Children = [tabBody],
                },
            ],
        };
    }

    private Node BuildSearchSheet(IRemoteWorkspace workspace)
    {
        var results = new List<Node>();
        var q = _searchQuery.Trim();

        foreach (var host in workspace.Hosts)
        {
            if (q.Length == 0 || host.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                var captured = host;
                results.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchHostsHeader),
                    Icon = ArcIcons.Monitor,
                    ShowChevron = true,
                    OnClick = ev =>
                    {
                        _searchOpen = false;
                        Navigator?.ShowHost(captured);
                    },
                });
            }
            foreach (var session in host.Projects.SelectMany(static p => p.Sessions))
            {
                if (q.Length == 0 || session.Title.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    var captured = session;
                    results.Add(new ListItem
                    {
                        Title = captured.Title,
                        Description = $"{host.Name} · {captured.Project.Name}",
                        Icon = ArcIcons.MessageSquare,
                        ShowChevron = true,
                        OnClick = ev =>
                        {
                            _searchOpen = false;
                            Navigator?.ShowSession(captured);
                        },
                    });
                }
            }
        }

        return new Sheet
        {
            Open = true,
            OpenChanged = open =>
            {
                _searchOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchTitle),
            ShowGrabber = true,
            Detents = [0.85],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Searchbar
                        {
                            Value = _searchQuery,
                            ValueChanged = v =>
                            {
                                _searchQuery = v;
                                if (IsMounted) Invalidate();
                            },
                            Placeholder = MobileLangResources.Get(MobileLangResourceKind.GlobalSearchPlaceholder),
                            Clearable = true,
                        },
                        results.Count > 0
                            ? new ListGroup { Inset = true, Children = [.. results] }
                            : new Text(MobileLangResources.Get(MobileLangResourceKind.GlobalSearchEmpty)) { Class = "mob-card-muted" },
                    ],
                },
            ],
        };
    }

    private Node BuildQuickDispatchSheet(IRemoteWorkspace workspace)
    {
        var targets = BuildQuickDispatchTargets(workspace);
        var selected = ResolveSelectedTarget(targets);
        var items = new List<Node>();

        // 1. Target selector (Projects + Bots across paired hosts)
        items.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.QuickDispatchTargetLabel)) { Class = "mob-section-title" });
        if (targets.Count == 0)
        {
            items.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.QuickDispatchNoTargets)) { Class = "mob-card-muted" });
        }
        else
        {
            var targetChips = new List<Node>();
            foreach (var target in targets)
            {
                var captured = target;
                var isSelected = selected is not null && string.Equals(captured.Key, selected.Key, StringComparison.Ordinal);
                var suffix = captured.IsHostOnline ? string.Empty : $" ({MobileLangResources.Get(MobileLangResourceKind.LinkOffline)})";
                var btn = new MobileButton
                {
                    Label = $"{captured.Label} · {captured.HostName}{suffix}",
                    Icon = captured.Kind == QuickDispatchTargetKind.Bot ? ArcIcons.MessageSquare : ArcIcons.Monitor,
                    Variant = isSelected ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                    OnClick = ev => SelectQuickDispatchTarget(captured.Key),
                };
                var btnWrap = new Div { Children = [btn] };
                btnWrap.Attributes["data-testid"] = $"quick-dispatch-target-{captured.Key}";
                targetChips.Add(btnWrap);
            }
            var targetWrap = new Div { Class = "mob-chip-wrap", Children = [.. targetChips] };
            targetWrap.Attributes["data-testid"] = "quick-dispatch-targets";
            items.Add(targetWrap);
        }

        // 2. Quick prompt chips
        string[] quickChips =
        [
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipCi),
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipSummary),
            MobileLangResources.Get(MobileLangResourceKind.QuickDispatchChipTests),
        ];
        var chipNodes = new List<Node>(quickChips.Length);
        for (var i = 0; i < quickChips.Length; i++)
        {
            var chipText = quickChips[i];
            var chip = new MobileButton
            {
                Label = chipText,
                Variant = MobileButtonVariant.Tinted,
                OnClick = ev => ApplyQuickPrompt(chipText),
            };
            var chipWrap = new Div { Children = [chip] };
            chipWrap.Attributes["data-testid"] = $"quick-dispatch-chip-{i}";
            chipNodes.Add(chipWrap);
        }
        items.Add(new Div { Class = "mob-chip-wrap", Children = [.. chipNodes] });

        // 3. Prompt editor
        items.Add(new MobileTextArea
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.NewSessionPrompt),
            Placeholder = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchPromptPlaceholder),
            Value = _quickDispatchPrompt,
            ValueChanged = v =>
            {
                _quickDispatchPrompt = v;
                _dispatchError = null;
                if (IsMounted) Invalidate();
            },
            Rows = 3,
        });

        if (!string.IsNullOrWhiteSpace(_dispatchError))
        {
            items.Add(new Text(_dispatchError) { Class = "mob-pill mob-pill-danger" });
        }

        if (!string.IsNullOrWhiteSpace(_dispatchNotice))
        {
            items.Add(new Text(_dispatchNotice) { Class = "mob-pill mob-pill-success" });
        }

        var isOfflineTarget = selected is { IsHostOnline: false };
        var sendLabel = _dispatching
            ? MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSendingAction)
            : isOfflineTarget
                ? MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSaveOfflineAction)
                : MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSendAction);

        items.Add(new MobileButton
        {
            Label = sendLabel,
            Variant = MobileButtonVariant.Filled,
            FullWidth = true,
            Disabled = _dispatching || selected is null || string.IsNullOrWhiteSpace(_quickDispatchPrompt),
            IsLoading = _dispatching,
            Class = "mob-btn-stretch",
            OnClick = ev => { _ = DispatchQuickPromptAsync(workspace); },
        });

        // 4. Persisted Offline Outbox section
        if (_outbox.Count > 0)
        {
            items.Add(new Text(MobileLangResources.Format(MobileLangResourceKind.QuickDispatchOutboxHeader, _outbox.Count)) { Class = "mob-section-title" });
            foreach (var rec in _outbox.ToArray())
            {
                var captured = rec;
                var hostOnline = workspace.Hosts.Any(h => string.Equals(h.Id, captured.HostId, StringComparison.Ordinal) && h.IsOnline);
                var card = new Div
                {
                    Class = "mob-card",
                    Children =
                    [
                        new Text($"{captured.TargetLabel} · {captured.HostName}") { Class = "mob-card-title" },
                        new Text(captured.Prompt) { Class = "mob-card-muted" },
                        ActivityTabView.BuildTwoColumnActionButtons(
                            leftId: $"outbox-resend-{captured.Id}",
                            leftLabel: MobileLangResources.Get(MobileLangResourceKind.QuickDispatchOutboxResendOne),
                            leftVariant: hostOnline ? MobileButtonVariant.Filled : MobileButtonVariant.Tinted,
                            leftDestructive: false,
                            leftClick: () => { _ = ResendOutboxItemAsync(captured.Id); },
                            rightId: $"outbox-discard-{captured.Id}",
                            rightLabel: MobileLangResources.Get(MobileLangResourceKind.QuickDispatchOutboxDiscard),
                            rightVariant: MobileButtonVariant.Tinted,
                            rightDestructive: true,
                            rightClick: () => DiscardOutboxItem(captured.Id)),
                    ],
                };
                card.Attributes["data-testid"] = $"quick-dispatch-outbox-{captured.Id}";
                items.Add(card);
            }
        }

        return new Sheet
        {
            Open = true,
            OpenChanged = open =>
            {
                _quickDispatchOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchSheetTitle),
            ShowGrabber = true,
            Detents = [0.85],
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children = [.. items],
                },
            ],
        };
    }

    private QuickDispatchTarget? ResolveSelectedTarget(IReadOnlyList<QuickDispatchTarget> targets)
    {
        if (targets.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(_selectedTargetKey))
        {
            var match = targets.FirstOrDefault(t => string.Equals(t.Key, _selectedTargetKey, StringComparison.Ordinal));
            if (match is not null) return match;
        }
        _selectedTargetKey = targets[0].Key;
        return targets[0];
    }

    private async Task DispatchQuickPromptAsync(IRemoteWorkspace workspace, CancellationToken cancellationToken = default)
    {
        if (_dispatching || string.IsNullOrWhiteSpace(_quickDispatchPrompt)) return;

        var targets = BuildQuickDispatchTargets(workspace);
        var target = ResolveSelectedTarget(targets);
        if (target is null) return;

        var prompt = _quickDispatchPrompt.Trim();

        // Queue into persistent offline outbox when target host is offline.
        if (!target.IsHostOnline)
        {
            QueueToOutbox(target, prompt);
            return;
        }

        _dispatching = true;
        _dispatchError = null;
        _dispatchNotice = null;
        if (IsMounted) Invalidate();

        try
        {
            RemoteSession created;
            if (target.Kind == QuickDispatchTargetKind.Bot && target.Bot is { } bot)
            {
                created = await DispatchToBotAsync(workspace, bot, prompt, cancellationToken).ConfigureAwait(false);
            }
            else if (target.Project is { } project)
            {
                created = await DispatchToProjectAsync(workspace, project, prompt, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                return;
            }

            MobileUiDispatcher.Post(() =>
            {
                _quickDispatchPrompt = string.Empty;
                _quickDispatchOpen = false;
                _dispatching = false;
                if (IsMounted) Invalidate();
                Navigator?.ShowSession(created);
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            QueueToOutbox(target, prompt, ex.Message);
        }
    }

    private void QueueToOutbox(QuickDispatchTarget target, string prompt, string? reason = null)
    {
        var record = new QuickDispatchOutboxRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            TargetKey = target.Key,
            TargetKind = target.Kind == QuickDispatchTargetKind.Bot ? "bot" : "project",
            HostId = target.HostId,
            HostName = target.HostName,
            TargetId = target.TargetId,
            TargetLabel = target.Label,
            Prompt = prompt,
            CreatedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        _outbox.Add(record);
        SaveOutbox();

        MobileUiDispatcher.Post(() =>
        {
            _dispatching = false;
            _quickDispatchPrompt = string.Empty;
            _dispatchError = reason;
            _dispatchNotice = MobileLangResources.Get(MobileLangResourceKind.QuickDispatchOutboxSavedToast);
            if (IsMounted) Invalidate();
        });
    }

    private static async Task<RemoteSession> DispatchToBotAsync(
        IRemoteWorkspace workspace,
        RemoteBot bot,
        string prompt,
        CancellationToken cancellationToken)
    {
        var existing = bot.Sessions.FirstOrDefault();
        var session = existing is not null
            ? await workspace.OpenBotChatAsync(bot, existing, cancellationToken).ConfigureAwait(false)
            : await workspace.CreateBotChatAsync(bot, title: null, bot.AgentId, cancellationToken).ConfigureAwait(false);
        await workspace.SendConversationMessageAsync(session, prompt, cancellationToken).ConfigureAwait(false);
        return session;
    }

    private static Task<RemoteSession> DispatchToProjectAsync(
        IRemoteWorkspace workspace,
        RemoteProject project,
        string prompt,
        CancellationToken cancellationToken)
    {
        var agentId = project.Host.Agents.FirstOrDefault()?.Id ?? "claude";
        return workspace.CreateSessionAsync(
            project,
            new NewSessionRequest(SessionKind.Agent, agentId, Prompt: prompt),
            cancellationToken);
    }

    private string? ResolveOutboxPath()
    {
        var dir = OutboxDirectory ?? MobilePreferences.Current.DataDirectory;
        return string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, OutboxFileName);
    }

    private void SaveOutbox()
    {
        var path = ResolveOutboxPath();
        if (path is null) return;
        string? temp = null;
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(_outbox, QuickDispatchOutboxJsonContext.Default.ListQuickDispatchOutboxRecord);
            temp = Path.Combine(dir, $"{OutboxFileName}.{Guid.NewGuid():N}.tmp");
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
            temp = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (temp is not null && File.Exists(temp))
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
