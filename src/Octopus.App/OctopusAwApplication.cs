using System.Globalization;
using AwA.Arc;
using AwA.Arc.Dock;
using AwA.Arc.Terminal;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Activity;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Windows;
using Octopus.Core.Plugins;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Runtime.Services;
using Octopus.Storage;
using Octopus.Updates;

namespace Octopus.App;

/// <summary>
/// Cross-platform AwAUI application entry point for Octopus.
/// Supports both isolated test construction (preserving backward compatibility for unit tests)
/// and live desktop runtime construction backed by <see cref="AwAppHost"/> and <see cref="AwWorkbenchRuntime"/>.
/// </summary>
public sealed class OctopusAwApplication : Application
{
    private const string TrayIconResourceName = "Octopus.App.Assets.Icon.octopus.png";

    private readonly ISettingsStore _settings;
    private readonly PlatformBackend? _platform;
    private readonly Func<AwThemeService, Node>? _shellFactory;
    private readonly Func<AwWorkbenchRuntime, Node>? _liveShellFactory;
    private readonly bool _initialDarkOverride;
    private readonly ShutdownMode _shutdownMode;
    private readonly bool _useLiveHost;
    private IDisposable? _windowPlacementTracker;
    private IDisposable? _protocolServer;
    private ISettingsStore? _subscribedSettings;
    private AwThemeService? _subscribedThemeService;
    private IItemActivityService? _subscribedTrayActivity;
    private AwWorkbenchRuntime? _subscribedTrayRuntime;
    private DesktopApplicationLifetime? _trayDesktop;
    private string? _lastTrayStatusHeader;
    private string? _lastTrayToolTip;
    private string? _lastTrayLanguage;
    private bool _trayLanguageSubscribed;
    private Window? _trackedMainWindow;
    private Bitmap? _trayIconBitmap;
    private bool _explicitQuitRequested;
    private bool _hideMainWindowAfterAttach;
    private bool _isMainWindowActive = true;
    private bool _applyingWindowGlass;
    private bool? _lastSyncedLaunchAtLogin;

    public OctopusAwApplication()
        : this(settings: null, platform: null, shellFactory: null, initialDarkOverride: false, shutdownMode: ShutdownMode.OnLastWindowClose)
    {
    }

    public OctopusAwApplication(
        ISettingsStore? settings = null,
        PlatformBackend? platform = null,
        Func<AwThemeService, Node>? shellFactory = null,
        bool initialDarkOverride = false,
        ShutdownMode shutdownMode = ShutdownMode.OnLastWindowClose)
    {
        _settings = settings ?? new VolatileSettingsStore();
        _platform = platform;
        _shellFactory = shellFactory;
        _initialDarkOverride = initialDarkOverride;
        _shutdownMode = shutdownMode;
        _useLiveHost = false;
    }

    private OctopusAwApplication(
        PlatformBackend? platform,
        Func<AwWorkbenchRuntime, Node>? liveShellFactory,
        bool initialDarkOverride,
        ShutdownMode shutdownMode)
    {
        _settings = new VolatileSettingsStore();
        _platform = platform;
        _liveShellFactory = liveShellFactory;
        _initialDarkOverride = initialDarkOverride;
        _shutdownMode = shutdownMode;
        _useLiveHost = true;
    }

    /// <summary>
    /// Creates an <see cref="OctopusAwApplication"/> wired to the real <see cref="AwAppHost"/> DI container
    /// and <see cref="AwWorkbenchRuntime"/> coordinator for desktop execution and end-to-end integration tests.
    /// </summary>
    public static OctopusAwApplication CreateLive(
        PlatformBackend? platform = null,
        Func<AwWorkbenchRuntime, Node>? liveShellFactory = null,
        bool initialDarkOverride = false,
        ShutdownMode shutdownMode = ShutdownMode.OnLastWindowClose) =>
        new(platform, liveShellFactory, initialDarkOverride, shutdownMode);

    /// <summary>Active runtime Arc + Octopus theme service for this application instance.</summary>
    public AwThemeService? ThemeService { get; private set; }

