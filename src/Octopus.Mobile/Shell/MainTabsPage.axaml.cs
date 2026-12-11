using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Updates;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Shell;

/// <summary>
/// Primary 4-tab mobile root shell (Activity / Bots / Devices / Me) using an always-labeled Liquid Glass bottom bar
/// (design: octopus-mobile-inbox-tab-spec.md §1–§12). Hosts extracted tab views while keeping overlays lazily mounted.
/// </summary>
public partial class MainTabsPage : Page, IClosablePage
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(10);

    private readonly HostsViewModel _viewModel;
    private readonly DispatcherTimer _refresh;
    private readonly Control[] _overlayOrder;
    private bool _attached;

    public MainTabsPage(HostsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();

        // Detach hidden overlays before DataContext propagates so cold-start rendering stays instantaneous.
        _overlayOrder =
        [
            AccountSheet,
            DeleteAccountConfirmDialog,
            StopCloudConfirmDialog,
            CloudPreviewSheet,
            QuickDispatchSheet,
            GlobalSearchSheet,
            AccountGlobalSearchSheet,
            NewBotGroupSheet,
            NewBotSheet,
            ImportBotSheet,
            QuickNewBotChatSheet,
            UpdateNotesSheet,
            UpdateDeferSheet,
        ];
        OverlayStagingHost.Children.Clear();
        DataContext = viewModel;
        SyncLazyOverlays();

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.Account.PropertyChanged += OnAccountViewModelPropertyChanged;
        viewModel.Account.QuickSearch.PropertyChanged += OnAccountQuickSearchPropertyChanged;
        viewModel.QuickSearch.PropertyChanged += OnQuickSearchPropertyChanged;
        viewModel.QuickDispatch.PropertyChanged += OnQuickDispatchPropertyChanged;
        viewModel.Bots.PropertyChanged += OnBotsViewModelPropertyChanged;
        viewModel.Updater.PropertyChanged += OnUpdaterPropertyChanged;

        _refresh = new DispatcherTimer { Interval = Refresh };
        _refresh.Tick += (_, _) =>
        {
            if (!MobileHost.IsBackgrounded) _ = viewModel.RefreshAsync();
        };
    }

    public HostsViewModel ViewModel => _viewModel;

    public void ShowNotice(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (Dispatcher.UIThread.CheckAccess()) MainTabsToast.Show(message);
        else Dispatcher.UIThread.Post(() => MainTabsToast.Show(message));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        MobileHost.Backgrounded += OnBackgrounded;
        MobileHost.Foregrounded += OnForegrounded;
        if (!MobileHost.IsBackgrounded)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_attached && !MobileHost.IsBackgrounded) _ = _viewModel.RefreshAsync();
            }, DispatcherPriority.Background);
            _refresh.Start();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _refresh.Stop();
    }

    /// <summary>Called when a Pop transition reveals this root page: refreshes hosts, relative times, and wallet state.</summary>
    internal void OnRevealed()
    {
        if (!_attached || !IsVisible || MobileHost.IsBackgrounded) return;
        _viewModel.RefreshRelativeTimes();
        _ = _viewModel.RefreshAsync();
        if (_viewModel.IsAccountTab && _viewModel.Account.IsSignedIn)
        {
            _ = _viewModel.Account.RefreshWalletQuietlyAsync();
        }
        _refresh.Start();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty || !_attached) return;
        if (IsVisible && !MobileHost.IsBackgrounded) _refresh.Start();
        else _refresh.Stop();
    }

    public void OnClosed()
    {
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Account.PropertyChanged -= OnAccountViewModelPropertyChanged;
        _viewModel.Account.QuickSearch.PropertyChanged -= OnAccountQuickSearchPropertyChanged;
        _viewModel.QuickSearch.PropertyChanged -= OnQuickSearchPropertyChanged;
        _viewModel.QuickDispatch.PropertyChanged -= OnQuickDispatchPropertyChanged;
        _viewModel.Bots.PropertyChanged -= OnBotsViewModelPropertyChanged;
        _viewModel.Updater.PropertyChanged -= OnUpdaterPropertyChanged;
        _refresh.Stop();
        _viewModel.Dispose();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HostsViewModel.IsStopCloudConfirmOpen):
            case nameof(HostsViewModel.IsCloudPreviewOpen):
                SyncHostOverlays();
                break;
        }
    }

    private void OnAccountViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(AccountPageViewModel.IsAccountOpen):
            case nameof(AccountPageViewModel.IsDeleteAccountConfirmOpen):
                SyncAccountOverlays();
                break;
        }
    }

    private void OnQuickSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickSearchViewModel.IsOpen) && _viewModel.QuickSearch.IsOpen)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, GlobalSearchSheet, _overlayOrder);
        }
    }

    private void OnQuickDispatchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickDispatchViewModel.IsOpen) && _viewModel.QuickDispatch.IsOpen)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, QuickDispatchSheet, _overlayOrder);
        }
    }

    private void OnAccountQuickSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickSearchViewModel.IsOpen) && _viewModel.Account.QuickSearch.IsOpen)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, AccountGlobalSearchSheet, _overlayOrder);
        }
    }

    private void OnBotsViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(BotsTabViewModel.IsNewGroupOpen):
            case nameof(BotsTabViewModel.IsNewBotOpen):
            case nameof(BotsTabViewModel.IsImportOpen):
            case nameof(BotsTabViewModel.IsNewChatOpen):
                SyncBotOverlays();
                break;
        }
    }

    private void OnUpdaterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileUpdater.IsNotesOpen) && _viewModel.Updater.IsNotesOpen)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, UpdateNotesSheet, _overlayOrder);
        }
        else if (e.PropertyName == nameof(MobileUpdater.IsDeferOpen) && _viewModel.Updater.IsDeferOpen)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, UpdateDeferSheet, _overlayOrder);
        }
    }

    private void SyncLazyOverlays()
    {
        SyncAccountOverlays();
        SyncHostOverlays();
        SyncBotOverlays();
        if (_viewModel.QuickSearch.IsOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, GlobalSearchSheet, _overlayOrder);
        if (_viewModel.QuickDispatch.IsOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, QuickDispatchSheet, _overlayOrder);
        if (_viewModel.Account.QuickSearch.IsOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, AccountGlobalSearchSheet, _overlayOrder);
        if (_viewModel.Updater.IsNotesOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, UpdateNotesSheet, _overlayOrder);
        if (_viewModel.Updater.IsDeferOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, UpdateDeferSheet, _overlayOrder);
    }

    private void SyncAccountOverlays()
    {
        if (_viewModel.Account.IsAccountOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, AccountSheet, _overlayOrder);
        if (_viewModel.Account.IsDeleteAccountConfirmOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, DeleteAccountConfirmDialog, _overlayOrder);
    }

    private void SyncHostOverlays()
    {
        if (_viewModel.IsStopCloudConfirmOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, StopCloudConfirmDialog, _overlayOrder);
        if (_viewModel.IsCloudPreviewOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, CloudPreviewSheet, _overlayOrder);
    }

    private void SyncBotOverlays()
    {
        if (_viewModel.Bots.IsNewGroupOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, NewBotGroupSheet, _overlayOrder);
        if (_viewModel.Bots.IsNewBotOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, NewBotSheet, _overlayOrder);
        if (_viewModel.Bots.IsImportOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, ImportBotSheet, _overlayOrder);
        if (_viewModel.Bots.IsNewChatOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, QuickNewBotChatSheet, _overlayOrder);
    }

    private void OnBackgrounded() => Dispatcher.UIThread.Post(_refresh.Stop);

    private void OnForegrounded() => Dispatcher.UIThread.Post(() =>
    {
        if (!_attached || MobileHost.IsBackgrounded) return;
        _ = _viewModel.RefreshAsync();
        _refresh.Start();
    });
}
