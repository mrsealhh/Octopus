using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.App.Appearance;
using Octopus.App.Platform;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

// AwAUI Application.Current and ArcThemeManager are process-scoped; sequential execution keeps tests deterministic.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Octopus.App.Tests;

/// <summary>
/// Headless AwAUI test fixture mirroring <c>Octopus.App.Tests.TestApp</c>.
/// Uses <see cref="HeadlessPlatform"/> test doubles (clipboard, storage picker, launcher, screens, notifications, tray)
/// and an isolated temporary folder so tests never read or write the real <c>~/.octopus</c>.
/// </summary>
public static class AwTestApp
{
    public static AwTestSession Fresh() => new();
}

/// <summary>Isolated per-test headless AwAUI environment with deterministic software rendering and temp storage.</summary>
public sealed class AwTestSession : IDisposable
{
    private readonly List<IDisposable> _owned = [];
    private bool _disposed;

    public AwTestSession()
    {
        ArcBundleControls.Register();
        ArcTheme.Register();
        OctopusThemeStyles.Register();

        // Reset global ArcThemeManager to a clean baseline before each test.
        ArcThemeManager.Apply(ArcThemeState.Default);

        Paths = new TempAppPaths();
        Settings = new InMemoryTestSettingsStore();
        Platform = new HeadlessPlatform();
        Reactive.DefaultDispatcher = Platform.Dispatcher;
        Reactive.CurrentThreadDispatcher = null;
        Renderer = new SoftwareRenderBackend();

        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: true);
        TextEngine = new DefaultTextEngine(fonts);

        PlatformServices = new AwPlatformServices(Platform);
        ThemeService = new AwThemeService(Settings, Platform.AppearancePreference);
    }

    public TempAppPaths Paths { get; }

    public InMemoryTestSettingsStore Settings { get; }

    public HeadlessPlatform Platform { get; }

    public SoftwareRenderBackend Renderer { get; }

    public TextEngine TextEngine { get; }

    public AwPlatformServices PlatformServices { get; }

    public AwThemeService ThemeService { get; }

    /// <summary>Advances the headless platform by <paramref name="count"/> deterministic 60Hz frames.</summary>
    public void PumpFrames(int count = 2)
    {
        for (var i = 0; i < count; i++)
        {
            Platform.RunFrame();
        }
    }

    /// <summary>Pumps frames until <paramref name="condition"/> becomes true or <paramref name="maxFrames"/> elapses.</summary>
    public bool PumpUntil(Func<bool> condition, int maxFrames = 60)
    {
        ArgumentNullException.ThrowIfNull(condition);
        for (var i = 0; i < maxFrames; i++)
        {
            if (condition())
            {
                return true;
            }

            Platform.RunFrame();
        }

        return condition();
    }

    /// <summary>
    /// Attaches <see cref="OctopusAwApplication"/> via <see cref="SingleViewApplicationLifetime"/> on a
    /// <see cref="HeadlessWindow"/> without blocking, pumping initial frames so layout and paint complete.
    /// </summary>
    public AwSingleViewHandle AttachSingleView(
        Func<AwThemeService, Node>? shellFactory = null,
        Size? size = null,
        bool initialDark = false)
    {
        var window = (HeadlessWindow)Platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus SingleView Test",
            Size = size ?? new Size(1024, 680),
        });
        var lifetime = new SingleViewApplicationLifetime(window, Platform, Renderer, TextEngine);
        var application = new OctopusAwApplication(
            settings: Settings,
            platform: Platform,
            shellFactory: shellFactory,
            initialDarkOverride: initialDark);
        var attachment = lifetime.Attach(application);
        Reactive.CurrentThreadDispatcher = null;
        var handle = new AwSingleViewHandle(this, application, lifetime, window, attachment);
        _owned.Add(handle);

        PumpFrames(2);
        return handle;
    }

    /// <summary>
    /// Boots <see cref="OctopusAwApplication"/> through <see cref="AwAppBuilder"/> and
    /// <see cref="DesktopApplicationLifetime"/> on <see cref="HeadlessPlatform"/>, runs <paramref name="verify"/>
    /// once the main window host is ready and rendered, and cleanly shuts down the desktop loop.
    /// </summary>
    public int RunDesktop(
        Action<AwDesktopContext> verify,
        Func<AwThemeService, Node>? shellFactory = null,
        bool initialDark = false)
    {
        ArgumentNullException.ThrowIfNull(verify);

        var application = new OctopusAwApplication(
            settings: Settings,
            platform: Platform,
            shellFactory: shellFactory,
            initialDarkOverride: initialDark,
            shutdownMode: ShutdownMode.OnExplicitShutdown);

        Exception? captured = null;
        var verified = false;

        using var builder = AwAppBuilder.Create()
            .UsePlatform(Platform)
            .UseRenderer(Renderer)
            .UseTextEngine(TextEngine)
            .UseShutdownMode(ShutdownMode.OnExplicitShutdown)
            .ConfigureHost(host =>
            {
                Reactive.CurrentThreadDispatcher = null;
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                Platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        PumpFrames(2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        verify(new AwDesktopContext(this, application, desktop, host));
                        verified = true;
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        application.Lifetime?.Shutdown(0);
                    }
                });
            });

        var exitCode = builder.RunApplication(application);
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.True(verified, "Desktop host callback did not execute.");
        return exitCode;
    }

    /// <summary>Mounts an arbitrary AwAUI <see cref="Node"/> on a <see cref="HeadlessWindow"/> with ArcTheme attached.</summary>
    public AwMountedNodeHandle MountNode(Node node, Size? size = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        var window = (HeadlessWindow)Platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus Node Test",
            Size = size ?? new Size(800, 600),
        });
        var host = new UIHost(window, Renderer, TextEngine, Platform.Dispatcher, Platform.HeadlessSettings);
        host.Root.UseArcFonts();
        ThemeService.Attach(host.Root);
        host.Mount(node);
        window.Show();
        host.RequestFrame();

        var handle = new AwMountedNodeHandle(this, window, host);
        Reactive.CurrentThreadDispatcher = null;
        _owned.Add(handle);
        PumpFrames(2);
        return handle;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }

        _owned.Clear();
        ThemeService.Dispose();
        PlatformServices.Dispose();
        Renderer.Dispose();
        Paths.Dispose();
        if (ReferenceEquals(Reactive.DefaultDispatcher, Platform.Dispatcher))
        {
            Reactive.DefaultDispatcher = null;
        }

        Reactive.CurrentThreadDispatcher = null;

        ArcThemeManager.Apply(ArcThemeState.Default);
    }
}

