using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Octopus.App.Composition;
using Octopus.Storage;

namespace Octopus.App.AgentGui;

/// <summary>
/// Lets the user set the composer input's height by dragging a grip on the card's top edge (up makes it taller).
/// The height is saved in <c>Layout.ComposerInputHeight</c> and applied to every composer when it is shown; a
/// double-click on the grip returns the input to its auto height (grows with the text up to the style's MaxHeight).
/// </summary>
internal static class ComposerResizeGrip
{
    internal const double MinInputHeight = 32;
    internal const double MaxInputHeight = 640;
    /// <summary>The input never takes more than this share of the window's height.</summary>
    private const double WindowShare = 0.6;
    /// <summary>How long the pointer must rest on the grip before its pill appears (VS Code's sash hover delay).</summary>
    private static readonly TimeSpan HoverDelay = TimeSpan.FromMilliseconds(300);

    public static void Attach(Border grip, TextBox input)
    {
        var dragging = false;
        double startY = 0, startHeight = 0;
        // The height the user last chose (0 = auto). Kept separate from input.Height so a window that shrinks can
        // clamp the input now and restore the chosen height when there is room again.
        double desiredHeight = 0;
        TopLevel? subscribedTop = null;

        double Clamp(double height)
        {
            var max = MaxInputHeight;
            if (TopLevel.GetTopLevel(input) is { } top && top.Bounds.Height > 0)
            {
                max = Math.Min(max, top.Bounds.Height * WindowShare);
            }
            var min = Math.Max(MinInputHeight, double.IsNaN(input.MinHeight) ? 0 : input.MinHeight);
            return Math.Clamp(height, min, Math.Max(min, max));
        }

        void Apply(double height)
        {
            if (height <= 0 || double.IsNaN(height))
            {
                // Back to the style: auto height with its MaxHeight.
                desiredHeight = 0;
                input.ClearValue(Layoutable.HeightProperty);
                input.ClearValue(Layoutable.MaxHeightProperty);
                return;
            }
            desiredHeight = height;
            input.MaxHeight = double.PositiveInfinity;
            input.Height = Clamp(height);
        }

        void OnTopLevelSizeChanged(object? sender, SizeChangedEventArgs e)
        {
            // Keep the documented share-of-window cap without forgetting the height the user dragged to.
            if (desiredHeight > 0) input.Height = Clamp(desiredHeight);
        }

        static void Save(double height) =>
            AppHost.Get<ISettingsStore>().UpdateQuiet(s => s.Layout.ComposerInputHeight = height > 0 ? Math.Round(height) : 0);

        void End()
        {
            if (!dragging) return;
            dragging = false;
            grip.Classes.Set("dragging", false);
            // The pointer stayed on the grip for the whole drag, so the dwell is already satisfied; keep the pill
            // visible on release instead of making the user wait another 300 ms.
            grip.Classes.Set("hover", grip.IsPointerOver);
            Save(double.IsNaN(input.Height) ? 0 : input.Height);
        }

        // Hover feedback: the pill only appears after the pointer has rested on the edge for HoverDelay, matching
        // VS Code's sash. A class (not :pointerover) is used so the delay can be timed here while leaving stays instant.
        var hoverTimer = new DispatcherTimer { Interval = HoverDelay };
        hoverTimer.Tick += (_, _) =>
        {
            hoverTimer.Stop();
            if (grip.IsPointerOver) grip.Classes.Set("hover", true);
        };
        grip.PointerEntered += (_, _) =>
        {
            hoverTimer.Stop();
            hoverTimer.Start();
        };
        grip.PointerExited += (_, _) =>
        {
            hoverTimer.Stop();
            if (!dragging) grip.Classes.Set("hover", false);
        };

        // A tab created later, or a window resized since, picks up the latest saved height when shown.
        grip.AttachedToVisualTree += (_, _) =>
        {
            Apply(AppHost.Get<ISettingsStore>().Current.Layout.ComposerInputHeight);
            var top = TopLevel.GetTopLevel(grip);
            if (ReferenceEquals(top, subscribedTop)) return;
            subscribedTop?.SizeChanged -= OnTopLevelSizeChanged;
            subscribedTop = top;
            subscribedTop?.SizeChanged += OnTopLevelSizeChanged;
        };
        grip.DetachedFromVisualTree += (_, _) =>
        {
            hoverTimer.Stop();
            grip.Classes.Set("hover", false);
            if (subscribedTop is null) return;
            subscribedTop.SizeChanged -= OnTopLevelSizeChanged;
            subscribedTop = null;
        };

        grip.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            hoverTimer.Stop();
            if (e.ClickCount >= 2)
            {
                dragging = false;
                grip.Classes.Set("dragging", false);
                Apply(0);
                Save(0);
                return;
            }
            dragging = true;
            startY = e.GetPosition(TopLevel.GetTopLevel(grip)).Y;
            startHeight = input.Bounds.Height;
            grip.Classes.Set("dragging", true);
            e.Pointer.Capture(grip);
        };

        grip.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            var y = e.GetPosition(TopLevel.GetTopLevel(grip)).Y;
            Apply(startHeight - (y - startY));
            e.Handled = true;
        };

        grip.PointerReleased += (_, e) =>
        {
            if (!dragging) return;
            End();
            e.Pointer.Capture(null);
            e.Handled = true;
        };

        grip.PointerCaptureLost += (_, _) => End();
    }
}
