using AwA.Arc.Mobile;
using AwAUI.Platform;

namespace Octopus.Mobile.Platform;

/// <summary>
/// Observable safe-area and software-keyboard inset state shared across all mobile pages.
/// Android, iOS, HarmonyOS, and Headless hosts push OS insets here via <see cref="MobilePlatformBridge"/>.
/// </summary>
public sealed class MobileSafeAreaState
{
    private Thickness _safeArea;
    private double _keyboardInset;

    public Thickness SafeArea => _safeArea;

    public double Top => _safeArea.Top;

    public double Bottom => _safeArea.Bottom;

    public double Left => _safeArea.Left;

    public double Right => _safeArea.Right;

    public double KeyboardInset => _keyboardInset;

    public KeyboardInsetSource KeyboardSource { get; } = new();

    public event Action<Thickness>? SafeAreaChanged;

    public event Action<double>? KeyboardInsetChanged;

    public void UpdateSafeArea(Thickness insets)
    {
        var normalized = new Thickness(
            Math.Max(0, insets.Left),
            Math.Max(0, insets.Top),
            Math.Max(0, insets.Right),
            Math.Max(0, insets.Bottom));
        if (_safeArea == normalized) return;
        _safeArea = normalized;
        SafeAreaChanged?.Invoke(normalized);
    }

    public void UpdateKeyboardInset(double height)
    {
        var clamped = Math.Max(0, height);
        if (Math.Abs(_keyboardInset - clamped) < 0.5) return;
        _keyboardInset = clamped;
        KeyboardSource.Set(clamped);
        KeyboardInsetChanged?.Invoke(clamped);
    }
}

/// <summary>
/// Unified mobile platform service bridge resolving AwAUI's host contracts
/// (<see cref="IHapticsService"/>, <see cref="IShareService"/>, <see cref="IAppActivationService"/>,
/// <see cref="ISystemBarsService"/>, <see cref="IBackButtonService"/>, and <see cref="WindowImpl.SafeAreaInsets"/>)
/// for Android, iOS, HarmonyOS, Desktop preview, and Headless tests.
/// </summary>
public sealed class MobilePlatformBridge : IDisposable
{
    private readonly PlatformBackend? _platform;
    private readonly IHapticsService? _haptics;
    private readonly IShareService? _share;
    private readonly IAppActivationService? _activation;
    private readonly ISystemBarsService? _systemBars;
    private readonly IBackButtonService? _backButton;
    private readonly MobileHapticsAdapter _hapticsAdapter;
    private WindowImpl? _attachedWindow;
    private bool _disposed;

    public MobilePlatformBridge(
        PlatformBackend? platform = null,
        IHapticsService? haptics = null,
        IShareService? share = null,
        IAppActivationService? activation = null,
        ISystemBarsService? systemBars = null,
        IBackButtonService? backButton = null)
    {
        _platform = platform;
        _haptics = haptics ?? platform?.GetService<IHapticsService>();
        _share = share ?? platform?.GetService<IShareService>();
        _activation = activation ?? platform?.GetService<IAppActivationService>();
        _systemBars = systemBars ?? platform?.GetService<ISystemBarsService>();
        _backButton = backButton ?? platform?.GetService<IBackButtonService>();

        SafeArea = new MobileSafeAreaState();
        _hapticsAdapter = new MobileHapticsAdapter(this);
        Haptics.Platform = _hapticsAdapter;

        if (_activation is not null)
        {
            _activation.Activated += OnPlatformActivated;
            if (_activation.InitialActivation is { Kind: AppActivationKind.Uri, Uri: { } initialUri })
            {
                MobileHost.HandleDeepLink(initialUri);
            }
        }

        _backButton?.BackRequested += OnPlatformBackRequested;
    }

    public PlatformBackend? Platform => _platform;

    public MobileSafeAreaState SafeArea { get; }

    public IHapticsService? HapticsService => _haptics;

    public IShareService? ShareService => _share;

