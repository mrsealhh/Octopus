using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Octopus.Platform.Windows;

/// <summary>
/// Native Windows Microsoft Edge WebView2 instance hosted inside a lightweight child <c>HWND</c> returned to
/// Avalonia's <c>NativeControlHost</c>. Uses pure COM vtable calls and <c>[UnmanagedCallersOnly]</c> callbacks
/// so release NativeAOT builds stay trim-safe with zero reflection or WinForms/WPF dependencies.
/// </summary>
internal sealed unsafe class WindowsWebViewInstance : IWebViewInstance
{
    private const string LoaderDll = "WebView2Loader.dll";
    private const string HostWindowClassName = "OctopusWebView2HostWindow";

    private const uint WsChild = 0x40000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint WsClipChildren = 0x02000000;

    private const uint WmSize = 0x0005;
    private const uint WmWindowPosChanged = 0x0047;
    private const uint WmNcDestroy = 0x0082;
    private const int ErrorClassAlreadyExists = 1410;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    private static readonly object WindowClassGate = new();
    private static bool s_windowClassRegistered;
    private static readonly ConcurrentDictionary<IntPtr, WeakReference<WindowsWebViewInstance>> Instances = new();

    private readonly WebViewOptions _options;
    private IntPtr _hwnd;
    private IntPtr _environment;
    private IntPtr _controller;
    private IntPtr _webView;

    private long _navStartingToken;
    private long _frameNavStartingToken;
    private long _navCompletedToken;
    private long _newWindowToken;

    private Uri? _pendingUri;
    private Uri? _lastStartedUri;
    private (string Message, int Code)? _pendingInitFailure;
    private bool _visible;
    private int _fallbackWidth;
    private int _fallbackHeight;
    private bool _disposed;

    public WindowsWebViewInstance(IntPtr parentNativeHandle, WebViewOptions options, string userDataFolder)
    {
        if (parentNativeHandle == IntPtr.Zero)
        {
            throw new ArgumentException("A valid parent HWND is required to host WebView2.", nameof(parentNativeHandle));
        }
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataFolder);

        _options = options;
        _pendingUri = options.InitialUrl;

        EnsureWindowClassRegistered();
        _hwnd = CreateWindowExW(
            dwExStyle: 0,
            lpClassName: HostWindowClassName,
            lpWindowName: "",
            dwStyle: WsChild | WsClipChildren | WsClipSiblings,
            x: 0,
            y: 0,
            nWidth: 1,
            nHeight: 1,
            hWndParent: parentNativeHandle,
            hMenu: IntPtr.Zero,
            hInstance: GetModuleHandleW(null),
            lpParam: IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Failed to create WebView2 host window (Win32 error {Marshal.GetLastPInvokeError()}).");
        }

        Instances[_hwnd] = new WeakReference<WindowsWebViewInstance>(this);

        try
        {
            Directory.CreateDirectory(userDataFolder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // WebView2 will report an environment creation failure if the folder cannot be used.
        }

        var envHandler = WindowsWebViewCom.CreateHResultCallback(
            WindowsWebViewCom.IidCreateEnvironmentCompletedHandler,
            OnEnvironmentCreated);
        try
        {
            var hr = CreateCoreWebView2EnvironmentWithOptions(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder,
                environmentOptions: IntPtr.Zero,
                environmentCreatedHandler: envHandler);
            if (hr != WindowsWebViewCom.SOk)
            {
                ReportInitFailure($"Failed to initialize Microsoft Edge WebView2 (HRESULT 0x{hr:X8}).", hr);
            }
        }
        finally
        {
            WindowsWebViewCom.Release(envHandler);
        }
    }

    public IntPtr NativeHandle => _hwnd;

    public event EventHandler<WebViewNavigationStartingEventArgs>? NavigationStarting;
    public event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<WebViewExternalLinkEventArgs>? ExternalLinkRequested;

    public void Navigate(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (_disposed) return;

        _pendingUri = uri;
        if (_pendingInitFailure is { } failure)
        {
            FlushPendingInitFailure(failure);
            return;
        }
        if (_webView != IntPtr.Zero)
        {
            _ = WindowsWebViewCom.WebViewNavigate(_webView, uri.AbsoluteUri);
        }
    }

