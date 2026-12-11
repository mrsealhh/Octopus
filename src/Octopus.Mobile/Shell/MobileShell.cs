using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Sessions;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using StreamMark.Avalonia.Rendering;
using TKCode.Arc.Mobile;

namespace Octopus.Mobile.Shell;

/// <summary>
/// The whole app in one control: a stack of pages that starts at the host list while there are hosts to show (signed
/// in, or used without an account), and at the welcome page otherwise. It is the navigator of every view model.
/// </summary>
public sealed class MobileShell : ContentControl, INavigator
{
    private readonly IRemoteWorkspace _workspace;
    private readonly IAccountSession _account;
    private readonly Action<Uri> _openBrowser;
    private readonly MobileUpdater _updater;
    private readonly bool _useBotHomeRoot;
    private readonly bool _useMainTabsRoot;
    // The pages above the first one, bottom to top: the stack control only tells that a page left, not which.
    private readonly List<Control> _pages = [];
    private MobileNavigationStack? _stack;
    private bool _accountSubscribed;
    private (bool IsSignedIn, bool IsLocalOnly, string SignedInServer) _lastAccountState;
    private Uri? _pendingSignedInDeepLink;
    private string? _wakingMirroredKey;
    private CancellationTokenSource? _sessionDeepLinkCts;

    internal Task? PendingMirroredWakeTask { get; private set; }
    internal Task? PendingSessionDeepLinkTask { get; private set; }
    internal string? LastNoticeMessage { get; private set; }
    internal TimeSpan SessionDeepLinkSyncTimeout { get; set; } = TimeSpan.FromSeconds(5);

    protected override Type StyleKeyOverride => typeof(ContentControl);

    public MobileShell(IRemoteWorkspace workspace, IAccountSession account, Action<Uri>? openBrowser = null, MobileUpdater? updater = null, bool useBotHomeRoot = false, bool useMainTabsRoot = true)
    {
        _workspace = workspace;
        _account = account;
        _openBrowser = openBrowser ?? (_ => { });
        _updater = updater ?? MobileUpdater.Unsupported;
        _useBotHomeRoot = useBotHomeRoot;
        _useMainTabsRoot = useMainTabsRoot;
        // Each Page keeps clear of the status bar, the gesture bar and the keyboard itself (Page.SafeArea). Avalonia
        // would also pad the top level's content by the same safe area, and every page would sit twice as far from the
        // edges: on Android 15+ (edge to edge) about a status bar's height of empty space above every header.
        TopLevel.SetAutoSafeAreaPadding(this, false);
        ApplyDensityClass();
        SubscribeAccount();
        Show();
    }

    private TopLevel? _topLevel;

    private (bool IsSignedIn, bool IsLocalOnly, string SignedInServer) CurrentAccountState() =>
        (_account.IsSignedIn, _account.IsLocalOnly, _account.IsSignedIn ? _account.Server ?? "" : "");

    private void SubscribeAccount()
    {
        if (_accountSubscribed) return;
        _account.Changed += OnAccountChanged;
        _accountSubscribed = true;
    }

