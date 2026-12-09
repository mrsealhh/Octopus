using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using TKCode.Arc.Motion;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Bots;

/// <summary>
/// Rewritten 5-Tab Liquid Glass Mobile Bot Workspace root page:
/// hosts a centered floating Bot avatar + name pill (opening the 5-Icon Bot Control Center),
/// context-aware top-right actions, a floating 5-tab Liquid Glass bottom dock
/// (Chat · Sessions · Capabilities · Tasks · Space/System Files),
/// and the zoom-push floating Left Drawer for global navigation &amp; Bot switching.
/// </summary>
public partial class BotHomePage : Page, IClosablePage
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(12);
    private static readonly SpringSpec DrawerSpring = SpringSpec.FromVisual(0.28, 0.0);
    private const double ViewportPushX = 278.0;
    private const double ViewportPushScale = 0.91;
    private const double DrawerClosedX = -316.0;
    private const double BottomDockClearance = 72.0;

    private readonly BotHomeViewModel _viewModel;
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private readonly DispatcherTimer _refreshTimer;

    private readonly TranslateTransform _viewportTranslate = new();
    private readonly ScaleTransform _viewportScale = new(1, 1);
    private readonly TranslateTransform _drawerTranslate = new(DrawerClosedX, 0);
    private readonly MotionValue<double> _drawerProgress;

    private ConversationPage? _embeddedConversation;
    private TerminalPage? _embeddedTerminal;
    private BotDetailViewModel? _wiredDetail;
    private bool _attached;
    private bool _closed;

    public BotHomePage(
        BotHomeViewModel viewModel,
        IRemoteWorkspace workspace,
        INavigator navigator,
        Action<Uri>? openBrowser = null)
    {
        _viewModel = viewModel;
        _workspace = workspace;
        _navigator = navigator;
        _openBrowser = openBrowser ?? MobileHost.OpenBrowser;

        InitializeComponent();

        MainViewport.RenderTransform = new TransformGroup
        {
            Children = { _viewportScale, _viewportTranslate },
        };
        LeftDrawerCard.RenderTransform = _drawerTranslate;
        _drawerProgress = new MotionValue<double>(MainViewport, 0.0, MotionVectors.Double);
        _drawerProgress.Changed += ApplyDrawerMotion;

        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.ActiveSessionChanged += OnActiveSessionChanged;
        viewModel.PrefillChatPromptRequested += OnPrefillChatPromptRequested;
        WireActiveBotDetail(viewModel.ActiveBotDetail);

        if (viewModel.ActiveHomeSession is { } initialSession)
        {
            MountConversation(initialSession);
        }

        _refreshTimer = new DispatcherTimer { Interval = RefreshInterval };
        _refreshTimer.Tick += (_, _) =>
        {
            if (!MobileHost.IsBackgrounded && !_closed) _ = _viewModel.RefreshAsync();
        };
    }

    internal BotHomeViewModel ViewModel => _viewModel;
    internal ConversationPage? EmbeddedConversation => _embeddedConversation;
    internal void ShowNotice(string message) => OnNoticeRequested(message);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == KeyboardInsetProperty)
        {
            var inset = change.GetNewValue<double>();
            _viewModel.IsKeyboardVisible = inset > 1.0;
            SyncEmbeddedBottomInset();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        MobileHost.Backgrounded += OnBackgrounded;
        MobileHost.Foregrounded += OnForegrounded;
        SyncEmbeddedBottomInset();
        if (!MobileHost.IsBackgrounded)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_attached && !_closed && !MobileHost.IsBackgrounded)
                {
                    _ = _viewModel.StartAsync();
                }
            }, DispatcherPriority.Loaded);
            _refreshTimer.Start();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        _refreshTimer.Stop();
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
    }

    public void OnRevealed()
    {
        if (_attached && !_closed && !MobileHost.IsBackgrounded)
        {
            _ = _viewModel.RefreshAsync();
        }
        _embeddedConversation?.ScrollToBottomOnEntry();
    }

    public bool TryDismissOpenDrawerOrOverlay()
    {
        if (_viewModel.IsSpaceOverflowOpen)
        {
            _viewModel.IsSpaceOverflowOpen = false;
            return true;
        }
        if (_viewModel.IsLeftDrawerOpen)
        {
            _viewModel.IsLeftDrawerOpen = false;
            return true;
        }
        if (_viewModel.IsBotSettingsOpen)
        {
            _viewModel.IsBotSettingsOpen = false;
            return true;
        }
        if (_viewModel.IsSystemFilesOpen)
        {
            _viewModel.NavigateSystemFilesBackCommand.Execute(null);
            return true;
        }
        return false;
    }

    public void OnClosed()
    {
        if (_closed) return;
        _closed = true;
        _refreshTimer.Stop();
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.ActiveSessionChanged -= OnActiveSessionChanged;
        _viewModel.PrefillChatPromptRequested -= OnPrefillChatPromptRequested;
        _drawerProgress.Changed -= ApplyDrawerMotion;
        WireActiveBotDetail(null);
        UnmountConversation();
        _viewModel.Dispose();
    }

    private void OnBackgrounded() => _refreshTimer.Stop();

    private void OnForegrounded()
    {
        if (!_attached || _closed) return;
        _refreshTimer.Start();
        _ = _viewModel.RefreshAsync();
    }

    private void WireActiveBotDetail(BotDetailViewModel? detail)
    {
        if (ReferenceEquals(_wiredDetail, detail)) return;
        if (_wiredDetail is not null)
        {
            _wiredDetail.CopyShareLinkRequested -= OnCopyShareLinkRequested;
            _wiredDetail.ErrorNoticeRequested -= OnNoticeRequested;
            _wiredDetail.OpenUrlRequested -= OnOpenUrlRequested;
        }
        _wiredDetail = detail;
        if (_wiredDetail is not null)
        {
            _wiredDetail.CopyShareLinkRequested += OnCopyShareLinkRequested;
            _wiredDetail.ErrorNoticeRequested += OnNoticeRequested;
            _wiredDetail.OpenUrlRequested += OnOpenUrlRequested;
        }
    }

    private async void OnCopyShareLinkRequested(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(text);
                BotHomeToast.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopiedShort));
            }
        }
        catch
        {
            // Clipboard unavailable on headless or restricted platforms.
        }
    }

    private void OnNoticeRequested(string message)
    {
        if (!string.IsNullOrWhiteSpace(message))
        {
            BotHomeToast.Show(message);
        }
    }

    private async void OnOpenUrlRequested(string url)
    {
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
            var launcher = TopLevel.GetTopLevel(this)?.Launcher;
            if (launcher is not null)
            {
                await launcher.LaunchUriAsync(uri);
            }
        }
        catch
        {
            // Launcher unavailable on headless or restricted platforms.
        }
    }

    private void OnPrefillChatPromptRequested(string prompt)
    {
        Dispatcher.UIThread.Post(() =>
        {
            _embeddedConversation?.PrefillPrompt(prompt);
        }, DispatcherPriority.Loaded);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BotHomeViewModel.IsLeftDrawerOpen))
        {
            var target = _viewModel.IsLeftDrawerOpen ? 1.0 : 0.0;
            if (ArcMotion.GetEffectiveLevel(this) == ArcMotionLevel.Full)
            {
                _ = _drawerProgress.AnimateTo(target, MotionSpec.Spring(DrawerSpring));
            }
            else
            {
                _drawerProgress.Jump(target);
            }
        }
        else if (e.PropertyName == nameof(BotHomeViewModel.ActiveBotDetail))
        {
            WireActiveBotDetail(_viewModel.ActiveBotDetail);
        }
        else if (e.PropertyName is nameof(BotHomeViewModel.ShowBottomWorkspaceDock) or nameof(BotHomeViewModel.IsKeyboardVisible))
        {
            SyncEmbeddedBottomInset();
        }
    }

    private void ApplyDrawerMotion(double p)
    {
        var clamped = Math.Clamp(p, 0.0, 1.0);
        _viewportTranslate.X = ViewportPushX * clamped;
        var scale = 1.0 - (1.0 - ViewportPushScale) * clamped;
        _viewportScale.ScaleX = scale;
        _viewportScale.ScaleY = scale;
        MainViewport.CornerRadius = new CornerRadius(24.0 * clamped);
        _drawerTranslate.X = DrawerClosedX * (1.0 - clamped);
    }

    private void SyncEmbeddedBottomInset()
    {
        var inset = _viewModel.ShowBottomWorkspaceDock ? BottomDockClearance : 0.0;
        _embeddedConversation?.SetExternalBottomInset(inset);
        _embeddedTerminal?.Padding = new Thickness(0, 82, 0, inset);
    }

    private void OnActiveSessionChanged(RemoteSession? session)
    {
        if (Dispatcher.UIThread.CheckAccess()) MountConversation(session);
        else Dispatcher.UIThread.Post(() => MountConversation(session));
    }

    private void MountConversation(RemoteSession? session)
    {
        if (_closed) return;
        if (session is null)
        {
            UnmountConversation();
            return;
        }
        if (session.IsGui && _workspace.SupportsConversations(session.Project.Host))
        {
            if (_embeddedConversation is { ViewModel: var existing } && ReferenceEquals(existing.Session, session))
            {
                SyncEmbeddedBottomInset();
                return;
            }
            UnmountConversation();
            var vm = new ConversationViewModel(
                session,
                _workspace,
                _navigator,
                _openBrowser,
                preferFullAccessDefault: _viewModel.ShouldPreferFullAccessForActiveBot);
            _embeddedConversation = new ConversationPage(vm, embeddedInBotHome: true);
            SyncEmbeddedBottomInset();
            ChatHost.Content = _embeddedConversation;
            _embeddedConversation.ScrollToBottomOnEntry();
            return;
        }

        if (_embeddedTerminal is { DataContext: TerminalViewModel existingTerm } && ReferenceEquals(existingTerm.Session, session))
        {
            SyncEmbeddedBottomInset();
            return;
        }
        UnmountConversation();
        var termVm = new TerminalViewModel(session, _workspace, _navigator);
        _embeddedTerminal = new TerminalPage(termVm)
        {
            Header = null,
            UsePlatformSafeArea = false,
            AvoidKeyboard = false,
            SafeArea = default,
            Padding = new Thickness(0, 82, 0, _viewModel.ShowBottomWorkspaceDock ? BottomDockClearance : 0.0),
        };
        ChatHost.Content = _embeddedTerminal;
    }

    private void UnmountConversation()
    {
        if (_embeddedConversation is not null)
        {
            var old = _embeddedConversation;
            _embeddedConversation = null;
            ChatHost.Content = null;
            old.OnClosed();
        }
        if (_embeddedTerminal is not null)
        {
            var oldTerm = _embeddedTerminal;
            _embeddedTerminal = null;
            ChatHost.Content = null;
            oldTerm.OnClosed();
        }
    }
}
