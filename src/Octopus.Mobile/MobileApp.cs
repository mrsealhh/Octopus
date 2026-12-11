using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Diagnostics;
using Octopus.Mobile.Notifications;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Fonts;
using TKCode.Arc.Localization;
using TKCode.Arc.Mobile;
using TKCode.Arc.Themes.Corners;

namespace Octopus.Mobile;

/// <summary>Outcome of invoking native iOS Sign in with Apple (<c>ASAuthorizationController</c>).</summary>
public enum NativeAppleSignInStatus
{
    Succeeded,
    Cancelled,
    /// <summary>Native Sign in with Apple is unavailable in this runtime/signing configuration; caller may fall back to web OAuth.</summary>
    Unavailable,
    Failed,
}

/// <summary>Credential or status returned by native iOS Sign in with Apple.</summary>
public sealed record NativeAppleSignInResult(
    NativeAppleSignInStatus Status,
    string? IdentityToken = null,
    string? AuthorizationCode = null,
    string? FullName = null,
    string? ErrorMessage = null);

/// <summary>
/// What the app runs on: the hosts it shows and the account it is signed in with. A platform head sets these before
/// Avalonia starts, from a <see cref="Remote.MobileRemote"/> on its own keystore (design/12-远程操作.md §9.6); left
/// alone, the app shows made-up data (<see cref="DemoWorkspace"/>), which the layout tests and "--demo" use.
/// </summary>
public static class MobileHost
{
    public static IRemoteWorkspace Workspace { get; set; } = new DemoWorkspace();
    public static IAccountSession Account { get; set; } = new DemoAccount();
    /// <summary>Opens a web address in the system browser; the head knows how.</summary>
    public static Action<Uri> OpenBrowser { get; set; } = _ => { };
    /// <summary>True on iOS where the login UI displays the Sign in with Apple button.</summary>
    public static bool SupportsAppleSignIn { get; set; } = OperatingSystem.IsIOS();
    /// <summary>
    /// False on iOS to comply with App Store Guideline 3.1.1 (no external Stripe top-up links or recharge tiers in iOS app;
    /// Wallet remains read-only on iOS while Android / Desktop keep full Stripe top-up).
    /// </summary>
    public static bool SupportsExternalTopUp { get; set; } = !OperatingSystem.IsIOS();
    /// <summary>Platform hook for native iOS Sign in with Apple (<c>ASAuthorizationAppleIDProvider</c>).</summary>
    public static Func<CancellationToken, Task<NativeAppleSignInResult>>? NativeAppleSignIn { get; set; }
    /// <summary>
    /// Optional in-app web authentication session (iOS <c>ASWebAuthenticationSession</c>). Opens <c>authorizeUrl</c>,
    /// waits for a redirect matching <c>callbackScheme</c> (e.g. <c>octopus</c>), and returns the callback URI or null when cancelled.
    /// </summary>
    public static Func<Uri, string, CancellationToken, Task<Uri?>>? AuthenticateInBrowser { get; set; }
    /// <summary>Raised when an <c>octopus://auth-callback</c> deep link returns from third-party OAuth sign-in.</summary>
    public static event Action<Uri>? AuthCallbackReceived;
    /// <summary>The app's updater; only a head that can install a package sets one (Android). Elsewhere: no update row.</summary>
    public static Updates.MobileUpdater Updater { get; set; } = Updates.MobileUpdater.Unsupported;

    /// <summary>
    /// Lets the person choose one picture (<see cref="Terminals.ImagePicking"/>: the photo library on iOS, the system's
    /// picker on Android); tests put their own picture here. Null when nothing was chosen.
    /// </summary>
    public static Func<Avalonia.Controls.TopLevel?, Task<Terminals.PickedImage?>> PickImage { get; set; } = Terminals.ImagePicking.PickWithStorageAsync;

