using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Inhibits macOS App Nap via Foundation's <c>NSProcessInfo.beginActivityWithOptions:reason:</c> using
/// <c>NSActivityUserInitiatedAllowingIdleSystemSleep</c> (<c>0x00FFFFFF</c>), which prevents timer coalescing and
/// background network throttling while hidden in the menu bar without blocking idle system sleep.
/// </summary>
public sealed class MacAppNapInhibitor : IAppNapInhibitor
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    // NSActivityUserInitiatedAllowingIdleSystemSleep (NSActivityUserInitiated & ~NSActivityIdleSystemSleepDisabled)
    private const ulong ActivityUserInitiatedAllowingIdleSystemSleep = 0x00FFFFFFUL;

    private readonly Lock _gate = new();
    private IntPtr _activityToken;
    private string? _activeReason;
    private bool _disposed;
    private bool _unavailable;

    public bool IsSupported
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && !_unavailable;
            }
        }
    }

    public bool IsActive
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _activityToken != IntPtr.Zero;
            }
        }
    }

    public bool SetActive(bool active, string? reason = null)
    {
        lock (_gate)
        {
            if (_disposed) return !active;
            if (!active) return ReleaseLocked();
            if (_unavailable) return false;

            var effectiveReason = string.IsNullOrWhiteSpace(reason) ? IAppNapInhibitor.DefaultReason : reason.Trim();
            if (_activityToken != IntPtr.Zero)
            {
                if (string.Equals(_activeReason, effectiveReason, StringComparison.Ordinal)) return true;
                var replacement = TryBeginActivity(effectiveReason);
                if (replacement != IntPtr.Zero)
                {
                    var previous = _activityToken;
                    _activityToken = replacement;
                    _activeReason = effectiveReason;
                    EndActivity(previous);
                }
                return true;
            }

            var token = TryBeginActivity(effectiveReason);
            if (token == IntPtr.Zero) return false;
            _activityToken = token;
            _activeReason = effectiveReason;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseLocked();
        }
    }

    private bool ReleaseLocked()
    {
        if (_activityToken == IntPtr.Zero) return true;
        var token = _activityToken;
        _activityToken = IntPtr.Zero;
        _activeReason = null;
        EndActivity(token);
        return true;
    }

    private IntPtr TryBeginActivity(string reason)
    {
        var pool = IntPtr.Zero;
        try
        {
            pool = AutoreleasePoolPush();
            var processInfoClass = GetClass("NSProcessInfo");
            var nsStringClass = GetClass("NSString");
            if (processInfoClass == IntPtr.Zero || nsStringClass == IntPtr.Zero)
            {
                _unavailable = true;
                return IntPtr.Zero;
            }

            var processInfo = Send(processInfoClass, Sel("processInfo"));
            var nsReason = SendUtf8(nsStringClass, Sel("stringWithUTF8String:"), reason);
            if (processInfo == IntPtr.Zero || nsReason == IntPtr.Zero) return IntPtr.Zero;

            var token = SendBeginActivity(
                processInfo,
                Sel("beginActivityWithOptions:reason:"),
                ActivityUserInitiatedAllowingIdleSystemSleep,
                nsReason);
            if (token == IntPtr.Zero) return IntPtr.Zero;

            // beginActivityWithOptions:reason: returns an autoreleased object; retain it across the pool pop.
            return Send(token, Sel("retain"));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _unavailable = true;
            return IntPtr.Zero;
        }
        finally
        {
            if (pool != IntPtr.Zero) AutoreleasePoolPop(pool);
        }
    }

    private static void EndActivity(IntPtr token)
    {
        var pool = IntPtr.Zero;
        try
        {
            pool = AutoreleasePoolPush();
            var processInfoClass = GetClass("NSProcessInfo");
            if (processInfoClass != IntPtr.Zero)
            {
                var processInfo = Send(processInfoClass, Sel("processInfo"));
                if (processInfo != IntPtr.Zero)
                {
                    SendVoid(processInfo, Sel("endActivity:"), token);
                }
            }
            SendVoid(token, Sel("release"));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        finally
        {
            if (pool != IntPtr.Zero) AutoreleasePoolPop(pool);
        }
    }

    [SuppressMessage("Globalization", "CA2101", Justification = "macOS Objective-C runtime takes UTF-8 C strings; marshalled explicitly as LPUTF8Str.")]
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [SuppressMessage("Globalization", "CA2101", Justification = "macOS Objective-C runtime takes UTF-8 C strings; marshalled explicitly as LPUTF8Str.")]
    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_autoreleasePoolPush")]
    private static extern IntPtr AutoreleasePoolPush();

    [DllImport(ObjC, EntryPoint = "objc_autoreleasePoolPop")]
    private static extern void AutoreleasePoolPop(IntPtr pool);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern void SendVoid(IntPtr receiver, IntPtr selector, IntPtr argument);

    [SuppressMessage("Globalization", "CA2101", Justification = "NSString stringWithUTF8String: takes a UTF-8 C string.")]
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendUtf8(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendBeginActivity(IntPtr receiver, IntPtr selector, ulong options, IntPtr reason);
}
