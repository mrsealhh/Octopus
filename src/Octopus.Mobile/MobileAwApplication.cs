using AwA.Arc;
using AwA.Arc.Mobile;
using AwA.Arc.QrCode;
using AwA.Arc.Special;
using AwA.Arc.Terminal;
using AwA.Arc.Video;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile;

/// <summary>Outcome of invoking native iOS Sign in with Apple (<c>ASAuthorizationController</c>).</summary>
public enum NativeAppleSignInStatus
{
    Succeeded,
    Cancelled,
    Unavailable,
    Failed,
}

public sealed record NativeAppleSignInResult(
    NativeAppleSignInStatus Status,
    string? IdentityToken = null,
    string? AuthorizationCode = null,
    string? FullName = null,
    string? ErrorMessage = null);

/// <summary>
/// Shared platform-host seam configured by Android, iOS, HarmonyOS, Desktop preview, or Headless tests
/// before <see cref="MobileAwApplication"/> starts. Uses <see cref="LiveRemoteWorkspace"/> whenever a
/// paired host or relay configuration exists, falling back cleanly to deterministic demo/onboarding data
/// (<see cref="DemoWorkspace"/>) when unpaired.
/// </summary>
public static class MobileHost
{
    private static readonly object DeepLinkGate = new();
    private static Uri? s_pendingDeepLink;
    private static int s_backgrounded;
    private static IRemoteWorkspace s_workspace = new DemoWorkspace();
    private static IAccountSession s_account = new DemoAccount();
    private static bool s_workspaceExplicitlySet;

    public static IRemoteWorkspace Workspace
    {
        get => s_workspace;
        set
        {
            s_workspace = value ?? throw new ArgumentNullException(nameof(value));
            s_workspaceExplicitlySet = true;
        }
    }

    public static IAccountSession Account
    {
        get => s_account;
        set => s_account = value ?? throw new ArgumentNullException(nameof(value));
    }

    public static MobileRemoteClientBridge? RemoteBridge { get; set; }
    public static IMobileRemoteStore? RemoteStore { get; set; }
    public static string? DeviceName { get; set; }
    public static string? OfficialRelayServer { get; set; }
    public static MobileUpdater Updater { get; set; } = MobileUpdater.Unsupported;
    public static MobileVoiceService Voice { get; set; } = new();
    public static MobileNotificationRouter Notifications { get; set; } = new();
    public static MobileDiagnosticsService Diagnostics { get; set; } = new();
    public static Action<MobileNotificationItem>? OnNotificationDispatched { get; set; }
    public static Action<MobileLiveActivitySnapshot>? OnLiveActivitySync { get; set; }
    public static Func<string, CancellationToken, Task<string>>? NativeVoiceRecognizer { get; set; }
    public static Func<CancellationToken, Task<byte[]>>? CaptureAudioAsync { get; set; }
    public static Action<Uri> OpenBrowser { get; set; } = static _ => { };
    public static Func<Task<string?>>? ScanQrCode { get; set; }
    public static bool SupportsAppleSignIn { get; set; } = OperatingSystem.IsIOS();
    public static bool SupportsExternalTopUp { get; set; } = !OperatingSystem.IsIOS();
    public static Func<CancellationToken, Task<NativeAppleSignInResult>>? NativeAppleSignIn { get; set; }
    public static MobilePlatformBridge? PlatformBridge { get; internal set; }

    internal static bool HasExplicitWorkspace => s_workspaceExplicitlySet;

    public static bool IsBackgrounded => Volatile.Read(ref s_backgrounded) != 0;