    /// <summary>
    /// Lets the person choose any file (<see cref="Terminals.ImagePicking.PickFileWithStorageAsync"/>) for GUI
    /// conversation attachments; tests put their own file here. Null when nothing was chosen.
    /// </summary>
    public static Func<Avalonia.Controls.TopLevel?, Task<Terminals.PickedImage?>> PickFile { get; set; } = Terminals.ImagePicking.PickFileWithStorageAsync;

    /// <summary>
    /// Saves or exports a downloaded remote file (given its local temporary path, original file name, and MIME type)
    /// to a user-visible destination. Platform heads override this (Android MediaStore Downloads, iOS Share Sheet,
    /// Desktop Save picker); tests substitute their own sink.
    /// </summary>
    public static Func<Avalonia.Controls.TopLevel?, string, string, string, CancellationToken, Task<Files.SavedFileResult>> SaveDownloadedFile { get; set; }
        = Files.FileDownloading.SaveWithStorageAsync;

    /// <summary>
    /// Opens the platform's native QR code scanner and returns the decoded text, or null when cancelled.
    /// Set by the iOS and Android platform heads (and by tests); null on heads without a camera (desktop preview).
    /// </summary>
    public static Func<Task<string?>>? ScanQrCode { get; set; }

    /// <summary>
    /// Voice input (design/ui/移动端输入框重写与语音输入方案.html): a head makes one with the phone's own recognizer and
    /// microphone. The default has neither, so the microphone button stays hidden (tests, the desktop preview).
    /// </summary>
    public static Voice.VoiceService Voice { get; set; } = new();

    /// <summary>A tap the phone can feel; the heads with haptics set it.</summary>
    public static Action<Voice.HapticKind> Haptic { get; set; } = _ => { };

    /// <summary>
    /// Platform local notification bridge (Android <c>NotificationManagerCompat</c>, iOS <c>UNUserNotificationCenter</c>).
    /// Defaults to <see cref="NoOpMobileNotificationPlatform"/> so headless tests and desktop preview stay quiet.
    /// </summary>
    public static IMobileNotificationPlatform Notifications { get; set; } = NoOpMobileNotificationPlatform.Instance;

    /// <summary>Active background notification monitor bound to <see cref="Workspace"/>, if initialized.</summary>
    internal static BackgroundNotificationMonitor? NotificationMonitor { get; set; }

    private static readonly object DeepLinkGate = new();
    private static Uri? s_pendingDeepLink;
    private static string? s_lastDeepLinkUri;
    private static long s_lastDeepLinkTick;

    /// <summary>Raised when an actionable <c>octopus://pair</c>, <c>octopus://relay</c>, <c>octopus://bot</c>, or <c>octopus://session</c> deep link arrives.</summary>
    public static event Action<Uri>? DeepLinkReceived;

    /// <summary>
    /// Optional platform predicate returning true when an internal full-screen native activity (such as Android's
    /// <c>QrScannerActivity</c>) temporarily covers the main window so <see cref="NotifyBackgrounded"/> is suppressed.
    /// </summary>
    public static Func<bool>? SuppressBackgroundTransition { get; set; }

    /// <summary>True while the mobile app is backgrounded by the OS.</summary>
    public static bool IsBackgrounded => Volatile.Read(ref s_backgrounded) != 0;
    private static int s_backgrounded;

    /// <summary>Raised when the mobile app moves to the background (timers can pause).</summary>
    public static event Action? Backgrounded;

    /// <summary>Raised when the mobile app returns to the foreground (timers resume and connections are probed).</summary>
    public static event Action? Foregrounded;

    /// <summary>Signals that the OS moved the app to the background; idempotent when already backgrounded.</summary>
    /// <param name="force">When true, bypasses <see cref="SuppressBackgroundTransition"/> (for example when an internal full-screen native activity itself is backgrounded).</param>
    public static void NotifyBackgrounded(bool force = false)
    {
        if (!force && SuppressBackgroundTransition?.Invoke() == true) return;
        if (Interlocked.Exchange(ref s_backgrounded, 1) != 0) return;
        MobileDiagnostics.NoteBackgrounded();
        MobileMarkdownImagePipeline.Resolve(Workspace).ClearMemoryCache();
        Workspace.OnAppBackgrounded();
        Backgrounded?.Invoke();
    }

