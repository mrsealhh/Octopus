using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Platform;

/// <summary>Aggregates all AwAUI platform service adapters for the active host backend.</summary>
public sealed class AwPlatformServices : IDisposable
{
    private PlatformBackend? _platform;
    private UIRoot? _root;
    private bool _attachedNotified;

    public AwPlatformServices(PlatformBackend? platform, UIRoot? root = null)
    {
        _platform = platform;
        _root = root;
        Dispatcher = new AwUiDispatcher(platform?.Dispatcher);
        Clipboard = new AwClipboard(() => _root?.Input.Clipboard ?? _platform?.Clipboard);
        StoragePicker = new AwStoragePicker(() =>
            _root?.Platform.Files is { IsSupported: true } rootFiles ? rootFiles : _platform?.StorageProvider);
        Launcher = new AwLauncher(() =>
            _root?.Platform.Launcher is { IsSupported: true } rootLauncher ? rootLauncher : _platform?.Launcher);
        Tray = new AwTrayService(platform?.GetService<TrayIconProvider>());
        Notifications = new AwNotificationService(platform?.Notifications ?? platform?.GetService<NotificationService>());
        AppearancePreference = platform?.GetService<IAppearancePreference>();
        ReducedMotionPreference = platform?.GetService<IReducedMotionPreference>();
    }

    public PlatformBackend? Platform => _platform;
    public UIRoot? Root => _root;
    public AwUiDispatcher Dispatcher { get; }
    public AwClipboard Clipboard { get; }
    public AwStoragePicker StoragePicker { get; }
    public AwLauncher Launcher { get; }
    public AwTrayService Tray { get; }
    public AwNotificationService Notifications { get; }
    public IAppearancePreference? AppearancePreference { get; private set; }
    public IReducedMotionPreference? ReducedMotionPreference { get; private set; }

    /// <summary>Raised when a live <see cref="PlatformBackend"/> is attached via <see cref="Attach"/>.</summary>
    public event Action? PlatformAttached;

    /// <summary>
    /// Attaches a live <see cref="PlatformBackend"/> (and optional <see cref="UIRoot"/>) after construction,
    /// upgrading the dispatcher, clipboard, storage picker, launcher, tray, notifications, and appearance adapters.
    /// </summary>
    public void Attach(PlatformBackend platform, UIRoot? root = null)
    {
        ArgumentNullException.ThrowIfNull(platform);

        var platformChanged = !ReferenceEquals(_platform, platform);
        _platform = platform;
        if (root is not null && (_root is null || platformChanged))
        {
            _root = root;
        }

        Dispatcher.Attach(platform.Dispatcher);
        Tray.Attach(platform.GetService<TrayIconProvider>());
        Notifications.Attach(platform.Notifications ?? platform.GetService<NotificationService>());
        AppearancePreference = platform.GetService<IAppearancePreference>();
        ReducedMotionPreference = platform.GetService<IReducedMotionPreference>();

        if (platformChanged || !_attachedNotified)
        {
            _attachedNotified = true;
            PlatformAttached?.Invoke();
        }
    }

    public void Dispose()
    {
        Tray.Dispose();
        Notifications.Dispose();
    }
}
