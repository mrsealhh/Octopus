using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Sends macOS Notification Center alerts. When running inside a packaged <c>.app</c> bundle, uses Apple's native
/// <c>UserNotifications.framework</c> (<c>UNUserNotificationCenter</c>) via AOT-safe Objective-C runtime P/Invoke so
/// banners carry Octopus's own icon and identity and clicking them activates Octopus and navigates to the target item.
/// Outside an <c>.app</c> bundle (for example bare <c>dotnet run</c>), falls back to <c>/usr/bin/osascript</c> because
/// <c>UNUserNotificationCenter.currentNotificationCenter</c> aborts processes without a bundle identifier (#349).
/// </summary>
public sealed unsafe class MacSystemNotificationService : ISystemNotificationService
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";
    private const string UserNotificationsFrameworkPath = "/System/Library/Frameworks/UserNotifications.framework/UserNotifications";
    private const string DelegateClassName = "OctopusUNUserNotificationCenterDelegate";
    private const string ActionIdUserInfoKey = "octopusActionId";
    private const string DismissActionIdentifier = "com.apple.UNNotificationDismissActionIdentifier";

    private const nuint UnAuthorizationOptionSound = 1 << 1;
    private const nuint UnAuthorizationOptionAlert = 1 << 2;
    private const nuint UnNotificationPresentationOptionSound = 1 << 1;
    private const nuint UnNotificationPresentationOptionList = 1 << 3;
    private const nuint UnNotificationPresentationOptionBanner = 1 << 4;
    private const int BlockIsGlobal = 1 << 28;
    private const int MaxPendingNotifications = 16;

    private const string ScriptWithSound =
        "on run argv\n" +
        "display notification (item 2 of argv) with title (item 1 of argv) sound name \"default\"\n" +
        "end run";

    private const string ScriptSilent =
        "on run argv\n" +
        "display notification (item 2 of argv) with title (item 1 of argv)\n" +
        "end run";

    private static readonly object StaticGate = new();
    private static readonly ConcurrentDictionary<IntPtr, WeakReference<MacSystemNotificationService>> DelegateInstances = new();
    private static readonly Lazy<bool> NativeSupported = new(CheckNativeUserNotificationsAvailable);

    private static IntPtr s_delegateClass;
    private static IntPtr s_authBlock;
    private static IntPtr s_mainDispatchQueue;
    private static WeakReference<MacSystemNotificationService>? s_authService;

    private readonly object _gate = new();
    private readonly Queue<PendingNotification> _pending = new();
    private IntPtr _delegate;
    private bool _nativeInitialized;
    private AuthState _authState;

    public event EventHandler<string?>? Activated;

    public void Initialize()
    {
        if (!NativeSupported.Value)
        {
            return;
        }
        _ = EnsureNativeInitialized();
    }

    public void Send(string title, string body, bool playSound = true, string? actionId = null)
    {
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body)) return;

        if (NativeSupported.Value && TrySendNative(title, body, playSound, actionId))
        {
            return;
        }

        SendViaOsascript(title, body, playSound);
    }

    internal static bool IsValidAppBundle(string? bundleIdentifier, string? bundlePath) =>
        !string.IsNullOrWhiteSpace(bundleIdentifier)
        && !string.IsNullOrWhiteSpace(bundlePath)
        && bundlePath.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase);

    internal static ProcessStartInfo BuildStartInfo(string title, string body, bool playSound)
    {
        var psi = new ProcessStartInfo("/usr/bin/osascript")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(playSound ? ScriptWithSound : ScriptSilent);
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(title ?? "");
        psi.ArgumentList.Add(body ?? "");
        return psi;
    }

    private static void SendViaOsascript(string title, string body, bool playSound)
    {
        try
        {
            var psi = BuildStartInfo(title, body, playSound);
            using var process = Process.Start(psi);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // Never disrupt the desktop UI if osascript is unavailable or blocked.
        }
    }

    private bool TrySendNative(string title, string body, bool playSound, string? actionId)
    {
        if (!EnsureNativeInitialized())
        {
            return false;
        }

        var authBlock = EnsureAuthBlock();
        if (authBlock == IntPtr.Zero)
        {
            return false;
        }

        var alreadyGranted = false;
        var shouldRequestAuth = false;
        lock (_gate)
        {
            if (_authState == AuthState.Granted)
            {
                alreadyGranted = true;
            }
            else
            {
                while (_pending.Count >= MaxPendingNotifications)
                {
                    _pending.Dequeue();
                }
                _pending.Enqueue(new PendingNotification(title, body, playSound, actionId));

                if (_authState == AuthState.Idle)
                {
                    _authState = AuthState.Requesting;
                    shouldRequestAuth = true;
                }
            }
        }

        if (alreadyGranted)
        {
            PostNativeNotification(title, body, playSound, actionId);
            return true;
        }

        if (shouldRequestAuth)
        {
            s_authService = new WeakReference<MacSystemNotificationService>(this);
            var pool = AutoreleasePoolPush();
            try
            {
                var center = GetCurrentNotificationCenter();
                if (center == IntPtr.Zero)
                {
                    ResetAuthStateAfterFailure();
                    return false;
                }
                SendVoidNuintPtr(
                    center,
                    Sel("requestAuthorizationWithOptions:completionHandler:"),
                    UnAuthorizationOptionAlert | UnAuthorizationOptionSound,
                    authBlock);
            }
            finally
            {
                AutoreleasePoolPop(pool);
            }
        }

        return true;
    }

    private void ResetAuthStateAfterFailure()
    {
        lock (_gate)
        {
            _authState = AuthState.Idle;
            _pending.Clear();
        }
    }

    private void HandleAuthorizationResult(bool granted)
    {
        List<PendingNotification>? toDeliver = null;
        lock (_gate)
        {
            if (granted)
            {
                _authState = AuthState.Granted;
                if (_pending.Count > 0)
                {
                    toDeliver = new List<PendingNotification>(_pending);
                    _pending.Clear();
                }
            }
            else
            {
                _authState = AuthState.Idle;
                _pending.Clear();
            }
        }

        if (toDeliver is null)
        {
            return;
        }

        foreach (var item in toDeliver)
        {
            PostNativeNotification(item.Title, item.Body, item.PlaySound, item.ActionId);
        }
    }

    private bool EnsureNativeInitialized()
    {
        lock (_gate)
        {
            if (_nativeInitialized)
            {
                return true;
            }

            var pool = AutoreleasePoolPush();
            try
            {
                var center = GetCurrentNotificationCenter();
                if (center == IntPtr.Zero)
                {
                    return false;
                }

                if (_delegate == IntPtr.Zero)
                {
                    var delegateClass = EnsureDelegateClass();
                    if (delegateClass != IntPtr.Zero)
                    {
                        var del = Send(Send(delegateClass, Sel("alloc")), Sel("init"));
                        if (del != IntPtr.Zero)
                        {
                            _delegate = del;
                            DelegateInstances[del] = new WeakReference<MacSystemNotificationService>(this);
                            SendVoid(center, Sel("setDelegate:"), del);
                        }
                    }
                }

                _nativeInitialized = true;
                return true;
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                return false;
            }
            finally
            {
                AutoreleasePoolPop(pool);
            }
        }
    }

    private static void PostNativeNotification(string title, string body, bool playSound, string? actionId)
    {
        var pool = AutoreleasePoolPush();
        try
        {
            var center = GetCurrentNotificationCenter();
            var contentClass = GetClass("UNMutableNotificationContent");
            var requestClass = GetClass("UNNotificationRequest");
            if (center == IntPtr.Zero || contentClass == IntPtr.Zero || requestClass == IntPtr.Zero)
            {
                return;
            }

            var content = Send(Send(contentClass, Sel("alloc")), Sel("init"));
            if (content == IntPtr.Zero)
            {
                return;
            }

            try
            {
                var nsTitle = CreateNsString(title ?? string.Empty);
                if (nsTitle != IntPtr.Zero)
                {
                    SendVoid(content, Sel("setTitle:"), nsTitle);
                }

                var nsBody = CreateNsString(body ?? string.Empty);
                if (nsBody != IntPtr.Zero)
                {
                    SendVoid(content, Sel("setBody:"), nsBody);
                }

                if (playSound)
                {
                    var soundClass = GetClass("UNNotificationSound");
                    if (soundClass != IntPtr.Zero)
                    {
                        var sound = Send(soundClass, Sel("defaultSound"));
                        if (sound != IntPtr.Zero)
                        {
                            SendVoid(content, Sel("setSound:"), sound);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(actionId))
                {
                    var key = CreateNsString(ActionIdUserInfoKey);
                    var val = CreateNsString(actionId);
                    var dictClass = GetClass("NSDictionary");
                    if (key != IntPtr.Zero && val != IntPtr.Zero && dictClass != IntPtr.Zero)
                    {
                        var dict = Send(dictClass, Sel("dictionaryWithObject:forKey:"), val, key);
                        if (dict != IntPtr.Zero)
                        {
                            SendVoid(content, Sel("setUserInfo:"), dict);
                        }
                    }
                }

                var identifier = CreateNsString(Guid.NewGuid().ToString("N"));
                if (identifier == IntPtr.Zero)
                {
                    return;
                }

                var request = Send(
                    requestClass,
                    Sel("requestWithIdentifier:content:trigger:"),
                    identifier,
                    content,
                    IntPtr.Zero);
                if (request != IntPtr.Zero)
                {
                    SendVoid(center, Sel("addNotificationRequest:withCompletionHandler:"), request, IntPtr.Zero);
                }
            }
            finally
            {
                SendVoid(content, Sel("release"));
            }
        }
        finally
        {
            AutoreleasePoolPop(pool);
        }
    }

    internal static bool AreUserNotificationsClassesLoaded()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }
        _ = NativeLibrary.TryLoad(UserNotificationsFrameworkPath, out _);
        return GetClass("UNUserNotificationCenter") != IntPtr.Zero
            && GetClass("UNMutableNotificationContent") != IntPtr.Zero
            && GetClass("UNNotificationRequest") != IntPtr.Zero
            && GetClass("UNNotificationSound") != IntPtr.Zero;
    }

    private static bool CheckNativeUserNotificationsAvailable()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        try
        {
            var pool = AutoreleasePoolPush();
            try
            {
                var bundleClass = GetClass("NSBundle");
                if (bundleClass == IntPtr.Zero)
                {
                    return false;
                }

                var mainBundle = Send(bundleClass, Sel("mainBundle"));
                if (mainBundle == IntPtr.Zero)
                {
                    return false;
                }

                var bundleId = ReadNsString(Send(mainBundle, Sel("bundleIdentifier")));
                var bundlePath = ReadNsString(Send(mainBundle, Sel("bundlePath")));
                if (!IsValidAppBundle(bundleId, bundlePath))
                {
                    return false;
                }

                return AreUserNotificationsClassesLoaded();
            }
            finally
            {
                AutoreleasePoolPop(pool);
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static IntPtr GetCurrentNotificationCenter()
    {
        var centerClass = GetClass("UNUserNotificationCenter");
        return centerClass == IntPtr.Zero ? IntPtr.Zero : Send(centerClass, Sel("currentNotificationCenter"));
    }

    internal static IntPtr EnsureDelegateClass()
    {
        if (s_delegateClass != IntPtr.Zero)
        {
            return s_delegateClass;
        }

        lock (StaticGate)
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

            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void> willPresent = &OnWillPresentNotification;
            delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void> didReceive = &OnDidReceiveNotificationResponse;

            _ = AddMethod(cls, Sel("userNotificationCenter:willPresentNotification:withCompletionHandler:"), (IntPtr)willPresent, "v@:@@@");
            _ = AddMethod(cls, Sel("userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:"), (IntPtr)didReceive, "v@:@@@");

            RegisterClassPair(cls);
            s_delegateClass = cls;
            return cls;
        }
    }

    internal static IntPtr EnsureAuthBlock()
    {
        if (s_authBlock != IntPtr.Zero)
        {
            return s_authBlock;
        }

        lock (StaticGate)
        {
            if (s_authBlock != IntPtr.Zero)
            {
                return s_authBlock;
            }

            if (!NativeLibrary.TryLoad(LibSystem, out var libSystem)
                || !NativeLibrary.TryGetExport(libSystem, "_NSConcreteGlobalBlock", out var globalBlockIsa))
            {
                return IntPtr.Zero;
            }

            if (NativeLibrary.TryGetExport(libSystem, "_dispatch_main_q", out var mainQueue))
            {
                s_mainDispatchQueue = mainQueue;
            }

            var descriptor = (BlockDescriptor*)NativeMemory.AllocZeroed((nuint)sizeof(BlockDescriptor));
            descriptor->Reserved = 0;
            descriptor->Size = (nuint)sizeof(BlockLiteral);

            var literal = (BlockLiteral*)NativeMemory.AllocZeroed((nuint)sizeof(BlockLiteral));
            literal->Isa = globalBlockIsa;
            literal->Flags = BlockIsGlobal;
            literal->Reserved = 0;
            literal->Invoke = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, byte, IntPtr, void>)&OnAuthorizationCompleted;
            literal->Descriptor = (IntPtr)descriptor;

            s_authBlock = (IntPtr)literal;
            return s_authBlock;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAuthorizationCompleted(IntPtr block, byte granted, IntPtr error)
    {
        _ = block;
        _ = error;
        try
        {
            if (s_authService is { } weak && weak.TryGetTarget(out var service))
            {
                service.HandleAuthorizationResult(granted != 0);
            }
        }
        catch (Exception)
        {
            // Never propagate managed exceptions across Objective-C block boundaries.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWillPresentNotification(
        IntPtr self,
        IntPtr sel,
        IntPtr center,
        IntPtr notification,
        IntPtr completionHandler)
    {
        _ = self;
        _ = sel;
        _ = center;
        var options = UnNotificationPresentationOptionBanner | UnNotificationPresentationOptionList;
        try
        {
            if (notification != IntPtr.Zero)
            {
                var request = Send(notification, Sel("request"));
                var content = request != IntPtr.Zero ? Send(request, Sel("content")) : IntPtr.Zero;
                var sound = content != IntPtr.Zero ? Send(content, Sel("sound")) : IntPtr.Zero;
                if (sound != IntPtr.Zero)
                {
                    options |= UnNotificationPresentationOptionSound;
                }
            }
        }
        catch (Exception)
        {
            // Never propagate managed exceptions across Objective-C boundaries.
        }
        finally
        {
            InvokePresentationCompletionHandler(completionHandler, options);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDidReceiveNotificationResponse(
        IntPtr self,
        IntPtr sel,
        IntPtr center,
        IntPtr response,
        IntPtr completionHandler)
    {
        _ = sel;
        _ = center;
        try
        {
            if (response != IntPtr.Zero)
            {
                var actionIdentifier = ReadNsString(Send(response, Sel("actionIdentifier")));
                if (!string.Equals(actionIdentifier, DismissActionIdentifier, StringComparison.Ordinal))
                {
                    var actionId = ExtractActionId(response);
                    ActivateApplicationOnMainThread();
                    if (DelegateInstances.TryGetValue(self, out var weak) && weak.TryGetTarget(out var service))
                    {
                        service.Activated?.Invoke(service, actionId);
                    }
                }
            }
        }
        catch (Exception)
        {
            // Never propagate managed exceptions across Objective-C boundaries.
        }
        finally
        {
            InvokeVoidCompletionHandler(completionHandler);
        }
    }

    private static string? ExtractActionId(IntPtr response)
    {
        var notification = Send(response, Sel("notification"));
        var request = notification != IntPtr.Zero ? Send(notification, Sel("request")) : IntPtr.Zero;
        var content = request != IntPtr.Zero ? Send(request, Sel("content")) : IntPtr.Zero;
        var userInfo = content != IntPtr.Zero ? Send(content, Sel("userInfo")) : IntPtr.Zero;
        if (userInfo == IntPtr.Zero)
        {
            return null;
        }

        var key = CreateNsString(ActionIdUserInfoKey);
        if (key == IntPtr.Zero)
        {
            return null;
        }

        var value = Send(userInfo, Sel("objectForKey:"), key);
        if (value == IntPtr.Zero)
        {
            return null;
        }

        var nsStringClass = GetClass("NSString");
        return nsStringClass != IntPtr.Zero && SendBoolPtr(value, Sel("isKindOfClass:"), nsStringClass) != 0
            ? ReadNsString(value)
            : null;
    }

    private static void ActivateApplicationOnMainThread()
    {
        var nsThreadClass = GetClass("NSThread");
        if (nsThreadClass != IntPtr.Zero && SendBool(nsThreadClass, Sel("isMainThread")) != 0)
        {
            ActivateApplicationNow();
            return;
        }

        var queue = s_mainDispatchQueue;
        if (queue == IntPtr.Zero
            && NativeLibrary.TryLoad(LibSystem, out var libSystem)
            && NativeLibrary.TryGetExport(libSystem, "_dispatch_main_q", out var mainQueue))
        {
            s_mainDispatchQueue = mainQueue;
            queue = mainQueue;
        }

        if (queue != IntPtr.Zero)
        {
            DispatchAsyncF(queue, IntPtr.Zero, &ActivateApplicationCallback);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ActivateApplicationCallback(IntPtr context)
    {
        _ = context;
        ActivateApplicationNow();
    }

    private static void ActivateApplicationNow()
    {
        try
        {
            var pool = AutoreleasePoolPush();
            try
            {
                var appClass = GetClass("NSApplication");
                if (appClass == IntPtr.Zero)
                {
                    return;
                }
                var app = Send(appClass, Sel("sharedApplication"));
                if (app == IntPtr.Zero)
                {
                    return;
                }
                SendVoid(app, Sel("unhide:"), IntPtr.Zero);
                SendVoidBool(app, Sel("activateIgnoringOtherApps:"), 1);
            }
            finally
            {
                AutoreleasePoolPop(pool);
            }
        }
        catch (Exception)
        {
            // Never propagate managed exceptions across GCD / Objective-C boundaries.
        }
    }

    private static void InvokePresentationCompletionHandler(IntPtr block, nuint options)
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
        var invoke = (delegate* unmanaged[Cdecl]<IntPtr, nuint, void>)invokePtr;
        invoke(block, options);
    }

    private static void InvokeVoidCompletionHandler(IntPtr block)
    {
        if (block == IntPtr.Zero)
        {
            return;
        }
        var invokePtr = *(IntPtr*)((byte*)block + 16);
        if (invokePtr == IntPtr.Zero)
        {
            return;
        }
        var invoke = (delegate* unmanaged[Cdecl]<IntPtr, void>)invokePtr;
        invoke(block);
    }

    private static IntPtr CreateNsString(string value)
    {
        var nsStringClass = GetClass("NSString");
        return nsStringClass == IntPtr.Zero ? IntPtr.Zero : SendUtf8(nsStringClass, Sel("stringWithUTF8String:"), value);
    }

    private static string? ReadNsString(IntPtr nsString)
    {
        if (nsString == IntPtr.Zero)
        {
            return null;
        }
        var utf8Ptr = Send(nsString, Sel("UTF8String"));
        return utf8Ptr == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(utf8Ptr);
    }

    private enum AuthState
    {
        Idle,
        Requesting,
        Granted,
    }

    private readonly record struct PendingNotification(string Title, string Body, bool PlaySound, string? ActionId);

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockDescriptor
    {
        public nuint Reserved;
        public nuint Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlockLiteral
    {
        public IntPtr Isa;
        public int Flags;
        public int Reserved;
        public IntPtr Invoke;
        public IntPtr Descriptor;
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

    [DllImport(ObjC, EntryPoint = "objc_autoreleasePoolPush")]
    private static extern IntPtr AutoreleasePoolPush();

    [DllImport(ObjC, EntryPoint = "objc_autoreleasePoolPop")]
    private static extern void AutoreleasePoolPop(IntPtr pool);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg1, IntPtr arg2, IntPtr arg3);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidNuintPtr(IntPtr receiver, IntPtr selector, nuint arg1, IntPtr arg2);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoidBool(IntPtr receiver, IntPtr selector, byte arg1);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBool(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern byte SendBoolPtr(IntPtr receiver, IntPtr selector, IntPtr arg1);

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C stringWithUTF8String: takes UTF-8 C string.")]
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendUtf8(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(LibSystem, EntryPoint = "dispatch_async_f")]
    private static extern void DispatchAsyncF(IntPtr queue, IntPtr context, delegate* unmanaged[Cdecl]<IntPtr, void> work);
}
