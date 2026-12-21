using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// Detects macOS dark mode via Objective-C runtime (<c>NSUserDefaults.standardUserDefaults</c>
/// <c>AppleInterfaceStyle</c> and <c>NSApp.effectiveAppearance.name</c>) and polls periodically
/// to notify listeners on OS appearance changes. Safe in headless tests and NativeAOT builds; never throws.
/// </summary>
public sealed class MacSystemAppearance : ISystemAppearance
{
    private const string ObjC = "/usr/lib/libobjc.A.dylib";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    private readonly Timer? _pollTimer;
    private volatile bool _prefersDark;
    private int _disposed;

    public MacSystemAppearance()
    {
        _prefersDark = QueryPrefersDark();
        if (OperatingSystem.IsMacOS())
        {
            _pollTimer = new Timer(PollTick, null, PollInterval, PollInterval);
        }
    }

    public bool PrefersDark => _prefersDark;

    public event Action<bool>? PrefersDarkChanged;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _pollTimer?.Dispose();
        }
    }

    private void PollTick(object? state)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var next = QueryPrefersDark();
        if (next == _prefersDark)
        {
            return;
        }

        _prefersDark = next;
        PrefersDarkChanged?.Invoke(next);
    }

    internal static bool QueryPrefersDark()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        try
        {
            var style = ReadUserDefaultsInterfaceStyle();
            if (!string.IsNullOrEmpty(style))
            {
                return style.Contains("Dark", StringComparison.OrdinalIgnoreCase);
            }

            var appAppearance = ReadAppEffectiveAppearanceName();
            if (!string.IsNullOrEmpty(appAppearance))
            {
                return appAppearance.Contains("Dark", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    private static string? ReadUserDefaultsInterfaceStyle()
    {
        var defaultsClass = GetClass("NSUserDefaults");
        if (defaultsClass == IntPtr.Zero)
        {
            return null;
        }

        var standardDefaults = Send(defaultsClass, Sel("standardUserDefaults"));
        if (standardDefaults == IntPtr.Zero)
        {
            return null;
        }

        var key = CreateNSString("AppleInterfaceStyle");
        if (key == IntPtr.Zero)
        {
            return null;
        }

        var nsValue = Send(standardDefaults, Sel("stringForKey:"), key);
        return ReadNSString(nsValue);
    }

    private static string? ReadAppEffectiveAppearanceName()
    {
        var appClass = GetClass("NSApplication");
        if (appClass == IntPtr.Zero)
        {
            return null;
        }

        var app = Send(appClass, Sel("sharedApplication"));
        if (app == IntPtr.Zero)
        {
            return null;
        }

        var appearance = Send(app, Sel("effectiveAppearance"));
        if (appearance == IntPtr.Zero)
        {
            return null;
        }

        var nsName = Send(appearance, Sel("name"));
        return ReadNSString(nsName);
    }

    private static IntPtr CreateNSString(string value)
    {
        var nsStringClass = GetClass("NSString");
        if (nsStringClass == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        return SendUtf8(nsStringClass, Sel("stringWithUTF8String:"), value);
    }

    private static string? ReadNSString(IntPtr nsString)
    {
        if (nsString == IntPtr.Zero)
        {
            return null;
        }

        var utf8 = Send(nsString, Sel("UTF8String"));
        return utf8 == IntPtr.Zero ? null : Marshal.PtrToStringUTF8(utf8);
    }

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C runtime API expects UTF-8 C strings.")]
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C runtime API expects UTF-8 C strings.")]
    [DllImport(ObjC, EntryPoint = "sel_registerName")]
    private static extern IntPtr Sel([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr argument);

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C stringWithUTF8String: takes UTF-8 C string.")]
    [DllImport(ObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendUtf8(IntPtr receiver, IntPtr selector, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
}