    public IAppActivationService? ActivationService => _activation;

    public ISystemBarsService? SystemBarsService => _systemBars;

    public IBackButtonService? BackButtonService => _backButton;

    public bool LastBackHandled { get; private set; }

    public int HapticCount { get; private set; }

    public HapticFeedbackKind? LastHaptic { get; private set; }

    /// <summary>Binds a window's safe-area insets to <see cref="SafeArea"/>.</summary>
    public void AttachWindow(WindowImpl? window)
    {
        _attachedWindow = window;
        if (window is not null)
        {
            SafeArea.UpdateSafeArea(window.SafeAreaInsets);
        }
    }

    /// <summary>Refreshes safe-area insets from the attached window (for example after rotation or cutout change).</summary>
    public void RefreshSafeAreaFromWindow()
    {
        if (_attachedWindow is not null)
        {
            SafeArea.UpdateSafeArea(_attachedWindow.SafeAreaInsets);
        }
    }

    /// <summary>Performs tactile feedback through <see cref="IHapticsService"/> if available on the host platform.</summary>
    public void PerformHaptic(HapticFeedbackKind kind)
    {
        HapticCount++;
        LastHaptic = kind;
        _haptics?.Perform(kind);
    }

    /// <summary>Maps an <see cref="AwA.Arc.Mobile.HapticKind"/> to <see cref="HapticFeedbackKind"/> and triggers it.</summary>
    public void PerformHaptic(HapticKind kind) => PerformHaptic(kind switch
    {
        HapticKind.Light => HapticFeedbackKind.Light,
        HapticKind.Medium => HapticFeedbackKind.Medium,
        HapticKind.Heavy => HapticFeedbackKind.Heavy,
        HapticKind.Success => HapticFeedbackKind.Success,
        HapticKind.Warning => HapticFeedbackKind.Warning,
        HapticKind.Error => HapticFeedbackKind.Error,
        _ => HapticFeedbackKind.Selection,
    });

    /// <summary>Invokes the host OS share sheet via <see cref="IShareService"/>.</summary>
    public Task<bool> ShareAsync(ShareRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_share is null || request.IsEmpty)
        {
            return Task.FromResult(false);
        }

        return _share.ShareAsync(request);
    }

    /// <summary>Shares plain text or a link through <see cref="IShareService"/>.</summary>
    public Task<bool> ShareTextAsync(string title, string text, Uri? uri = null) =>
        ShareAsync(new ShareRequest
        {
            Title = title,
            Text = text,
            Uri = uri,
        });

    /// <summary>Updates OS status &amp; navigation bar icon contrast for dark/light themes.</summary>
    public void SyncSystemBars(bool isDark)
    {
        if (_systemBars is null) return;
        var style = isDark ? SystemBarStyle.LightContent : SystemBarStyle.DarkContent;
        _systemBars.SetStatusBarStyle(style);
        _systemBars.SetNavigationBarStyle(style);
    }

    /// <summary>Dispatches a system back request through <see cref="MobileBackNavigation"/>.</summary>
    public bool DispatchBack()
    {
        LastBackHandled = MobileBackNavigation.DispatchBack();
        return LastBackHandled;
    }

    private static void OnPlatformActivated(AppActivationArgs args)
    {
        if (args.Kind == AppActivationKind.Uri && args.Uri is not null)
        {
            MobileHost.HandleDeepLink(args.Uri);
        }
    }

    private void OnPlatformBackRequested() => _ = DispatchBack();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _activation?.Activated -= OnPlatformActivated;
        _backButton?.BackRequested -= OnPlatformBackRequested;
        if (ReferenceEquals(Haptics.Platform, _hapticsAdapter))
        {
            Haptics.Platform = null;
        }
    }

    private sealed class MobileHapticsAdapter(MobilePlatformBridge bridge) : IHapticsPlatform
    {
        public void Trigger(HapticKind kind) => bridge.PerformHaptic(kind);
    }
}
