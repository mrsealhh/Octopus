using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.HarmonyOS;
using AwAUI.HarmonyOS.Interop;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS host bridge delegating ArkUI/NAPI capabilities (URI launcher, system bars, haptics, wakeup)
/// from <see cref="OhosPlatform"/> back to the ArkTS EntryAbility shell.
/// </summary>
public sealed class OctopusOhosHostBridge : OhosHostBridge
{
    private readonly DefaultOhosHostBridge _fallback = new();

    public Action? WakeupRequested { get; set; }
    public Action? VSyncRequested { get; set; }
    public Action<OhosSystemBarsState>? SystemBarsApplied { get; set; }
    public Action<HapticFeedbackKind>? HapticsPerformed { get; set; }
    public Func<Uri, Task<bool>>? LaunchUriHandler { get; set; }
    public Action<MobileNotificationItem>? NotificationDispatched { get; set; }
    public Action<MobileLiveActivitySnapshot>? LiveActivitySynced { get; set; }
    public Func<string, CancellationToken, Task<string>>? RecognizeSpeechHandler { get; set; }
    public Func<CancellationToken, Task<byte[]>>? CaptureAudioHandler { get; set; }
    public Action? ExitRequested { get; set; }

    public override void RequestWakeup() => WakeupRequested?.Invoke();

    public override void RequestVSync() => VSyncRequested?.Invoke();

    public override void ApplySystemBars(OhosSystemBarsState state) => SystemBarsApplied?.Invoke(state);

    public override void PerformHaptics(HapticFeedbackKind kind) => HapticsPerformed?.Invoke(kind);

    public override Task<bool> LaunchUriAsync(Uri uri) =>
        LaunchUriHandler is not null ? LaunchUriHandler(uri) : _fallback.LaunchUriAsync(uri);

    public override void ExitApplication() => ExitRequested?.Invoke();

    public override Task<string?> GetClipboardTextAsync() => _fallback.GetClipboardTextAsync();

    public override Task<bool> SetClipboardTextAsync(string text) => _fallback.SetClipboardTextAsync(text);

    public override Task<string?> GetClipboardHtmlAsync() => _fallback.GetClipboardHtmlAsync();

    public override Task<bool> SetClipboardHtmlAsync(string html) => _fallback.SetClipboardHtmlAsync(html);

    public override Task<bool> ClearClipboardAsync() => _fallback.ClearClipboardAsync();
}

/// <summary>
/// Manages the HarmonyOS <see cref="AwAUI.HarmonyOS.OhosPlatform"/> lifecycle and mounts
/// <see cref="MobileAwApplication"/> via <see cref="SingleViewApplicationLifetime"/> with zero
/// <c>Avalonia.OpenHarmony</c> dependency. All <c>awaui_ohos_*</c> surface/input/IME/a11y/window C ABI
/// entry points are exported directly by <c>AwAUI.HarmonyOS</c> once <see cref="OhosNativeHost.Attach"/> runs.
/// </summary>
public sealed class OhosAwHost : IDisposable
{
    private const string DataDirOverrideEnvVar = "OCTOPUS_OHOS_DATA_DIR";
    private const string DemoModeEnvVar = "OCTOPUS_OHOS_DEMO";

    private readonly IDisposable _attachment;
    private readonly SoftwareRenderBackend _renderer;
    private bool _disposed;

    private OhosAwHost(
        OhosPlatform platform,
        OhosWindow window,
        MobileAwApplication application,
        SingleViewApplicationLifetime lifetime,
        SoftwareRenderBackend renderer,
        OhosMobileStore store,
        IDisposable attachment)
    {
        Platform = platform;
        Window = window;
        Application = application;
        Lifetime = lifetime;
        _renderer = renderer;
        Store = store;
        _attachment = attachment;
    }

    public OhosPlatform Platform { get; }

    public OhosWindow Window { get; }

    public MobileAwApplication Application { get; }

    public SingleViewApplicationLifetime Lifetime { get; }

    public OhosMobileStore Store { get; }

    public static string ResolveDataDirectory()
    {
        var explicitDir = Environment.GetEnvironmentVariable(DataDirOverrideEnvVar)?.Trim();
        if (!string.IsNullOrWhiteSpace(explicitDir))
        {
            return explicitDir;
        }

        var filesDir = Environment.GetEnvironmentVariable(OhosDeviceInfo.FilesDirEnvVar)?.Trim();
        if (!string.IsNullOrWhiteSpace(filesDir))
        {
            return Path.Combine(filesDir, "octopus-ohos");
        }

        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Environment.GetEnvironmentVariable("XDG_CACHE_HOME")?.Trim();
        }

        if (string.IsNullOrWhiteSpace(baseDir))
        {
            baseDir = Path.GetTempPath();
        }