    /// <summary>Signals that the app returned to the foreground; probes stale connections and resumes timers.</summary>
    public static void NotifyForegrounded()
    {
        if (Interlocked.Exchange(ref s_backgrounded, 0) == 0) return;
        MobileDiagnostics.NoteForegrounded();
        Workspace.OnAppForegrounded();
        Foregrounded?.Invoke();
    }

    /// <summary>Clears the deep-link deduplication window between isolated unit tests.</summary>
    internal static void ResetDeepLinkDeduplicationForTests()
    {
        lock (DeepLinkGate)
        {
            s_lastDeepLinkUri = null;
            s_lastDeepLinkTick = 0;
        }
    }

    /// <summary>
    /// Handles an incoming <c>octopus://</c> deep link: <c>octopus://auth-done</c> after browser sign-in,
    /// <c>octopus://pair?…</c> for direct LAN/relay pairing (for example scanned by the system camera), or
    /// <c>octopus://relay?…</c> for self-hosted relay setup.
    /// </summary>
    public static void HandleDeepLink(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "octopus", StringComparison.OrdinalIgnoreCase)) return;
        var now = Environment.TickCount64;
        lock (DeepLinkGate)
        {
            if (string.Equals(s_lastDeepLinkUri, uri.AbsoluteUri, StringComparison.Ordinal)
                && now - s_lastDeepLinkTick < 1500)
            {
                return;
            }
            s_lastDeepLinkUri = uri.AbsoluteUri;
            s_lastDeepLinkTick = now;
        }
        MobileDiagnostics.Info("LINK", $"Deep link received: {Octopus.Core.Common.DeepLinkRedactor.RedactUri(uri)}");
        if (string.Equals(uri.Host, "auth-callback", StringComparison.OrdinalIgnoreCase))
        {
            AuthCallbackReceived?.Invoke(uri);
            return;
        }
        if (string.Equals(uri.Host, "auth-done", StringComparison.OrdinalIgnoreCase))
        {
            if (Account.IsSignedIn) Workspace.RefreshAsync().SafeFireAndForget("AUTH");
            return;
        }
        if (Octopus.Core.Agents.ProviderImportLink.IsProviderImportUri(uri))
        {
            MobileDiagnostics.Info("LINK", "Provider import deep links are managed on Octopus Desktop (Settings -> Model Providers -> Import Link).");
            return;
        }
        if (string.Equals(uri.Host, "pair", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "relay", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "bot", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Host, "session", StringComparison.OrdinalIgnoreCase))
        {
            Action<Uri>? handlers;
            lock (DeepLinkGate)
            {
                handlers = DeepLinkReceived;
                if (handlers is null) s_pendingDeepLink = uri;
            }
            handlers?.Invoke(uri);
        }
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
}

/// <summary>
/// The phone application. On a phone the shell is the single view; started on a desktop (the preview head) it sits in a
/// window the size of a phone.
/// </summary>
public class MobileApp : Application
{
    /// <summary>The preview window: a current phone's size in points.</summary>
    public const double PreviewWidth = 390;
    public const double PreviewHeight = 844;

    private BackgroundNotificationMonitor? _notificationMonitor;

    public MobileApp() => Name = "Octopus";

