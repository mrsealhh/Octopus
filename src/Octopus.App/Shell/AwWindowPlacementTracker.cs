using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Core.Settings;
using Octopus.Storage;

namespace Octopus.App.Shell;

/// <summary>
/// Opens the main AwAUI window where it was last closed and persists its placement on move, state change,
/// focus change after resize, and close. Skips off-screen coordinates when a previously attached monitor is
/// no longer present. 1:1 AwAUI counterpart of <c>Octopus.App.Appearance.WindowPlacementTracker</c>.
/// </summary>
public static class AwWindowPlacementTracker
{
    public static IDisposable Track(Window window, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);

        Restore(window, settings.Current.Window);

        void OnPlacementEvent(Window w) => Capture(w, settings);
        window.PositionChanged += OnPlacementEvent;
        window.StateChanged += OnPlacementEvent;
        window.Deactivated += OnPlacementEvent;
        window.Closed += OnPlacementEvent;
        return new DetachHandle(window, OnPlacementEvent);
    }

    public static void Restore(Window window, WindowSettings? placement)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (placement is null)
        {
            return;
        }

        var minW = window.MinWidth ?? 0;
        var minH = window.MinHeight ?? 0;
        if (placement.Width >= minW && placement.Height >= minH && placement.Width > 0 && placement.Height > 0)
        {
            window.Resize(new Size((float)placement.Width, (float)placement.Height));
        }

        var position = new Point(placement.X, placement.Y);
        var screens = window.Screens?.All;
        if (screens is { Count: > 0 })
        {
            foreach (var screen in screens)
            {
                if (screen.WorkingArea.Contains(position))
                {
                    window.StartupLocation = WindowStartupLocation.Manual;
                    window.Position = position;
                    break;
                }
            }
        }

        if (placement.IsMaximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }

    public static WindowSettings Capture(Window window, ISettingsStore settings)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(settings);

        var previous = settings.Current.Window;
        if (window.WindowState == WindowState.Minimized && previous is not null)
        {
            return previous;
        }

        var maximized = window.WindowState == WindowState.Maximized;
        WindowSettings placement;
        if (maximized && previous is not null)
        {
            // A maximized window keeps its prior normal bounds so un-maximizing restores the expected geometry.
            placement = new WindowSettings
            {
                X = previous.X,
                Y = previous.Y,
                Width = previous.Width,
                Height = previous.Height,
                IsMaximized = true,
            };
        }
        else
        {
            var size = window.ClientSize;
            if ((size.Width <= 0f || size.Height <= 0f) && previous is not null)
            {
                return previous;
            }

            placement = new WindowSettings
            {
                X = (int)MathF.Round(window.Position.X),
                Y = (int)MathF.Round(window.Position.Y),
                Width = size.Width,
                Height = size.Height,
                IsMaximized = maximized,
            };
        }

        if (previous is not null && PlacementEquals(previous, placement))
        {
            return previous;
        }

        settings.Update(s => s.Window = placement);
        return placement;
    }

    private static bool PlacementEquals(WindowSettings a, WindowSettings b) =>
        a.X == b.X
        && a.Y == b.Y
        && Math.Abs(a.Width - b.Width) < 0.5
        && Math.Abs(a.Height - b.Height) < 0.5
        && a.IsMaximized == b.IsMaximized;

    private sealed class DetachHandle(Window window, Action<Window> handler) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            window.PositionChanged -= handler;
            window.StateChanged -= handler;
            window.Deactivated -= handler;
            window.Closed -= handler;
        }
    }
}
