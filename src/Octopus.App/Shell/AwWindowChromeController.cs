using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.Shell;

/// <summary>
/// Manages frameless / extended-client-area custom window chrome (<see cref="WindowDecorations.ExtendClientArea"/> on macOS,
/// <see cref="WindowDecorations.None"/> on Windows/Linux) for desktop AwAUI windows:
/// OS non-client hit testing (top drag strip, Windows 11 Snap Layouts, 8-edge resize borders),
/// drag-move, 8-edge drag-resize, minimize/maximize-restore/close actions, and platform caption button geometry.
/// 1:1 AwAUI counterpart of <c>Octopus.App.Shell.Chrome.WindowChrome</c>.
/// </summary>
public sealed class AwWindowChromeController : IDisposable
{
    public const double DefaultTopRowHeight = 40.0;
    public const double DefaultResizeBorderThickness = 6.0;
    public const double MacTrafficLightMinimumInset = 72.0;

    private bool _disposed;

    public AwWindowChromeController(Window? window = null, WindowCaptionStyle? captionStyleOverride = null)
    {
        CaptionStyle = captionStyleOverride ?? (OperatingSystem.IsMacOS() ? WindowCaptionStyle.MacOS : WindowCaptionStyle.Windows);
        if (window is not null)
        {
            Window = window;
            SubscribeWindowEvents(window);
        }
    }

    public static WindowDecorations PreferredFramelessDecorations =>
        OperatingSystem.IsMacOS() ? WindowDecorations.ExtendClientArea : WindowDecorations.None;

    public static WindowDecorations GetPreferredFramelessDecorations(WindowCaptionStyle style) =>
        style == WindowCaptionStyle.MacOS ? WindowDecorations.ExtendClientArea : WindowDecorations.None;

    public Window? Window { get; private set; }

    public WindowCaptionStyle CaptionStyle { get; }

    public double TopRowHeight { get; set; } = DefaultTopRowHeight;

    public double ResizeBorderThickness { get; set; } = DefaultResizeBorderThickness;

    public bool IsFrameless => Window?.Decorations is WindowDecorations.None or WindowDecorations.ExtendClientArea;

    public bool IsMaximized => Window?.WindowState == WindowState.Maximized;

    public bool IsFullScreen => Window?.WindowState == WindowState.FullScreen;

    /// <summary>
    /// Horizontal space reserved at the top-left corner for native macOS traffic-light buttons when running
    /// with <see cref="WindowDecorations.ExtendClientArea"/> (0 in fullscreen or on Windows/Linux).
    /// </summary>
    public double LeftTrafficLightInset
    {
        get
        {
            if (CaptionStyle != WindowCaptionStyle.MacOS
                || Window is null
                || Window.Decorations != WindowDecorations.ExtendClientArea
                || Window.WindowState == WindowState.FullScreen)
            {
                return 0.0;
            }

            return Math.Max(MacTrafficLightMinimumInset, Window.TitleBarInsets.Left);
        }
    }

    /// <summary>
    /// True when the application must render custom Min/Max/Close caption buttons:
    /// false on macOS when <see cref="WindowDecorations.ExtendClientArea"/> provides native traffic lights;
    /// true on Windows/Linux (top-right buttons) or on macOS when <see cref="WindowDecorations.None"/> is used.
    /// </summary>
    public bool ShowCustomCaptionButtons
    {
        get
        {
            if (Window is { Decorations: WindowDecorations.System })
            {
                return false;
            }

            if (CaptionStyle == WindowCaptionStyle.MacOS)
            {
                return Window?.Decorations == WindowDecorations.None;
            }

            return true;
        }
    }

    /// <summary>
    /// True when invisible 8-edge perimeter resize grips should be mounted inside the root layout
    /// (<see cref="WindowDecorations.None"/> on a resizable non-maximized, non-fullscreen window).
    /// </summary>
    public bool ShowResizeGrips =>
        Window is { Decorations: WindowDecorations.None, Resizable: true }
        && Window.WindowState is not (WindowState.Maximized or WindowState.FullScreen);

    /// <summary>Raised when window state or native title-bar insets change.</summary>
    public event EventHandler? Changed;

    public void Attach(Window window, bool borderless = true)
    {
        var decorations = borderless
            ? GetPreferredFramelessDecorations(CaptionStyle)
            : WindowDecorations.System;
        Attach(window, decorations);
    }

    public void Attach(Window window, WindowDecorations decorations)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (!ReferenceEquals(Window, window))
        {
            if (Window is not null)
            {
                UnsubscribeWindowEvents(Window);
            }

            Window = window;
            SubscribeWindowEvents(window);
        }

