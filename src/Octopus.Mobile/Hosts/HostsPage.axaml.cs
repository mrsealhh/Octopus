using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Octopus.Mobile.Common;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Scheme A Liquid Glass Computers &amp; Devices hub: cross-device collapsible approvals, Octopus Cloud Hero card
/// (meters, port preview, wake/hibernate, 1-tap project chips), online local computer cards with project chips,
/// unpaired/offline hosts, and collapsible account phones. Replaces the legacy 4-tab bottom-dock dashboard.
/// </summary>
public partial class HostsPage : Page, IClosablePage
{
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(10);

    private readonly HostsViewModel _viewModel;
    private readonly DispatcherTimer _refresh;
    private readonly Control[] _overlayOrder;
    private bool _attached;

    public HostsPage(HostsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();

        // Detach hidden overlays before DataContext propagates so opening the Devices hub stays instantaneous.
        _overlayOrder =
        [
            AccountSheet,
            DeleteAccountConfirmDialog,
            StopCloudConfirmDialog,
            CloudPreviewSheet,
            GlobalSearchSheet,
            UpdateNotesSheet,
            UpdateDeferSheet,
        ];
        OverlayStagingHost.Children.Clear();
        DataContext = viewModel;
        SyncLazyOverlays();
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.QuickSearch.PropertyChanged += OnQuickSearchPropertyChanged;
        viewModel.Updater.PropertyChanged += OnUpdaterPropertyChanged;

        _refresh = new DispatcherTimer { Interval = Refresh };
        _refresh.Tick += (_, _) =>
        {
            if (!MobileHost.IsBackgrounded) _ = viewModel.RefreshAsync();
        };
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

    /// <summary>Called when a Pop transition finishes revealing this page: refreshes hosts and relative timestamps without stalling the slide.</summary>
    internal void OnRevealed()
    {
        if (!_attached || !IsVisible || MobileHost.IsBackgrounded) return;
        _viewModel.RefreshRelativeTimes();
        _ = _viewModel.RefreshAsync();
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
        _viewModel.QuickSearch.PropertyChanged -= OnQuickSearchPropertyChanged;
        _viewModel.Updater.PropertyChanged -= OnUpdaterPropertyChanged;
        _refresh.Stop();
        _viewModel.Dispose();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HostsViewModel.IsAccountOpen):
            case nameof(HostsViewModel.IsDeleteAccountConfirmOpen):
            case nameof(HostsViewModel.IsStopCloudConfirmOpen):
            case nameof(HostsViewModel.IsCloudPreviewOpen):
                SyncHostOverlays();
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
        SyncHostOverlays();
        if (_viewModel.QuickSearch.IsOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, GlobalSearchSheet, _overlayOrder);
        if (_viewModel.Updater.IsNotesOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, UpdateNotesSheet, _overlayOrder);
        if (_viewModel.Updater.IsDeferOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, UpdateDeferSheet, _overlayOrder);
    }

    private void SyncHostOverlays()
    {
        if (_viewModel.IsAccountOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, AccountSheet, _overlayOrder);
        if (_viewModel.IsDeleteAccountConfirmOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, DeleteAccountConfirmDialog, _overlayOrder);
        if (_viewModel.IsStopCloudConfirmOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, StopCloudConfirmDialog, _overlayOrder);
        if (_viewModel.IsCloudPreviewOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, CloudPreviewSheet, _overlayOrder);
    }

    private void OnBackgrounded() => Dispatcher.UIThread.Post(_refresh.Stop);

    private void OnForegrounded() => Dispatcher.UIThread.Post(() =>
    {
        if (!_attached || MobileHost.IsBackgrounded) return;
        _ = _viewModel.RefreshAsync();
        _refresh.Start();
    });
}
