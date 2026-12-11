using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Octopus.App.Common;

/// <summary>
/// Attached behavior that scrolls the nearest enclosing <see cref="ScrollViewer"/> (including <c>arc:ScrollArea</c>)
/// just enough to keep the decorated control visible whenever <see cref="WhenProperty"/> becomes <c>true</c>.
/// Intended for keyboard-navigated <see cref="ItemsControl"/> popups (e.g. <c>@</c> mentions, <c>/</c> commands,
/// model pickers) whose selection highlight is driven by a view-model boolean rather than <see cref="ListBox"/>.
/// </summary>
public static class ScrollIntoView
{
    public static readonly AttachedProperty<bool> WhenProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("When", typeof(ScrollIntoView));

    private static readonly AttachedProperty<bool> AttachedHookedProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("AttachedHooked", typeof(ScrollIntoView));

    private static readonly AttachedProperty<bool> LayoutRetryHookedProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("LayoutRetryHooked", typeof(ScrollIntoView));

    static ScrollIntoView()
    {
        WhenProperty.Changed.AddClassHandler<Control>(OnWhenChanged);
    }

    public static bool GetWhen(Control control) => control.GetValue(WhenProperty);

    public static void SetWhen(Control control, bool value) => control.SetValue(WhenProperty, value);

    private static void OnWhenChanged(Control control, AvaloniaPropertyChangedEventArgs e)
    {
        if (!e.GetNewValue<bool>())
        {
            UnhookPending(control);
            return;
        }

        if (control.IsAttachedToVisualTree())
        {
            Schedule(control);
            return;
        }

        if (!control.GetValue(AttachedHookedProperty))
        {
            control.SetValue(AttachedHookedProperty, true);
            control.AttachedToVisualTree += OnControlAttached;
        }
    }

    private static void UnhookPending(Control control)
    {
        if (control.GetValue(AttachedHookedProperty))
        {
            control.AttachedToVisualTree -= OnControlAttached;
            control.SetValue(AttachedHookedProperty, false);
        }

        if (control.GetValue(LayoutRetryHookedProperty))
        {
            control.LayoutUpdated -= OnControlLayoutUpdated;
            control.SetValue(LayoutRetryHookedProperty, false);
        }
    }

    private static void OnControlAttached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is not Control control) return;
        control.AttachedToVisualTree -= OnControlAttached;
        control.SetValue(AttachedHookedProperty, false);
        if (GetWhen(control))
        {
            Schedule(control);
        }
    }

    private static void Schedule(Control control)
    {
        Dispatcher.UIThread.Post(() => TryBringIntoView(control, allowLayoutRetry: true), DispatcherPriority.Loaded);
    }

    internal static bool TryBringIntoView(Control control, bool allowLayoutRetry = false)
    {
        if (!GetWhen(control) || !control.IsAttachedToVisualTree()) return false;

        var scroller = control.FindAncestorOfType<ScrollViewer>();
        if (scroller is null) return false;

        ScrollContentPresenter? presenter = null;
        for (var visual = control.GetVisualParent(); visual is not null && !ReferenceEquals(visual, scroller); visual = visual.GetVisualParent())
        {
            if (visual is ScrollContentPresenter scp)
            {
                presenter = scp;
                break;
            }
        }

        var viewport = (Visual?)presenter ?? scroller;
        if (control.Bounds.Height <= 0 || viewport.Bounds.Height <= 0)
        {
            if (allowLayoutRetry && !control.GetValue(LayoutRetryHookedProperty))
            {
                control.SetValue(LayoutRetryHookedProperty, true);
                control.LayoutUpdated += OnControlLayoutUpdated;
            }
            return false;
        }

        var topPoint = control.TranslatePoint(default, viewport);
        var bottomPoint = control.TranslatePoint(new Point(0, control.Bounds.Height), viewport);
        if (topPoint is not { } top || bottomPoint is not { } bottom) return false;

        var visibleTop = presenter?.Padding.Top ?? 0;
        var visibleBottom = viewport.Bounds.Height - (presenter?.Padding.Bottom ?? 0);
        if (visibleBottom <= visibleTop) return false;

        double deltaY = 0;
        if (top.Y < visibleTop)
        {
            deltaY = top.Y - visibleTop;
        }
        else if (bottom.Y > visibleBottom)
        {
            deltaY = bottom.Y - visibleBottom;
        }

        if (Math.Abs(deltaY) < 0.5) return true;

        var maxOffsetY = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        var targetY = Math.Clamp(scroller.Offset.Y + deltaY, 0, maxOffsetY);
        if (Math.Abs(targetY - scroller.Offset.Y) >= 0.5)
        {
            scroller.Offset = new Vector(scroller.Offset.X, targetY);
        }

        return true;
    }

    private static void OnControlLayoutUpdated(object? sender, EventArgs e)
    {
        if (sender is not Control control) return;
        control.LayoutUpdated -= OnControlLayoutUpdated;
        control.SetValue(LayoutRetryHookedProperty, false);
        if (GetWhen(control))
        {
            TryBringIntoView(control, allowLayoutRetry: false);
        }
    }
}
