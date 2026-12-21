using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.iOS;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Voice;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Shared AwAUI single-view host attachment invoked by both <see cref="AppDelegate"/> and
/// <see cref="SceneDelegate"/> (iOS 27 <c>UIApplicationSceneManifest</c> lifecycle).
/// </summary>
internal static class IosHostBootstrap
{
    private static IosNotificationBridge? s_notifications;
    private static IosLiveActivitySyncBridge? s_liveActivitySync;

    public static KeychainMobileStore? SecretStore { get; private set; }

    public static void ConfigureProcess()
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Octopus");
        Directory.CreateDirectory(directory);

        SecretStore = new KeychainMobileStore(directory);
        MobilePreferences.Current.Load(directory);

        var deviceName = UIDevice.CurrentDevice.Name?.Trim();
        MobileHost.DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "iPhone" : deviceName;

        if (MobileHost.IsDemoEnvironmentRequested())
        {
            MobileHost.Workspace = new DemoWorkspace();
            MobileHost.Account = new DemoAccount();
        }
        else
        {
            MobileHost.RemoteStore = SecretStore;
        }

        s_notifications = new IosNotificationBridge();
        s_notifications.InstallDelegate();
        s_liveActivitySync = new IosLiveActivitySyncBridge(directory);

        MobileHost.OpenBrowser = OpenBrowser;
        MobileHost.SupportsAppleSignIn = true;
        MobileHost.SupportsExternalTopUp = false;
        MobileHost.NativeAppleSignIn = IosAuth.SignInWithAppleAsync;
        MobileHost.ScanQrCode = IosQrScanner.ScanAsync;
        MobileHost.OnNotificationDispatched = s_notifications.Dispatch;
        MobileHost.OnLiveActivitySync = s_liveActivitySync.Sync;
        MobileHost.Voice = new MobileVoiceService
        {
            IsAvailable = IosVoiceBridge.IsSpeechRecognitionAvailable(),
        };
        MobileHost.NativeVoiceRecognizer = IosVoiceBridge.RecognizeAsync;
        MobileHost.CaptureAudioAsync = IosVoiceBridge.CaptureWavAsync;

        IosLiveActivityBridge.InstallTokenCallback();
        IosLiveActivityBridge.SyncControlCenterOverridesToPreferences();
    }

    public static IDisposable Attach(IosPlatform platform)
    {
        var window = (IosWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus Mobile",
        });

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

                if (application.PlatformBridge is { } bridge)
                {
                    bridge.AttachWindow(window);
                    host.SafeAreaChanged += bridge.SafeArea.UpdateSafeArea;
                }

                window.PrefersDarkChanged += isDark => MobilePreferences.Current.ApplyTheme(isDark);
                MobilePreferences.Current.ApplyTheme(window.PrefersDark);
                ApplyNativeInterfaceStyle();
            },
        };

        var attachment = lifetime.Attach(application);
        return new IosHostSession(attachment, renderer);
    }

    public static void ApplyNativeInterfaceStyle()
    {
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
        {
            var style = MobilePreferences.Current.ThemeMode switch
            {
                MobileThemeMode.Dark => UIUserInterfaceStyle.Dark,
                MobileThemeMode.Light => UIUserInterfaceStyle.Light,
                _ => UIUserInterfaceStyle.Unspecified,
            };
            foreach (var scene in UIApplication.SharedApplication.ConnectedScenes)
            {
                if (scene is UIWindowScene windowScene)
                {
                    foreach (var window in windowScene.Windows)
                    {
                        window.OverrideUserInterfaceStyle = style;
                    }
                }
            }
        });
    }

    private static void OpenBrowser(Uri address)
    {
        if (address.Scheme is not ("https" or "http")) return;
        UIApplication.SharedApplication.BeginInvokeOnMainThread(() =>
            UIApplication.SharedApplication.OpenUrl(new NSUrl(address.AbsoluteUri), new UIApplicationOpenUrlOptions(), null));
    }

    private sealed class IosHostSession(IDisposable attachment, SoftwareRenderBackend renderer) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            attachment.Dispose();
            renderer.Dispose();
        }
    }
}

/// <summary>
/// iOS UIApplicationDelegate built on <see cref="AwAUIAppDelegate"/> with scene configuration,
/// background grace task, <c>NWPathMonitor</c> network transitions, and Control Center sync.
/// </summary>
[Register("AppDelegate")]
public sealed class AppDelegate : AwAUIAppDelegate
{
    private static readonly TimeSpan BackgroundSocketGraceWindow = TimeSpan.FromSeconds(28);

    private Network.NWPathMonitor? _networkMonitor;
    private bool _networkPathSeen;
    private nint _backgroundTaskId = UIApplication.BackgroundTaskInvalid;
    private CancellationTokenSource? _backgroundGraceCts;
    private bool _prefsSubscribed;

