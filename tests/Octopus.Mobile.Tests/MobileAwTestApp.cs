using AwA.Arc;
using AwA.Arc.Fonts;
using AwA.Arc.Mobile;
using AwA.Arc.QrCode;
using AwA.Arc.Special;
using AwA.Arc.Terminal;
using AwA.Arc.Video;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Xunit;

// AwAUI Application.Current, ArcThemeManager, MobileHost, and MobileBackNavigation are process-scoped.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Octopus.Mobile.Tests;

/// <summary>
/// Headless mobile test harness mirroring <c>Octopus.Mobile.Tests.Phone</c> on <see cref="HeadlessPlatform"/>
/// and <see cref="SingleViewApplicationLifetime"/> with a 390x844 phone viewport.
/// </summary>
public static class MobileAwTestApp
{
    public static MobileAwTestSession Fresh(bool signedIn = true, bool localOnly = false) =>
        new(signedIn, localOnly);
}

public sealed class MobileAwTestSession : IDisposable
{
    private readonly List<IDisposable> _owned = [];
    private bool _disposed;

    public MobileAwTestSession(bool signedIn = true, bool localOnly = false)
    {
        ArcMobileControls.Register();
        ArcBundleControls.Register();
        ArcTerminalControls.Register();
        ArcVideoControls.Register();
        ArcQrCodeControls.Register();
        ArcSpecialControls.Register();
        ArcTheme.Register();
        MobileThemeStyles.Register();

        ArcThemeManager.Apply(ArcThemeState.Default);
        MobilePreferences.Current.ResetToDefaults();
        MobileHost.ResetForTests();

        Workspace = new DemoWorkspace(localOnly);
        Account = new DemoAccount(signedIn, localOnly);
        MobileHost.Workspace = Workspace;
        MobileHost.Account = Account;

        Platform = new HeadlessPlatform { DefaultScale = 1 };
        Reactive.DefaultDispatcher = Platform.Dispatcher;
        Reactive.CurrentThreadDispatcher = null;
        Renderer = new SoftwareRenderBackend();
        var fonts = ArcFonts.CreateFontCollection(includeSystemFonts: true);
        TextEngine = new DefaultTextEngine(fonts);

        Haptics = new FakeHapticsService();
        Share = new FakeShareService();
        Activation = Platform.Activation;
        SystemBars = new FakeSystemBarsService();
        BackButton = new FakeBackButtonService();

        Bridge = new MobilePlatformBridge(
            platform: Platform,
            haptics: Haptics,
            share: Share,
            activation: Activation,
            systemBars: SystemBars,
            backButton: BackButton);
        MobileHost.PlatformBridge = Bridge;
    }

    public DemoWorkspace Workspace { get; }
    public DemoAccount Account { get; }
    public HeadlessPlatform Platform { get; }
    public SoftwareRenderBackend Renderer { get; }
    public TextEngine TextEngine { get; }
    public FakeHapticsService Haptics { get; }
    public FakeShareService Share { get; }
    public DesktopAppActivationService Activation { get; }
    public FakeSystemBarsService SystemBars { get; }
    public FakeBackButtonService BackButton { get; }
    public MobilePlatformBridge Bridge { get; }

    public void PumpFrames(int count = 3)
    {
        for (var i = 0; i < count; i++)
        {
            Platform.RunFrame();
        }
    }

    public bool PumpUntil(Func<bool> condition, int maxFrames = 80, UIHost? host = null)
    {
        ArgumentNullException.ThrowIfNull(condition);
        for (var i = 0; i < maxFrames; i++)
        {
            if (condition()) return true;
            Platform.RunFrame();
            host?.RunFrame();
            Thread.Sleep(5);
        }
        Platform.RunFrame();
        host?.RunFrame();
        return condition();
    }

