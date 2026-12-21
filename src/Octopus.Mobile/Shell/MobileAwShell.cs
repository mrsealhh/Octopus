using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Sessions;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Teams;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using MobileNavigationEventArgs = AwA.Arc.Mobile.NavigationEventArgs;
using MobileNavigationKind = AwA.Arc.Mobile.NavigationKind;
using MobileNavigationStack = AwA.Arc.Mobile.NavigationStack;

namespace Octopus.Mobile.Shell;

/// <summary>
/// Top-level mobile application shell coordinating <see cref="AwA.Arc.Mobile.NavigationStack"/>, <see cref="MobileBackNavigation"/>,
/// safe-area insets, deep-link routing, and switching between <see cref="WelcomePage"/> and <see cref="MainTabsPage"/>.
/// </summary>
public sealed class MobileAwShell : Component, INavigator
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly MobileUpdater _updater;
    private readonly MobileVoiceService _voice;
    private readonly MobilePlatformBridge _bridge;
    private MobileNavigationStack _stack = new();
    private readonly List<Node> _pushedPages = [];
    private MainTabsPage? _mainTabs;
    private bool _showingMainTabs;
    private IDisposable? _backSubscription;

    public MobileAwShell(
        IRemoteWorkspace workspace,
        IAccountSession account,
        MobileUpdater? updater = null,
        MobileVoiceService? voice = null,
        MobilePlatformBridge? bridge = null)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _account = account ?? throw new ArgumentNullException(nameof(account));
        _updater = updater ?? MobileUpdater.Unsupported;
        _voice = voice ?? MobileHost.Voice;
        _bridge = bridge ?? MobileHost.PlatformBridge ?? new MobilePlatformBridge();

        _stack.IsSwipeBackEnabled = true;
        _stack.Navigated += OnStackNavigated;
        ResetRoot();
    }

    public MobileNavigationStack Stack => _stack;

    public MobileSafeAreaState SafeArea => _bridge.SafeArea;

    public MainTabsPage? MainTabs => _mainTabs;

    public int StackDepth => _stack.Depth;

    public Node? TopPage => _stack.Top;

    protected override void OnMount()
    {
        if (Root is not null)
        {
            ArcTheme.Attach(Root);
        }
        _account.Changed += OnAccountChanged;
        MobileHost.DeepLinkReceived += HandleDeepLink;
        _backSubscription = MobileBackNavigation.Register(MobileBackPriority.Navigation, Back);

        if (MobileHost.TakePendingDeepLink() is { } pending)
        {
            HandleDeepLink(pending);
        }
    }

    protected override void OnUnmount()
    {
        DetachBackNavigation();
        _account.Changed -= OnAccountChanged;
        MobileHost.DeepLinkReceived -= HandleDeepLink;
    }

    internal void DetachBackNavigation()
    {
        _backSubscription?.Dispose();
        _backSubscription = null;
        _mainTabs?.DetachBackNavigation();
    }

    protected override Node Build() =>
        new Div
        {
            Class = "mob-shell",
            Children = [_stack],
        };

    private void OnAccountChanged()
    {
        MobileUiDispatcher.Post(() =>
        {
            var shouldShowMainTabs = _account.IsSignedIn || _account.IsLocalOnly;
            if (shouldShowMainTabs != _showingMainTabs)
            {
                ResetRoot();
            }

            if (IsMounted) Invalidate();
        });
    }

    private void ResetRoot()
    {
        CloseAllPushed();
        _stack.Navigated -= OnStackNavigated;
        _stack = new MobileNavigationStack { IsSwipeBackEnabled = true };
        _stack.Navigated += OnStackNavigated;

        _showingMainTabs = _account.IsSignedIn || _account.IsLocalOnly;
        if (_showingMainTabs)
        {
            _mainTabs = new MainTabsPage
            {
                Workspace = _workspace,
                Account = _account,
                Updater = _updater,
                Navigator = this,
                SafeArea = _bridge.SafeArea,
            };
            _stack.Root = _mainTabs;
        }
        else
        {
            _mainTabs = null;
            _stack.Root = new WelcomePage
            {
                Account = _account,
                Navigator = this,
                SafeArea = _bridge.SafeArea,
            };
        }
    }

    public void HandleDeepLink(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;

        var host = uri.Host.ToLowerInvariant();
        var query = ParseQuery(uri.Query);
        switch (host)
        {
            case "pair":
                ShowAddHost(uri.AbsoluteUri, autoConnect: false);
                break;
            case "scan":
                PushPage(new AddHostPage { AutoScan = true, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });
                break;
            case "relay":
                ShowCustomServer(uri.AbsoluteUri);
                break;
            case "activity":
                ShowTab(MainTabsPage.TabActivityId);
                break;
            case "bots":
                ShowTab(MainTabsPage.TabBotsId);
                break;
            case "devices":
                ShowTab(MainTabsPage.TabHostsId);
                break;
            case "dispatch":
                ShowTab(MainTabsPage.TabActivityId);
                _mainTabs?.OpenQuickDispatch(BuildDispatchDraft(query));
                break;
            case "session":
                HandleSessionDeepLink(uri, query);
                break;
            case "notifications":
                ShowNotifications();
                break;
            case "teams":
                ShowTeams();
                break;
            case "diagnostics":
                ShowDiagnostics();
                break;
        }
    }

    private void HandleSessionDeepLink(Uri uri, Dictionary<string, string> query)
    {
        var sessionId = FirstNonEmpty(
            query.GetValueOrDefault("id"),
            query.GetValueOrDefault("session"),
            query.GetValueOrDefault("sessionId"),
            uri.AbsolutePath.Trim('/'));
        var hostId = FirstNonEmpty(
            query.GetValueOrDefault("host"),
            query.GetValueOrDefault("hostId"));

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            foreach (var h in _workspace.Hosts)
            {
                if (!string.IsNullOrWhiteSpace(hostId) && !string.Equals(h.Id, hostId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var project in h.Projects)
                {
                    var match = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.OrdinalIgnoreCase));
                    if (match is not null)
                    {
                        ShowSession(match);
                        return;
                    }
                }
            }
        }

        ShowTab(MainTabsPage.TabActivityId);
    }

    private static string? BuildDispatchDraft(Dictionary<string, string> query)
    {
        var title = query.GetValueOrDefault("title")?.Trim();
        var text = query.GetValueOrDefault("text")?.Trim();
        if (!string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(text))
        {
            return $"{title}\n{text}";
        }
        return !string.IsNullOrEmpty(text) ? text : !string.IsNullOrEmpty(title) ? title : null;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }
        return null;
    }

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query)) return result;

        var trimmed = query.TrimStart('?');
        foreach (var segment in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = segment.IndexOf('=');
            if (eq < 0)
            {
                result[UnescapeQueryPart(segment)] = string.Empty;
            }
            else
            {
                result[UnescapeQueryPart(segment[..eq])] = UnescapeQueryPart(segment[(eq + 1)..]);
            }
        }
        return result;
    }

    private static string UnescapeQueryPart(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    public void PushPage(Node page)
    {
        ArgumentNullException.ThrowIfNull(page);
        _pushedPages.Add(page);
        _stack.Push(page);
        if (IsMounted) Invalidate();
    }

    public void ShowHost(RemoteHost host) =>
        PushPage(new HostPage { Host = host, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowProjectHub(RemoteProject project, int initialTab = 0) =>
        PushPage(new ProjectHubPage { Project = project, InitialTab = initialTab, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowSession(RemoteSession session)
    {
        if (session.IsGuiConversation)
        {
            ShowConversation(session);
        }
        else
        {
            ShowTerminal(session);
        }
    }

    public void ShowConversation(RemoteSession session) =>
        PushPage(new ConversationPage { Session = session, Workspace = _workspace, Voice = _voice, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowTerminal(RemoteSession session) =>
        PushPage(new TerminalPage { Session = session, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowSessionDetails(RemoteSession session) =>
        PushPage(new SessionDetailPage { Session = session, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowBot(RemoteBot bot, BotDetailTab initialTab = BotDetailTab.Sessions) =>
        PushPage(new BotDetailPage { Bot = bot, InitialTab = initialTab, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowBotGroup(RemoteBotGroup group) =>
        PushPage(new BotGroupPage { Group = group, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowBotCalendar(RemoteBot? scopeBot = null) =>
        PushPage(new BotCalendarPage { ScopeBot = scopeBot, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowFiles(RemoteProject project, string? folder = null) =>
        PushPage(new FilesPage { Project = project, Folder = folder, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowFile(RemoteProject project, string path, bool editMode = false) =>
        PushPage(new FileViewerPage { Project = project, FilePath = path, InitialEditMode = editMode, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowChanges(RemoteProject project) =>
        PushPage(new ChangesPage { Project = project, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowDiff(RemoteProject project, RemoteChange change) =>
        PushPage(new DiffPage { Project = project, Change = change, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowAddHost(string? initialTarget = null, bool autoConnect = false) =>
        PushPage(new AddHostPage { InitialTarget = initialTarget, AutoConnect = autoConnect, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowPairing(RemoteHost host) =>
        ShowPairing(host.Name, _workspace.BeginPairing(host));

    public void ShowPairing(string hostName, PairingAttempt attempt) =>
        PushPage(new PairingPage { HostName = hostName, Attempt = attempt, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowAccessPassword(RemoteHost host) =>
        PushPage(new AccessPasswordPage { Host = host, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowCustomServer(string? initialLink = null) =>
        PushPage(new CustomServerPage { InitialLink = initialLink, Account = _account, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowSignIn() => _ = _account.SignInAsync();

    public void ShowSettings() =>
        PushPage(new SettingsPage { Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowNotifications() =>
        PushPage(new NotificationsPage { Router = MobileHost.Notifications, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowTeams() =>
        PushPage(new TeamsPage { Workspace = _workspace, Account = _account, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowDiagnostics() =>
        PushPage(new DiagnosticsPage { Diagnostics = MobileHost.Diagnostics, Workspace = _workspace, Account = _account, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowVoiceSettings() =>
        PushPage(new VoiceSettingsPage { Voice = _voice, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowUpdates() =>
        PushPage(new UpdatesPage { Updater = _updater, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowWallet() =>
        PushPage(new WalletPage { Account = _account, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowUsage(RemoteHost? host = null) =>
        PushPage(new UsagePage { Host = host, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowTunnels(RemoteHost? host = null) =>
        PushPage(new TunnelsPage { Host = host, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowDesktopSettings(RemoteHost? host = null) =>
        PushPage(new DesktopSettingsPage { Host = host, Workspace = _workspace, Navigator = this, SafeArea = _bridge.SafeArea });

    public void ShowTab(string tabId)
    {
        ShowFirst();
        _mainTabs?.SelectTab(tabId);
    }

    public void ShowFirst()
    {
        if (!_stack.CanGoBack) return;
        CloseAllPushed();
        _stack.PopToRoot();
        if (IsMounted) Invalidate();
    }

    public bool Back()
    {
        if (!_stack.CanGoBack) return false;
        var popped = _stack.Pop();
        if (popped && _pushedPages.Count > 0)
        {
            var last = _pushedPages[^1];
            _pushedPages.RemoveAt(_pushedPages.Count - 1);
            if (last is IClosablePage closable)
            {
                closable.OnClosed();
            }
        }
        if (IsMounted) Invalidate();
        return popped;
    }

    private void OnStackNavigated(object? sender, MobileNavigationEventArgs e)
    {
        if (e.Kind == MobileNavigationKind.Pop && e.Page is IClosablePage closable)
        {
            _pushedPages.Remove(e.Page);
            closable.OnClosed();
        }
    }

    private void CloseAllPushed()
    {
        for (var i = _pushedPages.Count - 1; i >= 0; i--)
        {
            if (_pushedPages[i] is IClosablePage closable)
            {
                closable.OnClosed();
            }
        }
        _pushedPages.Clear();
    }
}