    public void Reload()
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        _ = WindowsWebViewCom.WebViewReload(_webView);
    }

    public void GoBack()
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        if (WindowsWebViewCom.WebViewGetCanGoBack(_webView))
        {
            _ = WindowsWebViewCom.WebViewGoBack(_webView);
        }
    }

    public void GoForward()
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        if (WindowsWebViewCom.WebViewGetCanGoForward(_webView))
        {
            _ = WindowsWebViewCom.WebViewGoForward(_webView);
        }
    }

    public void SetBounds(double x, double y, double width, double height)
    {
        _ = x;
        _ = y;
        if (_disposed) return;

        _fallbackWidth = Math.Max(0, (int)Math.Round(width));
        _fallbackHeight = Math.Max(0, (int)Math.Round(height));
        SyncControllerBounds();
    }

    public void SetVisible(bool visible)
    {
        if (_disposed) return;

        _visible = visible;
        if (_hwnd != IntPtr.Zero)
        {
            _ = ShowWindow(_hwnd, visible ? SwShowNoActivate : SwHide);
        }
        if (_controller != IntPtr.Zero)
        {
            _ = WindowsWebViewCom.ControllerPutIsVisible(_controller, visible);
            if (visible)
            {
                SyncControllerBounds();
            }
        }
        else if (visible && _pendingInitFailure is { } failure)
        {
            FlushPendingInitFailure(failure);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var webView = _webView;
        var controller = _controller;
        var environment = _environment;
        var hwnd = _hwnd;

        _webView = IntPtr.Zero;
        _controller = IntPtr.Zero;
        _environment = IntPtr.Zero;
        _hwnd = IntPtr.Zero;

        if (hwnd != IntPtr.Zero)
        {
            Instances.TryRemove(hwnd, out _);
        }

        if (webView != IntPtr.Zero)
        {
            if (_navStartingToken != 0) _ = WindowsWebViewCom.WebViewRemoveNavigationStarting(webView, _navStartingToken);
            if (_frameNavStartingToken != 0) _ = WindowsWebViewCom.WebViewRemoveFrameNavigationStarting(webView, _frameNavStartingToken);
            if (_navCompletedToken != 0) _ = WindowsWebViewCom.WebViewRemoveNavigationCompleted(webView, _navCompletedToken);
            if (_newWindowToken != 0) _ = WindowsWebViewCom.WebViewRemoveNewWindowRequested(webView, _newWindowToken);
            WindowsWebViewCom.Release(webView);
        }

        if (controller != IntPtr.Zero)
        {
            _ = WindowsWebViewCom.ControllerClose(controller);
            WindowsWebViewCom.Release(controller);
        }

        if (environment != IntPtr.Zero)
        {
            WindowsWebViewCom.Release(environment);
        }

        if (hwnd != IntPtr.Zero)
        {
            _ = DestroyWindow(hwnd);
        }
    }

    private void OnEnvironmentCreated(int errorCode, IntPtr environment)
    {
        if (_disposed || _hwnd == IntPtr.Zero)
        {
            return;
        }
        if (errorCode != WindowsWebViewCom.SOk || environment == IntPtr.Zero)
        {
            ReportInitFailure($"Failed to create WebView2 environment (HRESULT 0x{errorCode:X8}).", errorCode);
            return;
        }

        WindowsWebViewCom.AddRef(environment);
        _environment = environment;

        var controllerHandler = WindowsWebViewCom.CreateHResultCallback(
            WindowsWebViewCom.IidCreateControllerCompletedHandler,
            OnControllerCreated);
        try
        {
            var hr = WindowsWebViewCom.EnvironmentCreateController(environment, _hwnd, controllerHandler);
            if (hr != WindowsWebViewCom.SOk)
            {
                ReportInitFailure($"Failed to create WebView2 controller (HRESULT 0x{hr:X8}).", hr);
            }
        }
        finally
        {
            WindowsWebViewCom.Release(controllerHandler);
        }
    }

    private void OnControllerCreated(int errorCode, IntPtr controller)
    {
        if (errorCode != WindowsWebViewCom.SOk || controller == IntPtr.Zero)
        {
            if (!_disposed)
            {
                ReportInitFailure($"Failed to attach WebView2 controller (HRESULT 0x{errorCode:X8}).", errorCode);
            }
            return;
        }

        if (_disposed || _hwnd == IntPtr.Zero)
        {
            _ = WindowsWebViewCom.ControllerClose(controller);
            return;
        }

        WindowsWebViewCom.AddRef(controller);
        _controller = controller;

        if (_options.AllowTransparentBackground
            && WindowsWebViewCom.QueryInterface(controller, WindowsWebViewCom.IidICoreWebView2Controller2, out var controller2) == WindowsWebViewCom.SOk
            && controller2 != IntPtr.Zero)
        {
            try
            {
                _ = WindowsWebViewCom.Controller2PutDefaultBackgroundColor(
                    controller2,
                    new WindowsWebViewCom.CoreWebView2Color { A = 0, R = 0, G = 0, B = 0 });
            }
            finally
            {
                WindowsWebViewCom.Release(controller2);
            }
        }

        if (WindowsWebViewCom.ControllerGetCoreWebView2(controller, out var webView) != WindowsWebViewCom.SOk
            || webView == IntPtr.Zero)
        {
            ReportInitFailure("Failed to acquire CoreWebView2 instance.", -1);
            return;
        }

        _webView = webView;
        ConfigureSettings(webView);
        SubscribeEvents(webView);

        SyncControllerBounds();
        _ = WindowsWebViewCom.ControllerPutIsVisible(controller, _visible);

        if (_pendingUri is { } uri)
        {
            _ = WindowsWebViewCom.WebViewNavigate(webView, uri.AbsoluteUri);
        }
    }

    private void ConfigureSettings(IntPtr webView)
    {
        if (WindowsWebViewCom.WebViewGetSettings(webView, out var settings) != WindowsWebViewCom.SOk
            || settings == IntPtr.Zero)
        {
            return;
        }
        try
        {
            _ = WindowsWebViewCom.SettingsPutAreDevToolsEnabled(settings, _options.DevToolsEnabled);
            _ = WindowsWebViewCom.SettingsPutIsStatusBarEnabled(settings, enabled: false);
            _ = WindowsWebViewCom.SettingsPutIsBuiltInErrorPageEnabled(settings, enabled: false);
        }
        finally
        {
            WindowsWebViewCom.Release(settings);
        }
    }

    private void SubscribeEvents(IntPtr webView)
    {
        var navStartingHandler = WindowsWebViewCom.CreateCallback(
            WindowsWebViewCom.IidNavigationStartingEventHandler,
            (_, args) => HandleNavigationStarting(args, isMainFrame: true));
        try
        {
            _ = WindowsWebViewCom.WebViewAddNavigationStarting(webView, navStartingHandler, out _navStartingToken);
        }
        finally
        {
            WindowsWebViewCom.Release(navStartingHandler);
        }

        var frameNavStartingHandler = WindowsWebViewCom.CreateCallback(
            WindowsWebViewCom.IidNavigationStartingEventHandler,
            (_, args) => HandleNavigationStarting(args, isMainFrame: false));
        try
        {
            _ = WindowsWebViewCom.WebViewAddFrameNavigationStarting(webView, frameNavStartingHandler, out _frameNavStartingToken);
        }
        finally
        {
            WindowsWebViewCom.Release(frameNavStartingHandler);
        }

        var navCompletedHandler = WindowsWebViewCom.CreateCallback(
            WindowsWebViewCom.IidNavigationCompletedEventHandler,
            HandleNavigationCompleted);
        try
        {
            _ = WindowsWebViewCom.WebViewAddNavigationCompleted(webView, navCompletedHandler, out _navCompletedToken);
        }
        finally
        {
            WindowsWebViewCom.Release(navCompletedHandler);
        }

        var newWindowHandler = WindowsWebViewCom.CreateCallback(
            WindowsWebViewCom.IidNewWindowRequestedEventHandler,
            HandleNewWindowRequested);
        try
        {
            _ = WindowsWebViewCom.WebViewAddNewWindowRequested(webView, newWindowHandler, out _newWindowToken);
        }
        finally
        {
            WindowsWebViewCom.Release(newWindowHandler);
        }
    }

    private void HandleNavigationStarting(IntPtr args, bool isMainFrame)
    {
        if (_disposed || args == IntPtr.Zero) return;

        var rawUri = WindowsWebViewCom.NavStartingGetUri(args);
        if (string.IsNullOrWhiteSpace(rawUri) || !Uri.TryCreate(rawUri, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (isMainFrame)
        {
            _lastStartedUri = uri;
        }
        var eventArgs = new WebViewNavigationStartingEventArgs(uri, isMainFrame);
        NavigationStarting?.Invoke(this, eventArgs);
        if (eventArgs.Cancel)
        {
            _ = WindowsWebViewCom.NavStartingPutCancel(args, cancel: true);
        }
    }

    private void HandleNavigationCompleted(IntPtr sender, IntPtr args)
    {
        if (_disposed || args == IntPtr.Zero) return;

        var webView = sender != IntPtr.Zero ? sender : _webView;
        var isSuccess = WindowsWebViewCom.NavCompletedGetIsSuccess(args);
        var errorStatus = isSuccess ? 0 : WindowsWebViewCom.NavCompletedGetWebErrorStatus(args);
        if (!isSuccess && WindowsWebViewCom.IsCancelledNavigationStatus(errorStatus))
        {
            // Cancelled by policy decision or superseded navigation: do not overwrite with an error card.
            return;
        }

        var rawSource = webView != IntPtr.Zero ? WindowsWebViewCom.WebViewGetSource(webView) : null;
        var uri = ResolveCompletedUri(rawSource, isSuccess, _lastStartedUri, _pendingUri);
        var title = webView != IntPtr.Zero ? WindowsWebViewCom.WebViewGetDocumentTitle(webView) : null;
        var canGoBack = webView != IntPtr.Zero && WindowsWebViewCom.WebViewGetCanGoBack(webView);
        var canGoForward = webView != IntPtr.Zero && WindowsWebViewCom.WebViewGetCanGoForward(webView);
        var errorMessage = isSuccess ? null : WindowsWebViewCom.FormatWebErrorStatus(errorStatus);

        NavigationCompleted?.Invoke(
            this,
            new WebViewNavigationCompletedEventArgs(
                uri,
                isSuccess,
                errorMessage: errorMessage,
                errorCode: isSuccess ? null : errorStatus,
                title: title,
                canGoBack: canGoBack,
                canGoForward: canGoForward));
    }

    private void HandleNewWindowRequested(IntPtr sender, IntPtr args)
    {
        _ = sender;
        if (_disposed || args == IntPtr.Zero) return;

        // Always suppress unmanaged popup windows and delegate the target URL to Octopus.
        _ = WindowsWebViewCom.NewWindowPutHandled(args, handled: true);
        var rawUri = WindowsWebViewCom.NewWindowGetUri(args);
        if (!string.IsNullOrWhiteSpace(rawUri) && Uri.TryCreate(rawUri, UriKind.Absolute, out var uri))
        {
            ExternalLinkRequested?.Invoke(this, new WebViewExternalLinkEventArgs(uri));
        }
    }

    private void SyncControllerBounds()
    {
        if (_disposed || _controller == IntPtr.Zero) return;

        // Prefer the Win32 host HWND's physical client rect (already scaled by Avalonia's NativeControlHost
        // for per-monitor DPI), falling back to the last reported logical bounds before the first WM_SIZE.
        WindowsWebViewCom.WinRect rect;
        if (_hwnd != IntPtr.Zero && GetClientRect(_hwnd, out var clientRect) && (clientRect.Right > 0 || clientRect.Bottom > 0))
        {
            rect = clientRect;
        }
        else
        {
            rect = new WindowsWebViewCom.WinRect
            {
                Left = 0,
                Top = 0,
                Right = _fallbackWidth,
                Bottom = _fallbackHeight,
            };
        }

        _ = WindowsWebViewCom.ControllerPutBounds(_controller, rect);
    }

    private void ReportInitFailure(string message, int code)
    {
        if (_disposed) return;
        if (NavigationCompleted is null)
        {
            // CreateCoreWebView2EnvironmentWithOptions can fail synchronously before WebViewHost attaches event handlers.
            _pendingInitFailure = (message, code);
            return;
        }
        NavigationCompleted.Invoke(
            this,
            new WebViewNavigationCompletedEventArgs(
                _pendingUri,
                isSuccess: false,
                errorMessage: message,
                errorCode: code));
    }

    private void FlushPendingInitFailure((string Message, int Code) failure)
    {
        if (NavigationCompleted is null) return;
        _pendingInitFailure = null;
        NavigationCompleted.Invoke(
            this,
            new WebViewNavigationCompletedEventArgs(
                _pendingUri,
                isSuccess: false,
                errorMessage: failure.Message,
                errorCode: failure.Code));
    }

    internal static Uri? ResolveCompletedUri(string? rawSource, bool isSuccess, Uri? lastStartedUri, Uri? pendingUri)
    {
        if (!isSuccess
            && (string.IsNullOrWhiteSpace(rawSource)
                || string.Equals(rawSource, "about:blank", StringComparison.OrdinalIgnoreCase)))
        {
            return lastStartedUri ?? pendingUri;
        }
        return !string.IsNullOrWhiteSpace(rawSource) && Uri.TryCreate(rawSource, UriKind.Absolute, out var parsed)
            ? parsed
            : lastStartedUri ?? pendingUri;
    }

    private static void EnsureWindowClassRegistered()
    {
        if (s_windowClassRegistered) return;
        lock (WindowClassGate)
        {
            if (s_windowClassRegistered) return;
            var hInstance = GetModuleHandleW(null);
            delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> wndProc = &HostWndProc;
            fixed (char* className = HostWindowClassName)
            {
                var wc = new WndClassExW
                {
                    CbSize = (uint)sizeof(WndClassExW),
                    Style = 0,
                    LpfnWndProc = (IntPtr)wndProc,
                    HInstance = hInstance,
                    LpszClassName = className,
                };
                var atom = RegisterClassExW(&wc);
                if (atom != 0 || Marshal.GetLastPInvokeError() == ErrorClassAlreadyExists)
                {
                    s_windowClassRegistered = true;
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr HostWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WmNcDestroy)
            {
                if (Instances.TryRemove(hwnd, out var dyingWeak)
                    && dyingWeak.TryGetTarget(out var dyingInstance)
                    && dyingInstance._hwnd == hwnd)
                {
                    dyingInstance._hwnd = IntPtr.Zero;
                }
            }
            else if ((msg == WmSize || msg == WmWindowPosChanged)
                && Instances.TryGetValue(hwnd, out var weak)
                && weak.TryGetTarget(out var instance)
                && !instance._disposed
                && instance._controller != IntPtr.Zero)
            {
                if (msg == WmSize)
                {
                    instance.SyncControllerBounds();
                }
                else
                {
                    _ = WindowsWebViewCom.ControllerNotifyParentWindowPositionChanged(instance._controller);
                }
            }
        }
        catch (Exception)
        {
            // Never propagate managed exceptions across Win32 WndProc boundaries.
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint CbSize;
        public uint Style;
        public IntPtr LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public IntPtr HInstance;
        public IntPtr HIcon;
        public IntPtr HCursor;
        public IntPtr HbrBackground;
        public char* LpszMenuName;
        public char* LpszClassName;
        public IntPtr HIconSm;
    }

    [DllImport(LoaderDll, CharSet = CharSet.Unicode)]
    private static extern int CreateCoreWebView2EnvironmentWithOptions(
        string? browserExecutableFolder,
        string? userDataFolder,
        IntPtr environmentOptions,
        IntPtr environmentCreatedHandler);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern ushort RegisterClassExW(WndClassExW* lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out WindowsWebViewCom.WinRect lpRect);
}
