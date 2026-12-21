using System.Net;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.Runtime;
using Android.Util;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.Android;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Remote.Relay;
using AndroidBuild = Android.OS.Build;
using AndroidContext = Android.Content.Context;
using SystemUri = System.Uri;

namespace Octopus.Mobile.Android;

/// <summary>
/// Android runtime permission helper coordinated with <see cref="MainActivity.OnRequestPermissionsResult"/>.
/// </summary>
internal static class AndroidPermissions
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<int, (string Permission, TaskCompletionSource<bool> Asked)> Pending = [];
    private static readonly Dictionary<string, TaskCompletionSource<bool>> InFlight = new(StringComparer.Ordinal);
    private static int s_nextCode = 48100;

    public static Task<bool> EnsureAsync(string permission)
    {
        if (MainActivity.Current is not { } current || !current.TryGetTarget(out var activity))
        {
            return Task.FromResult(false);
        }

        if (activity.CheckSelfPermission(permission) == Permission.Granted)
        {
            return Task.FromResult(true);
        }

        TaskCompletionSource<bool> asked;
        int code;
        lock (Gate)
        {
            if (InFlight.TryGetValue(permission, out var existing))
            {
                return existing.Task;
            }

            asked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            code = s_nextCode++;
            Pending[code] = (permission, asked);
            InFlight[permission] = asked;
        }

        activity.RunOnUiThread(() => activity.RequestPermissions([permission], code));
        return asked.Task;
    }

    public static void Complete(int requestCode, Permission[] results)
    {
        (string Permission, TaskCompletionSource<bool> Asked) entry;
        lock (Gate)
        {
            if (!Pending.Remove(requestCode, out entry))
            {
                return;
            }

            InFlight.Remove(entry.Permission);
        }

        entry.Asked.TrySetResult(results.Length > 0 && results.All(static result => result == Permission.Granted));
    }
}

/// <summary>
/// Android process entry point: initializes bundled TLS roots, hardware-backed Android Keystore secret store,
/// preferences, and <see cref="MobileHost"/> platform hooks before <see cref="MainActivity"/> mounts AwAUI.
/// </summary>
[global::Android.App.Application]
public sealed class AndroidApp : global::Android.App.Application
{
    private const string LogTag = "OctopusApp";

    public AndroidApp(IntPtr handle, JniHandleOwnership ownership)
        : base(handle, ownership)
    {
    }

    public static KeystoreMobileStore? SecretStore { get; private set; }

    public override void OnCreate()
    {
        base.OnCreate();

        ConfigureBundledRoots();

        RelayHttp.HandlerFactory = static automaticDecompression => new BundledRootsAndroidMessageHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = automaticDecompression ? DecompressionMethods.All : DecompressionMethods.None,
        };

        ConfigureHost(this);
    }

    private void ConfigureBundledRoots()
    {
        try
        {
            using var stream = Resources?.OpenRawResource(Resource.Raw.ca_roots);
            if (stream is null) return;
            using var reader = new StreamReader(stream);
            var roots = RelayHttp.LoadPemCertificates(reader.ReadToEnd());
            if (roots.Count > 0)
            {
                AndroidTlsTrust.Initialize(roots);
                RelayHttp.WebSocketCertificateChainPolicyFactory = AndroidTlsTrust.CreateWebSocketChainPolicy;
                RelayHttp.WebSocketCertificateValidationCallback = null;
            }
        }
        catch (Exception ex) when (ex is IOException or Java.Lang.Exception)
        {
            Log.Warn(LogTag, $"Could not load bundled root CAs: {ex.Message}");
        }
    }

    private static void ConfigureHost(AndroidContext context)
    {
        var directory = Path.Combine(context.FilesDir!.AbsolutePath, "octopus");
        Directory.CreateDirectory(directory);

        SecretStore = new KeystoreMobileStore(directory);
        MobilePreferences.Current.Load(directory);

        var deviceName = $"{AndroidBuild.Manufacturer} {AndroidBuild.Model}".Trim();
        MobileHost.DeviceName = string.IsNullOrWhiteSpace(deviceName) ? "Android Phone" : deviceName;

        if (MobileHost.IsDemoEnvironmentRequested())
        {
            MobileHost.Workspace = new DemoWorkspace();
            MobileHost.Account = new DemoAccount();
        }
        else
        {
            MobileHost.RemoteStore = SecretStore;
        }

        var notifications = new AndroidNotificationBridge(context);
        var liveActivity = new AndroidLiveActivityBridge(context, directory);

        MobileHost.OpenBrowser = address => OpenBrowser(context, address);
        MobileHost.SupportsAppleSignIn = false;
        MobileHost.SupportsExternalTopUp = true;
        MobileHost.ScanQrCode = () => AndroidQrScanner.ScanAsync(context);
        MobileHost.Updater = new MobileUpdater(new AndroidUpdatePlatform(context), MobilePreferences.Current);
        MobileHost.OnNotificationDispatched = notifications.Dispatch;
        MobileHost.OnLiveActivitySync = liveActivity.Sync;
        MobileHost.Voice = new MobileVoiceService
        {
            IsAvailable = AndroidVoiceBridge.IsSpeechRecognitionAvailable(context),
        };
        MobileHost.NativeVoiceRecognizer = (language, ct) => AndroidVoiceBridge.RecognizeAsync(context, language, ct);
        MobileHost.CaptureAudioAsync = ct => AndroidVoiceBridge.CaptureWavAsync(context, ct);
    }

    private static void OpenBrowser(AndroidContext context, SystemUri address)
    {
        if (address.Scheme is not ("https" or "http")) return;
        var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(address.AbsoluteUri));
        intent.AddFlags(ActivityFlags.NewTask);
        try
        {
            context.StartActivity(intent);
        }
        catch (ActivityNotFoundException)
        {
        }
    }
}

