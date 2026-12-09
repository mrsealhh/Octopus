using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.Platform;

namespace Octopus.App.Preview;

/// <summary>
/// Avalonia <see cref="NativeControlHost"/> wrapping a platform <see cref="IWebViewInstance"/> with
/// bounds/DPI synchronization, tab host-visibility forwarding, and an explicit airspace overlay guard so
/// native WebViews never float over Avalonia modals, QuickJump, popovers, or dock drags.
/// </summary>
public sealed class WebViewHost : NativeControlHost
{
    private IWebViewFactory? _factory;
    private WebViewAirspaceCoordinator? _airspace;
    private IWebViewInstance? _instance;
    private Uri? _pendingUri;
    private bool _hostVisible = true;
    private bool _airspaceSuppressed;
    private bool _disposed;

    public IWebViewFactory WebViewFactory
    {
        get => _factory ??= ResolveFactory();
        set => _factory = value;
    }

    public WebViewAirspaceCoordinator? AirspaceCoordinator
    {
        get => _airspace;
        set
        {
            if (ReferenceEquals(_airspace, value)) return;
            _airspace?.SuppressionChanged -= OnAirspaceSuppressionChanged;
            _airspace = value;
            if (_airspace is not null)
            {
                _airspace.SuppressionChanged += OnAirspaceSuppressionChanged;
                SetAirspaceSuppressed(_airspace.IsSuppressed);
            }
        }
    }

    public bool IsSupported => WebViewFactory.IsSupported;

    /// <summary>Live native WebView backend instance, or null when unsupported/unattached/disposed.</summary>
    public IWebViewInstance? Instance => _instance;

    /// <summary>True when the native WebView is currently visible to the user (not hidden by host or airspace guard).</summary>
    public bool IsNativeVisible { get; private set; }

    /// <summary>True while an Avalonia overlay is suppressing native WebView visibility.</summary>
    public bool IsAirspaceSuppressed => _airspaceSuppressed;

    public event EventHandler<WebViewNavigationStartingEventArgs>? NavigationStarting;
    public event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<WebViewExternalLinkEventArgs>? ExternalLinkRequested;

    public void Navigate(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        _pendingUri = uri;
        if (_instance is not null && !_disposed)
        {
            _instance.Navigate(uri);
        }
    }

    public void Reload()
    {
        if (_instance is not null && !_disposed)
        {
            _instance.Reload();
        }
    }

    public void GoBack()
    {
        if (_instance is not null && !_disposed)
        {
            _instance.GoBack();
        }
    }

    public void GoForward()
    {
        if (_instance is not null && !_disposed)
        {
            _instance.GoForward();
        }
    }

    /// <summary>Updates visibility when the hosting project/tab layout is shown or hidden.</summary>
    public void SetHostVisible(bool visible)
    {
        if (_hostVisible == visible) return;
        _hostVisible = visible;
        SyncNativeVisibility();
    }

    /// <summary>Applies airspace guard suppression when Avalonia overlays cover the window.</summary>
    public void SetAirspaceSuppressed(bool suppressed)
    {
        if (_airspaceSuppressed == suppressed) return;
        _airspaceSuppressed = suppressed;
        SyncNativeVisibility();
    }

    public void DisposeWebView()
    {
        _disposed = true;
        DetachInstance();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_airspace is null && AppHost.Services.GetService(typeof(WebViewAirspaceCoordinator)) is WebViewAirspaceCoordinator coordinator)
        {
            AirspaceCoordinator = coordinator;
        }
        else if (_airspace is not null)
        {
            _airspace.SuppressionChanged -= OnAirspaceSuppressionChanged;
            _airspace.SuppressionChanged += OnAirspaceSuppressionChanged;
            SetAirspaceSuppressed(_airspace.IsSuppressed);
        }
        SyncNativeVisibility();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _airspace?.SuppressionChanged -= OnAirspaceSuppressionChanged;
        if (_instance is not null)
        {
            _instance.SetVisible(false);
            IsNativeVisible = false;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty)
        {
            SyncNativeVisibility();
        }
        else if (change.Property == BoundsProperty)
        {
            SyncBounds(Bounds.Size);
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        SyncBounds(arranged);
        return arranged;
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (_disposed || !WebViewFactory.IsSupported)
        {
            return base.CreateNativeControlCore(parent);
        }

        var options = new WebViewOptions(InitialUrl: _pendingUri, DevToolsEnabled: true);
        var instance = WebViewFactory.Create(parent.Handle, options);
        _instance = instance;
        instance.NavigationStarting += OnInstanceNavigationStarting;
        instance.NavigationCompleted += OnInstanceNavigationCompleted;
        instance.ExternalLinkRequested += OnInstanceExternalLinkRequested;

        SyncBounds(Bounds.Size);
        SyncNativeVisibility();
        // Avalonia's NativeControlHost attachment calls InitWithChild right after CreateNativeControlCore
        // returns and unhides the child NSView; re-apply visibility after render so hidden/suppressed
        // hosts stay hidden.
        Dispatcher.UIThread.Post(SyncNativeVisibility, DispatcherPriority.Loaded);

        var descriptor = OperatingSystem.IsMacOS() ? "NSView" : OperatingSystem.IsWindows() ? "HWND" : "XID";
        return new PlatformHandle(instance.NativeHandle, descriptor);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        DetachInstance();
        base.DestroyNativeControlCore(control);
    }

    private void DetachInstance()
    {
        var instance = _instance;
        _instance = null;
        IsNativeVisible = false;
        if (instance is null)
        {
            return;
        }

        instance.NavigationStarting -= OnInstanceNavigationStarting;
        instance.NavigationCompleted -= OnInstanceNavigationCompleted;
        instance.ExternalLinkRequested -= OnInstanceExternalLinkRequested;
        try
        {
            instance.Dispose();
        }
        catch (Exception)
        {
            // Never throw during visual-tree teardown.
        }
    }

    private void SyncBounds(Size size)
    {
        if (_instance is null || _disposed) return;
        var width = Math.Max(0, size.Width);
        var height = Math.Max(0, size.Height);
        _instance.SetBounds(0, 0, width, height);
    }

    private void SyncNativeVisibility()
    {
        var shouldShow = !_disposed && _hostVisible && !_airspaceSuppressed && IsVisible;
        if (_instance is not null)
        {
            _instance.SetVisible(shouldShow);
            IsNativeVisible = shouldShow;
        }
        else
        {
            IsNativeVisible = false;
        }
    }

    private void OnAirspaceSuppressionChanged(object? sender, bool suppressed)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            SetAirspaceSuppressed(suppressed);
        }
        else
        {
            Dispatcher.UIThread.Post(() => SetAirspaceSuppressed(suppressed));
        }
    }

    private void OnInstanceNavigationStarting(object? sender, WebViewNavigationStartingEventArgs e) =>
        NavigationStarting?.Invoke(this, e);

    private void OnInstanceNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            NavigationCompleted?.Invoke(this, e);
        }
        else
        {
            Dispatcher.UIThread.Post(() => NavigationCompleted?.Invoke(this, e));
        }
    }

    private void OnInstanceExternalLinkRequested(object? sender, WebViewExternalLinkEventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ExternalLinkRequested?.Invoke(this, e);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ExternalLinkRequested?.Invoke(this, e));
        }
    }

    private static IWebViewFactory ResolveFactory() =>
        AppHost.Services.GetService(typeof(IWebViewFactory)) as IWebViewFactory
        ?? new UnsupportedWebViewFactory();
}
