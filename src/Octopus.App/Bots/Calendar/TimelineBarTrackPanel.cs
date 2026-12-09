using Avalonia;
using Avalonia.Controls;

namespace Octopus.App.Bots.Calendar;

/// <summary>
/// Positions horizontal timeline bars and checkpoint markers by normalized fractions [0..1] of the track width.
/// </summary>
public sealed class TimelineBarTrackPanel : Panel
{
    public static readonly AttachedProperty<double> StartFractionProperty =
        AvaloniaProperty.RegisterAttached<TimelineBarTrackPanel, Control, double>("StartFraction", 0d);

    public static readonly AttachedProperty<double> WidthFractionProperty =
        AvaloniaProperty.RegisterAttached<TimelineBarTrackPanel, Control, double>("WidthFraction", 0d);

    public static readonly AttachedProperty<double> CenterFractionProperty =
        AvaloniaProperty.RegisterAttached<TimelineBarTrackPanel, Control, double>("CenterFraction", double.NaN);

    static TimelineBarTrackPanel()
    {
        AffectsParentArrange<TimelineBarTrackPanel>(StartFractionProperty, WidthFractionProperty, CenterFractionProperty);
    }

    public static double GetStartFraction(Control element) => element.GetValue(StartFractionProperty);
    public static void SetStartFraction(Control element, double value) => element.SetValue(StartFractionProperty, value);

    public static double GetWidthFraction(Control element) => element.GetValue(WidthFractionProperty);
    public static void SetWidthFraction(Control element, double value) => element.SetValue(WidthFractionProperty, value);

    public static double GetCenterFraction(Control element) => element.GetValue(CenterFractionProperty);
    public static void SetCenterFraction(Control element, double value) => element.SetValue(CenterFractionProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 600 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? 40 : availableSize.Height;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            var center = GetCenterFraction(child);
            if (!double.IsNaN(center))
            {
                child.Measure(new Size(double.PositiveInfinity, height));
            }
            else
            {
                var wf = Math.Clamp(GetWidthFraction(child), 0d, 1d);
                var cw = wf > 0 ? Math.Max(18, width * wf - 4) : width;
                child.Measure(new Size(cw, height));
            }
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var w = finalSize.Width;
        var h = finalSize.Height;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            var center = GetCenterFraction(child);
            if (!double.IsNaN(center))
            {
                var cw = child.DesiredSize.Width;
                var ch = child.VerticalAlignment == Avalonia.Layout.VerticalAlignment.Stretch && double.IsNaN(child.Height)
                    ? h
                    : child.DesiredSize.Height;
                var x = Math.Clamp(center, 0d, 1d) * w - cw / 2d;
                var y = (h - ch) / 2d;
                child.Arrange(new Rect(x, y, cw, ch));
            }
            else
            {
                var sf = Math.Clamp(GetStartFraction(child), 0d, 1d);
                var wf = Math.Clamp(GetWidthFraction(child), 0d, 1d - sf);
                if (wf <= 0d)
                {
                    child.Arrange(new Rect(0, 0, 0, 0));
                    continue;
                }
                var x = sf * w + 2d;
                var cw = Math.Max(16d, wf * w - 4d);
                var ch = Math.Min(h, child.DesiredSize.Height > 0 ? child.DesiredSize.Height : h);
                var y = (h - ch) / 2d;
                child.Arrange(new Rect(x, y, cw, ch));
            }
        }
        return finalSize;
    }
}