        if (!window.IsShown)
        {
            window.Decorations = decorations;
        }

        if (window.Decorations is WindowDecorations.None or WindowDecorations.ExtendClientArea)
        {
            window.NonClientHitTest = HitTest;
        }
        else if (ReferenceEquals(window.NonClientHitTest, (Func<Point, WindowHitTestKind>)HitTest))
        {
            window.NonClientHitTest = null;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Native OS non-client hit-test callback wired to <see cref="Window.NonClientHitTest"/>.
    /// Supports 6px 8-edge resize borders (non-macOS / borderless non-maximized windows),
    /// top 40px drag strips (OS drag + double-click zoom/maximize), Windows 11 Snap Layouts on maximize buttons,
    /// while keeping all interactive buttons, inputs, tabs, and capsules as <see cref="WindowHitTestKind.Client"/>.
    /// </summary>
    public WindowHitTestKind HitTest(Point clientPoint)
    {
        var window = Window;
        if (window is null || window.IsClosed || !IsFrameless)
        {
            return WindowHitTestKind.Default;
        }

        var size = window.ClientSize;
        var needsCustomEdgeResize = (CaptionStyle != WindowCaptionStyle.MacOS || window.Decorations == WindowDecorations.None)
            && window.Resizable
            && window.WindowState == WindowState.Normal
            && size.Width > 0f
            && size.Height > 0f;

        if (needsCustomEdgeResize)
        {
            var border = (float)ResizeBorderThickness;
            var left = clientPoint.X >= 0f && clientPoint.X < border;
            var right = clientPoint.X <= size.Width && clientPoint.X >= size.Width - border;
            var top = clientPoint.Y >= 0f && clientPoint.Y < border;
            var bottom = clientPoint.Y <= size.Height && clientPoint.Y >= size.Height - border;

            if (top && left) return WindowHitTestKind.ResizeNorthWest;
            if (top && right) return WindowHitTestKind.ResizeNorthEast;
            if (bottom && left) return WindowHitTestKind.ResizeSouthWest;
            if (bottom && right) return WindowHitTestKind.ResizeSouthEast;
            if (top) return WindowHitTestKind.ResizeNorth;
            if (bottom) return WindowHitTestKind.ResizeSouth;
            if (left) return WindowHitTestKind.ResizeWest;
            if (right) return WindowHitTestKind.ResizeEast;
        }

        // Keep the macOS traffic-light safe zone out of caption drag handling so native window buttons stay responsive.
        var leftInset = LeftTrafficLightInset;
        if (leftInset > 0.0 && clientPoint.X >= 0f && clientPoint.X < leftInset && clientPoint.Y >= 0f && clientPoint.Y < TopRowHeight)
        {
            return WindowHitTestKind.Client;
        }

        if (window.Host is { } host)
        {
            var scale = host.ContentScale > 0 ? (float)host.ContentScale : 1f;
            var contentPoint = new Point(clientPoint.X / scale, clientPoint.Y / scale);
            var element = host.Pipeline.HitTest(contentPoint);
            if (element is not null)
            {
                var elementResult = ResolveElementHitTest(element);
                if (elementResult != WindowHitTestKind.Default)
                {
                    return elementResult;
                }
            }
        }

        if (clientPoint.Y >= 0f && clientPoint.Y < TopRowHeight)
        {
            return WindowHitTestKind.Caption;
        }

        return WindowHitTestKind.Client;
    }

    public bool BeginDragMove()
    {
        if (Window is null || Window.IsClosed || Window.WindowState == WindowState.FullScreen)
        {
            return false;
        }

        return Window.BeginDragMove();
    }

    public bool BeginDragResize(WindowResizeEdge edge)
    {
        if (Window is null || Window.IsClosed || !Window.Resizable || Window.IsMaximized || Window.WindowState == WindowState.FullScreen)
        {
            return false;
        }

        return Window.BeginDragResize(edge);
    }

    public bool Minimize()
    {
        if (Window is null || Window.IsClosed)
        {
            return false;
        }

        return Window.Minimize();
    }

    public bool ToggleMaximize()
    {
        if (Window is null || Window.IsClosed)
        {
            return false;
        }

        return Window.ToggleMaximize();
    }

    public void Close()
    {
        if (Window is null || Window.IsClosed)
        {
            return;
        }

        Window.Close();
    }

    public void RestoreForeground()
    {
        if (Window is null || Window.IsClosed)
        {
            return;
        }

        WindowsMinimizeRestoreGuard.EnsureRestoredAndForeground(Window);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Window is not null)
        {
            UnsubscribeWindowEvents(Window);
        }
    }