    /// <summary>Active platform service adapters bound to this application's host backend.</summary>
    public AwPlatformServices? PlatformServices { get; private set; }

    /// <summary>Active live workbench runtime coordinator when booted via <see cref="CreateLive"/>.</summary>
    public AwWorkbenchRuntime? Runtime { get; private set; }

    /// <summary>Active window chrome controller attached to the desktop main window.</summary>
    public AwWindowChromeController? ChromeController { get; private set; }

    /// <summary>Manager tracking detached frameless session windows owned by this application.</summary>
    public DetachedSessionWindowManager? DetachedWindows { get; private set; }

    /// <summary>Background and post-startup memory trim coordinator attached to the main window and renderer.</summary>
    public AwBackgroundMemoryTrimService? MemoryTrimService { get; private set; }

    /// <summary>True when <see cref="AwWindowPlacementTracker"/> is currently attached to the desktop main window.</summary>
    public bool IsWindowPlacementTracked => _windowPlacementTracker is not null;

    /// <summary>True when the desktop system tray icon has been attached and shown.</summary>
    public bool IsTrayAttached { get; private set; }

    /// <summary>Optional <see cref="IWindowGlass"/> override used by tests.</summary>
    internal IWindowGlass? WindowGlassOverride { get; set; }

    private ISettingsStore EffectiveSettings => Runtime?.Settings ?? _settings;

    private bool IsHeadlessPlatform =>
        string.Equals((PlatformServices?.Platform ?? _platform)?.Name, "Headless", StringComparison.OrdinalIgnoreCase);

    public override void Initialize()
    {
        // Register only essential startup stylesheets (primitives, dock, terminal, theme tokens).
        // Editor and QR code controls self-register lazily when mounted; Charts/Tables/Extras are unused.
        ArcControls.RegisterPrimitives();
        ArcDockControls.Register();
        ArcTerminalControls.Register();
        ArcTheme.Register();
        OctopusThemeStyles.Register();

        if (_useLiveHost)
        {
            if (_platform is not null && !AwAppHost.IsInitialized)
            {
                AwAppHost.PlatformBackend = _platform;
            }

            PlatformServices = AwAppHost.Get<AwPlatformServices>();
            ThemeService = AwAppHost.Get<AwThemeService>();
            Runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            Runtime.InitializeAsync().GetAwaiter().GetResult();
        }
        else
        {
            PlatformServices = new AwPlatformServices(_platform);
            ThemeService = new AwThemeService(_settings, PlatformServices.AppearancePreference);
        }

        if (_initialDarkOverride)
        {
            ThemeService.SetTheme("dark");
        }
        else
        {
            ThemeService.ApplyCurrent();
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var themeService = ThemeService ?? new AwThemeService(_settings);
        var chromeController = new AwWindowChromeController();
        var detachedWindows = new DetachedSessionWindowManager();
        ChromeController = chromeController;
        DetachedWindows = detachedWindows;

        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                var effectiveSettings = EffectiveSettings;
                _subscribedSettings = effectiveSettings;
                effectiveSettings.Changed += OnSettingsChanged;
                _subscribedThemeService = themeService;
                themeService.ThemeApplied += OnThemeApplied;

                desktop.ShutdownMode = _shutdownMode;
                var startInTray = !IsHeadlessPlatform && ShouldStartInTray(desktop.Args, effectiveSettings.Current);

                if (startInTray && PlatformServices?.Tray.IsSupported == true && AttachTray(desktop))
                {
                    // Keep the desktop loop alive with only the tray icon until the user opens the window or quits.
                    desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                }
                else
                {
                    _ = EnsureMainWindow(desktop, themeService, chromeController, detachedWindows);

                    if (!IsHeadlessPlatform && effectiveSettings.Current.Tray.Enabled)
                    {
                        _ = AttachTray(desktop);
                    }

                    if (startInTray)
                    {
                        // PlatformBackend attaches during ConfigureHost when booted via AwAppBuilder;
                        // hide the main window once the tray attaches there.
                        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                        _hideMainWindowAfterAttach = true;
                    }
                }

                if (_useLiveHost && !IsHeadlessPlatform)
                {
                    StartDesktopBackgroundServices(desktop, effectiveSettings);
                }

                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = CreateShell(themeService, chromeController, detachedWindows);
                break;
        }
    }

