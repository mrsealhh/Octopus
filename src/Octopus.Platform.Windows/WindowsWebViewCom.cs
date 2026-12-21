using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Octopus.Platform.Windows;

/// <summary>
/// AOT-safe raw COM vtable definitions and unmanaged callback helpers for Microsoft Edge WebView2.
/// All IIDs and vtable slot offsets match the official <c>WebView2.h</c> (SDK 1.0.3240.44) ABI directly,
/// requiring zero <c>[ComImport]</c> reflection or managed WinForms/WPF wrappers.
/// </summary>
internal static unsafe class WindowsWebViewCom
{
    internal const int SOk = 0;
    internal const int ENoInterface = unchecked((int)0x80004002);
    internal const int WebErrorStatusOperationCanceled = 14;

    internal static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    internal static readonly Guid IidICoreWebView2Controller2 = new("c979903e-d4ca-4228-92eb-47ee3fa96eab");

    internal static readonly Guid IidCreateEnvironmentCompletedHandler = new("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d");
    internal static readonly Guid IidCreateControllerCompletedHandler = new("6c4819f3-c9b7-4260-8127-c9f5bde7f68c");
    internal static readonly Guid IidNavigationStartingEventHandler = new("9adbe429-f36d-432b-9ddc-f8881fbd76e3");
    internal static readonly Guid IidNavigationCompletedEventHandler = new("d33a35bf-1c49-4f98-93ab-006e0533fe1c");
    internal static readonly Guid IidNewWindowRequestedEventHandler = new("d4c185fe-c81c-4989-97af-2d3fa7ab5651");

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CoreWebView2Color
    {
        public byte A;
        public byte R;
        public byte G;
        public byte B;
    }

    // Standard IUnknown helpers (slots 0..2).
    internal static int QueryInterface(IntPtr comObject, in Guid iid, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (comObject == IntPtr.Zero) return ENoInterface;
        var vtable = *(void***)comObject;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtable[0];
        var localIid = iid;
        IntPtr localResult;
        var hr = fn(comObject, &localIid, &localResult);
        result = localResult;
        return hr;
    }

    internal static uint AddRef(IntPtr comObject)
    {
        if (comObject == IntPtr.Zero) return 0;
        var vtable = *(void***)comObject;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[1];
        return fn(comObject);
    }

    internal static uint Release(IntPtr comObject)
    {
        if (comObject == IntPtr.Zero) return 0;
        var vtable = *(void***)comObject;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
        return fn(comObject);
    }

