using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Workspace;
using Octopus.Platform;

namespace Octopus.App.Preview;

/// <summary>
/// Built-in Web Preview tab view implementing <see cref="ITabContent"/>.
/// Hosts <see cref="WebViewHost"/> with address bar, viewport presets, airspace visibility forwarding,
/// lazy-loading on first visible focus, and clean teardown of any owned <see cref="LocalHtmlPreviewServer"/>.
/// </summary>
public partial class WebPreviewTabView : UserControl, ITabContent
{
    private WebPreviewTabViewModel? _boundModel;
    private bool _isHostVisible = true;

    public WebPreviewTabView()
    {
        InitializeComponent();
        AddressBox.KeyDown += OnAddressKeyDown;
        NativeWebView.NavigationStarting += OnNavigationStarting;
        NativeWebView.NavigationCompleted += OnNavigationCompleted;
        NativeWebView.ExternalLinkRequested += OnExternalLinkRequested;
    }

    public WebPreviewTabViewModel? Model => DataContext as WebPreviewTabViewModel;
    public WebViewHost WebViewHostControl => NativeWebView;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_boundModel is not null)
        {
            _boundModel.NavigateRequested -= OnModelNavigateRequested;
            _boundModel.ReloadRequested -= OnModelReloadRequested;
            _boundModel.GoBackRequested -= OnModelGoBackRequested;
            _boundModel.GoForwardRequested -= OnModelGoForwardRequested;
            _boundModel.PropertyChanged -= OnModelPropertyChanged;
            _boundModel = null;
        }

        if (Model is { } model)
        {
            _boundModel = model;
            NativeWebView.WebViewFactory = model.WebViewFactory;
            model.NavigateRequested += OnModelNavigateRequested;
            model.ReloadRequested += OnModelReloadRequested;
            model.GoBackRequested += OnModelGoBackRequested;
            model.GoForwardRequested += OnModelGoForwardRequested;
            model.PropertyChanged += OnModelPropertyChanged;
            UpdateViewportFrameAlignment(model);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_isHostVisible && Model is { IsRestored: false } model)
        {
            model.EnsureLoaded();
        }
        NativeWebView.SetHostVisible(_isHostVisible);
    }

    private void OnAddressKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Model is { } model)
        {
            model.NavigateAddressCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WebPreviewTabViewModel.ViewportPreset) && Model is { } model)
        {
            UpdateViewportFrameAlignment(model);
        }
    }

    private void UpdateViewportFrameAlignment(WebPreviewTabViewModel model)
    {
        var fixedViewport = model.HasFixedViewport;
        var scrollVisibility = fixedViewport ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ViewportScroller.HorizontalScrollBarVisibility = scrollVisibility;
        ViewportScroller.VerticalScrollBarVisibility = scrollVisibility;
        ViewportFrame.HorizontalAlignment = fixedViewport ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        ViewportFrame.VerticalAlignment = fixedViewport ? VerticalAlignment.Center : VerticalAlignment.Stretch;
        ViewportFrame.BorderThickness = fixedViewport ? new Thickness(1) : new Thickness(0);
        ViewportFrame.Margin = fixedViewport ? new Thickness(16) : new Thickness(0);
    }

    private void OnModelNavigateRequested(Uri uri)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            NativeWebView.Navigate(uri);
        }
        else
        {
            Dispatcher.UIThread.Post(() => NativeWebView.Navigate(uri));
        }
    }

    private void OnModelReloadRequested()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            NativeWebView.Reload();
        }
        else
        {
            Dispatcher.UIThread.Post(() => NativeWebView.Reload());
        }
    }

    private void OnModelGoBackRequested() => NativeWebView.GoBack();
    private void OnModelGoForwardRequested() => NativeWebView.GoForward();

    private void OnNavigationStarting(object? sender, WebViewNavigationStartingEventArgs e) =>
        Model?.HandleNavigationStarting(e);

    private void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e) =>
        Model?.HandleNavigationCompleted(e);

    private void OnExternalLinkRequested(object? sender, WebViewExternalLinkEventArgs e) =>
        Model?.HandleExternalLinkRequested(e);

    public Task<bool> HasRunningChildAsync() => Task.FromResult(false);

    public Task<bool> HasLiveSessionAsync() => Task.FromResult(false);

    public Task<bool> HasUnsavedChangesAsync() => Task.FromResult(false);

    public Task CloseAsync()
    {
        NativeWebView.DisposeWebView();
        Model?.Dispose();
        return Task.CompletedTask;
    }

    public Task RestartAsync()
    {
        Model?.ReloadCommand.Execute(null);
        return Task.CompletedTask;
    }

    public void FocusContent()
    {
        if (Model is { } model)
        {
            model.EnsureLoaded();
            if (model.IsBlankState)
            {
                AddressBox.Focus();
                return;
            }
        }
        AddressBox.Focus();
    }

    public void SetHostVisible(bool visible)
    {
        if (_isHostVisible == visible)
        {
            return;
        }
        _isHostVisible = visible;
        NativeWebView.SetHostVisible(visible);
        if (visible && this.IsAttachedToVisualTree() && IsVisible && Model is { } model)
        {
            model.EnsureLoaded();
        }
    }
}
