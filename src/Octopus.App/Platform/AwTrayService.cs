using AwAUI.Graphics;
using AwAUI.Platform;

namespace Octopus.App.Platform;

/// <summary>Platform-neutral system tray icon adapter backed by <see cref="TrayIconProvider"/>.</summary>
public sealed class AwTrayService : IDisposable
{
    private TrayIconProvider? _provider;
    private TrayIcon? _trayIcon;
    private bool _disposed;

    public AwTrayService(TrayIconProvider? provider)
    {
        _provider = provider;
    }

    public bool IsSupported => _provider is not null;

    public bool IsVisible => _trayIcon?.IsVisible ?? false;

    public TrayIcon? CurrentIcon => _trayIcon;

    public event Action? Clicked;

    public event Action? DoubleClicked;

    /// <summary>Attaches or replaces the backing <see cref="TrayIconProvider"/> after construction.</summary>
    public void Attach(TrayIconProvider? provider)
    {
        if (_disposed || ReferenceEquals(_provider, provider))
        {
            return;
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Clicked -= OnClicked;
            _trayIcon.DoubleClicked -= OnDoubleClicked;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _provider = provider;
    }

    /// <summary>Creates or updates the system tray icon when supported by the host platform.</summary>
    public bool Show(
        string? toolTip = null,
        NativeMenu? menu = null,
        Bitmap? icon = null,
        bool isTemplateIcon = false,
        TrayIconClickBehavior clickBehavior = TrayIconClickBehavior.PlatformDefault)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_provider is null)
        {
            return false;
        }

        if (_trayIcon is null)
        {
            _trayIcon = _provider.Create();
            _trayIcon.Clicked += OnClicked;
            _trayIcon.DoubleClicked += OnDoubleClicked;
        }

        _trayIcon.ToolTip = toolTip;
        _trayIcon.Menu = menu;
        _trayIcon.Icon = icon;
        _trayIcon.IsTemplateIcon = isTemplateIcon;
        _trayIcon.ClickBehavior = clickBehavior;
        _trayIcon.IsVisible = true;
        return true;
    }

    public void Hide()
    {
        _trayIcon?.IsVisible = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_trayIcon is not null)
        {
            _trayIcon.Clicked -= OnClicked;
            _trayIcon.DoubleClicked -= OnDoubleClicked;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
    }

    private void OnClicked() => Clicked?.Invoke();

    private void OnDoubleClicked() => DoubleClicked?.Invoke();
}
