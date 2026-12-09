using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Native macOS <c>WKWebView</c> instance driven purely through <c>libobjc</c> P/Invoke and
/// <c>[UnmanagedCallersOnly]</c> delegate methods (fully NativeAOT compatible, zero COM/ObjC wrapper NuGet deps).
/// </summary>
internal sealed unsafe class MacWebViewInstance : IWebViewInstance
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string DelegateClassName = "OctopusWKNavigationDelegate";
    private const nint WkNavigationActionPolicyCancel = 0;
    private const nint WkNavigationActionPolicyAllow = 1;
    private const nint NsUrlErrorCancelled = -999;

    // NSViewNotSizable (0): Avalonia's AvnNativeControlHostTopLevelAttachment::ShowInBounds sets
    // the child frame to (0,0,w,h) BEFORE resizing its non-flipped holder NSView to (x,y,w,h).
    // With flexible width/height autoresizing enabled, AppKit applies the holder's size delta a
    // second time onto the WKWebView (doubling its width/height and overflowing upward over the
    // toolbar/tab strip). Keeping NSViewNotSizable lets Avalonia own the exact child frame.
    private const nuint NsViewNotSizable = 0;

    private static readonly object DelegateClassGate = new();
    private static IntPtr s_delegateClass;

    // Maps native delegate NSObject* -> live managed instance so Objective-C callbacks stay AOT-safe without GCHandle leaks.
    private static readonly ConcurrentDictionary<IntPtr, WeakReference<MacWebViewInstance>> Instances = new();

    private IntPtr _webView;
    private IntPtr _delegate;
    private bool _disposed;

    public MacWebViewInstance(IntPtr parentNativeHandle, WebViewOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var configClass = GetClass("WKWebViewConfiguration");
        var webViewClass = GetClass("WKWebView");
        if (configClass == IntPtr.Zero || webViewClass == IntPtr.Zero)
        {
            throw new NotSupportedException("WebKit classes (WKWebView / WKWebViewConfiguration) could not be loaded.");
        }

        var config = Send(Send(configClass, Sel("alloc")), Sel("init"));
        if (config == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to allocate WKWebViewConfiguration.");
        }

        try
        {
            if (options.DevToolsEnabled)
            {
                var prefs = Send(config, Sel("preferences"));
                if (prefs != IntPtr.Zero)
                {
                    var key = CreateNsString("developerExtrasEnabled");
                    var yesVal = SendBoolBox(GetClass("NSNumber"), Sel("numberWithBool:"), 1);
                    if (key != IntPtr.Zero && yesVal != IntPtr.Zero)
                    {
                        Send(prefs, Sel("setValue:forKey:"), yesVal, key);
                    }
                }
            }

            var frame = new CgRect(0, 0, 1, 1);
            var allocated = Send(webViewClass, Sel("alloc"));
            _webView = SendInitWithFrameAndConfig(allocated, Sel("initWithFrame:configuration:"), frame, config);
            if (_webView == IntPtr.Zero)
            {
                throw new InvalidOperationException("Failed to initialize WKWebView.");
            }
        }
        finally
        {
            SendVoid(config, Sel("release"));
        }

        SendNuintArg(_webView, Sel("setAutoresizingMask:"), NsViewNotSizable);

        if (parentNativeHandle != IntPtr.Zero)
        {
            // On macOS 14+ NSView.clipsToBounds defaults to NO; clip Avalonia's holder view so
            // transient frame updates or inner scrolling can never paint over sibling Avalonia chrome.
            var setClipsSel = Sel("setClipsToBounds:");
            if (SendBoolPtr(parentNativeHandle, Sel("respondsToSelector:"), setClipsSel) != 0)
            {
                SendBoolArg(parentNativeHandle, setClipsSel, 1);
            }
            var parentLayer = Send(parentNativeHandle, Sel("layer"));
            if (parentLayer != IntPtr.Zero)
            {
                SendBoolArg(parentLayer, Sel("setMasksToBounds:"), 1);
            }
        }

        if (options.AllowTransparentBackground)
        {
            var key = CreateNsString("drawsBackground");
            var noVal = SendBoolBox(GetClass("NSNumber"), Sel("numberWithBool:"), 0);
            if (key != IntPtr.Zero && noVal != IntPtr.Zero)
            {
                Send(_webView, Sel("setValue:forKey:"), noVal, key);
            }
        }

        var delegateClass = EnsureDelegateClass();
        if (delegateClass != IntPtr.Zero)
        {
            _delegate = Send(Send(delegateClass, Sel("alloc")), Sel("init"));
            if (_delegate != IntPtr.Zero)
            {
                Instances[_delegate] = new WeakReference<MacWebViewInstance>(this);
                Send(_webView, Sel("setNavigationDelegate:"), _delegate);
                Send(_webView, Sel("setUIDelegate:"), _delegate);
            }
        }

        // Parent attachment is handled by Avalonia NativeControlHost using NativeHandle;
        // parentNativeHandle (the Avalonia holder NSView) is configured above for clipping.

        if (options.InitialUrl is { } initialUrl)
        {
            Navigate(initialUrl);
        }
    }

    public IntPtr NativeHandle => _webView;

    public event EventHandler<WebViewNavigationStartingEventArgs>? NavigationStarting;
    public event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<WebViewExternalLinkEventArgs>? ExternalLinkRequested;

    public void Navigate(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (_disposed || _webView == IntPtr.Zero)
        {
            return;
        }
        var nsString = CreateNsString(uri.AbsoluteUri);
        if (nsString == IntPtr.Zero)
        {
            return;
        }
        var nsUrl = Send(GetClass("NSURL"), Sel("URLWithString:"), nsString);
        if (nsUrl == IntPtr.Zero)
        {
            return;
        }
        var request = Send(GetClass("NSURLRequest"), Sel("requestWithURL:"), nsUrl);
        if (request == IntPtr.Zero)
        {
            return;
        }
        _ = Send(_webView, Sel("loadRequest:"), request);
    }

    public void Reload()
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        _ = Send(_webView, Sel("reload"));
    }

    public void GoBack()
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        _ = Send(_webView, Sel("goBack"));
    }

    public void GoForward()
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        _ = Send(_webView, Sel("goForward"));
    }

    public void SetBounds(double x, double y, double width, double height)
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        var w = Math.Max(0, width);
        var h = Math.Max(0, height);
        SendRect(_webView, Sel("setFrame:"), new CgRect(x, y, w, h));
    }

    public void SetVisible(bool visible)
    {
        if (_disposed || _webView == IntPtr.Zero) return;
        SendBoolArg(_webView, Sel("setHidden:"), visible ? (byte)0 : (byte)1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var webView = _webView;
        var del = _delegate;
        _webView = IntPtr.Zero;
        _delegate = IntPtr.Zero;

        if (del != IntPtr.Zero)
        {
            Instances.TryRemove(del, out _);
        }

        if (webView != IntPtr.Zero)
        {
            SendVoid(webView, Sel("stopLoading"));
            Send(webView, Sel("setNavigationDelegate:"), IntPtr.Zero);
            Send(webView, Sel("setUIDelegate:"), IntPtr.Zero);
            SendVoid(webView, Sel("removeFromSuperview"));
            SendVoid(webView, Sel("release"));
        }

        if (del != IntPtr.Zero)
        {
            SendVoid(del, Sel("release"));
        }
    }

    private static IntPtr EnsureDelegateClass()
    {
        if (s_delegateClass != IntPtr.Zero)
        {
            return s_delegateClass;
        }
        lock (DelegateClassGate)
        {
            if (s_delegateClass != IntPtr.Zero)
            {
                return s_delegateClass;
            }
            var existing = GetClass(DelegateClassName);
            if (existing != IntPtr.Zero)
            {
                s_delegateClass = existing;
                return existing;
            }
            var nsObject = GetClass("NSObject");
            if (nsObject == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            var cls = AllocateClassPair(nsObject, DelegateClassName, 0);
            if (cls == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }

            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void> decidePolicy = &OnDecidePolicyForNavigationAction;
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void> didFinish = &OnDidFinishNavigation;
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void> didFail = &OnDidFailNavigation;
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr> createWebView = &OnCreateWebView;

            _ = AddMethod(cls, Sel("webView:decidePolicyForNavigationAction:decisionHandler:"), (IntPtr)decidePolicy, "v@:@@@");
            _ = AddMethod(cls, Sel("webView:didFinishNavigation:"), (IntPtr)didFinish, "v@:@@");
            _ = AddMethod(cls, Sel("webView:didFailNavigation:withError:"), (IntPtr)didFail, "v@:@@@");
            _ = AddMethod(cls, Sel("webView:didFailProvisionalNavigation:withError:"), (IntPtr)didFail, "v@:@@@");
            _ = AddMethod(cls, Sel("webView:createWebViewWithConfiguration:forNavigationAction:windowFeatures:"), (IntPtr)createWebView, "@@:@@@@");

            RegisterClassPair(cls);
            s_delegateClass = cls;
            return cls;
        }
    }

    private static bool TryGetInstance(IntPtr self, out MacWebViewInstance? instance)
    {
        if (Instances.TryGetValue(self, out var weak) && weak.TryGetTarget(out instance) && !instance._disposed)
        {
            return true;
        }
        instance = null;
        return false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDecidePolicyForNavigationAction(
        IntPtr self,
        IntPtr sel,
        IntPtr webView,
        IntPtr navigationAction,
        IntPtr decisionHandler)
    {
        _ = sel;
        _ = webView;
        var policy = WkNavigationActionPolicyAllow;
        try
        {
            if (TryGetInstance(self, out var instance) && instance is not null && navigationAction != IntPtr.Zero)
            {
                var uri = ExtractNavigationActionUri(navigationAction);
                var targetFrame = Send(navigationAction, Sel("targetFrame"));
                if (targetFrame == IntPtr.Zero)
                {
                    // target="_blank" or new-window request: always deny in-place and delegate externally.
                    policy = WkNavigationActionPolicyCancel;
                    if (uri is not null)
                    {
                        instance.ExternalLinkRequested?.Invoke(instance, new WebViewExternalLinkEventArgs(uri));
                    }
                }
                else if (uri is not null)
                {
                    var isMainFrame = SendBool(targetFrame, Sel("isMainFrame")) != 0;
                    var args = new WebViewNavigationStartingEventArgs(uri, isMainFrame);
                    instance.NavigationStarting?.Invoke(instance, args);
                    if (args.Cancel)
                    {
                        policy = WkNavigationActionPolicyCancel;
                    }
                }
            }
        }
        catch (Exception)
        {
            policy = WkNavigationActionPolicyCancel;
        }
        finally
        {
            InvokeDecisionHandler(decisionHandler, policy);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDidFinishNavigation(IntPtr self, IntPtr sel, IntPtr webView, IntPtr navigation)
    {
        _ = sel;
        _ = navigation;
        try
        {
            if (!TryGetInstance(self, out var instance) || instance is null || webView == IntPtr.Zero)
            {
                return;
            }
            var uri = ReadWebViewUri(webView);
            var title = ReadNsString(Send(webView, Sel("title")));
            var canGoBack = SendBool(webView, Sel("canGoBack")) != 0;
            var canGoForward = SendBool(webView, Sel("canGoForward")) != 0;
            instance.NavigationCompleted?.Invoke(
                instance,
                new WebViewNavigationCompletedEventArgs(uri, isSuccess: true, title: title, canGoBack: canGoBack, canGoForward: canGoForward));
        }
        catch (Exception)
        {
            // Never propagate managed exceptions across Objective-C boundaries.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDidFailNavigation(IntPtr self, IntPtr sel, IntPtr webView, IntPtr navigation, IntPtr error)
    {
        _ = sel;
        _ = navigation;
        try
        {
            if (!TryGetInstance(self, out var instance) || instance is null || webView == IntPtr.Zero)
            {
                return;
            }
            var code = error != IntPtr.Zero ? SendNint(error, Sel("code")) : 0;
            if (code == NsUrlErrorCancelled)
            {
                // Cancelled by policy decision or superseded navigation: not a load error card.
                return;
            }
            var description = error != IntPtr.Zero ? ReadNsString(Send(error, Sel("localizedDescription"))) : null;
            var uri = ReadWebViewUri(webView);
            var canGoBack = SendBool(webView, Sel("canGoBack")) != 0;
            var canGoForward = SendBool(webView, Sel("canGoForward")) != 0;
            instance.NavigationCompleted?.Invoke(
                instance,
                new WebViewNavigationCompletedEventArgs(
                    uri,
                    isSuccess: false,
                    errorMessage: description ?? "Navigation failed.",
                    errorCode: (int)code,
                    canGoBack: canGoBack,
                    canGoForward: canGoForward));
        }
        catch (Exception)
        {
            // Never propagate managed exceptions across Objective-C boundaries.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static IntPtr OnCreateWebView(
        IntPtr self,
        IntPtr sel,
        IntPtr webView,
        IntPtr configuration,
        IntPtr navigationAction,
        IntPtr windowFeatures)
    {
        _ = sel;
        _ = webView;
        _ = configuration;
        _ = windowFeatures;
        try
        {
            if (TryGetInstance(self, out var instance) && instance is not null && navigationAction != IntPtr.Zero)
            {
                if (ExtractNavigationActionUri(navigationAction) is { } uri)
                {
                    instance.ExternalLinkRequested?.Invoke(instance, new WebViewExternalLinkEventArgs(uri));
                }
            }
        }
        catch (Exception)
        {
            // Never propagate managed exceptions across Objective-C boundaries.
        }
        return IntPtr.Zero;
    }

    private static void InvokeDecisionHandler(IntPtr block, nint policy)
    {
        if (block == IntPtr.Zero)
        {
            return;
        }
        // Apple 64-bit Clang Block ABI: { void* isa (0); int flags (8); int reserved (12); void (*invoke)(void*, ...) (16); }
        var invokePtr = *(IntPtr*)((byte*)block + 16);
        if (invokePtr == IntPtr.Zero)
        {
            return;
        }
        var invoke = (delegate* unmanaged[Cdecl]<IntPtr, nint, void>)invokePtr;
        invoke(block, policy);
    }

    private static Uri? ExtractNavigationActionUri(IntPtr navigationAction)
    {
        var request = Send(navigationAction, Sel("request"));
        if (request == IntPtr.Zero) return null;
        var nsUrl = Send(request, Sel("URL"));
        if (nsUrl == IntPtr.Zero) return null;
        var text = ReadNsString(Send(nsUrl, Sel("absoluteString")));
        return !string.IsNullOrWhiteSpace(text) && Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri : null;
    }

    private static Uri? ReadWebViewUri(IntPtr webView)
    {
        var nsUrl = Send(webView, Sel("URL"));
        if (nsUrl == IntPtr.Zero) return null;
        var text = ReadNsString(Send(nsUrl, Sel("absoluteString")));
        return !string.IsNullOrWhiteSpace(text) && Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri : null;
    }

    private static IntPtr CreateNsString(string value)
    {
        var nsStringClass = GetClass("NSString");
        if (nsStringClass == IntPtr.Zero) return IntPtr.Zero;
        return SendUtf8(nsStringClass, Sel("stringWithUTF8String:"), value);
    }

    private static string? ReadNsString(IntPtr nsString)
    {
        if (nsString == IntPtr.Zero) return null;
        var utf8Ptr = Send(nsString, Sel("UTF8String"));
        return utf8Ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(utf8Ptr);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct CgRect(double x, double y, double width, double height)
    {
        public readonly double X = x;
        public readonly double Y = y;
        public readonly double Width = width;
        public readonly double Height = height;
    }

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C runtime C API taking UTF-8 strings.")]
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C runtime C API taking UTF-8 strings.")]
    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C runtime C API taking UTF-8 strings.")]
    [DllImport(ObjC, EntryPoint = "objc_allocateClassPair")]
    private static extern IntPtr AllocateClassPair(IntPtr superclass, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nuint extraBytes);

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C runtime C API taking UTF-8 strings.")]
    [DllImport(ObjC, EntryPoint = "class_addMethod")]
    private static extern byte AddMethod(IntPtr cls, IntPtr name, IntPtr imp, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);

    [DllImport(ObjC, EntryPoint = "objc_registerClassPair")]
    private static extern void RegisterClassPair(IntPtr cls);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendInitWithFrameAndConfig(IntPtr receiver, IntPtr selector, CgRect frame, IntPtr config);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendRect(IntPtr receiver, IntPtr selector, CgRect rect);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendBoolArg(IntPtr receiver, IntPtr selector, byte argument);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendBoolBox(IntPtr receiver, IntPtr selector, byte argument);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendNuintArg(IntPtr receiver, IntPtr selector, nuint argument);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBool(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBoolPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern nint SendNint(IntPtr receiver, IntPtr selector);

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C stringWithUTF8String: takes UTF-8 C string.")]
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendUtf8(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
}