    /// <summary>
    /// Attaches the live host <see cref="PlatformBackend"/>, <see cref="UIRoot"/>, and optional <see cref="RenderBackend"/>
    /// once the desktop host creates its native window, upgrading platform services, OS appearance tracking,
    /// system tray, and background memory trimming.
    /// </summary>
    public void AttachPlatform(PlatformBackend platform, UIRoot? root, RenderBackend? renderer = null)
    {
        ArgumentNullException.ThrowIfNull(platform);

        PlatformServices?.Attach(platform, root);
        ThemeService?.AttachAppearancePreference(PlatformServices?.AppearancePreference);
        ApplyWindowGlass();

        if (Lifetime is DesktopApplicationLifetime desktop && !IsHeadlessPlatform)
        {
            if (EffectiveSettings.Current.Tray.Enabled && !IsTrayAttached)
            {
                _ = AttachTray(desktop);
            }

            EnsureMemoryTrimService(renderer);
            MemoryTrimService?.SchedulePostStartupCompaction();

            if (_hideMainWindowAfterAttach && IsTrayAttached && _trackedMainWindow is not null)
            {
                _hideMainWindowAfterAttach = false;
                PlatformServices?.Dispatcher.Post(HideMainWindowToTray);
            }
        }
        else if (renderer is not null)
        {
            MemoryTrimService?.AttachRenderer(renderer);
        }
    }

    /// <summary>
    /// Attaches the desktop system tray icon (dynamic activity status header / Show / Hide / Check for Updates / Quit)
    /// and wires foreground restoration through <see cref="ChromeController"/> (<see cref="WindowsMinimizeRestoreGuard"/>).
    /// </summary>
    public bool AttachTray(DesktopApplicationLifetime desktop)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        if (IsTrayAttached || PlatformServices?.Tray is not { IsSupported: true } tray)
        {
            return IsTrayAttached;
        }

        _trayIconBitmap ??= LoadTrayIconBitmap();
        _trayDesktop = desktop;

        var (workingCount, waitingCount) = GetTrayActivityCounts();
        var (statusHeader, toolTip) = FormatTrayStatus(workingCount, waitingCount);
        var menu = BuildTrayMenu(desktop, statusHeader);
        _lastTrayStatusHeader = statusHeader;
        _lastTrayToolTip = toolTip;
        _lastTrayLanguage = AppLangResources.CurrentLanguage;

        tray.Clicked += RestoreMainWindowForeground;
        tray.DoubleClicked += RestoreMainWindowForeground;
        IsTrayAttached = tray.Show(
            toolTip: toolTip,
            menu: menu,
            icon: _trayIconBitmap,
            isTemplateIcon: OperatingSystem.IsMacOS());

        if (IsTrayAttached)
        {
            SubscribeTrayStatusSources();
        }

