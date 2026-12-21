using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public sealed class WindowsWebViewTests
{
    [Fact]
    public void AddWindowsPlatform_RegistersWindowsWebViewFactory()
    {
        var services = new ServiceCollection();
        services.AddWindowsPlatform();
        using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IWebViewFactory>();
        Assert.IsType<WindowsWebViewFactory>(factory);
    }

    [Fact]
    public void ResolveUserDataFolder_PlacesProfileUnderCacheDirectory()
    {
        var paths = new StubAppPaths("/tmp/octopus-test-cache");
        var folder = WindowsWebViewFactory.ResolveUserDataFolder(paths);

        Assert.Equal(Path.Combine("/tmp/octopus-test-cache", "webview2"), folder);
    }

    [Fact]
    public void EvaluateRuntimeProbe_ReturnsUnavailableWhenLoaderOrRuntimeMissing()
    {
        var missingLoader = WindowsWebViewFactory.EvaluateRuntimeProbe(loaderLoaded: false, hresult: 0, version: "135.0.0.0");
        Assert.False(missingLoader.Available);
        Assert.Contains("WebView2Loader.dll", missingLoader.Reason);

        var missingRuntime = WindowsWebViewFactory.EvaluateRuntimeProbe(loaderLoaded: true, hresult: unchecked((int)0x80070002), version: null);
        Assert.False(missingRuntime.Available);
        Assert.Contains("WebView2 Runtime", missingRuntime.Reason);

        var ready = WindowsWebViewFactory.EvaluateRuntimeProbe(loaderLoaded: true, hresult: WindowsWebViewCom.SOk, version: " 135.0.3179.54 ");
        Assert.True(ready.Available);
        Assert.Equal("135.0.3179.54", ready.Version);
        Assert.Null(ready.Reason);
    }

    [Fact]
    public void Factory_RejectsCreateWhenRuntimeUnavailable()
    {
        var factory = new WindowsWebViewFactory(
            Path.Combine(Path.GetTempPath(), "octopus-wv2-test"),
            () => new WindowsWebViewFactory.RuntimeProbeResult(false, null, "Runtime not installed."));

        Assert.False(factory.IsSupported);
        Assert.NotNull(factory.UnavailableReason);
        Assert.Throws<NotSupportedException>(() => factory.Create(new IntPtr(1), new WebViewOptions()));
    }

    [Fact]
    public void FormatWebErrorStatus_IdentifiesCancelledAndFormatsKnownErrors()
    {
        Assert.True(WindowsWebViewCom.IsCancelledNavigationStatus(WindowsWebViewCom.WebErrorStatusOperationCanceled));
        Assert.False(WindowsWebViewCom.IsCancelledNavigationStatus(12));
        Assert.Contains("connect", WindowsWebViewCom.FormatWebErrorStatus(12), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("999", WindowsWebViewCom.FormatWebErrorStatus(999), StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveCompletedUri_PreservesTargetUrlWhenFailedInitialLoadReportsAboutBlank()
    {
        var started = new Uri("http://localhost:5173/app");
        var pending = new Uri("http://localhost:5173/");

        Assert.Equal(started, WindowsWebViewInstance.ResolveCompletedUri("about:blank", isSuccess: false, started, pending));
        Assert.Equal(pending, WindowsWebViewInstance.ResolveCompletedUri(null, isSuccess: false, lastStartedUri: null, pending));
        Assert.Equal(new Uri("http://localhost:5173/final"), WindowsWebViewInstance.ResolveCompletedUri("http://localhost:5173/final", isSuccess: true, started, pending));
    }

    [Fact]
    public void ComCallback_SupportsQueryInterfaceRefCountingAndInvoke()
    {
        var expectedIid = WindowsWebViewCom.IidNavigationCompletedEventHandler;
        var receivedArg1 = IntPtr.Zero;
        var receivedArg2 = IntPtr.Zero;

        var comPtr = WindowsWebViewCom.CreateCallback(expectedIid, (a, b) =>
        {
            receivedArg1 = a;
            receivedArg2 = b;
        });

        try
        {
            Assert.Equal(WindowsWebViewCom.SOk, WindowsWebViewCom.QueryInterface(comPtr, WindowsWebViewCom.IidIUnknown, out var unkPtr));
            Assert.Equal(comPtr, unkPtr);
            Assert.Equal(1u, WindowsWebViewCom.Release(unkPtr));

            Assert.Equal(WindowsWebViewCom.SOk, WindowsWebViewCom.QueryInterface(comPtr, expectedIid, out var typedPtr));
            Assert.Equal(comPtr, typedPtr);
            Assert.Equal(1u, WindowsWebViewCom.Release(typedPtr));

            var unrelatedIid = Guid.NewGuid();
            Assert.Equal(WindowsWebViewCom.ENoInterface, WindowsWebViewCom.QueryInterface(comPtr, unrelatedIid, out var missingPtr));
            Assert.Equal(IntPtr.Zero, missingPtr);

            // Invoke through vtable slot 3 just like native WebView2 does.
            var hr = WindowsWebViewCom.InvokeCallback(comPtr, new IntPtr(42), new IntPtr(99));
            Assert.Equal(WindowsWebViewCom.SOk, hr);
            Assert.Equal(new IntPtr(42), receivedArg1);
            Assert.Equal(new IntPtr(99), receivedArg2);
        }
        finally
        {
            Assert.Equal(0u, WindowsWebViewCom.Release(comPtr));
        }
    }

    [Fact]
    public void ComHResultCallback_SwallowsManagedExceptionsAndPassesHResult()
    {
        var receivedHr = 0;
        var receivedPtr = IntPtr.Zero;
        var comPtr = WindowsWebViewCom.CreateHResultCallback(
            WindowsWebViewCom.IidCreateEnvironmentCompletedHandler,
            (hr, ptr) =>
            {
                receivedHr = hr;
                receivedPtr = ptr;
                throw new InvalidOperationException("must not escape COM boundary");
            });

        try
        {
            var callHr = WindowsWebViewCom.InvokeHResultCallback(comPtr, unchecked((int)0x80070005), new IntPtr(1234));
            Assert.Equal(WindowsWebViewCom.SOk, callHr);
            Assert.Equal(unchecked((int)0x80070005), receivedHr);
            Assert.Equal(new IntPtr(1234), receivedPtr);
        }
        finally
        {
            Assert.Equal(0u, WindowsWebViewCom.Release(comPtr));
        }
    }

    [Fact]
    public void DesktopApp_DeclaresWindows10SupportedOsManifestForNativeChildWindows()
    {
        var repoRoot = FindRepoRoot();
        var csprojPath = Path.Combine(repoRoot, "src", "Octopus.App", "Octopus.App.csproj");
        var manifestPath = Path.Combine(repoRoot, "src", "Octopus.App", "app.manifest");

        Assert.True(File.Exists(manifestPath), "Windows WebView2 NativeControlHost requires src/Octopus.App/app.manifest.");

        var csproj = XDocument.Load(csprojPath);
        Assert.Contains(
            csproj.Descendants().Where(e => e.Name.LocalName == "ApplicationManifest"),
            e => string.Equals(e.Value.Trim(), "app.manifest", StringComparison.OrdinalIgnoreCase));

        var manifest = XDocument.Load(manifestPath);
        Assert.Contains(
            manifest.Descendants().Where(e => e.Name.LocalName == "supportedOS"),
            e => string.Equals(e.Attribute("Id")?.Value, "{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}", StringComparison.OrdinalIgnoreCase));
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Octopus.slnx")))
            {
                return dir.FullName;
            }
        }
        throw new DirectoryNotFoundException("Could not locate Octopus.slnx above test output directory.");
    }

    private sealed class StubAppPaths(string cacheDir) : IAppPaths
    {
        public string DataDirectory => cacheDir;
        public string CacheDirectory => cacheDir;
    }
}
