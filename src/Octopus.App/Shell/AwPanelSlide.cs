using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI.UI;

namespace Octopus.App.Shell;

/// <summary>
/// Animates a side panel width (or peek progress) using <see cref="MotionValue"/> and <see cref="ArcSpring.Smooth"/>
/// (1:1 AwAUI counterpart of Avalonia <c>PanelSlide</c>).
/// Follows the active <see cref="ArcMotionLevel"/> (jumps immediately under <see cref="ArcMotionLevel.Reduced"/> and
/// <see cref="ArcMotionLevel.Off"/>), preserves velocity when reversed mid-flight, and ticks on AwAUI's <see cref="UIClock"/>.
/// </summary>
public sealed class AwPanelSlide : IDisposable
{
    private readonly Func<UIClock?> _clockProvider;
    private readonly Func<ArcMotionLevel> _motionLevelProvider;
    private readonly ArcSpring _spring;
    private readonly MotionValue _value;
    private int _generation;
    private bool _disposed;

    public AwPanelSlide(
        Func<UIClock?> clockProvider,
        Func<ArcMotionLevel>? motionLevelProvider = null,
        double initial = 0.0,
        ArcSpring spring = ArcSpring.Smooth)
    {
        _clockProvider = clockProvider ?? throw new ArgumentNullException(nameof(clockProvider));
        _motionLevelProvider = motionLevelProvider ?? (static () => ArcThemeManager.MotionLevel);
        _spring = spring;
        _value = new MotionValue(initial)
        {
            OnUpdate = OnValueUpdated,
        };
        Target = initial;
    }

    /// <summary>The current animated width or progress value.</summary>
    public double Width => _value.Peek();

    /// <summary>The current target value of the slide or last jump.</summary>
    public double Target { get; private set; }

    /// <summary>True from the start of a spring slide until it settles (or is cancelled by a jump).</summary>
    public bool IsSliding { get; private set; }

    /// <summary>Raised on every spring step (and on jumps) with the current width.</summary>
    public event Action<double>? Frame;

    /// <summary>Raised once when the slide settles at its target (or immediately on a jump).</summary>
    public event Action? Arrived;

    /// <summary>Sets the width immediately and cancels any in-flight spring.</summary>
    public void Jump(double width)
    {
        if (_disposed)
        {
            return;
        }

        _generation++;
        Target = width;
        IsSliding = false;
        _value.Jump(width);
        Frame?.Invoke(width);
        Arrived?.Invoke();
    }

    /// <summary>
    /// Slides smoothly to <paramref name="width"/> using <see cref="ArcSpring.Smooth"/> (preserving velocity if already sliding),
    /// or jumps immediately when motion is <see cref="ArcMotionLevel.Reduced"/> / <see cref="ArcMotionLevel.Off"/> or no clock is attached.
    /// </summary>
    public void Slide(double width)
    {
        if (_disposed)
        {
            return;
        }

        var generation = ++_generation;
        Target = width;

        var clock = _clockProvider();
        if (_motionLevelProvider() != ArcMotionLevel.Full || clock is null)
        {
            IsSliding = false;
            _value.Jump(width);
            Frame?.Invoke(width);
            Arrived?.Invoke();
            return;
        }

        if (!IsSliding && Math.Abs(_value.Peek() - width) <= 0.25)
        {
            _value.Jump(width);
            Frame?.Invoke(width);
            Arrived?.Invoke();
            return;
        }

        IsSliding = true;
        _value.AnimateTo(
            clock,
            width,
            _spring,
            initialVelocity: null,
            onSettled: () =>
            {
                if (_disposed || generation != _generation)
                {
                    return;
                }

                IsSliding = false;
                Frame?.Invoke(width);
                Arrived?.Invoke();
            });
    }

    /// <summary>Stops any active animation without raising <see cref="Arrived"/>.</summary>
    public void Stop()
    {
        if (_disposed)
        {
            return;
        }

        _generation++;
        IsSliding = false;
        _value.Stop();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _generation++;
        IsSliding = false;
        _value.OnUpdate = null;
        _value.Dispose();
    }

    private void OnValueUpdated(double current)
    {
        if (_disposed)
        {
            return;
        }

        Frame?.Invoke(current);
    }
}
