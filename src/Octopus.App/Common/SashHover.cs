using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Octopus.App.Common;

/// <summary>
/// VS Code-style sash feedback: a splitter only lights up after the pointer has rested on it for a moment, so merely
/// sweeping across one leaves no flash. The delay is timed here (a style <c>Transition.Delay</c> cannot be asymmetric:
/// leaving must be immediate) and exposed as the <c>sash-hover</c> class, which the splitter template's accent layer
/// follows. A press is handled by the template's <c>:pressed</c> rule, which shows the same accent immediately and at
/// the same opacity, so dragging never waits for the delay and never darkens.
/// </summary>
public static class SashHover
{
    internal const string ClassName = "sash-hover";
    private static readonly TimeSpan HoverDelay = TimeSpan.FromMilliseconds(300);

    private static readonly AttachedProperty<State?> StateProperty =
        AvaloniaProperty.RegisterAttached<Control, State?>("State", typeof(SashHover));

    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsEnabled", typeof(SashHover));

    static SashHover()
    {
        IsEnabledProperty.Changed.AddClassHandler<Control>(static (control, e) =>
        {
            if (e.GetNewValue<bool>()) Enable(control);
        });
    }

    public static bool GetIsEnabled(Control control) => control.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(Control control, bool value) => control.SetValue(IsEnabledProperty, value);

    private sealed class State
    {
        public required DispatcherTimer Timer { get; init; }
    }

    private static void Enable(Control control)
    {
        if (control.GetValue(StateProperty) is not null) return;

        var timer = new DispatcherTimer { Interval = HoverDelay };
        control.SetValue(StateProperty, new State { Timer = timer });

        void Show() => control.Classes.Set(ClassName, true);
        void Hide()
        {
            timer.Stop();
            control.Classes.Set(ClassName, false);
        }

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (control.IsPointerOver) Show();
        };

        control.PointerEntered += (_, _) =>
        {
            timer.Stop();
            timer.Start();
        };
        control.PointerExited += (_, _) => Hide();
        // The Thumb handles the press/release itself, so these must be registered for handled events as well. A press
        // shows the accent through :pressed; a release keeps the hover layer on without making the user wait again.
        control.AddHandler(
            InputElement.PointerReleasedEvent,
            (_, _) =>
            {
                timer.Stop();
                if (control.IsPointerOver) Show();
            },
            RoutingStrategies.Bubble,
            handledEventsToo: true);
        control.DetachedFromVisualTree += (_, _) => Hide();
    }
}