    public override bool FinishedLaunching(UIApplication application, NSDictionary? launchOptions)
    {
        StartNetworkMonitor();
        if (!_prefsSubscribed)
        {
            _prefsSubscribed = true;
            MobilePreferences.Current.Changed += OnPreferencesChanged;
        }

        return base.FinishedLaunching(application, launchOptions);
    }

    public override UISceneConfiguration GetConfiguration(
        UIApplication application,
        UISceneSession connectingSceneSession,
        UISceneConnectionOptions options)
    {
        var config = new UISceneConfiguration("Default Configuration", connectingSceneSession.Role)
        {
            DelegateType = typeof(SceneDelegate),
        };
        return config;
    }

    protected override IDisposable? OnAttachPlatform(IosPlatform platform) =>
        IosHostBootstrap.Attach(platform);

    public override void DidEnterBackground(UIApplication application)
    {
        base.DidEnterBackground(application);
        BeginBackgroundGraceTask();
        MobileHost.NotifyBackgrounded();
        IosLiveActivityBridge.ReloadWidgets();
    }

    public override void WillEnterForeground(UIApplication application)
    {
        base.WillEnterForeground(application);
        EndBackgroundGraceTask();
        IosHostBootstrap.ApplyNativeInterfaceStyle();
        IosLiveActivityBridge.SyncControlCenterOverridesToPreferences();
        MobileHost.NotifyForegrounded();
    }

    private static void OnPreferencesChanged()
    {
        IosHostBootstrap.ApplyNativeInterfaceStyle();
        IosLiveActivityBridge.SyncPreferencesMuteToControlCenter();
    }

    private void StartNetworkMonitor()
    {
        if (_networkMonitor is not null) return;
        try
        {
            var monitor = new Network.NWPathMonitor();
            monitor.SetQueue(CoreFoundation.DispatchQueue.DefaultGlobalQueue);
            monitor.SnapshotHandler = path =>
            {
                if (!_networkPathSeen)
                {
                    _networkPathSeen = true;
                    return;
                }

                if (path.Status == Network.NWPathStatus.Satisfied)
                {
                    MobileHost.NotifyNetworkChanged();
                }
            };
            monitor.Start();
            _networkMonitor = monitor;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
        {
        }
    }

    private void BeginBackgroundGraceTask()
    {
        EndBackgroundGraceTask();
        try
        {
            var taskId = UIApplication.SharedApplication.BeginBackgroundTask(
                "OctopusBackgroundNotifications",
                EndBackgroundGraceTask);
            if (taskId == UIApplication.BackgroundTaskInvalid) return;
            _backgroundTaskId = taskId;

            var cts = new CancellationTokenSource();
            _backgroundGraceCts = cts;
            _ = Task.Delay(BackgroundSocketGraceWindow, cts.Token).ContinueWith(
                t =>
                {
                    if (!t.IsCanceled)
                    {
                        UIApplication.SharedApplication.BeginInvokeOnMainThread(EndBackgroundGraceTask);
                    }
                },
                TaskScheduler.Default);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
        {
        }
    }

    private void EndBackgroundGraceTask()
    {
        var cts = Interlocked.Exchange(ref _backgroundGraceCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            cts.Dispose();
        }

        var taskId = _backgroundTaskId;
        if (taskId == UIApplication.BackgroundTaskInvalid) return;
        _backgroundTaskId = UIApplication.BackgroundTaskInvalid;
        try
        {
            UIApplication.SharedApplication.EndBackgroundTask(taskId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NSErrorException)
        {
        }
    }
}

/// <summary>
/// UIWindowSceneDelegate built on <see cref="AwAUISceneDelegate"/> for modern UIKit scene lifecycles.
/// </summary>
[Register("SceneDelegate")]
public sealed class SceneDelegate : AwAUISceneDelegate
{
    protected override IDisposable? OnAttachPlatform(IosPlatform platform) =>
        IosHostBootstrap.Attach(platform);

    public override void DidBecomeActive(UIScene scene)
    {
        base.DidBecomeActive(scene);
        IosHostBootstrap.ApplyNativeInterfaceStyle();
        IosLiveActivityBridge.SyncControlCenterOverridesToPreferences();
        MobileHost.NotifyForegrounded();
    }

    public override void DidEnterBackground(UIScene scene)
    {
        base.DidEnterBackground(scene);
        MobileHost.NotifyBackgrounded();
        IosLiveActivityBridge.ReloadWidgets();
    }
}

public static class Program
{
    private static void Main(string[] args)
    {
        IosHostBootstrap.ConfigureProcess();
        IosApplication.Configure(IosHostBootstrap.Attach);
        UIApplication.Main(args, null, typeof(AppDelegate));
    }
}