    /// <summary>Returns true when <c>OCTOPUS_DEMO=1</c> (or true/yes) explicitly opts into deterministic demo mode.</summary>
    public static bool IsDemoEnvironmentRequested()
    {
        var raw = Environment.GetEnvironmentVariable("OCTOPUS_DEMO")?.Trim();
        return string.Equals(raw, "1", StringComparison.Ordinal)
            || string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "yes", StringComparison.OrdinalIgnoreCase);
    }

    public static event Action<Uri>? DeepLinkReceived;
    public static event Action? Backgrounded;
    public static event Action? Foregrounded;

    /// <summary>
    /// Probes <paramref name="store"/> for a paired host or saved relay configuration and binds
    /// <see cref="LiveRemoteWorkspace"/> + <see cref="RelayMobileAccountSession"/> into <see cref="MobileHost"/>
    /// when configured (or when <paramref name="bindEvenWhenUnpaired"/> is true). Returns <see langword="false"/>
    /// and leaves the demo/onboarding workspace untouched when unpaired.
    /// </summary>
    public static bool TryBindLiveRemote(
        IMobileRemoteStore store,
        out MobileRemoteClientBridge? boundBridge,
        string? deviceName = null,
        string? officialServer = null,
        Action<Action>? dispatchToUi = null,
        bool startBackgroundRefresh = true,
        bool bindEvenWhenUnpaired = false)
    {
        ArgumentNullException.ThrowIfNull(store);

        var resolvedName = !string.IsNullOrWhiteSpace(deviceName)
            ? deviceName.Trim()
            : !string.IsNullOrWhiteSpace(DeviceName)
                ? DeviceName.Trim()
                : $"{Environment.MachineName} (Mobile)";
        var resolvedOfficial = officialServer ?? OfficialRelayServer;

        var candidate = new MobileRemoteClientBridge(
            store,
            resolvedName,
            resolvedOfficial,
            dispatchToUi,
            dial: null,
            startBackgroundRefresh: false);

        try
        {
            candidate.Load();
            var hasLiveConfig = HasLiveRemoteConfiguration(candidate);
            if (!hasLiveConfig && !bindEvenWhenUnpaired)
            {
                candidate.Dispose();
                boundBridge = null;
                return false;
            }

            if (startBackgroundRefresh)
            {
                var liveBridge = new MobileRemoteClientBridge(
                    store,
                    resolvedName,
                    resolvedOfficial,
                    dispatchToUi,
                    dial: null,
                    startBackgroundRefresh: true);
                candidate.Dispose();
                liveBridge.Load();
                candidate = liveBridge;
            }

            candidate.BindToMobileHost();
            RemoteBridge = candidate;
            boundBridge = candidate;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            candidate.Dispose();
            boundBridge = null;
            return false;
        }
    }

    internal static bool HasLiveRemoteConfiguration(MobileRemoteClientBridge bridge) =>
        bridge.LiveWorkspace.HasPairedHosts
        || bridge.Account.IsSignedIn
        || bridge.Account.IsLocalOnly
        || !string.IsNullOrWhiteSpace(bridge.Settings.Custom);

    public static void NotifyBackgrounded()
    {
        if (Interlocked.Exchange(ref s_backgrounded, 1) != 0) return;
        Workspace.OnAppBackgrounded();
        Backgrounded?.Invoke();
    }

    public static void NotifyForegrounded()
    {
        if (Interlocked.Exchange(ref s_backgrounded, 0) == 0) return;
        Workspace.OnAppForegrounded();
        Foregrounded?.Invoke();
    }

    public static void NotifyNetworkChanged()
    {
        if (IsBackgrounded) return;
        Workspace.OnNetworkChanged();
    }

    public static void HandleDeepLink(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;

        Action<Uri>? handlers;
        lock (DeepLinkGate)
        {
            handlers = DeepLinkReceived;
            if (handlers is null)
            {
                s_pendingDeepLink = uri;
            }
        }
        handlers?.Invoke(uri);
    }

    internal static Uri? TakePendingDeepLink()
    {
        lock (DeepLinkGate)
        {
            var pending = s_pendingDeepLink;
            s_pendingDeepLink = null;
            return pending;
        }
    }

    internal static void ResetForTests()
    {
        lock (DeepLinkGate)
        {
            s_pendingDeepLink = null;
        }
        Interlocked.Exchange(ref s_backgrounded, 0);
        s_workspace = new DemoWorkspace();
        s_account = new DemoAccount();
        s_workspaceExplicitlySet = false;
        RemoteBridge = null;
        RemoteStore = null;
        DeviceName = null;
        OfficialRelayServer = null;
        Updater = MobileUpdater.Unsupported;
        Voice = new MobileVoiceService();
        Notifications = new MobileNotificationRouter();
        Diagnostics = new MobileDiagnosticsService();
        OnNotificationDispatched = null;
        OnLiveActivitySync = null;
        NativeVoiceRecognizer = null;
        CaptureAudioAsync = null;
        OpenBrowser = static _ => { };
        ScanQrCode = null;
    }
}

