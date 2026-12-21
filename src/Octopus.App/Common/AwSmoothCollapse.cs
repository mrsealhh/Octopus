using System.Globalization;
using AwA.Arc;
using AwAUI.UI;

namespace Octopus.App.Common;

/// <summary>
/// NativeAOT-safe collapsible AwAUI container (1:1 counterpart of Avalonia <c>SmoothCollapse</c>) that smoothly
/// interpolates height and opacity (<c>200ms CubicEaseOut</c>) when <see cref="IsExpanded"/> toggles.
/// Snaps cleanly on initial mount so mount never animates, supports optional lazy child mounting, and respects
/// reduced-motion and headless test environments without leaking timers on unmount.
/// </summary>
public sealed class AwSmoothCollapse : Component
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan StepInterval = TimeSpan.FromMilliseconds(16);

    private readonly Ref<Element> _outerRef = new();
    private readonly Ref<Element> _innerRef = new();
    private IDisposable? _timer;
    private TimeSpan _animStart;
    private TimeSpan _animDuration;
    private double _animFrom;
    private double _animTo;
    private double _progress;
    private double _measuredHeight;
    private bool _lastExpanded;
    private bool _pendingExpandAfterMount;
    private int _generation;

    /// <summary>Whether the collapsible section is expanded.</summary>
    public bool IsExpanded { get; set; }

    /// <summary>
    /// When <c>true</c> (or when <see cref="LazyContent"/> is set), the child subtree is only mounted while
    /// expanded or animating and is detached once collapsed.
    /// </summary>
    public bool LazyMount { get; set; }

    /// <summary>Direct child node rendered inside the collapsible container.</summary>
    public Node? Child { get; set; }

    /// <summary>Optional lazy factory invoked only when content is mounted.</summary>
    public Func<Node?>? LazyContent { get; set; }

    /// <summary>Transition duration (defaults to <c>200ms</c> matching Avalonia <c>SmoothCollapse</c>).</summary>
    public TimeSpan Duration { get; set; } = DefaultDuration;

    /// <summary>Optional additional CSS classes on the outer clip container.</summary>
    public string? Class { get; set; }

    /// <summary>Optional extra inline styles on the outer clip container.</summary>
    public string? Style { get; set; }

    /// <summary>Optional <c>data-slot</c> attribute on the outer clip container.</summary>
    public string? DataSlot { get; set; }

    /// <summary>Optional test clock override for deterministic headless animation tests.</summary>
    public UIClock? ClockOverride { get; set; }

    /// <summary>Optional motion level override for deterministic tests.</summary>
    public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }

    /// <summary>Current normalized reveal progress in <c>[0, 1]</c>.</summary>
    public double Progress => _progress;

    /// <summary>True while the height/opacity reveal tween is running.</summary>
    public bool IsAnimating { get; private set; }

    /// <summary>True when the child subtree is currently mounted inside the container.</summary>
    public bool IsContentMounted => !IsLazyMode || IsExpanded || _progress > 0.001;

    private bool IsLazyMode => LazyMount || LazyContent is not null;

    /// <summary>Computes the Avalonia-parity opacity ramp: <c>p &lt;= 0.001 ? 0 : clamp((p - 0.1) / 0.9, 0, 1)</c>.</summary>
    public static double ComputeOpacity(double progress)
    {
        var p = Math.Clamp(progress, 0.0, 1.0);
        return p <= 0.001 ? 0.0 : Math.Clamp((p - 0.1) / 0.9, 0.0, 1.0);
    }

    /// <summary>Evaluates <c>CubicEaseOut</c>: <c>1 - (1 - t)^3</c>.</summary>
    public static double EvaluateCubicEaseOut(double t)
    {
        var clamped = Math.Clamp(t, 0.0, 1.0);
        var inv = 1.0 - clamped;
        return 1.0 - (inv * inv * inv);
    }

    protected override void OnMount()
    {
        // Snap on initial mount so mounting never plays an entrance animation.
        _lastExpanded = IsExpanded;
        _progress = IsExpanded ? 1.0 : 0.0;
        IsAnimating = false;
        _pendingExpandAfterMount = false;
    }

    protected override void OnUnmount()
    {
        _generation++;
        CancelTimer();
        IsAnimating = false;
        _pendingExpandAfterMount = false;
        if (!IsExpanded)
        {
            _progress = 0.0;
        }
    }

    protected override Node Build()
    {
        var p = Math.Clamp(_progress, 0.0, 1.0);
        var opacity = ComputeOpacity(p);
        var heightStyle = IsAnimating
            ? FormattableString.Invariant($"height:{Math.Max(0.0, _measuredHeight * p):0.##}px;")
            : (p <= 0.001 && !IsExpanded ? "height:0px;" : "height:auto;");
        var pointerStyle = IsExpanded ? "pointer-events:auto;" : "pointer-events:none;";
        var baseStyle = FormattableString.Invariant(
            $"overflow:hidden;box-sizing:border-box;opacity:{opacity:0.###};{heightStyle}{pointerStyle}");
        var fullStyle = string.IsNullOrWhiteSpace(Style) ? baseStyle : $"{baseStyle}{Style}";

        var outer = new Div
        {
            Ref = _outerRef,
            Class = Class,
            Style = fullStyle,
            Attributes =
            {
                ["data-expanded"] = IsExpanded ? "true" : "false",
                ["data-collapse-progress"] = p.ToString("0.###", CultureInfo.InvariantCulture),
            },
        };

        if (!string.IsNullOrWhiteSpace(DataSlot))
        {
            outer.Attributes["data-slot"] = DataSlot!;
        }

        if (IsContentMounted)
        {
            var innerChildren = new NodeList();
            var contentNode = LazyContent is not null ? LazyContent() : Child;
            if (contentNode is not null)
            {
                innerChildren.Add(contentNode);
            }

            outer.Children.Add(new Div
            {
                Ref = _innerRef,
                Style = "display:flex;flex-direction:column;width:100%;",
                Children = innerChildren,
            });
        }

        if (_pendingExpandAfterMount && Root is { } root)
        {
            _pendingExpandAfterMount = false;
            var expectedGen = _generation;
            root.RequestAfterLayout(() =>
            {
                if (!IsMounted || expectedGen != _generation || !IsExpanded)
                {
                    return;
                }

                BeginTween(target: 1.0);
            });
        }

        return outer;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSmoothCollapse)other;
        var expandedChanged = IsExpanded != o.IsExpanded;
        IsExpanded = o.IsExpanded;
        LazyMount = o.LazyMount;
        Child = o.Child;
        LazyContent = o.LazyContent;
        Duration = o.Duration;
        Class = o.Class;
        Style = o.Style;
        DataSlot = o.DataSlot;
        ClockOverride = o.ClockOverride;
        MotionLevelOverride = o.MotionLevelOverride;

        if (!IsMounted)
        {
            _lastExpanded = IsExpanded;
            _progress = IsExpanded ? 1.0 : 0.0;
            IsAnimating = false;
            return;
        }

        if (expandedChanged || _lastExpanded != IsExpanded)
        {
            _lastExpanded = IsExpanded;
            HandleExpandedChanged(IsExpanded);
        }
    }

    private void HandleExpandedChanged(bool expanded)
    {
        var target = expanded ? 1.0 : 0.0;
        var level = AwProjectSwitchMotion.ResolveEffectiveMotionLevel(Root, MotionLevelOverride, ClockOverride);
        var clock = ClockOverride ?? Root?.Clock;

        if (level != ArcMotionLevel.Full || clock is null || Duration <= TimeSpan.Zero)
        {
            SnapTo(target);
            return;
        }

        if (expanded && IsLazyMode && _innerRef.Current is null)
        {
            // Mount the lazy content first so we can measure its natural height right after layout.
            _generation++;
            CancelTimer();
            _pendingExpandAfterMount = true;
            IsAnimating = true;
            _progress = 0.0;
            ApplyCurrentStyles();
            return;
        }

        BeginTween(target);
    }

    private void BeginTween(double target)
    {
        var clock = ClockOverride ?? Root?.Clock;
        if (clock is null)
        {
            SnapTo(target);
            return;
        }

        var measured = _innerRef.Current?.GetBoundingRect().Height ?? 0.0;
        if (measured > 0.0)
        {
            _measuredHeight = measured;
        }

        if (_measuredHeight <= 0.0)
        {
            // No measurable height yet (e.g., empty child): snap cleanly without an invisible timer.
            SnapTo(target);
            return;
        }

        var generation = ++_generation;
        CancelTimer();
        _animFrom = _progress;
        _animTo = target;
        _animStart = clock.Now;
        var delta = Math.Abs(target - _animFrom);
        if (delta <= 0.001)
        {
            SnapTo(target);
            return;
        }

        _animDuration = Duration;
        IsAnimating = true;
        ApplyCurrentStyles();
        ScheduleTick(clock, generation);
    }

    private void ScheduleTick(UIClock clock, int generation)
    {
        CancelTimer();
        _timer = clock.Schedule(StepInterval, () =>
        {
            _timer = null;
            if (!IsMounted || generation != _generation || !IsAnimating)
            {
                return;
            }

            var elapsed = clock.Now - _animStart;
            var raw = _animDuration.TotalMilliseconds > 0.0
                ? Math.Clamp(elapsed.TotalMilliseconds / _animDuration.TotalMilliseconds, 0.0, 1.0)
                : 1.0;
            var eased = EvaluateCubicEaseOut(raw);
            _progress = _animFrom + ((_animTo - _animFrom) * eased);

            if (raw >= 1.0)
            {
                FinishTween(_animTo);
            }
            else
            {
                ApplyCurrentStyles();
                ScheduleTick(clock, generation);
            }
        });
    }

    private void FinishTween(double target)
    {
        _progress = target;
        IsAnimating = false;
        ApplyCurrentStyles();
        Invalidate();
    }

    private void SnapTo(double target)
    {
        _generation++;
        CancelTimer();
        _pendingExpandAfterMount = false;
        _progress = target;
        IsAnimating = false;
        ApplyCurrentStyles();
    }

    private void ApplyCurrentStyles()
    {
        if (_outerRef.Current is not { } outer)
        {
            return;
        }

        var p = Math.Clamp(_progress, 0.0, 1.0);
        var opacity = ComputeOpacity(p);
        outer.SetStyleOverride("opacity", opacity.ToString("0.###", CultureInfo.InvariantCulture));
        outer.SetStyleOverride("pointer-events", IsExpanded ? "auto" : "none");

        if (IsAnimating)
        {
            outer.SetStyleOverride("height", FormattableString.Invariant($"{Math.Max(0.0, _measuredHeight * p):0.##}px"));
        }
        else if (p <= 0.001 && !IsExpanded)
        {
            outer.SetStyleOverride("height", "0px");
        }
        else
        {
            outer.SetStyleOverride("height", "auto");
        }
    }

    private void CancelTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