    // ICoreWebView2Environment (slots 3..7).
    internal static int EnvironmentCreateController(IntPtr env, IntPtr parentHwnd, IntPtr completedHandler)
    {
        var vtable = *(void***)env;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)vtable[3];
        return fn(env, parentHwnd, completedHandler);
    }

    // ICoreWebView2Controller (slots 3..25).
    internal static int ControllerPutIsVisible(IntPtr controller, bool visible)
    {
        var vtable = *(void***)controller;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtable[4];
        return fn(controller, visible ? 1 : 0);
    }

    internal static int ControllerPutBounds(IntPtr controller, WinRect bounds)
    {
        var vtable = *(void***)controller;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, WinRect, int>)vtable[6];
        return fn(controller, bounds);
    }

    internal static int ControllerNotifyParentWindowPositionChanged(IntPtr controller)
    {
        var vtable = *(void***)controller;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[23];
        return fn(controller);
    }

    internal static int ControllerClose(IntPtr controller)
    {
        var vtable = *(void***)controller;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[24];
        return fn(controller);
    }

    internal static int ControllerGetCoreWebView2(IntPtr controller, out IntPtr webView)
    {
        var vtable = *(void***)controller;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[25];
        IntPtr ptr;
        var hr = fn(controller, &ptr);
        webView = ptr;
        return hr;
    }

    // ICoreWebView2Controller2 inherits ICoreWebView2Controller: slot 26 = get_DefaultBackgroundColor, 27 = put_DefaultBackgroundColor.
    internal static int Controller2PutDefaultBackgroundColor(IntPtr controller2, CoreWebView2Color color)
    {
        var vtable = *(void***)controller2;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, CoreWebView2Color, int>)vtable[27];
        return fn(controller2, color);
    }

    // ICoreWebView2Settings (slots 3..20).
    internal static int SettingsPutIsStatusBarEnabled(IntPtr settings, bool enabled)
    {
        var vtable = *(void***)settings;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtable[10];
        return fn(settings, enabled ? 1 : 0);
    }

    internal static int SettingsPutAreDevToolsEnabled(IntPtr settings, bool enabled)
    {
        var vtable = *(void***)settings;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtable[12];
        return fn(settings, enabled ? 1 : 0);
    }

    internal static int SettingsPutIsBuiltInErrorPageEnabled(IntPtr settings, bool enabled)
    {
        var vtable = *(void***)settings;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtable[20];
        return fn(settings, enabled ? 1 : 0);
    }

    // ICoreWebView2 (slots 3..60).
    internal static int WebViewGetSettings(IntPtr webView, out IntPtr settings)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[3];
        IntPtr ptr;
        var hr = fn(webView, &ptr);
        settings = ptr;
        return hr;
    }

    internal static string? WebViewGetSource(IntPtr webView)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[4];
        IntPtr strPtr;
        return fn(webView, &strPtr) == SOk ? ReadAndFreeCoTaskMemString(strPtr) : null;
    }

    internal static int WebViewNavigate(IntPtr webView, string uri)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, char*, int>)vtable[5];
        fixed (char* ptr = uri)
        {
            return fn(webView, ptr);
        }
    }

    internal static int WebViewAddNavigationStarting(IntPtr webView, IntPtr handler, out long token)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)vtable[7];
        long t;
        var hr = fn(webView, handler, &t);
        token = t;
        return hr;
    }

    internal static int WebViewRemoveNavigationStarting(IntPtr webView, long token)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtable[8];
        return fn(webView, token);
    }

    internal static int WebViewAddNavigationCompleted(IntPtr webView, IntPtr handler, out long token)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)vtable[15];
        long t;
        var hr = fn(webView, handler, &t);
        token = t;
        return hr;
    }

    internal static int WebViewRemoveNavigationCompleted(IntPtr webView, long token)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtable[16];
        return fn(webView, token);
    }

    internal static int WebViewAddFrameNavigationStarting(IntPtr webView, IntPtr handler, out long token)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)vtable[17];
        long t;
        var hr = fn(webView, handler, &t);
        token = t;
        return hr;
    }

    internal static int WebViewRemoveFrameNavigationStarting(IntPtr webView, long token)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtable[18];
        return fn(webView, token);
    }

    internal static int WebViewReload(IntPtr webView)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[31];
        return fn(webView);
    }

    internal static bool WebViewGetCanGoBack(IntPtr webView)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtable[38];
        int value;
        return fn(webView, &value) == SOk && value != 0;
    }

    internal static bool WebViewGetCanGoForward(IntPtr webView)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtable[39];
        int value;
        return fn(webView, &value) == SOk && value != 0;
    }

    internal static int WebViewGoBack(IntPtr webView)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[40];
        return fn(webView);
    }

    internal static int WebViewGoForward(IntPtr webView)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtable[41];
        return fn(webView);
    }

    internal static int WebViewAddNewWindowRequested(IntPtr webView, IntPtr handler, out long token)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)vtable[44];
        long t;
        var hr = fn(webView, handler, &t);
        token = t;
        return hr;
    }

    internal static int WebViewRemoveNewWindowRequested(IntPtr webView, long token)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtable[45];
        return fn(webView, token);
    }

    internal static string? WebViewGetDocumentTitle(IntPtr webView)
    {
        var vtable = *(void***)webView;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[48];
        IntPtr strPtr;
        return fn(webView, &strPtr) == SOk ? ReadAndFreeCoTaskMemString(strPtr) : null;
    }

    // ICoreWebView2NavigationStartingEventArgs (slots 3..9).
    internal static string? NavStartingGetUri(IntPtr args)
    {
        var vtable = *(void***)args;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[3];
        IntPtr strPtr;
        return fn(args, &strPtr) == SOk ? ReadAndFreeCoTaskMemString(strPtr) : null;
    }

    internal static int NavStartingPutCancel(IntPtr args, bool cancel)
    {
        var vtable = *(void***)args;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtable[8];
        return fn(args, cancel ? 1 : 0);
    }

    // ICoreWebView2NavigationCompletedEventArgs (slots 3..5).
    internal static bool NavCompletedGetIsSuccess(IntPtr args)
    {
        var vtable = *(void***)args;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtable[3];
        int value;
        return fn(args, &value) == SOk && value != 0;
    }

    internal static int NavCompletedGetWebErrorStatus(IntPtr args)
    {
        var vtable = *(void***)args;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtable[4];
        int status;
        return fn(args, &status) == SOk ? status : 0;
    }

    // ICoreWebView2NewWindowRequestedEventArgs (slots 3..10).
    internal static string? NewWindowGetUri(IntPtr args)
    {
        var vtable = *(void***)args;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)vtable[3];
        IntPtr strPtr;
        return fn(args, &strPtr) == SOk ? ReadAndFreeCoTaskMemString(strPtr) : null;
    }

    internal static int NewWindowPutHandled(IntPtr args, bool handled)
    {
        var vtable = *(void***)args;
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtable[6];
        return fn(args, handled ? 1 : 0);
    }

    internal static string? ReadAndFreeCoTaskMemString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return null;
        try
        {
            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    internal static bool IsCancelledNavigationStatus(int webErrorStatus) =>
        webErrorStatus == WebErrorStatusOperationCanceled;

    internal static string FormatWebErrorStatus(int webErrorStatus) => webErrorStatus switch
    {
        1 => "Certificate common name is incorrect.",
        2 => "Certificate has expired.",
        3 => "Client certificate contains errors.",
        4 => "Certificate has been revoked.",
        5 => "Certificate is invalid.",
        6 => "Server is unreachable.",
        7 => "Connection timed out.",
        8 => "Invalid HTTP server response.",
        9 => "Connection was aborted.",
        10 => "Connection was reset.",
        11 => "Network disconnected.",
        12 => "Could not connect to the server.",
        13 => "Host name could not be resolved.",
        14 => "Navigation was canceled.",
        15 => "Redirect failed.",
        16 => "Unexpected error during navigation.",
        17 => "Authentication credentials are required.",
        18 => "Proxy authentication credentials are required.",
        _ => $"Navigation failed (WebView2 error {webErrorStatus}).",
    };

    /// <summary>
    /// Allocates a minimal, NativeAOT-safe COM callback object implementing <c>IUnknown</c> + a single
    /// <c>Invoke(IntPtr arg1, IntPtr arg2)</c> slot (matching every WebView2 completed/event handler ABI).
    /// Returns a COM pointer with ref-count 1; the caller must <see cref="Release"/> its own reference after
    /// handing it to WebView2.
    /// </summary>
    internal static IntPtr CreateCallback(in Guid expectedIid, Action<IntPtr, IntPtr> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var obj = (ComCallbackObject*)NativeMemory.AllocZeroed((nuint)sizeof(ComCallbackObject));
        obj->Vtable = ComCallbackVtable.Pointer;
        obj->RefCount = 1;
        obj->ExpectedIid = expectedIid;
        obj->Handle = GCHandle.ToIntPtr(GCHandle.Alloc(callback));
        return (IntPtr)obj;
    }

    /// <summary>
    /// Allocates a WebView2 completion handler whose first Invoke parameter is an <c>HRESULT</c> (int)
    /// and second parameter is a COM pointer (<c>ICoreWebView2Environment*</c> or <c>ICoreWebView2Controller*</c>).
    /// </summary>
    internal static IntPtr CreateHResultCallback(in Guid expectedIid, Action<int, IntPtr> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var obj = (ComCallbackObject*)NativeMemory.AllocZeroed((nuint)sizeof(ComCallbackObject));
        obj->Vtable = ComHResultCallbackVtable.Pointer;
        obj->RefCount = 1;
        obj->ExpectedIid = expectedIid;
        obj->Handle = GCHandle.ToIntPtr(GCHandle.Alloc(callback));
        return (IntPtr)obj;
    }

    internal static int InvokeCallback(IntPtr comCallback, IntPtr arg1, IntPtr arg2)
    {
        var vtable = *(void***)comCallback;
        var invoke = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)vtable[3];
        return invoke(comCallback, arg1, arg2);
    }

    internal static int InvokeHResultCallback(IntPtr comCallback, int errorCode, IntPtr comResult)
    {
        var vtable = *(void***)comCallback;
        var invoke = (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int>)vtable[3];
        return invoke(comCallback, errorCode, comResult);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComCallbackObject
    {
        public void** Vtable;
        public int RefCount;
        public Guid ExpectedIid;
        public IntPtr Handle;
    }

    private static class ComCallbackVtable
    {
        public static readonly void** Pointer = Allocate();

        private static void** Allocate()
        {
            var vt = (void**)NativeMemory.Alloc((nuint)(4 * sizeof(void*)));
            delegate* unmanaged[Stdcall]<ComCallbackObject*, Guid*, IntPtr*, int> qi = &QueryInterfaceImpl;
            delegate* unmanaged[Stdcall]<ComCallbackObject*, uint> addRef = &AddRefImpl;
            delegate* unmanaged[Stdcall]<ComCallbackObject*, uint> release = &ReleaseImpl;
            delegate* unmanaged[Stdcall]<ComCallbackObject*, IntPtr, IntPtr, int> invoke = &InvokePointerPairImpl;
            vt[0] = qi;
            vt[1] = addRef;
            vt[2] = release;
            vt[3] = invoke;
            return vt;
        }
    }

    private static class ComHResultCallbackVtable
    {
        public static readonly void** Pointer = Allocate();

        private static void** Allocate()
        {
            var vt = (void**)NativeMemory.Alloc((nuint)(4 * sizeof(void*)));
            delegate* unmanaged[Stdcall]<ComCallbackObject*, Guid*, IntPtr*, int> qi = &QueryInterfaceImpl;
            delegate* unmanaged[Stdcall]<ComCallbackObject*, uint> addRef = &AddRefImpl;
            delegate* unmanaged[Stdcall]<ComCallbackObject*, uint> release = &ReleaseImpl;
            delegate* unmanaged[Stdcall]<ComCallbackObject*, int, IntPtr, int> invoke = &InvokeHResultImpl;
            vt[0] = qi;
            vt[1] = addRef;
            vt[2] = release;
            vt[3] = invoke;
            return vt;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int QueryInterfaceImpl(ComCallbackObject* self, Guid* riid, IntPtr* ppvObject)
    {
        if (ppvObject is null) return unchecked((int)0x80004003); // E_POINTER
        if (riid is null)
        {
            *ppvObject = IntPtr.Zero;
            return ENoInterface;
        }
        var requested = *riid;
        if (requested == IidIUnknown || requested == self->ExpectedIid)
        {
            Interlocked.Increment(ref self->RefCount);
            *ppvObject = (IntPtr)self;
            return SOk;
        }
        *ppvObject = IntPtr.Zero;
        return ENoInterface;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint AddRefImpl(ComCallbackObject* self) =>
        (uint)Interlocked.Increment(ref self->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ReleaseImpl(ComCallbackObject* self)
    {
        var remaining = Interlocked.Decrement(ref self->RefCount);
        if (remaining == 0)
        {
            if (self->Handle != IntPtr.Zero)
            {
                var gcHandle = GCHandle.FromIntPtr(self->Handle);
                self->Handle = IntPtr.Zero;
                gcHandle.Free();
            }
            NativeMemory.Free(self);
        }
        return (uint)Math.Max(0, remaining);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int InvokePointerPairImpl(ComCallbackObject* self, IntPtr arg1, IntPtr arg2)
    {
        try
        {
            if (self->Handle != IntPtr.Zero
                && GCHandle.FromIntPtr(self->Handle).Target is Action<IntPtr, IntPtr> callback)
            {
                callback(arg1, arg2);
            }
        }
        catch (Exception)
        {
            // Never allow managed exceptions to unwind across a native COM boundary.
        }
        return SOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int InvokeHResultImpl(ComCallbackObject* self, int errorCode, IntPtr comResult)
    {
        try
        {
            if (self->Handle != IntPtr.Zero
                && GCHandle.FromIntPtr(self->Handle).Target is Action<int, IntPtr> callback)
            {
                callback(errorCode, comResult);
            }
        }
        catch (Exception)
        {
            // Never allow managed exceptions to unwind across a native COM boundary.
        }
        return SOk;
    }
}