public sealed record AwDesktopContext(
    AwTestSession Session,
    OctopusAwApplication Application,
    DesktopApplicationLifetime Lifetime,
    UIHost MainHost);

public sealed class AwSingleViewHandle : IDisposable
{
    private readonly IDisposable _attachment;
    private bool _disposed;

    internal AwSingleViewHandle(
        AwTestSession session,
        OctopusAwApplication application,
        SingleViewApplicationLifetime lifetime,
        HeadlessWindow window,
        IDisposable attachment)
    {
        Session = session;
        Application = application;
        Lifetime = lifetime;
        Window = window;
        _attachment = attachment;
    }

    public AwTestSession Session { get; }
    public OctopusAwApplication Application { get; }
    public SingleViewApplicationLifetime Lifetime { get; }
    public HeadlessWindow Window { get; }
    public UIHost Host => Lifetime.Host ?? throw new InvalidOperationException("SingleView host is not mounted.");
    public UIRoot Root => Host.Root;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (Lifetime.Host is { } host && Session.Platform.Dispatcher.CheckAccess())
            {
                Lifetime.MainView = null;
                host.RunFrame();
            }
        }
        finally
        {
            _attachment.Dispose();
            Window.Close();
        }
    }
}

public sealed class AwMountedNodeHandle : IDisposable
{
    private bool _disposed;

    internal AwMountedNodeHandle(AwTestSession session, HeadlessWindow window, UIHost host)
    {
        Session = session;
        Window = window;
        Host = host;
    }

    public AwTestSession Session { get; }
    public HeadlessWindow Window { get; }
    public UIHost Host { get; }
    public UIRoot Root => Host.Root;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (Session.Platform.Dispatcher.CheckAccess())
            {
                Host.Mount(new Div());
                Host.RunFrame();
            }
        }
        finally
        {
            Host.Dispose();
            Window.Close();
        }
    }
}

/// <summary>Isolated temporary directories standing in for <c>~/.octopus</c> during tests.</summary>
public sealed class TempAppPaths : IAppPaths, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-awaui-tests-").FullName;

    public string Root => _root;
    public string DataDirectory => Path.Combine(_root, "data");
    public string CacheDirectory => Path.Combine(_root, "cache");
    public string Home => Path.Combine(_root, "home");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>In-memory <see cref="ISettingsStore"/> for deterministic tests without disk I/O.</summary>
public sealed class InMemoryTestSettingsStore : ISettingsStore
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