    /// <summary>Boots <see cref="MobileAwApplication"/> via <see cref="SingleViewApplicationLifetime"/> on a 390x844 phone window.</summary>
    public MobileSingleViewHandle LaunchPhone(Size? size = null, Thickness? safeArea = null)
    {
        var window = (HeadlessWindow)Platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus Mobile Headless",
            Size = size ?? new Size((float)MobileAwApplication.PreviewWidth, (float)MobileAwApplication.PreviewHeight),
        });
        if (safeArea is { } insets)
        {
            window.SendSafeArea(insets);
        }

        var lifetime = new SingleViewApplicationLifetime(window, Platform, Renderer, TextEngine);
        var application = new MobileAwApplication(platform: Platform, bridge: Bridge);
        var attachment = lifetime.Attach(application);
        Reactive.CurrentThreadDispatcher = null;

        var handle = new MobileSingleViewHandle(this, application, lifetime, window, attachment);
        _owned.Add(handle);
        PumpFrames(3);
        return handle;
    }

    /// <summary>Mounts a single mobile page/component directly in a headless phone window.</summary>
    public MobileMountedNodeHandle MountNode(Node node, Size? size = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        var window = (HeadlessWindow)Platform.CreateWindow(new WindowOptions
        {
            Title = "Octopus Mobile Node",
            Size = size ?? new Size((float)MobileAwApplication.PreviewWidth, (float)MobileAwApplication.PreviewHeight),
        });
        var host = new UIHost(window, Renderer, TextEngine, Platform.Dispatcher, Platform.HeadlessSettings);
        Reactive.CurrentThreadDispatcher = null;
        host.Root.UseArcFonts();
        ArcTheme.Attach(host.Root);
        host.Mount(node);
        window.Show();
        host.RequestFrame();

        var handle = new MobileMountedNodeHandle(this, window, host);
        _owned.Add(handle);
        PumpFrames(3);
        host.RunFrame();
        return handle;
    }

    public static IEnumerable<Element> EnumerateElements(Element? root)
    {
        if (root is null) yield break;
        var stack = new Stack<Element>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            var children = current.Children;
            for (var i = children.Count - 1; i >= 0; i--)
            {
                stack.Push(children[i]);
            }
        }
    }

    public static Element? FindByTestId(Element? root, string testId) =>
        EnumerateElements(root).FirstOrDefault(e =>
            string.Equals(e.GetAttribute("data-testid"), testId, StringComparison.Ordinal));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (var i = _owned.Count - 1; i >= 0; i--)
        {
            _owned[i].Dispose();
        }
        _owned.Clear();
        Bridge.Dispose();
        // Close any orphaned overlays/stacks left in the process-scoped MobileBackNavigation if an async test's
        // Dispose() resumed off the HeadlessPlatform UI thread and could not run an unmount frame.
        for (var i = 0; i < 32 && MobileBackNavigation.DispatchBack(); i++)
        {
        }
        Renderer.Dispose();
        if (ReferenceEquals(Reactive.DefaultDispatcher, Platform.Dispatcher))
        {
            Reactive.DefaultDispatcher = null;
        }
        Reactive.CurrentThreadDispatcher = null;
        MobilePreferences.Current.ResetToDefaults();
        MobileHost.ResetForTests();
        ArcThemeManager.Apply(ArcThemeState.Default);
    }
}

public sealed class MobileSingleViewHandle : IDisposable
{
    private readonly IDisposable _attachment;
    private bool _disposed;

    internal MobileSingleViewHandle(
        MobileAwTestSession session,
        MobileAwApplication application,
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

    public MobileAwTestSession Session { get; }
    public MobileAwApplication Application { get; }
    public SingleViewApplicationLifetime Lifetime { get; }
    public HeadlessWindow Window { get; }
    public MobileAwShell Shell => Application.Shell ?? throw new InvalidOperationException("MobileAwShell is not mounted.");
    public UIHost Host => Lifetime.Host ?? throw new InvalidOperationException("SingleView UIHost is not attached.");
    public UIRoot Root => Host.Root;

    public void UpdateSafeArea(Thickness insets)
    {
        Window.SendSafeArea(insets);
        Session.Bridge.SafeArea.UpdateSafeArea(insets);
        Session.PumpFrames(2);
        Host.RunFrame();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (Lifetime.Host is { } host)
            {
                if (Session.Platform.Dispatcher.CheckAccess())
                {
                    Lifetime.MainView = null;
                    host.RunFrame();
                }
                else
                {
                    Application.Shell?.ShowFirst();
                }

                host.Dispose();
            }
        }
        finally
        {
            Application.OnExit(0);
            _attachment.Dispose();
            Window.Close();
        }
    }
}

public sealed class MobileMountedNodeHandle : IDisposable
{
    private bool _disposed;

    internal MobileMountedNodeHandle(MobileAwTestSession session, HeadlessWindow window, UIHost host)
    {
        Session = session;
        Window = window;
        Host = host;
    }

    public MobileAwTestSession Session { get; }
    public HeadlessWindow Window { get; }
    public UIHost Host { get; }
    public UIRoot Root => Host.Root;

    public void Dispose()
    {
        if (_disposed) return;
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

public sealed class FakeHapticsService : IHapticsService
{
    public List<HapticFeedbackKind> Performed { get; } = [];

    public void Perform(HapticFeedbackKind kind) => Performed.Add(kind);
}

public sealed class FakeShareService : IShareService
{
    public List<ShareRequest> Requests { get; } = [];

    public Task<bool> ShareAsync(ShareRequest request)
    {
        Requests.Add(request);
        return Task.FromResult(true);
    }
}

public sealed class FakeSystemBarsService : ISystemBarsService
{
    public SystemBarStyle StatusBarStyle { get; private set; } = SystemBarStyle.Default;
    public SystemBarStyle NavigationBarStyle { get; private set; } = SystemBarStyle.Default;

    public void SetStatusBarStyle(SystemBarStyle style) => StatusBarStyle = style;
    public void SetNavigationBarStyle(SystemBarStyle style) => NavigationBarStyle = style;
}

public sealed class FakeBackButtonService : IBackButtonService
{
    public event Action? BackRequested;

    public void PressBack() => BackRequested?.Invoke();
}