        return IsTrayAttached;
    }

    /// <summary>Refreshes the system tray status header and tooltip to reflect active working/waiting counts.</summary>
    public void RefreshTrayStatus()
    {
        if (!IsTrayAttached
            || _trayDesktop is not { } desktop
            || PlatformServices?.Tray is not { IsSupported: true } tray)
        {
            return;
        }

        var (workingCount, waitingCount) = GetTrayActivityCounts();
        var (statusHeader, toolTip) = FormatTrayStatus(workingCount, waitingCount);
        var currentLanguage = AppLangResources.CurrentLanguage;
        var languageChanged = !string.Equals(_lastTrayLanguage, currentLanguage, StringComparison.OrdinalIgnoreCase);

        if (!languageChanged
            && string.Equals(_lastTrayStatusHeader, statusHeader, StringComparison.Ordinal)
            && string.Equals(_lastTrayToolTip, toolTip, StringComparison.Ordinal))
        {
            return;
        }

        _lastTrayStatusHeader = statusHeader;
        _lastTrayToolTip = toolTip;
        _lastTrayLanguage = currentLanguage;

        var menu = BuildTrayMenu(desktop, statusHeader);
        _ = tray.Show(
            toolTip: toolTip,
            menu: menu,
            icon: _trayIconBitmap,
            isTemplateIcon: OperatingSystem.IsMacOS());
    }

    /// <summary>
    /// Synchronizes AwAUI <see cref="Window.Backdrop"/>, platform <see cref="IWindowGlass"/>, and
    /// <see cref="AwThemeService.WindowGlassRuntime"/> for the active theme and OS accessibility preferences.
    /// </summary>
    public void ApplyWindowGlass()
    {
        if (_applyingWindowGlass || ThemeService is not { } themeService)
        {
            return;
        }

        _applyingWindowGlass = true;
        try
        {
            var windowGlass = ResolveWindowGlass();
            var accessibility = windowGlass?.GetAccessibilityState() ?? PlatformAccessibilityState.Default;
            var glass = themeService.ActiveComposedTheme?.Effects?.Glass;
            var (desiredBackdrop, desiredMaterial) = MapWindowGlass(glass, accessibility);

            var nativeBackdropActive = false;
            if (_trackedMainWindow is { IsClosed: false } window)
            {
                if (window.Backdrop != desiredBackdrop)
                {
                    window.Backdrop = desiredBackdrop;
                }

                if (windowGlass is not null
                    && window.TryGetPlatformHandle() is { Handle: var handle }
                    && handle != IntPtr.Zero)
                {
                    windowGlass.Apply(handle, desiredMaterial, themeService.IsDark);
                }

                nativeBackdropActive = desiredBackdrop != WindowBackdrop.None && !IsHeadlessPlatform;
            }

            themeService.UpdateWindowGlassRuntime(new AwWindowGlassRuntime(
                NativeBackdropActive: nativeBackdropActive,
                WindowActive: _isMainWindowActive,
                ReduceTransparency: accessibility.ReduceTransparency,
                ReduceMotion: accessibility.ReduceMotion));
        }
        finally
        {
            _applyingWindowGlass = false;
        }
    }

    internal static (WindowBackdrop Backdrop, WindowGlassMaterial Material) MapWindowGlass(
        GlassEffect? glass,
        PlatformAccessibilityState accessibility)
    {
        if (glass is null
            || accessibility.ReduceTransparency
            || glass.Backdrop is GlassBackdropKind.None or GlassBackdropKind.Simulated)
        {
            return (WindowBackdrop.None, WindowGlassMaterial.None);
        }

        var backdrop = glass.Backdrop switch
        {
            GlassBackdropKind.Vibrancy => WindowBackdrop.Vibrancy,
            GlassBackdropKind.Acrylic => WindowBackdrop.Acrylic,
            GlassBackdropKind.Mica => WindowBackdrop.Mica,
            _ => WindowBackdrop.None,
        };

        var material = glass.Material switch
        {
            GlassMaterialKind.Sidebar => WindowGlassMaterial.Sidebar,
            GlassMaterialKind.UnderWindow => WindowGlassMaterial.UnderWindow,
            GlassMaterialKind.Hud => WindowGlassMaterial.Hud,
            GlassMaterialKind.Liquid => WindowGlassMaterial.Liquid,
            _ => WindowGlassMaterial.UnderWindow,
        };

        return backdrop == WindowBackdrop.None
            ? (WindowBackdrop.None, WindowGlassMaterial.None)
            : (backdrop, material);
    }

    internal static (string StatusHeader, string ToolTip) FormatTrayStatus(int workingCount, int waitingCount)
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        if (waitingCount > 0 && workingCount > 0)
        {
            var waitingText = string.Format(
                CultureInfo.CurrentCulture,
                AppLangResources.Get(AppLangResourceKind.TrayWaiting),
                waitingCount);
            var workingSuffix = isZh
                ? string.Create(CultureInfo.CurrentCulture, $"{workingCount} 运行中")
                : string.Create(CultureInfo.CurrentCulture, $"{workingCount} running");
            var combined = $"{waitingText} · {workingSuffix}";
            return (combined, combined);
        }

        if (waitingCount > 0)
        {
            var waitingText = string.Format(
                CultureInfo.CurrentCulture,
                AppLangResources.Get(AppLangResourceKind.TrayWaiting),
                waitingCount);
            return (waitingText, waitingText);
        }

        if (workingCount > 0)
        {
            var workingText = isZh
                ? string.Create(CultureInfo.CurrentCulture, $"Octopus · {workingCount} 个 Agent 运行中")
                : string.Create(CultureInfo.CurrentCulture, $"Octopus · {workingCount} active");
            return (workingText, workingText);
        }

        var idleHeader = isZh ? "Octopus · 就绪" : "Octopus · Ready";
        return (idleHeader, "Octopus");
    }

    public override void OnExit(int exitCode)
    {
        _subscribedSettings?.Changed -= OnSettingsChanged;
        _subscribedSettings = null;

        _subscribedThemeService?.ThemeApplied -= OnThemeApplied;
        _subscribedThemeService = null;

        _protocolServer?.Dispose();
        _protocolServer = null;

        if (_trackedMainWindow is not null)
        {
            _trackedMainWindow.Activated -= OnMainWindowActivated;
            _trackedMainWindow.Deactivated -= OnMainWindowDeactivated;
            _trackedMainWindow.ClosingRequested -= OnMainWindowClosingRequested;
            _trackedMainWindow = null;
        }

        MemoryTrimService?.Dispose();
        MemoryTrimService = null;

        _windowPlacementTracker?.Dispose();
        _windowPlacementTracker = null;

        DetachedWindows?.Dispose();
        DetachedWindows = null;

        DetachTray();
        _trayIconBitmap?.Dispose();
        _trayIconBitmap = null;

        ChromeController?.Dispose();
        ChromeController = null;

        if (_useLiveHost)
        {
            AwAppHost.TryGetExisting<SleepPreventionService>()?.Dispose();
            (Runtime?.TunnelService ?? AwAppHost.TryGetExisting<ITunnelService>())?.StopAll();
            Runtime?.Dispose();
            Runtime = null;
            AwAppHost.FlushStores();
            _ = AwAppHost.TryGetExisting<IUpdateService>()?.InstallOnExit();
            AwAppHost.Reset();
            ThemeService = null;
            PlatformServices = null;
            return;
        }

        _settings.Flush();
        ThemeService?.Dispose();
        ThemeService = null;
        PlatformServices?.Dispose();
        PlatformServices = null;
    }

    internal static bool HasBackgroundFlag(string[]? args)
    {
        if (args is null || args.Length == 0)
        {
            return false;
        }

        foreach (var arg in args)
        {
            if (string.Equals(arg, "--background", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--start-hidden", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool ShouldStartInTray(string[]? args, AppSettingsModel settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!settings.Tray.Enabled)
        {
            return false;
        }

        if (args is { Length: > 0 } && AwProtocolActivation.TryParseProtocolUri(args) is not null)
        {
            return false;
        }

        return HasBackgroundFlag(args) || settings.Startup.StartInTray;
    }

    private Node CreateShell(
        AwThemeService themeService,
        AwWindowChromeController chromeController,
        DetachedSessionWindowManager detachedWindows)
    {
        Node shell;
        if (_useLiveHost && Runtime is not null)
        {
            shell = _liveShellFactory is not null
                ? _liveShellFactory(Runtime)
                : new OctopusAwShell
                {
                    Runtime = Runtime,
                    ThemeService = themeService,
                    ChromeController = chromeController,
                    DetachedWindows = detachedWindows,
                };
        }
        else
        {
            shell = _shellFactory is not null
                ? _shellFactory(themeService)
                : new OctopusAwShell
                {
                    ThemeService = themeService,
                    ChromeController = chromeController,
                    DetachedWindows = detachedWindows,
                };
        }

        if (shell is OctopusAwShell awShell)
        {
            if (awShell.ChromeController.Window is null)
            {
                awShell.ChromeController = chromeController;
            }

            awShell.DetachedWindows = detachedWindows;
        }

        return shell;
    }

    private Window EnsureMainWindow(
        DesktopApplicationLifetime desktop,
        AwThemeService themeService,
        AwWindowChromeController chromeController,
        DetachedSessionWindowManager detachedWindows)
    {
        if (_trackedMainWindow is { IsClosed: false } existing)
        {
            return existing;
        }

        var shell = CreateShell(themeService, chromeController, detachedWindows);
        var decorations = AwWindowChromeController.PreferredFramelessDecorations;
        var mainWindow = new Window(new WindowOptions
        {
            Title = "Octopus",
            Size = new Size(1280, 820),
            MinWidth = 720,
            MinHeight = 480,
            Decorations = decorations,
            StartupLocation = WindowStartupLocation.CenterScreen,
        })
        {
            Content = shell,
        };
        chromeController.Attach(mainWindow, decorations);

        _windowPlacementTracker?.Dispose();
        _windowPlacementTracker = AwWindowPlacementTracker.Track(mainWindow, EffectiveSettings);
        _trackedMainWindow = mainWindow;
        _isMainWindowActive = true;
        mainWindow.Activated += OnMainWindowActivated;
        mainWindow.Deactivated += OnMainWindowDeactivated;
        mainWindow.ClosingRequested += OnMainWindowClosingRequested;
        MemoryTrimService?.AttachWindow(mainWindow);
        ApplyWindowGlass();

        desktop.MainWindow = mainWindow;
        return mainWindow;
    }

    private void EnsureMemoryTrimService(RenderBackend? renderer)
    {
        if (MemoryTrimService is null)
        {
            var trimmer = _useLiveHost ? AwAppHost.TryGetExisting<IMemoryTrimmer>() : null;
            MemoryTrimService = new AwBackgroundMemoryTrimService(trimmer, PlatformServices?.Dispatcher, renderer);
        }
        else if (renderer is not null)
        {
            MemoryTrimService.AttachRenderer(renderer);
        }

        if (_trackedMainWindow is not null)
        {
            MemoryTrimService.AttachWindow(_trackedMainWindow);
        }
    }

    private void StartDesktopBackgroundServices(DesktopApplicationLifetime desktop, ISettingsStore effectiveSettings)
    {
        var launchAtLogin = effectiveSettings.Current.Startup.LaunchAtLogin;
        _lastSyncedLaunchAtLogin = launchAtLogin;
        SyncAutoStartInBackground(launchAtLogin);

        AwAppHost.TryGet<SleepPreventionService>()?.Start();
        AwAppHost.TryGet<IUpdateService>()?.Start();

        _protocolServer = AwProtocolActivation.StartServer(
            uri => PlatformServices?.Dispatcher.Post(() =>
            {
                RestoreMainWindowForeground();
                _ = AwDeepLinkRouter.Dispatch(uri);
            }),
            () => PlatformServices?.Dispatcher.Post(RestoreMainWindowForeground),
            AwProtocolActivation.ResolvePipeName());

        if (AwProtocolActivation.TryParseProtocolUri(desktop.Args) is { } startupUri)
        {
            PlatformServices?.Dispatcher.Post(() => _ = AwDeepLinkRouter.Dispatch(startupUri));
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        var settings = EffectiveSettings.Current;

        if (Lifetime is DesktopApplicationLifetime desktop)
        {
            var trayEnabled = settings.Tray.Enabled;
            PlatformServices?.Dispatcher.Post(() =>
            {
                if (trayEnabled && !IsTrayAttached && !IsHeadlessPlatform)
                {
                    _ = AttachTray(desktop);
                }
                else if (!trayEnabled && IsTrayAttached)
                {
                    DetachTray();
                }
            });
        }

        if (_useLiveHost && !IsHeadlessPlatform)
        {
            var launchAtLogin = settings.Startup.LaunchAtLogin;
            if (_lastSyncedLaunchAtLogin != launchAtLogin)
            {
                _lastSyncedLaunchAtLogin = launchAtLogin;
                SyncAutoStartInBackground(launchAtLogin);
            }
        }
    }

    private static void SyncAutoStartInBackground(bool enabled)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var autoStart = AwAppHost.TryGetExisting<IAutoStartService>() ?? AwAppHost.TryGet<IAutoStartService>();
                if (autoStart is { IsSupported: true })
                {
                    _ = autoStart.SetEnabled(enabled);
                }
            }
            catch (Exception ex) when (AwCrashLog.ShouldRecover(ex))
            {
                _ = AwCrashLog.WriteUnobserved(ex);
            }
        });
    }

    private void DetachTray()
    {
        UnsubscribeTrayStatusSources();
        _trayDesktop = null;
        _lastTrayStatusHeader = null;
        _lastTrayToolTip = null;
        _lastTrayLanguage = null;

        if (!IsTrayAttached)
        {
            return;
        }

        if (PlatformServices?.Tray is { } tray)
        {
            tray.Clicked -= RestoreMainWindowForeground;
            tray.DoubleClicked -= RestoreMainWindowForeground;
            tray.Hide();
        }

        IsTrayAttached = false;
    }

    private NativeMenu BuildTrayMenu(DesktopApplicationLifetime desktop, string statusHeader)
    {
        var menu = new NativeMenu();
        menu.Items.Add(new NativeMenuItem(statusHeader) { IsEnabled = false });
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(new NativeMenuItem(
            AppLangResources.Get(AppLangResourceKind.TrayShow),
            RestoreMainWindowForeground));
        menu.Items.Add(new NativeMenuItem(
            AppLangResources.Get(AppLangResourceKind.AccountDevicesHide),
            HideMainWindowToTray));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(new NativeMenuItem(
            AppLangResources.Get(AppLangResourceKind.SettingsUpdateCheck),
            CheckForUpdatesFromTray));
        menu.Items.Add(NativeMenuItem.Separator());
        menu.Items.Add(new NativeMenuItem(
            AppLangResources.Get(AppLangResourceKind.TrayQuit),
            () => RequestExplicitQuit(desktop)));
        return menu;
    }

    private (int WorkingCount, int WaitingCount) GetTrayActivityCounts() =>
        Runtime?.GetActiveActivityCounts() ?? (0, 0);

    private void SubscribeTrayStatusSources()
    {
        if (!_trayLanguageSubscribed)
        {
            AppLangResources.LanguageChanged += OnTrayLanguageChanged;
            _trayLanguageSubscribed = true;
        }

        if (_subscribedTrayRuntime is null && Runtime is { } runtime)
        {
            _subscribedTrayRuntime = runtime;
            runtime.StateChanged += OnTrayRuntimeStateChanged;
        }

        if (_subscribedTrayActivity is null && Runtime?.ActivityService is { } activity)
        {
            _subscribedTrayActivity = activity;
            activity.Changed += OnTrayActivityChanged;
        }
    }

    private void UnsubscribeTrayStatusSources()
    {
        if (_trayLanguageSubscribed)
        {
            AppLangResources.LanguageChanged -= OnTrayLanguageChanged;
            _trayLanguageSubscribed = false;
        }

        _subscribedTrayRuntime?.StateChanged -= OnTrayRuntimeStateChanged;
        _subscribedTrayRuntime = null;

        _subscribedTrayActivity?.Changed -= OnTrayActivityChanged;
        _subscribedTrayActivity = null;
    }

    private void OnTrayLanguageChanged(object? sender, string _) => ScheduleTrayStatusRefresh();

    private void OnTrayRuntimeStateChanged(object? sender, EventArgs e) => ScheduleTrayStatusRefresh();

    private void OnTrayActivityChanged(object? sender, string _) => ScheduleTrayStatusRefresh();

    private void ScheduleTrayStatusRefresh()
    {
        if (!IsTrayAttached)
        {
            return;
        }

        if (PlatformServices?.Dispatcher is { } dispatcher)
        {
            dispatcher.Post(RefreshTrayStatus);
        }
        else
        {
            RefreshTrayStatus();
        }
    }

    private IWindowGlass? ResolveWindowGlass() =>
        WindowGlassOverride
        ?? (_useLiveHost && AwAppHost.IsInitialized
            ? AwAppHost.TryGetExisting<IWindowGlass>() ?? AwAppHost.TryGet<IWindowGlass>()
            : null);

    private void OnThemeApplied(object? sender, ArcThemeState e) => ApplyWindowGlass();

    private void OnMainWindowActivated(Window window)
    {
        _isMainWindowActive = true;
        if (window.WindowState == WindowState.Minimized)
        {
            ChromeController?.RestoreForeground();
        }

        ApplyWindowGlass();
    }

    private void OnMainWindowDeactivated(Window window)
    {
        _isMainWindowActive = false;
        ApplyWindowGlass();
    }

    private void OnMainWindowClosingRequested(WindowClosingEventArgs e)
    {
        if (_explicitQuitRequested || e.Reason == WindowCloseReason.ApplicationShutdown)
        {
            return;
        }

        var traySettings = EffectiveSettings.Current.Tray;
        if (traySettings.Enabled
            && IsTrayAttached
            && string.Equals(traySettings.EffectiveCloseAction(), TrayCloseActions.MinimizeToTray, StringComparison.Ordinal))
        {
            e.Cancel = true;
            HideMainWindowToTray();
        }
    }

    private void HideMainWindowToTray()
    {
        if (_trackedMainWindow is { IsClosed: false } window)
        {
            window.Hide();
            MemoryTrimService?.NotifyWindowHidden();
        }
    }

    private void RestoreMainWindowForeground()
    {
        if (_trackedMainWindow is null or { IsClosed: true }
            && Lifetime is DesktopApplicationLifetime desktop
            && ThemeService is { } themeService
            && ChromeController is { } chromeController
            && DetachedWindows is { } detachedWindows)
        {
            var window = EnsureMainWindow(desktop, themeService, chromeController, detachedWindows);
            window.Show();
            chromeController.RestoreForeground();
            MemoryTrimService?.NotifyWindowShown();
            return;
        }

        if (_trackedMainWindow is { IsClosed: false } existing && !existing.IsVisible)
        {
            existing.Show();
        }

        ChromeController?.RestoreForeground();
        MemoryTrimService?.NotifyWindowShown();
    }

    private void CheckForUpdatesFromTray()
    {
        RestoreMainWindowForeground();
        if (!_useLiveHost)
        {
            Runtime?.OpenSettings("updates");
            return;
        }

        var updater = AwAppHost.TryGetExisting<IUpdateService>() ?? AwAppHost.TryGet<IUpdateService>();
        if (updater is not null)
        {
            _ = CheckForUpdatesSafelyAsync(updater);
        }
        else
        {
            Runtime?.OpenSettings("updates");
        }
    }

    private static async Task CheckForUpdatesSafelyAsync(IUpdateService updater)
    {
        try
        {
            await updater.CheckAsync(manual: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (AwCrashLog.ShouldRecover(ex))
        {
            _ = AwCrashLog.WriteUnobserved(ex);
        }
    }

    private void RequestExplicitQuit(DesktopApplicationLifetime desktop)
    {
        _explicitQuitRequested = true;
        desktop.Shutdown(0);
    }

    private static Bitmap? LoadTrayIconBitmap()
    {
        try
        {
            using var stream = typeof(OctopusAwApplication).Assembly.GetManifestResourceStream(TrayIconResourceName);
            if (stream is null)
            {
                return null;
            }

            using var buffer = new MemoryStream(stream.CanSeek ? (int)stream.Length : 4096);
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            return bytes.Length > 0 ? PngCodec.Decode(bytes) : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    private sealed class VolatileSettingsStore : ISettingsStore
    {
        private readonly AppSettingsModel _current = new();

        public AppSettingsModel Current => _current;

        public event EventHandler? Changed;

        public void Load()
        {
        }

        public void Update(Action<AppSettingsModel> mutate)
        {
            ArgumentNullException.ThrowIfNull(mutate);
            mutate(_current);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Flush()
        {
        }
    }
}