/// <summary>
/// Cross-platform AwAUI mobile application entry point.
/// Registers all Arc &amp; Arc.Mobile controls, connects <see cref="LiveRemoteWorkspace"/> whenever a paired
/// host or relay configuration exists (falling back cleanly to demo/onboarding when unpaired), attaches
/// <see cref="MobilePlatformBridge"/> to <see cref="SingleViewApplicationLifetime"/> (phones) or
/// <see cref="DesktopApplicationLifetime"/> (preview), and mounts <see cref="MobileAwShell"/>.
/// </summary>
public sealed class MobileAwApplication : Application
{
    public const double PreviewWidth = 390;
    public const double PreviewHeight = 844;

    private readonly PlatformBackend? _platform;
    private readonly MobilePlatformBridge? _explicitBridge;
    private readonly Func<MobileAwShell>? _shellFactory;
    private readonly IMobileRemoteStore? _remoteStore;
    private readonly string? _deviceName;
    private readonly string? _officialServer;
    private readonly bool _preferLiveRemote;
    private readonly bool _ownsBridge;
    private MobileRemoteClientBridge? _ownedRemoteBridge;

    public MobileAwApplication()
        : this(platform: null, bridge: null, shellFactory: null)
    {
    }

    public MobileAwApplication(
        PlatformBackend? platform = null,
        MobilePlatformBridge? bridge = null,
        Func<MobileAwShell>? shellFactory = null,
        IMobileRemoteStore? remoteStore = null,
        string? deviceName = null,
        string? officialServer = null,
        bool preferLiveRemote = false)
    {
        _platform = platform;
        _explicitBridge = bridge;
        _ownsBridge = bridge is null;
        _shellFactory = shellFactory;
        _remoteStore = remoteStore;
        _deviceName = deviceName;
        _officialServer = officialServer;
        _preferLiveRemote = preferLiveRemote;
    }

    public MobilePlatformBridge? PlatformBridge { get; private set; }

    public MobileRemoteClientBridge? RemoteBridge { get; private set; }

    public bool IsUsingLiveRemote => MobileHost.Workspace is LiveRemoteWorkspace;

    public MobileAwShell? Shell { get; private set; }

    public override void Initialize()
    {
        ArcMobileControls.Register();
        ArcBundleControls.Register();
        ArcTerminalControls.Register();
        ArcVideoControls.Register();
        ArcQrCodeControls.Register();
        ArcSpecialControls.Register();
        ArcTheme.Register();
        MobileThemeStyles.Register();

        PlatformBridge = _explicitBridge ?? new MobilePlatformBridge(_platform);
        MobileHost.PlatformBridge = PlatformBridge;

        ResolveWorkspaceProvider();

        MobilePreferences.Current.ApplyLanguage();
        MobilePreferences.Current.ApplyTheme();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var bridge = PlatformBridge ?? new MobilePlatformBridge(_platform);
        PlatformBridge = bridge;
        MobileHost.PlatformBridge = bridge;

        var shell = _shellFactory is not null
            ? _shellFactory()
            : CreateShell(bridge);
        Shell = shell;

        switch (Lifetime)
        {
            case SingleViewApplicationLifetime singleView:
                bridge.AttachWindow(singleView.Window);
                singleView.MainView = shell;
                break;

            case DesktopApplicationLifetime desktop:
                var window = new Window(new WindowOptions
                {
                    Title = "Octopus Mobile",
                    Size = new Size((float)PreviewWidth, (float)PreviewHeight),
                    MinWidth = 320,
                    MinHeight = 568,
                    Resizable = true,
                    StartupLocation = WindowStartupLocation.CenterScreen,
                })
                {
                    Content = shell,
                };
                desktop.MainWindow = window;
                break;
        }
    }

