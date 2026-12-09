namespace Octopus.Platform;

/// <summary>Creation options passed to <see cref="IWebViewFactory.Create"/>.</summary>
public sealed record WebViewOptions(
    Uri? InitialUrl = null,
    bool DevToolsEnabled = false,
    bool AllowTransparentBackground = false);

/// <summary>Raised before the WebView initiates a navigation or redirect; set <see cref="Cancel"/> to block it.</summary>
public sealed class WebViewNavigationStartingEventArgs(Uri uri, bool isMainFrame) : EventArgs
{
    public Uri Uri { get; } = uri;
    public bool IsMainFrame { get; } = isMainFrame;
    public bool Cancel { get; set; }
}

/// <summary>Raised when a main-frame navigation finishes or fails.</summary>
public sealed class WebViewNavigationCompletedEventArgs(
    Uri? uri,
    bool isSuccess,
    string? errorMessage = null,
    int? errorCode = null,
    string? title = null,
    bool canGoBack = false,
    bool canGoForward = false) : EventArgs
{
    public Uri? Uri { get; } = uri;
    public bool IsSuccess { get; } = isSuccess;
    public string? ErrorMessage { get; } = errorMessage;
    public int? ErrorCode { get; } = errorCode;
    public string? Title { get; } = title;
    public bool CanGoBack { get; } = canGoBack;
    public bool CanGoForward { get; } = canGoForward;
}

/// <summary>Raised when the page requests opening a link in a new window/external browser (e.g. <c>target="_blank"</c>).</summary>
public sealed class WebViewExternalLinkEventArgs(Uri uri) : EventArgs
{
    public Uri Uri { get; } = uri;
}

/// <summary>
/// Platform factory for creating native embedded WebView controls. AOT-safe with zero UI-framework dependencies.
/// </summary>
public interface IWebViewFactory
{
    /// <summary>True when this platform provides a native embedded WebView backend.</summary>
    bool IsSupported { get; }

    /// <summary>Human-readable explanation when <see cref="IsSupported"/> is false; null when supported.</summary>
    string? UnavailableReason { get; }

    /// <summary>Creates a native WebView hosted under <paramref name="parentNativeHandle"/>.</summary>
    IWebViewInstance Create(IntPtr parentNativeHandle, WebViewOptions options);
}

/// <summary>A live native WebView control instance.</summary>
public interface IWebViewInstance : IDisposable
{
    /// <summary>Native platform view handle (e.g. <c>WKWebView*</c> / <c>NSView*</c> on macOS).</summary>
    IntPtr NativeHandle { get; }

    void Navigate(Uri uri);
    void Reload();
    void GoBack();
    void GoForward();
    void SetBounds(double x, double y, double width, double height);
    void SetVisible(bool visible);

    event EventHandler<WebViewNavigationStartingEventArgs>? NavigationStarting;
    event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    event EventHandler<WebViewExternalLinkEventArgs>? ExternalLinkRequested;
}

/// <summary>Fallback <see cref="IWebViewFactory"/> for platforms without a native WebView backend yet.</summary>
public sealed class UnsupportedWebViewFactory : IWebViewFactory
{
    public const string DefaultReason =
        "Built-in WebView preview is not available on this platform yet. Use 'Open in External Browser' instead.";

    public UnsupportedWebViewFactory(string? unavailableReason = null)
    {
        UnavailableReason = string.IsNullOrWhiteSpace(unavailableReason) ? DefaultReason : unavailableReason;
    }

    public bool IsSupported => false;

    public string? UnavailableReason { get; }

    public IWebViewInstance Create(IntPtr parentNativeHandle, WebViewOptions options) =>
        throw new NotSupportedException(UnavailableReason ?? DefaultReason);
}