    private void UnsubscribeAccount()
    {
        if (!_accountSubscribed) return;
        _account.Changed -= OnAccountChanged;
        _accountSubscribed = false;
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        SubscribeAccount();
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged += OnScalingChanged;
            _topLevel.BackRequested += OnBackRequested;
        }
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        ApplyDensityClass();
        MobileHost.DeepLinkReceived += OnDeepLinkReceived;
        if (_lastAccountState != CurrentAccountState()) Show();
        if (MobileHost.TakePendingDeepLink() is { } pending) HandleDeepLink(pending);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        CancelPendingSessionDeepLink();
        UnsubscribeAccount();
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        MobileHost.DeepLinkReceived -= OnDeepLinkReceived;
        if (_topLevel is not null)
        {
            _topLevel.ScalingChanged -= OnScalingChanged;
            _topLevel.BackRequested -= OnBackRequested;
            _topLevel = null;
        }
    }

    private void OnPreferencesChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) ApplyDensityClass();
        else Dispatcher.UIThread.Post(ApplyDensityClass);
    }

    private void ApplyDensityClass() => Classes.Set("compact", MobilePreferences.Current.CompactDensity);

    private void OnDeepLinkReceived(Uri uri)
    {
        if (Dispatcher.UIThread.CheckAccess()) HandleDeepLink(uri);
        else Dispatcher.UIThread.Post(() => HandleDeepLink(uri));
    }

    internal void HandleDeepLink(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(uri.Host, "relay", StringComparison.OrdinalIgnoreCase))
        {
            if (Top is CustomServerPage) Back();
            ShowCustomServer(uri.AbsoluteUri);
            return;
        }

        var isPair = string.Equals(uri.Host, "pair", StringComparison.OrdinalIgnoreCase);
        var isBotImport = string.Equals(uri.Host, "bot", StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.AbsolutePath.Trim('/'), "import", StringComparison.OrdinalIgnoreCase);
        var isSession = string.Equals(uri.Host, "session", StringComparison.OrdinalIgnoreCase);
        if (!isPair && !isBotImport && !isSession) return;

        if (isSession)
        {
            if (!SessionDeepLink.TryParse(uri, out var sessionTarget) || sessionTarget is null) return;
            CancelDeliveredSessionNotifications(sessionTarget);
            if (!_account.IsSignedIn)
            {
                _pendingSignedInDeepLink = uri;
                return;
            }
            BeginSessionDeepLinkRouting(sessionTarget);
            return;
        }

        if (!_account.IsSignedIn)
        {
            _pendingSignedInDeepLink = uri;
            return;
        }

        if (isPair)
        {
            if (Top is AddHostPage) Back();
            ShowAddHost(uri.AbsoluteUri, autoConnect: true);
        }
        else if (isBotImport)
        {
            ShowFirst();
            if (_stack?.Root is BotHomePage botHome)
            {
                botHome.ViewModel.OpenBotImportLink(uri.AbsoluteUri);
            }
            else if (_stack?.Root is MainTabsPage mainTabs)
            {
                mainTabs.ViewModel.SelectedTab = HostsViewModel.TabBots;
                mainTabs.ViewModel.Bots.OpenImportBotCommand.Execute(null);
                mainTabs.ViewModel.Bots.ImportLink = uri.AbsoluteUri;
            }
            else if (_stack?.Root is HostsPage { DataContext: HostsViewModel hosts })
            {
                hosts.SelectedTab = HostsViewModel.TabBots;
                hosts.Bots.OpenImportBotCommand.Execute(null);
                hosts.Bots.ImportLink = uri.AbsoluteUri;
            }
        }
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Handled) return;
        if (HandleBackRequest()) e.Handled = true;
    }

    /// <summary>
    /// Handles a system back gesture or hardware back press (Android full-screen edge swipe, back button, desktop Alt+Left).
    /// Dismisses the topmost open modal/sheet/popover on the active page first; otherwise pops the navigation stack.
    /// Returns false only at the root page with no open overlays so the OS can background/exit the app.
    /// </summary>
    public bool HandleBackRequest()
    {
        if (TryDismissTopOverlay()) return true;
        if (_stack is { CanGoBack: true })
        {
            Back();
            return true;
        }
        return false;
    }

    /// <summary>True when a fullscreen viewer, voice recording overlay, modal, sheet, dialog, popup, or popover is currently open.</summary>
    internal bool HasOpenOverlay()
    {
        if (Top is not { } top) return false;
        if (OverlayLayer.GetOverlayLayer(top) is { } overlayLayer
            && overlayLayer.Children.Any(c => c.IsVisible && c is ImageViewer))
        {
            return true;
        }
        if (top is ConversationPage { DataContext: ConversationViewModel { Voice.IsRecording: true } })
        {
            return true;
        }
        if (top is BotHomePage botHome)
        {
            if (botHome.ViewModel.IsLeftDrawerOpen
                || botHome.ViewModel.IsBotSettingsOpen
                || botHome.ViewModel.IsSpaceOverflowOpen
                || botHome.ViewModel.IsSystemFilesOpen)
            {
                return true;
            }
            if (botHome.EmbeddedConversation?.ViewModel.Voice.IsRecording == true) return true;
        }
        foreach (var visual in top.GetVisualDescendants())
        {
            switch (visual)
            {
                case Popup { IsOpen: true }:
                case ModalPage { IsOpen: true }:
                case TKCode.Arc.Mobile.Dialog { IsOpen: true }:
                case Sheet { IsOpen: true }:
                case SessionWorkspaceOverlay { IsPopoverOpen: true }:
                    return true;
            }
        }
        return false;
    }

    private bool TryDismissTopOverlay()
    {
        if (Top is not { } top) return false;

        // 1. Full-screen Markdown image viewer hosted in Avalonia's TopLevel OverlayLayer.
        if (OverlayLayer.GetOverlayLayer(top) is { } overlayLayer)
        {
            for (var i = overlayLayer.Children.Count - 1; i >= 0; i--)
            {
                if (overlayLayer.Children[i] is ImageViewer { IsVisible: true } viewer)
                {
                    viewer.Close();
                    return true;
                }
            }
        }

        // 2. Active hold-to-talk voice recording overlay on ConversationPage (or embedded Bot Home conversation).
        if (top is ConversationPage { DataContext: ConversationViewModel { Voice.IsRecording: true } conv })
        {
            conv.Voice.Abort();
            return true;
        }
        if (top is BotHomePage botHome)
        {
            if (botHome.EmbeddedConversation?.ViewModel is { Voice.IsRecording: true } embeddedConv)
            {
                embeddedConv.Voice.Abort();
                return true;
            }
            if (botHome.ViewModel.IsSpaceOverflowOpen)
            {
                botHome.ViewModel.IsSpaceOverflowOpen = false;
                return true;
            }
            if (botHome.ViewModel.IsLeftDrawerOpen)
            {
                botHome.ViewModel.IsLeftDrawerOpen = false;
                return true;
            }
            if (botHome.ViewModel.IsSystemFilesOpen)
            {
                botHome.ViewModel.NavigateSystemFilesBackCommand.Execute(null);
                return true;
            }
        }

        // 3. Walk in reverse visual order so nested overlays (e.g. an ActionSheet opened on top of a Sheet) close topmost-first.
        foreach (var visual in top.GetVisualDescendants().Reverse())
        {
            switch (visual)
            {
                case Popup { IsOpen: true } popup:
                    if (popup.IsLightDismissEnabled) popup.IsOpen = false;
                    return true;
                case ModalPage { IsOpen: true } modal:
                    if (modal.IsDismissible) modal.IsOpen = false;
                    return true;
                case TKCode.Arc.Mobile.Dialog { IsOpen: true } dialog:
                    if (dialog.IsDismissible) dialog.IsOpen = false;
                    return true;
                case Sheet { IsOpen: true } sheet:
                    if (sheet.IsDismissible) sheet.IsOpen = false;
                    return true;
                case SessionWorkspaceOverlay { IsPopoverOpen: true } popover:
                    if (popover.DataContext is SessionWorkspaceViewModel vm && vm.ClosePopoverCommand.CanExecute(null))
                    {
                        vm.ClosePopoverCommand.Execute(null);
                    }
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Android reports the safe area in device pixels divided by the top level's scaling, and the first page reads it
    /// while that scaling is still 1: the status and gesture bars' pixels (128 and 63 on a 2.625 phone) become as many
    /// points, a wide empty band above the header and under the tab bar. A change of scaling raises no safe-area
    /// change, so the pages showing then read it again here (a page covered by another reads it when it is back).
    /// </summary>
    private void OnScalingChanged(object? sender, EventArgs e)
    {
        if (_topLevel?.InsetsManager is not { } insets) return;
        foreach (var page in this.GetVisualDescendants().OfType<TKCode.Arc.Mobile.Page>())
        {
            if (page.UsePlatformSafeArea) page.SafeArea = insets.SafeAreaPadding;
        }
    }

    /// <summary>The stack of pages.</summary>
    public MobileNavigationStack? Stack => _stack;

    /// <summary>The page on top of the stack.</summary>
    public Control? Top => _stack?.Top;

    /// <summary>True while the first page is the host list rather than the login page (mobile requires sign-in).</summary>
    private bool ShowsHosts => _account.IsSignedIn;

    public void ShowHost(RemoteHost host) => ShowHost(host, initialProjectGroupKey: null, initialExpandedProjectId: null);

    public void ShowHost(RemoteHost host, string? initialProjectGroupKey, string? initialExpandedProjectId = null)
    {
        if (Top is HostPage { DataContext: HostViewModel existing } && ReferenceEquals(existing.Host, host))
        {
            if (initialProjectGroupKey is not null) existing.SelectProjectGroup(initialProjectGroupKey);
            if (!string.IsNullOrWhiteSpace(initialExpandedProjectId)) existing.FocusProject(initialExpandedProjectId);
            return;
        }
        Push(new HostPage(new HostViewModel(host, _workspace, this, initialProjectGroupKey, initialExpandedProjectId)));
    }

    public void ReplaceHost(RemoteHost host)
    {
        if (Top is HostPage { DataContext: HostViewModel existing } && ReferenceEquals(existing.Host, host)) return;
        if (_stack is null || _stack.Depth <= 1)
        {
            ShowHost(host);
            return;
        }
        var next = new HostPage(new HostViewModel(host, _workspace, this));
        Control? replaced;
        try
        {
            replaced = _stack.ReplaceTop(next);
            if (replaced is not null) _pages.Remove(replaced);
            _pages.Add(next);
            MobileDiagnostics.NotePage(next.GetType().Name);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_stack.Top, next))
            {
                _pages.Remove(next);
                try { next.OnClosed(); } catch { }
            }
            MobileDiagnostics.RecordCrash("MobileShell.ReplaceHost", ex, isTerminating: false, isRecovered: true);
            return;
        }
        if (replaced is not null)
        {
            try { (replaced as IClosablePage)?.OnClosed(); }
            catch (Exception ex)
            {
                MobileDiagnostics.RecordCrash($"MobileShell.ReplaceHost.Close({replaced.GetType().Name})", ex, isTerminating: false, isRecovered: true);
            }
        }
    }

    public void ShowDevices()
    {
        if (_stack?.Root is MainTabsPage mainTabs)
        {
            ShowFirst();
            mainTabs.ViewModel.SelectedTab = HostsViewModel.TabHosts;
            return;
        }
        if (Top is HostsPage) return;
        Push(new HostsPage(new HostsViewModel(_workspace, _account, this, _openBrowser, _updater, HostsViewModel.TabHosts, canGoBack: true)));
    }

    public void ShowAccount()
    {
        if (_stack?.Root is MainTabsPage mainTabs)
        {
            ShowFirst();
            mainTabs.ViewModel.SelectedTab = HostsViewModel.TabAccount;
            return;
        }
        if (Top is AccountPage) return;
        Push(new AccountPage(new AccountPageViewModel(_workspace, _account, this, _openBrowser, _updater)));
    }

    public void ShowDashboard(int initialTab = HostsViewModel.TabHosts)
    {
        if (_stack?.Root is MainTabsPage mainTabs)
        {
            ShowFirst();
            mainTabs.ViewModel.SelectedTab = initialTab;
            return;
        }
        if (initialTab == HostsViewModel.TabAccount)
        {
            ShowAccount();
            return;
        }
        ShowDevices();
    }

    public void ShowBot(RemoteBot bot, BotDetailTab initialTab = BotDetailTab.Sessions)
    {
        if (_stack?.Root is MainTabsPage && initialTab == BotDetailTab.Home)
        {
            if (Top is BotHomePage existingHome && ReferenceEquals(existingHome.ViewModel.ActiveBot, bot))
            {
                return;
            }
            Push(new BotHomePage(
                new BotHomeViewModel(_workspace, _account, this, _openBrowser, initialBot: bot, isSecondaryWorkspace: true),
                _workspace,
                this,
                _openBrowser));
            return;
        }
        if (Top is BotDetailPage { DataContext: BotDetailViewModel existing }
            && ReferenceEquals(existing.Bot, bot)
            && existing.SelectedTab == (int)initialTab)
        {
            return;
        }
        Push(new BotDetailPage(new BotDetailViewModel(bot, _workspace, this, initialTab)));
    }

    public void ShowBotGroup(RemoteBotGroup group, string? threadId = null)
    {
        if (Top is BotGroupDetailPage { DataContext: BotGroupDetailViewModel existing }
            && ReferenceEquals(existing.Group, group)
            && string.Equals(existing.CurrentThreadId ?? "", threadId ?? "", StringComparison.Ordinal))
        {
            return;
        }
        Push(new BotGroupDetailPage(new BotGroupDetailViewModel(group, _workspace, this, threadId)));
    }

    public void ShowBotCalendar(RemoteBot? scopeBot = null)
    {
        if (Top is BotCalendarPage) return;
        Push(new BotCalendarPage(new BotCalendarViewModel(_workspace, this, scopeBot)));
    }

    public void ShowSession(RemoteSession session)
    {
        if (TryWakeMirroredCloudSession(session, replace: false, forceConversation: false)) return;
        var originalHostId = session.Project.Host.Id;
        var resolved = ResolveExecutableSession(session);
        if (!string.Equals(originalHostId, resolved.Project.Host.Id, StringComparison.Ordinal))
        {
            MobileSessionReadStore.Current.MarkRead(originalHostId, session.Id);
        }
        ShowResolvedSession(resolved);
    }

    public void ReplaceSession(RemoteSession session)
    {
        if (_stack is null) return;
        if (TryWakeMirroredCloudSession(session, replace: true, forceConversation: false)) return;
        ReplaceResolvedSession(ResolveExecutableSession(session));
    }

    private bool IsShowingSession(RemoteSession session) =>
        (Top is ConversationPage { DataContext: ConversationViewModel cvm } && ReferenceEquals(cvm.Session, session))
        || (Top is TerminalPage { DataContext: TerminalViewModel tvm } && ReferenceEquals(tvm.Session, session))
        || (Top is SessionDetailPage { DataContext: SessionDetailViewModel svm } && ReferenceEquals(svm.Session, session));

    private void ShowResolvedSession(RemoteSession session)
    {
        MobileSessionReadStore.Current.MarkRead(session.Project.Host.Id, session.Id);
        if (IsShowingSession(session)) return;
        Push(CreateSessionPage(session));
    }

    private void ReplaceResolvedSession(RemoteSession session)
    {
        if (_stack is null || IsShowingSession(session)) return;
        var next = CreateSessionPage(session);
        if (_stack.Depth <= 1)
        {
            Push(next);
            return;
        }
        Control? replaced;
        try
        {
            replaced = _stack.ReplaceTop(next);
            if (replaced is not null) _pages.Remove(replaced);
            _pages.Add(next);
            MobileDiagnostics.NotePage(next.GetType().Name);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_stack.Top, next))
            {
                _pages.Remove(next);
                try { (next as IClosablePage)?.OnClosed(); } catch { }
            }
            MobileDiagnostics.RecordCrash($"MobileShell.ReplaceSession({next.GetType().Name})", ex, isTerminating: false, isRecovered: true);
            return;
        }
        if (replaced is not null)
        {
            try { (replaced as IClosablePage)?.OnClosed(); }
            catch (Exception ex)
            {
                MobileDiagnostics.RecordCrash($"MobileShell.ReplaceSession.Close({replaced.GetType().Name})", ex, isTerminating: false, isRecovered: true);
            }
        }
    }

    private Control CreateSessionPage(RemoteSession session)
    {
        // A GUI session opens its conversation when the host speaks acp.gui (G-A), or its details with an update note (G-0).
        if (session.IsGui)
        {
            return _workspace.SupportsConversations(session.Project.Host)
                ? new ConversationPage(new ConversationViewModel(session, _workspace, this, _openBrowser))
                : new SessionDetailPage(new SessionDetailViewModel(session, _workspace, this));
        }
        return new TerminalPage(new TerminalViewModel(session, _workspace, this));
    }

    /// <summary>
    /// Transparent cross-host session routing (design/29 §5.4): when a user taps a mirrored cross-device session
    /// listed under an initiator host (e.g. a Mac session whose execution host is Octopus Cloud), jump directly to
    /// the real executing session on that host when it is already synced online.
    /// </summary>
    internal RemoteSession ResolveExecutableSession(RemoteSession session)
    {
        if (!session.IsExecutedRemotely || string.IsNullOrWhiteSpace(session.ExecutionHostId)) return session;
        var execHost = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, session.ExecutionHostId, StringComparison.Ordinal));
        if (execHost is null || !execHost.IsOnline) return session;
        return FindSessionOnHost(execHost, session.Id) ?? session;
    }

    private static RemoteSession? FindSessionOnHost(RemoteHost host, string sessionId)
    {
        foreach (var project in host.Projects)
        {
            var real = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, sessionId, StringComparison.Ordinal));
            if (real is not null) return real;
        }
        return null;
    }

    private bool TryWakeMirroredCloudSession(RemoteSession session, bool replace, bool forceConversation)
    {
        if (!session.IsExecutedRemotely || string.IsNullOrWhiteSpace(session.ExecutionHostId)) return false;
        var execHost = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, session.ExecutionHostId, StringComparison.Ordinal));
        if (execHost is not { IsCloud: true }) return false;
        var needsWake = execHost.IsCloudHibernated || execHost.IsCloudTransitioning;
        var needsConnect = execHost.IsOnline && !execHost.IsPaired;
        if (!needsWake && !needsConnect) return false;

        var key = $"{execHost.Id}\0{session.Id}";
        if (string.Equals(_wakingMirroredKey, key, StringComparison.Ordinal)) return true;
        _wakingMirroredKey = key;
        var label = needsConnect
            ? MobileLangResources.Get(MobileLangResourceKind.CloudConnectAction)
            : MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting);
        NotifyCurrentPage($"{execHost.Name} · {label}", isError: false);

        var wakeTask = WakeAndOpenMirroredCloudSessionAsync(session, execHost, key, needsConnect, replace, forceConversation);
        PendingMirroredWakeTask = wakeTask;
        wakeTask.SafeFireAndForget("CLOUD_MIRROR");
        return true;
    }

    private async Task WakeAndOpenMirroredCloudSessionAsync(
        RemoteSession session,
        RemoteHost execHost,
        string key,
        bool needsConnect,
        bool replace,
        bool forceConversation)
    {
        try
        {
            var ready = needsConnect
                ? await _workspace.ConnectCloudHostAsync(execHost).ConfigureAwait(false)
                : await _workspace.WakeCloudAsync(execHost).ConfigureAwait(false);
            if (ready is { IsOnline: true, IsPaired: true } && FindSessionOnHost(ready, session.Id) is null)
            {
                await _workspace.RefreshAsync().ConfigureAwait(false);
            }
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_stack is null) return;
                var resolved = (ready is not null ? FindSessionOnHost(ready, session.Id) : null)
                    ?? FindSessionOnHost(execHost, session.Id);
                if (resolved is not null)
                {
                    OpenResolvedSession(resolved, replace, forceConversation);
                }
                else if (ready is { IsOnline: true, IsPaired: true })
                {
                    ShowHost(ready);
                }
                else
                {
                    NotifyCurrentPage(MobileLangResources.Format(MobileLangResourceKind.CloudActionFailed, execHost.Name), isError: true);
                }
            });
        }
        catch (Octopus.Remote.Security.HandshakeException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_stack is null) return;
                if (execHost.AcceptsPassword) ShowAccessPassword(execHost);
                else ShowPairing(execHost);
            });
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            var message = e.Message.Contains("cowork_required", StringComparison.OrdinalIgnoreCase)
                ? MobileLangResources.Get(MobileLangResourceKind.CloudCoWorkRequired)
                : MobileLangResources.Format(MobileLangResourceKind.CloudActionFailed, e.Message);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_stack is not null) NotifyCurrentPage(message, isError: true);
            });
        }
        finally
        {
            if (string.Equals(_wakingMirroredKey, key, StringComparison.Ordinal))
            {
                _wakingMirroredKey = null;
            }
        }
    }

    private void OpenResolvedSession(RemoteSession session, bool replace, bool forceConversation)
    {
        if (replace)
        {
            ReplaceResolvedSession(session);
        }
        else if (forceConversation)
        {
            if (Top is ConversationPage { DataContext: ConversationViewModel existing } && ReferenceEquals(existing.Session, session)) return;
            Push(new ConversationPage(new ConversationViewModel(session, _workspace, this, _openBrowser)));
        }
        else
        {
            ShowResolvedSession(session);
        }
    }

    private void NotifyCurrentPage(string message, bool isError)
    {
        LastNoticeMessage = message;
        switch (Top)
        {
            case HostPage { DataContext: HostViewModel hostVm }:
                hostVm.Actions.ShowNotice(message);
                break;
            case ConversationPage { DataContext: ConversationViewModel convVm }:
                convVm.Actions.ShowNotice(message);
                break;
            case TerminalPage { DataContext: TerminalViewModel termVm }:
                termVm.Actions.ShowNotice(message);
                break;
            case SessionDetailPage { DataContext: SessionDetailViewModel detailVm }:
                detailVm.Actions.ShowNotice(message);
                break;
            case BotHomePage botHome:
                botHome.ShowNotice(message);
                break;
            case MainTabsPage mainTabs:
                if (isError && mainTabs.ViewModel.IsHostsTab) mainTabs.ViewModel.ShowCloudError(message);
                else mainTabs.ShowNotice(message);
                break;
            case HostsPage { DataContext: HostsViewModel hostsVm } when isError:
                hostsVm.ShowCloudError(message);
                break;
        }
    }

    private static void CancelDeliveredSessionNotifications(SessionDeepLink target)
    {
        if (string.IsNullOrWhiteSpace(target.ItemId)) return;
        MobileHost.Notifications.Cancel(SessionDeepLink.BuildNotificationIdentifier(target.HostId, target.ItemId, target.EntryId, target.Kind));
        if (!string.IsNullOrWhiteSpace(target.EntryId))
        {
            MobileHost.Notifications.Cancel(SessionDeepLink.BuildNotificationIdentifier(target.HostId, target.ItemId, entryId: null, MobileNotificationCategory.Approval));
        }
        MobileHost.NotificationMonitor?.CancelForSession(target.HostId, target.ItemId);
    }

    private void CancelPendingSessionDeepLink()
    {
        var previous = Interlocked.Exchange(ref _sessionDeepLinkCts, null);
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
        try { previous.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private void BeginSessionDeepLinkRouting(SessionDeepLink target)
    {
        CancelPendingSessionDeepLink();
        var cts = new CancellationTokenSource();
        _sessionDeepLinkCts = cts;
        var task = RouteSessionDeepLinkAsync(target, cts.Token);
        PendingSessionDeepLinkTask = task;
        task.SafeFireAndForget("LINK");
    }

    private async Task RouteSessionDeepLinkAsync(SessionDeepLink target, CancellationToken cancellationToken)
    {
        try
        {
            // Trigger foreground reconnect & refresh before resolving the target host/session.
            MobileHost.NotifyForegrounded();
            _workspace.OnAppForegrounded();
            try
            {
                await _workspace.RefreshAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested) return;
            }

            if (cancellationToken.IsCancellationRequested) return;

            var (host, project, session) = await ResolveSessionTargetWithWaitAsync(target, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested) return;

            // Phase 1 4-Tab Activity landing (spec §7): for approval push notifications on MainTabsPage,
            // revalidate live state against the host first, then land on Activity & highlight the live card
            // (never auto-approve; expired/handled items surface a clear notice without exposing stale buttons).
            var isMainTabsApprovalPush = string.Equals(target.Kind, SessionDeepLink.CategoryKey(MobileNotificationCategory.Approval), StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(target.EntryId)
                && await Dispatcher.UIThread.InvokeAsync(() => _stack?.Root is MainTabsPage);

            if (isMainTabsApprovalPush)
            {
                var stillPending = await RevalidatePendingApprovalAsync(host, session, target, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested) return;

                if (stillPending)
                {
                    var mainTabs = await Dispatcher.UIThread.InvokeAsync(() => _stack?.Root as MainTabsPage);
                    if (mainTabs is not null)
                    {
                        await Dispatcher.UIThread.InvokeAsync(async () =>
                        {
                            if (_stack is null || cancellationToken.IsCancellationRequested) return;
                            ShowFirst();
                            mainTabs.ViewModel.SelectedTab = HostsViewModel.TabActivity;
                            await mainTabs.ViewModel.RefreshPendingApprovalsAsync();
                            if (_stack is null || cancellationToken.IsCancellationRequested) return;
                            var highlighted = mainTabs.ViewModel.HighlightApprovalCard(target.HostId, target.ItemId, target.EntryId);
                            if (!highlighted && session is not null)
                            {
                                ShowSession(session);
                            }
                        });
                    }
                }
                else
                {
                    MobileActivityTelemetry.RecordInboxCardStale("approval_push");
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_stack is null || cancellationToken.IsCancellationRequested) return;
                        if (_stack.Root is MainTabsPage mainTabs)
                        {
                            ShowFirst();
                            mainTabs.ViewModel.SelectedTab = HostsViewModel.TabActivity;
                        }
                        NotifyCurrentPage(MobileLangResources.Get(MobileLangResourceKind.NotificationApprovalExpired), isError: false);
                    });
                }
                return;
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_stack is null || cancellationToken.IsCancellationRequested) return;
                if (session is not null)
                {
                    ShowSession(session);
                }
                else if (host is { IsOnline: true, IsPaired: true })
                {
                    ShowHost(host, initialProjectGroupKey: null, initialExpandedProjectId: project?.Id ?? target.ProjectId);
                    if (!string.IsNullOrWhiteSpace(target.ItemId) && string.IsNullOrWhiteSpace(target.EntryId))
                    {
                        NotifyCurrentPage(MobileLangResources.Get(MobileLangResourceKind.NotificationSessionClosed), isError: false);
                    }
                }
                else if (host is not null && !host.IsOnline && string.IsNullOrWhiteSpace(target.EntryId))
                {
                    NotifyCurrentPage(MobileLangResources.Format(MobileLangResourceKind.NotificationHostOffline, host.Name), isError: false);
                }
            });

            // Mandatory stale-approval security rule: NEVER auto-approve or act on cached notification payload.
            // Re-query fresh state from the host; if entryId is no longer pending (handled, cancelled, or host offline),
            // display a clear informational notice and never permit stale decisions.
            if (!string.IsNullOrWhiteSpace(target.EntryId))
            {
                var stillPending = await RevalidatePendingApprovalAsync(host, session, target, cancellationToken).ConfigureAwait(false);
                if (!stillPending && !cancellationToken.IsCancellationRequested)
                {
                    MobileActivityTelemetry.RecordInboxCardStale("approval_push");
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_stack is null || cancellationToken.IsCancellationRequested) return;
                        NotifyCurrentPage(MobileLangResources.Get(MobileLangResourceKind.NotificationApprovalExpired), isError: false);
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            MobileDiagnostics.Warn("LINK", $"Session deep-link routing failed: {ex.Message}");
        }
    }

    private async Task<(RemoteHost? Host, RemoteProject? Project, RemoteSession? Session)> ResolveSessionTargetWithWaitAsync(
        SessionDeepLink target,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + SessionDeepLinkSyncTimeout;
        var loadedWithoutSessionChecks = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            var resolved = await Dispatcher.UIThread.InvokeAsync(() => TryResolveSessionTarget(target));
            if (resolved.Session is not null) return resolved;
            if (string.IsNullOrWhiteSpace(target.ItemId) && resolved.Host is not null) return resolved;

            var host = resolved.Host;
            if (host is not null && !host.IsOnline && !_workspace.IsResuming)
            {
                return resolved;
            }
            if (host is { IsOnline: true, IsPaired: false } && !_workspace.IsResuming)
            {
                return resolved;
            }
            if (host is { IsOnline: true, IsPaired: true } && host.Projects.Count > 0 && !_workspace.IsResuming)
            {
                if (++loadedWithoutSessionChecks >= 4)
                {
                    return resolved;
                }
            }

            if (DateTimeOffset.UtcNow >= deadline) return resolved;
            await Task.Delay(50, cancellationToken).ConfigureAwait(false);
        }

        return (null, null, null);
    }

    private (RemoteHost? Host, RemoteProject? Project, RemoteSession? Session) TryResolveSessionTarget(SessionDeepLink target)
    {
        var host = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, target.HostId, StringComparison.Ordinal));
        if (host is null) return (null, null, null);

        var project = !string.IsNullOrWhiteSpace(target.ProjectId)
            ? host.Projects.FirstOrDefault(p => string.Equals(p.Id, target.ProjectId, StringComparison.Ordinal))
            : null;

        RemoteSession? session = null;
        if (!string.IsNullOrWhiteSpace(target.ItemId))
        {
            session = project?.Sessions.FirstOrDefault(s => string.Equals(s.Id, target.ItemId, StringComparison.Ordinal))
                ?? FindSessionOnHost(host, target.ItemId);
            if (session is not null)
            {
                project = session.Project;
            }
        }

        return (host, project, session);
    }

    private async Task<bool> RevalidatePendingApprovalAsync(
        RemoteHost? host,
        RemoteSession? session,
        SessionDeepLink target,
        CancellationToken cancellationToken)
    {
        if (host is not { IsOnline: true, IsPaired: true } || string.IsNullOrWhiteSpace(target.EntryId))
        {
            return false;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(5));

        try
        {
            if (_workspace.SupportsAcpInbox(host))
            {
                var pending = await _workspace.ListPendingApprovalsAsync(host, limit.Token).ConfigureAwait(false);
                return pending.Any(a =>
                    string.Equals(a.EntryId, target.EntryId, StringComparison.Ordinal)
                    && (string.IsNullOrWhiteSpace(target.ItemId) || string.Equals(a.ItemId, target.ItemId, StringComparison.Ordinal)));
            }

            if (session is { IsGui: true } && _workspace.SupportsConversations(host))
            {
                using var conversation = await _workspace.OpenConversationAsync(session, limit.Token).ConfigureAwait(false);
                return await Dispatcher.UIThread.InvokeAsync(() => conversation.Entries.Any(entry =>
                    string.Equals(entry.Id, target.EntryId, StringComparison.Ordinal)
                    && ((entry is ConversationPermissionEntry perm && perm.IsOpen)
                        || (entry is ConversationQuestionEntry question && question.IsOpen))));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }

        return false;
    }

    public void ShowConversation(RemoteSession session)
    {
        if (TryWakeMirroredCloudSession(session, replace: false, forceConversation: true)) return;
        var originalHostId = session.Project.Host.Id;
        session = ResolveExecutableSession(session);
        MobileSessionReadStore.Current.MarkRead(session.Project.Host.Id, session.Id);
        if (!string.Equals(originalHostId, session.Project.Host.Id, StringComparison.Ordinal))
        {
            MobileSessionReadStore.Current.MarkRead(originalHostId, session.Id);
        }
        if (Top is ConversationPage { DataContext: ConversationViewModel existing } && ReferenceEquals(existing.Session, session)) return;
        Push(new ConversationPage(new ConversationViewModel(session, _workspace, this, _openBrowser)));
    }

    public void ShowSessionDetails(RemoteSession session)
    {
        if (Top is SessionDetailPage { DataContext: SessionDetailViewModel existing } && ReferenceEquals(existing.Session, session)) return;
        Push(new SessionDetailPage(new SessionDetailViewModel(session, _workspace, this)));
    }

    public void ShowFolderPicker(RemoteHost host, Action<RemoteProject>? created = null)
    {
        if (Top is FolderPickerPage { DataContext: FolderPickerViewModel existing } && ReferenceEquals(existing.Host, host)) return;
        Push(new FolderPickerPage(new FolderPickerViewModel(host, _workspace, this, created)));
    }

    // Files, changes and diffs (Files/).
    public void ShowFiles(RemoteProject project, string? folder = null)
    {
        var targetFolder = folder ?? project.Path;
        if (Top is FilesPage { DataContext: FilesViewModel existing }
            && ReferenceEquals(existing.Project, project)
            && string.Equals(existing.Folder, targetFolder, StringComparison.Ordinal))
        {
            return;
        }
        Push(new FilesPage(new FilesViewModel(project, targetFolder, _workspace, this)));
    }

    public void ShowFile(RemoteProject project, string path, string? location = null) =>
        ShowFileCore(project, path, location, openInEditMode: false);

    public void ShowFileForEdit(RemoteProject project, string path, string? location = null) =>
        ShowFileCore(project, path, location, openInEditMode: true);

    private void ShowFileCore(RemoteProject project, string path, string? location, bool openInEditMode)
    {
        if (Top is FileViewerPage { DataContext: FileViewerViewModel existing }
            && ReferenceEquals(existing.Project, project)
            && string.Equals(existing.Path, path, StringComparison.Ordinal))
        {
            if (openInEditMode) existing.EnterEditModeCommand.Execute(null);
            return;
        }
        Push(new FileViewerPage(new FileViewerViewModel(project, path, location, _workspace, this, _openBrowser, openInEditMode)));
    }

    public void ShowChanges(RemoteProject project, string? workspacePath = null)
    {
        if (Top is ChangesPage { DataContext: ChangesViewModel existing }
            && ReferenceEquals(existing.Project, project)
            && string.Equals(existing.WorkspacePath ?? "", workspacePath ?? "", StringComparison.Ordinal))
        {
            return;
        }
        Push(new ChangesPage(new ChangesViewModel(project, workspacePath, _workspace, this)));
    }

    public void ShowDiff(RemoteProject project, string? workspacePath, RemoteChange change)
    {
        if (Top is DiffPage { DataContext: DiffViewModel existing }
            && ReferenceEquals(existing.Project, project)
            && string.Equals(existing.WorkspacePath ?? "", workspacePath ?? "", StringComparison.Ordinal)
            && string.Equals(existing.Change.Path, change.Path, StringComparison.Ordinal))
        {
            return;
        }
        Push(new DiffPage(new DiffViewModel(project, workspacePath, change, _workspace, this)));
    }

    public void ShowPairing(RemoteHost host)
    {
        if (Top is PairingPage { DataContext: PairingViewModel existing }
            && string.Equals(existing.HostName, host.Name, StringComparison.Ordinal))
        {
            return;
        }
        Push(new PairingPage(new PairingViewModel(host, _workspace, this)));
    }

    public void ShowAccessPassword(RemoteHost host)
    {
        if (Top is AccessPasswordPage { DataContext: AccessPasswordViewModel existing } && ReferenceEquals(existing.Host, host)) return;
        Push(new AccessPasswordPage(new AccessPasswordViewModel(host, _workspace, this)));
    }

    public void ShowPairing(string hostName, PairingAttempt attempt)
    {
        if (Top is PairingPage { DataContext: PairingViewModel existing }
            && string.Equals(existing.HostName, hostName, StringComparison.Ordinal))
        {
            return;
        }
        Push(new PairingPage(new PairingViewModel(hostName, attempt, this)));
    }

    public void ShowAddHost() => ShowAddHost(null, autoConnect: false);

    public void ShowAddHost(string? initialTarget, bool autoConnect = false)
    {
        if (Top is AddHostPage) return;
        Push(new AddHostPage(new AddHostViewModel(_workspace, _account, this, initialTarget, autoConnect)));
    }

    public void ShowSignIn()
    {
        // With an official service: the welcome page's "Sign in", on top of the list. Without one there is only the address to ask for.
        if (_account.OfficialServer is null)
        {
            ShowCustomServer();
        }
        else
        {
            if (Top is WelcomePage) return;
            Push(new WelcomePage(new WelcomeViewModel(_account, _workspace, this, _openBrowser, isOnTop: true)));
        }
    }

    public void ShowCustomServer() => ShowCustomServer(null);

    public void ShowCustomServer(string? initialLink)
    {
        if (Top is CustomServerPage) return;
        Push(new CustomServerPage(new CustomServerViewModel(_account, this, _openBrowser, initialLink)));
    }

    public void ShowVoiceSettings()
    {
        if (Top is VoiceSettingsPage) return;
        Push(new VoiceSettingsPage(new VoiceSettingsViewModel(MobileHost.Voice, this)));
    }

    public void ShowSettings()
    {
        if (Top is SettingsPage) return;
        Push(new SettingsPage(new SettingsViewModel(_workspace, _account, this, _openBrowser, _updater)));
    }

    public void ShowWallet()
    {
        if (Top is WalletPage) return;
        Push(new WalletPage(new WalletViewModel(_workspace, _account, this, _openBrowser)));
    }

    public void ShowDiagnostics()
    {
        if (Top is DiagnosticsPage) return;
        Push(new DiagnosticsPage(_workspace, _account, this, _openBrowser));
    }

    public void ShowProjectHub(RemoteProject project, int initialTab = 0)
    {
        if (Top is ProjectHubPage { DataContext: ProjectHubViewModel existing }
            && ReferenceEquals(existing.Project, project)
            && existing.SelectedTab == initialTab)
        {
            return;
        }
        Push(new ProjectHubPage(new ProjectHubViewModel(project, _workspace, this, initialTab)));
    }

    public void ShowUsage(RemoteHost? host = null)
    {
        if (Top is UsagePage) return;
        Push(new UsagePage(new UsageViewModel(_workspace, this, host)));
    }

    public void ShowTunnels(RemoteHost? host = null)
    {
        if (Top is TunnelsPage) return;
        Push(new TunnelsPage(new TunnelsViewModel(_workspace, this, host)));
    }

    public void ShowDesktopSettings(RemoteHost? host = null)
    {
        if (Top is DesktopSettingsPage) return;
        Push(new DesktopSettingsPage(new DesktopSettingsViewModel(_workspace, this, host)));
    }

    public void ShowFirst() => _stack?.PopToRoot();

    public void Back() => _stack?.Pop();

    private void Push(Control page)
    {
        if (_stack is null) return;
        try
        {
            _pages.Add(page);
            _stack.Push(page);
            MobileDiagnostics.NotePage(page.GetType().Name);
        }
        catch (Exception ex)
        {
            _pages.Remove(page);
            MobileDiagnostics.RecordCrash($"MobileShell.Push({page.GetType().Name})", ex, isTerminating: false, isRecovered: true);
        }
    }

    // Signing in or out, and choosing or leaving the use without an account, replace everything: no page of one
    // survives into the other.
    private void Show()
    {
        _lastAccountState = CurrentAccountState();
        CloseAll();
        Control first = ShowsHosts
            ? (_useBotHomeRoot
                ? new BotHomePage(new BotHomeViewModel(_workspace, _account, this, _openBrowser), _workspace, this, _openBrowser)
                : _useMainTabsRoot
                    ? new MainTabsPage(new HostsViewModel(_workspace, _account, this, _openBrowser, _updater))
                    : new HostsPage(new HostsViewModel(_workspace, _account, this, _openBrowser, _updater)))
            : new WelcomePage(new WelcomeViewModel(_account, _workspace, this, _openBrowser));
        _stack = new MobileNavigationStack
        {
            Root = first,
            CanBeginSwipeBack = () => !HasOpenOverlay(),
        };
        _stack.Navigated += OnNavigated;
        _stack.PageRevealed += OnPageRevealed;
        _stack.PageClosed += OnPageClosed;
        Content = _stack;
        MobileDiagnostics.NotePage(first.GetType().Name);
        if (_account.IsSignedIn && _pendingSignedInDeepLink is { } pending)
        {
            _pendingSignedInDeepLink = null;
            HandleDeepLink(pending);
        }
    }

    private void CloseAll()
    {
        CancelPendingSessionDeepLink();
        if (_stack is not null)
        {
            _stack.Settle();
            _stack.CanBeginSwipeBack = null;
            _stack.Navigated -= OnNavigated;
            _stack.PageRevealed -= OnPageRevealed;
            _stack.PageClosed -= OnPageClosed;
        }
        var pagesToClose = _pages.ToList();
        _pages.Clear();
        foreach (var page in pagesToClose) (page as IClosablePage)?.OnClosed();
        (_stack?.Root as IClosablePage)?.OnClosed();
        _stack = null;
    }

    private static void OnPageRevealed(Control page)
    {
        if (page is BotHomePage botHome) botHome.OnRevealed();
        else if (page is MainTabsPage mainTabs) mainTabs.OnRevealed();
        else if (page is HostsPage hosts) hosts.OnRevealed();
        else if (page is HostPage host) host.OnRevealed();
        else if (page is FilesPage files) files.OnRevealed();
    }

    private void OnPageClosed(Control page) => _pages.Remove(page);

    private void OnNavigated(object? sender, MobileNavigationEventArgs e)
    {
        if (_stack?.Top is { } top)
        {
            MobileDiagnostics.NotePage(top.GetType().Name);
        }
        if (_stack?.Top is ConversationPage conversation)
        {
            conversation.ScrollToBottomOnEntry();
        }
    }

    private void OnAccountChanged(object? sender, EventArgs e)
    {
        void Apply()
        {
            if (!_accountSubscribed || _lastAccountState == CurrentAccountState()) return;
            Show();
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }
}