    public override void OnFrameworkInitializationCompleted()
    {
        // Created through its class, not loaded by URI: a trimmed (NativeAOT) build does not keep the URI lookup.
        Styles.Add(new MobileStyles());
        Common.MobilePreferences.Current.ApplyTheme();
        _notificationMonitor?.Dispose();
        _notificationMonitor = new BackgroundNotificationMonitor(MobileHost.Workspace, static () => MobileHost.Notifications);
        MobileHost.NotificationMonitor = _notificationMonitor;
        switch (ApplicationLifetime)
        {
            case ISingleViewApplicationLifetime single:
                single.MainView = CreateShell();
                break;
            case IClassicDesktopStyleApplicationLifetime desktop:
                desktop.MainWindow = new Window
                {
                    Title = "Octopus",
                    Width = PreviewWidth,
                    Height = PreviewHeight,
                    CanResize = true,
                    Content = CreateShell(),
                };
                break;
        }
        if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
        {
            activatable.Activated += (_, e) =>
            {
                if (e is ProtocolActivatedEventArgs { Uri: { } uri }) MobileHost.HandleDeepLink(uri);
                else if (e.Kind == ActivationKind.Background) MobileHost.NotifyForegrounded();
            };
            activatable.Deactivated += (_, e) =>
            {
                if (e.Kind == ActivationKind.Background) MobileHost.NotifyBackgrounded();
            };
        }
        // Once per start and quietly: a newer version shows in the "Me" tab; nothing downloads without a tap.
        MobileHost.Updater.CheckQuietlyAsync().SafeFireAndForget("UPDATE");
        base.OnFrameworkInitializationCompleted();
    }

    public static MobileShell CreateShell() => new(MobileHost.Workspace, MobileHost.Account, MobileHost.OpenBrowser, MobileHost.Updater);
}

/// <summary>How every head (a phone, the desktop preview, a test host) sets up Avalonia and Arc for the phone app.</summary>
public static class MobileSetup
{
    // TKCode.Arc.Markdown's UseArcMarkdown() still depends on parameterless UseArcControls(), which would root
    // all desktop Arc controls. Registering only MarkdownTheme via UnsafeAccessorType keeps R8 / iOS NativeAOT
    // trimming able to drop unused desktop controls while TKCode.Arc and TKCode.Arc.Special use their official
    // trim-safe selective builders below.
    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "MarkdownTheme")]
    private static extern ArcThemeAsset CreateMarkdownThemeAsset(
        [UnsafeAccessorType("TKCode.Arc.Generated.TKCodeArcMarkdown.ArcGeneratedThemeAssets, TKCode.Arc.Markdown")] object? target);

    /// <summary>Fonts, Arc's touch controls, selectively registered Arc components, saved theme, and the app's own text.</summary>
    public static AppBuilder UseOctopusMobile(this AppBuilder builder) =>
        builder.WithInterFont()
               .WithArcFonts()
               .UseArc(arc => arc
                   .UseLanguages(InitialLanguage, [LanguageTags.ZhCN, LanguageTags.EnUS])
                   .UseArcMobile()
                   .UseArcControls(static controls => controls
                       .UseAlert()
                       .UseBadge()
                       .UseEmptyState()
                       .UseCopyButton()
                       .UseSkeleton()
                       .UseUsageMeter())
                   .UseArcSpecial(static special => special
                       .UseGlassCard()
                       .UseGlassTabBar()
                       .UseLiquidTabBar()
                       .UseGlassSegmented())
                   .UseArcCorners()
                   .UsePackage("TKCode.Arc.Mobile.Markdown", static p => p
                       .AddTokens([MarkdownTokens.Descriptor])
                       .AddThemes([CreateMarkdownThemeAsset(null)]))
                   // The app's own package: its text (Localization/).
                   .UsePackage("Octopus.Mobile", static p => TKCode.Arc.Generated.OctopusMobile.ArcGeneratedAssets.AddTo(p))
                   .WithTheme(MobilePreferences.Current.ApplyStartupTheme));

    /// <summary>Simplified Chinese on a Chinese system, English anywhere else.</summary>
    private static LanguageTag InitialLanguage =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? LanguageTags.ZhCN : LanguageTags.EnUS;
}