    public override void OnExit(int exitCode)
    {
        if (_ownedRemoteBridge is not null)
        {
            if (ReferenceEquals(MobileHost.RemoteBridge, _ownedRemoteBridge))
            {
                MobileHost.RemoteBridge = null;
            }

            _ownedRemoteBridge.Dispose();
            _ownedRemoteBridge = null;
        }

        RemoteBridge = null;

        if (_ownsBridge)
        {
            PlatformBridge?.Dispose();
        }
        if (ReferenceEquals(MobileHost.PlatformBridge, PlatformBridge))
        {
            MobileHost.PlatformBridge = null;
        }
        PlatformBridge = null;
        Shell?.DetachBackNavigation();
        Shell = null;
    }

    public static MobileAwShell CreateShell(MobilePlatformBridge? bridge = null) =>
        new(
            MobileHost.Workspace,
            MobileHost.Account,
            MobileHost.Updater,
            MobileHost.Voice,
            bridge ?? MobileHost.PlatformBridge ?? new MobilePlatformBridge());

    /// <summary>Returns true when <paramref name="dataDirectory"/> contains persisted paired hosts, relay session, or relay settings.</summary>
    public static bool HasConfiguredRemoteData(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !Directory.Exists(dataDirectory))
        {
            return false;
        }

        try
        {
            var hostsFile = Path.Combine(dataDirectory, "hosts.json");
            if (File.Exists(hostsFile) && new FileInfo(hostsFile).Length > 2)
            {
                return true;
            }

            var sessionFile = Path.Combine(dataDirectory, "secrets", "relay-session");
            if (File.Exists(sessionFile) && new FileInfo(sessionFile).Length > 0)
            {
                return true;
            }

            var serverFile = Path.Combine(dataDirectory, "server.txt");
            if (File.Exists(serverFile) && !string.IsNullOrWhiteSpace(File.ReadAllText(serverFile)))
            {
                return true;
            }

            var modeFile = Path.Combine(dataDirectory, "mode.txt");
            if (File.Exists(modeFile) && string.Equals(File.ReadAllText(modeFile).Trim(), "local", StringComparison.Ordinal))
            {
                return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    private void ResolveWorkspaceProvider()
    {
        if (MobileHost.Workspace is LiveRemoteWorkspace)
        {
            RemoteBridge = MobileHost.RemoteBridge;
            return;
        }

        Action<Action>? dispatchToUi = _platform is not null
            ? action => _platform.Dispatcher.Post(action)
            : null;

        if (MobileHost.HasExplicitWorkspace && !_preferLiveRemote)
        {
            return;
        }

        var explicitStore = _remoteStore ?? MobileHost.RemoteStore;
        if (explicitStore is not null)
        {
            if (MobileHost.TryBindLiveRemote(
                explicitStore,
                out var bound,
                _deviceName ?? MobileHost.DeviceName,
                _officialServer ?? MobileHost.OfficialRelayServer,
                dispatchToUi,
                startBackgroundRefresh: true,
                bindEvenWhenUnpaired: true) && bound is not null)
            {
                _ownedRemoteBridge = bound;
                RemoteBridge = bound;
                _ = bound.LiveWorkspace.RefreshAsync();
            }

            return;
        }

        var defaultDir = ResolveDefaultRemoteDataDirectory();
        if (!HasConfiguredRemoteData(defaultDir) && !_preferLiveRemote)
        {
            return;
        }

        var fileStore = new FileMobileRemoteStore(defaultDir);
        if (MobileHost.TryBindLiveRemote(
            fileStore,
            out var autoBound,
            _deviceName ?? MobileHost.DeviceName,
            _officialServer ?? MobileHost.OfficialRelayServer,
            dispatchToUi,
            startBackgroundRefresh: true,
            bindEvenWhenUnpaired: _preferLiveRemote) && autoBound is not null)
        {
            _ownedRemoteBridge = autoBound;
            RemoteBridge = autoBound;
            _ = autoBound.LiveWorkspace.RefreshAsync();
        }
    }

    private static string ResolveDefaultRemoteDataDirectory() =>
        Environment.GetEnvironmentVariable("OCTOPUS_MOBILE_DATA_DIR") is { Length: > 0 } given
            ? given
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Octopus", "mobile-awaui");
}