    private WindowHitTestKind ResolveElementHitTest(Element element)
    {
        var seenInteractive = false;
        for (var current = element; current is not null; current = current.Parent)
        {
            var slot = current.GetAttribute("data-slot");
            if (CaptionStyle != WindowCaptionStyle.MacOS && string.Equals(slot, "arc-caption-maximize", StringComparison.Ordinal))
            {
                // Expose MaximizeButton to Win32 WM_NCHITTEST so Windows 11 Snap Layouts flyout activates on hover.
                return WindowHitTestKind.MaximizeButton;
            }

            var region = current.GetAttribute("data-window-region");
            if (!string.IsNullOrEmpty(region))
            {
                var parsed = ParseRegion(region);
                if (parsed != WindowHitTestKind.Default)
                {
                    if (seenInteractive && parsed == WindowHitTestKind.Caption)
                    {
                        return WindowHitTestKind.Client;
                    }

                    return parsed;
                }
            }

            if (!seenInteractive && IsInteractiveElement(current))
            {
                seenInteractive = true;
            }
        }

        return seenInteractive ? WindowHitTestKind.Client : WindowHitTestKind.Default;
    }

    private static WindowHitTestKind ParseRegion(string region)
    {
        var span = region.AsSpan().Trim();
        if (span.Equals("caption", StringComparison.OrdinalIgnoreCase) || span.Equals("drag", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.Caption;
        }

        if (span.Equals("client", StringComparison.OrdinalIgnoreCase)
            || span.Equals("no-drag", StringComparison.OrdinalIgnoreCase)
            || span.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.Client;
        }

        if (span.Equals("minimize", StringComparison.OrdinalIgnoreCase) || span.Equals("min", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.MinimizeButton;
        }

        if (span.Equals("maximize", StringComparison.OrdinalIgnoreCase)
            || span.Equals("max", StringComparison.OrdinalIgnoreCase)
            || span.Equals("restore", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.MaximizeButton;
        }

        if (span.Equals("close", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.CloseButton;
        }

        if (span.Equals("sysmenu", StringComparison.OrdinalIgnoreCase) || span.Equals("system-menu", StringComparison.OrdinalIgnoreCase))
        {
            return WindowHitTestKind.SystemMenu;
        }

        return WindowHitTestKind.Default;
    }

    private static bool IsInteractiveElement(Element element)
    {
        if (element.IsDisabled)
        {
            return false;
        }

        if (element.IsFocusable)
        {
            return true;
        }

        if (element.Role is Role.Button or Role.Link or Role.TextBox or Role.CheckBox or Role.Radio or Role.Switch
            or Role.Slider or Role.ComboBox or Role.Option or Role.TreeItem or Role.Tab or Role.MenuItem)
        {
            return true;
        }

        var tag = element.Tag;
        if (string.Equals(tag, "button", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tag, "input", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tag, "textarea", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tag, "select", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(tag, "a", StringComparison.OrdinalIgnoreCase) && element.GetAttribute("href") is not null))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(element.GetAttribute("data-action")))
        {
            return true;
        }

        var roleAttr = element.GetAttribute("role");
        if (!string.IsNullOrEmpty(roleAttr))
        {
            var r = roleAttr.AsSpan().Trim();
            if (r.Equals("button", StringComparison.OrdinalIgnoreCase)
                || r.Equals("tab", StringComparison.OrdinalIgnoreCase)
                || r.Equals("link", StringComparison.OrdinalIgnoreCase)
                || r.Equals("textbox", StringComparison.OrdinalIgnoreCase)
                || r.Equals("combobox", StringComparison.OrdinalIgnoreCase)
                || r.Equals("menuitem", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var slot = element.GetAttribute("data-slot");
        if (string.Equals(slot, "arc-caption-minimize", StringComparison.Ordinal)
            || string.Equals(slot, "arc-caption-maximize", StringComparison.Ordinal)
            || string.Equals(slot, "arc-caption-close", StringComparison.Ordinal)
            || string.Equals(slot, "strip-add-button", StringComparison.Ordinal)
            || string.Equals(slot, "octopus-account-capsule", StringComparison.Ordinal)
            || string.Equals(slot, "octopus-collapsed-lead", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private void SubscribeWindowEvents(Window window)
    {
        window.TitleBarInsetsChanged += OnWindowChromeMetricsChanged;
        window.StateChanged += OnWindowChromeMetricsChanged;
    }

    private void UnsubscribeWindowEvents(Window window)
    {
        window.TitleBarInsetsChanged -= OnWindowChromeMetricsChanged;
        window.StateChanged -= OnWindowChromeMetricsChanged;
    }

    private void OnWindowChromeMetricsChanged(Window _) => Changed?.Invoke(this, EventArgs.Empty);
}
