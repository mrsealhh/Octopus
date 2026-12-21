using System.Runtime.InteropServices;

namespace Octopus.Platform.Windows;

/// <summary>
/// AOT-safe Windows <see cref="IWebViewFactory"/> backed by Microsoft Edge WebView2 via
/// <c>WebView2Loader.dll</c> and direct COM vtable P/Invoke.
/// </summary>
public sealed class WindowsWebViewFactory : IWebViewFactory
{
    private const string LoaderDll = "WebView2Loader.dll";

    private readonly string _userDataFolder;
    private readonly Lazy<RuntimeProbeResult> _probe;

    public WindowsWebViewFactory(IAppPaths? appPaths = null)
        : this(ResolveUserDataFolder(appPaths), ProbeWebView2Runtime)
    {
    }

    internal WindowsWebViewFactory(string userDataFolder, Func<RuntimeProbeResult> probe)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userDataFolder);
        ArgumentNullException.ThrowIfNull(probe);
        _userDataFolder = userDataFolder;
        _probe = new Lazy<RuntimeProbeResult>(probe);
    }

    internal string UserDataFolder => _userDataFolder;

    public bool IsSupported => OperatingSystem.IsWindows() && _probe.Value.Available;

    public string? UnavailableReason
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return "Windows WebView2 is only available on Windows.";
            }
            return _probe.Value.Available ? null : _probe.Value.Reason;
        }
    }

    public IWebViewInstance Create(IntPtr parentNativeHandle, WebViewOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!IsSupported)
        {
            throw new NotSupportedException(UnavailableReason ?? "Microsoft Edge WebView2 Runtime is unavailable.");
        }
        return new WindowsWebViewInstance(parentNativeHandle, options, _userDataFolder);
    }

    internal static string ResolveUserDataFolder(IAppPaths? appPaths)
    {
        if (appPaths is not null && !string.IsNullOrWhiteSpace(appPaths.CacheDirectory))
        {
            return Path.Combine(appPaths.CacheDirectory, "webview2");
        }
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "Octopus", "Cache", "webview2");
        }
        return Path.Combine(Path.GetTempPath(), "Octopus", "webview2");
    }

    internal static RuntimeProbeResult EvaluateRuntimeProbe(bool loaderLoaded, int hresult, string? version)
    {
        if (!loaderLoaded)
        {
            return new RuntimeProbeResult(
                Available: false,
                Version: null,
                Reason: "WebView2Loader.dll could not be loaded. Reinstall Octopus or use 'Open in External Browser' instead.");
        }
        if (hresult != WindowsWebViewCom.SOk || string.IsNullOrWhiteSpace(version))
        {
            return new RuntimeProbeResult(
                Available: false,
                Version: null,
                Reason: "Microsoft Edge WebView2 Runtime is not installed on this computer. Install the Evergreen WebView2 Runtime or use 'Open in External Browser' instead.");
        }
        return new RuntimeProbeResult(Available: true, Version: version.Trim(), Reason: null);
    }

    private static RuntimeProbeResult ProbeWebView2Runtime()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new RuntimeProbeResult(false, null, "Windows WebView2 is only available on Windows.");
        }
        try
        {
            // Pass searchPath: null so .NET uses AssemblyLoadContext default probing, which resolves both
            // runtimes/win-{arch}/native/WebView2Loader.dll (framework-dependent / dotnet run) and the
            // app root directory (NativeAOT single-directory publish).
            if (!NativeLibrary.TryLoad(LoaderDll, typeof(WindowsWebViewFactory).Assembly, searchPath: null, out _))
            {
                return EvaluateRuntimeProbe(loaderLoaded: false, hresult: -1, version: null);
            }

            var hr = GetAvailableCoreWebView2BrowserVersionString(IntPtr.Zero, out var versionPtr);
            var version = WindowsWebViewCom.ReadAndFreeCoTaskMemString(versionPtr);
            return EvaluateRuntimeProbe(loaderLoaded: true, hresult: hr, version: version);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return EvaluateRuntimeProbe(loaderLoaded: false, hresult: -1, version: null);
        }
    }

    [DllImport(LoaderDll, CharSet = CharSet.Unicode)]
    private static extern int GetAvailableCoreWebView2BrowserVersionString(
        IntPtr browserExecutableFolder,
        out IntPtr versionInfo);

    internal readonly record struct RuntimeProbeResult(bool Available, string? Version, string? Reason);
}