/// <summary>
/// Main Android Activity built on <see cref="AwAUIAndroidActivity"/>:
/// hosts <see cref="MobileAwApplication"/> via <see cref="SingleViewApplicationLifetime"/>,
/// wires edge-to-edge safe areas, system bars, predictive back navigation, network change monitoring,
/// deep links, share intents, and native ML Kit QR scanning.
/// </summary>
[Activity(
    Label = "Octopus",
    MainLauncher = true,
    Icon = "@mipmap/octopus",
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar",
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation
        | ConfigChanges.ScreenSize
        | ConfigChanges.UiMode
        | ConfigChanges.ScreenLayout
        | ConfigChanges.SmallestScreenSize
        | ConfigChanges.Density
        | ConfigChanges.FontScale
        | ConfigChanges.Keyboard
        | ConfigChanges.KeyboardHidden,
    WindowSoftInputMode = global::Android.Views.SoftInput.AdjustResize)]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable], DataScheme = "octopus")]
[IntentFilter([Intent.ActionSend], Categories = [Intent.CategoryDefault], DataMimeType = "text/plain", Label = "Octopus")]
[MetaData("android.app.shortcuts", Resource = "@xml/shortcuts")]
public sealed class MainActivity : AwAUIAndroidActivity
{
    private ConnectivityManager? _connectivityManager;
    private ConnectivityManager.NetworkCallback? _networkCallback;

    internal static WeakReference<MainActivity>? Current { get; private set; }

    protected override IDisposable? OnAttachPlatform(AndroidPlatform platform, Bundle? savedInstanceState)
    {
        Current = new WeakReference<MainActivity>(this);
        RegisterNetworkCallback();
        DispatchCustomIntent(Intent);

        var window = (AndroidWindow)platform.CreateWindow(new WindowOptions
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
            },
        };

        var attachment = lifetime.Attach(application);
        return new AndroidHostSession(attachment, renderer, UnregisterNetworkCallback);
    }

    protected override void OnResume()
    {
        base.OnResume();
        Current = new WeakReference<MainActivity>(this);
        MobileHost.NotifyForegrounded();
    }

    protected override void OnStop()
    {
        base.OnStop();
        // Launching our own full-screen QrScannerActivity covers MainActivity without leaving the app.
        if (!AndroidQrScanner.IsActive)
        {
            MobileHost.NotifyBackgrounded();
        }
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, [GeneratedEnum] Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        AndroidPermissions.Complete(requestCode, grantResults);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        DispatchCustomIntent(intent);
    }

    private void RegisterNetworkCallback()
    {
        if (_networkCallback is not null || !OperatingSystem.IsAndroidVersionAtLeast(24)) return;
        try
        {
            if (GetSystemService(ConnectivityService) is not ConnectivityManager manager) return;
            var callback = new NetworkChangeCallback();
            manager.RegisterDefaultNetworkCallback(callback);
            _connectivityManager = manager;
            _networkCallback = callback;
        }
        catch (Exception ex) when (ex is Java.Lang.SecurityException or Java.Lang.RuntimeException)
        {
        }
    }

    private void UnregisterNetworkCallback()
    {
        if (_connectivityManager is { } manager && _networkCallback is { } callback)
        {
            try
            {
                manager.UnregisterNetworkCallback(callback);
            }
            catch (Exception ex) when (ex is Java.Lang.IllegalArgumentException or Java.Lang.RuntimeException)
            {
            }

            callback.Dispose();
        }

        _networkCallback = null;
        _connectivityManager = null;
    }

    private static void DispatchCustomIntent(Intent? intent)
    {
        if (intent is null) return;
        if (string.Equals(intent.Action, Intent.ActionSend, StringComparison.Ordinal))
        {
            var sharedText = intent.GetStringExtra(Intent.ExtraText);
            var subject = intent.GetStringExtra(Intent.ExtraSubject);
            if (!string.IsNullOrWhiteSpace(sharedText) || !string.IsNullOrWhiteSpace(subject))
            {
                var query = SystemUri.EscapeDataString(string.IsNullOrWhiteSpace(subject) ? sharedText! : $"{subject}\n{sharedText}");
                if (SystemUri.TryCreate($"octopus://dispatch?text={query}", UriKind.Absolute, out var dispatchUri))
                {
                    MobileHost.HandleDeepLink(dispatchUri);
                }
            }

            return;
        }

        if (intent.DataString is { Length: > 0 } raw && SystemUri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            MobileHost.HandleDeepLink(uri);
        }
    }

    private sealed class NetworkChangeCallback : ConnectivityManager.NetworkCallback
    {
        private int _seenInitial;

        public override void OnAvailable(Network network)
        {
            if (Interlocked.Exchange(ref _seenInitial, 1) == 0) return;
            MobileHost.NotifyNetworkChanged();
        }

        public override void OnLost(Network network)
        {
            if (Volatile.Read(ref _seenInitial) == 0) return;
            MobileHost.NotifyNetworkChanged();
        }
    }

    private sealed class AndroidHostSession(IDisposable attachment, SoftwareRenderBackend renderer, Action onDispose) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            onDispose();
            attachment.Dispose();
            renderer.Dispose();
        }
    }
}
