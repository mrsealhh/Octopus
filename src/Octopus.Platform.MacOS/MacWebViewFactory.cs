using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Octopus.Platform.MacOS;

/// <summary>
/// AOT-safe macOS <see cref="IWebViewFactory"/> backed by Apple's <c>WebKit.framework</c> (<c>WKWebView</c>)
/// via direct Objective-C runtime P/Invoke and <c>[UnmanagedCallersOnly]</c> delegate callbacks.
/// </summary>
public sealed class MacWebViewFactory : IWebViewFactory
{
    private const string WebKitFrameworkPath = "/System/Library/Frameworks/WebKit.framework/WebKit";
    private const string ObjC = "/usr/lib/libobjc.A.dylib";

    private static readonly Lazy<bool> WebKitAvailable = new(CheckWebKitAvailable);

    public bool IsSupported => OperatingSystem.IsMacOS() && WebKitAvailable.Value;

    public string? UnavailableReason => IsSupported
        ? null
        : "macOS WebKit (WKWebView) is not available in this runtime environment.";

    public IWebViewInstance Create(IntPtr parentNativeHandle, WebViewOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsSupported)
        {
            throw new NotSupportedException(UnavailableReason ?? "WKWebView is unavailable.");
        }
        return new MacWebViewInstance(parentNativeHandle, options);
    }

    private static bool CheckWebKitAvailable()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }
        try
        {
            NativeLibrary.TryLoad(WebKitFrameworkPath, out _);
            return GetClass("WKWebView") != IntPtr.Zero && GetClass("WKWebViewConfiguration") != IntPtr.Zero;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    [SuppressMessage("Globalization", "CA2101", Justification = "Objective-C runtime C API taking UTF-8 class name.")]
    [DllImport(ObjC, EntryPoint = "objc_getClass")]
    private static extern IntPtr GetClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}