        return Path.Combine(baseDir, "octopus-ohos");
    }

    public static bool IsDemoModeEnabled()
    {
        if (MobileHost.IsDemoEnvironmentRequested())
        {
            return true;
        }

        var raw = Environment.GetEnvironmentVariable(DemoModeEnvVar)?.Trim();
        return string.Equals(raw, "1", StringComparison.Ordinal)
            || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "yes", StringComparison.OrdinalIgnoreCase);
    }

    public static OhosAwHost Start(
        int initialPixelWidth,
        int initialPixelHeight,
        double initialDensity,
        OhosHostBridge? hostBridge = null)
    {
        var width = Math.Max(1, initialPixelWidth);
        var height = Math.Max(1, initialPixelHeight);
        var density = OhosInputMapping.NormalizeScale(initialDensity);

        var dataDirectory = ResolveDataDirectory();
        Directory.CreateDirectory(dataDirectory);

        var store = new OhosMobileStore(dataDirectory);
        MobilePreferences.Current.Load(dataDirectory);
        _ = OhosTlsTrust.Configure();

        var bridge = hostBridge ?? new OctopusOhosHostBridge();
        var platform = new OhosPlatform(bridge, width, height, density);
        OhosNativeHost.Attach(platform);

        ConfigureMobileHost(platform, store, dataDirectory, bridge as OctopusOhosHostBridge);

        var window = platform.MainWindow ?? (OhosWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus Mobile",
        });
        window.SetExpectedFrameRateRange(OhosFrameRateRange.Adaptive);

        var renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: true);
        var textEngine = new DefaultTextEngine(fonts);

        var application = new MobileAwApplication(platform: platform);
        var lifetime = new SingleViewApplicationLifetime(window, platform, renderer, textEngine)
        {
            HostConfigured = host =>
            {
                host.Root.UseArcFonts();
                ArcTheme.Attach(host.Root);

                if (application.PlatformBridge is { } platformBridge)
                {
                    platformBridge.AttachWindow(window);
                    host.SafeAreaChanged += platformBridge.SafeArea.UpdateSafeArea;
                }

                host.LifecycleChanged += state => OnLifecycleChanged(window, state);
                window.PrefersDarkChanged += prefersDark => MobilePreferences.Current.ApplyTheme(prefersDark);
            },
        };

        var attachment = lifetime.Attach(application);
        return new OhosAwHost(platform, window, application, lifetime, renderer, store, attachment);
    }

    private static void ConfigureMobileHost(
        OhosPlatform platform,
        OhosMobileStore store,
        string dataDirectory,
        OctopusOhosHostBridge? hostBridge)
    {
        MobileHost.DeviceName = OhosDeviceInfo.GetDeviceDisplayName();
        if (IsDemoModeEnabled())
        {
            MobileHost.Workspace = new DemoWorkspace();
            MobileHost.Account = new DemoAccount();
        }
        else
        {
            MobileHost.RemoteStore = store;
        }

        var notifications = new OhosNotificationBridge(dataDirectory, hostBridge);
        var liveActivity = new OhosLiveActivityBridge(dataDirectory, hostBridge);
        var voiceBridge = new OhosVoiceBridge(hostBridge);

        MobileHost.SupportsAppleSignIn = false;
        MobileHost.SupportsExternalTopUp = true;
        MobileHost.Updater = MobileUpdater.Unsupported;
        MobileHost.OnNotificationDispatched = notifications.Dispatch;
        MobileHost.OnLiveActivitySync = liveActivity.Sync;
        MobileHost.Voice = new MobileVoiceService { IsAvailable = voiceBridge.IsAvailable };
        MobileHost.NativeVoiceRecognizer = voiceBridge.RecognizeAsync;
        MobileHost.CaptureAudioAsync = voiceBridge.CaptureAudioAsync;
        MobileHost.ScanQrCode = null;
        MobileHost.OpenBrowser = uri =>
        {
            if (uri.Scheme is not ("https" or "http") || platform.Launcher is not { } launcher) return;
            _ = launcher.LaunchUriAsync(uri).ContinueWith(
                static task =>
                {
                    if (task.Exception is { } ex)
                    {
                        Debug.WriteLine($"[OHOS] OpenBrowser failed: {ex.GetBaseException().Message}");
                    }
                },
                TaskScheduler.Default);
        };
    }

    private static void OnLifecycleChanged(OhosWindow window, AppLifecycle state)
    {
        switch (state)
        {
            case AppLifecycle.Background:
                // Step down LTPO target frame rate to 30Hz idle when backgrounded for thermal discipline.
                window.SetExpectedFrameRateRange(OhosFrameRateRange.Idle);
                MobileHost.NotifyBackgrounded();
                break;

            case AppLifecycle.Active:
            case AppLifecycle.Foreground:
                window.SetExpectedFrameRateRange(OhosFrameRateRange.Adaptive);
                MobileHost.NotifyForegrounded();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _attachment.Dispose();
        OhosNativeHost.Detach(Platform);
        _renderer.Dispose();
        Platform.Dispose();
    }
}

/// <summary>
/// NativeAOT C ABI entry points invoked by the ArkTS/C++ NAPI shell alongside the standard
/// <c>awaui_ohos_*</c> exports provided directly by <see cref="AwAUI.HarmonyOS.Interop.OhosNativeHost"/>.
/// </summary>
public static class OhosNativeEntry
{
    private static readonly Lock Gate = new();
    private static OhosAwHost? s_host;

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_init", CallConvs = [typeof(CallConvCdecl)])]
    public static int Init(int pixelWidth, int pixelHeight, double density)
    {
        lock (Gate)
        {
            if (s_host is not null)
            {
                return 1;
            }

            try
            {
                s_host = OhosAwHost.Start(pixelWidth, pixelHeight, density);
                return 1;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[OHOS] octopus_ohos_init failed: {ex}");
                return 0;
            }
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_shutdown", CallConvs = [typeof(CallConvCdecl)])]
    public static void Shutdown()
    {
        OhosAwHost? host;
        lock (Gate)
        {
            host = s_host;
            s_host = null;
        }

        host?.Dispose();
    }

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_open_uri", CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe int OpenUri(byte* utf8Uri, int byteLength)
    {
        if (utf8Uri is null || byteLength is <= 0 or > 65_536)
        {
            return 0;
        }

        var raw = Encoding.UTF8.GetString(new ReadOnlySpan<byte>(utf8Uri, byteLength));
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return 0;
        }

        MobileHost.HandleDeepLink(uri);
        return 1;
    }

    [UnmanagedCallersOnly(EntryPoint = "octopus_ohos_notify_network_changed", CallConvs = [typeof(CallConvCdecl)])]
    public static void NotifyNetworkChanged() => MobileHost.NotifyNetworkChanged();
}
