using System.Diagnostics;
using System.Numerics;
using AwA.Arc;
using AwA.Arc.Motion;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;

namespace Octopus.App.AgentGui;

/// <summary>
/// 1:1 AwAUI port of <c>Octopus.App.Common.SteppedPillSlider</c>:
/// native Apple-style stepped pill slider with discrete tick dots, vibrant blue-indigo accent fill,
/// elevated circular white thumb with <see cref="ArcSpring.Snappy"/> spring physics, clickable step labels,
/// pointer drag capture, Left/Right/Home/End keyboard support, and an afterburner rainbow jet trailing
/// flame + particles + subtle harmonic thumb tremor when dragged or selected at the maximum step.
/// </summary>
public sealed class AwSteppedPillSlider : Component
{
    private const float TrackHeight = 22.0f;
    private const float TrackTop = 3.0f;
    private const float TrackAreaHeight = 28.0f;
    private const float EdgePad = 13.0f;
    private const float ThumbRadiusRest = 13.0f;
    private const float ThumbRadiusHover = 13.7f;
    private const float ThumbRadiusDrag = 14.3f;
    private const float TickRadius = 2.5f;
    private const int MaxParticles = 36;

    private static readonly TimeSpan ActiveFrameInterval = TimeSpan.FromMilliseconds(16);

    private static readonly Color TrackLightFill = Color.FromRgba(0x78, 0x7C, 0x88, 0x2B);
    private static readonly Color TrackLightBorder = Color.FromRgba(0x0F, 0x17, 0x2A, 0x16);
    private static readonly Color TrackDarkFill = Color.FromRgba(0xFF, 0xFF, 0xFF, 0x1E);
    private static readonly Color TrackDarkBorder = Color.FromRgba(0xFF, 0xFF, 0xFF, 0x18);
    private static readonly Color TickPassedFill = Color.FromRgba(0xFF, 0xFF, 0xFF, 0x96);
    private static readonly Color TickLightRestFill = Color.FromRgba(0x0F, 0x17, 0x2A, 0x45);
    private static readonly Color TickDarkRestFill = Color.FromRgba(0xFF, 0xFF, 0xFF, 0x48);
    private static readonly Color ThumbBorderLight = Color.FromRgba(0x0F, 0x17, 0x2A, 0x26);
    private static readonly Color ThumbBorderDark = Color.FromRgba(0x00, 0x00, 0x00, 0x38);
    private static readonly Color ShadowOuter = Color.FromRgba(0x00, 0x00, 0x00, 0x1E);
    private static readonly Color ShadowInner = Color.FromRgba(0x00, 0x00, 0x00, 0x2C);
    private static readonly Color TopSheenFill = Color.FromRgba(0xFF, 0xFF, 0xFF, 0x38);
    private static readonly Color ZeroCapsuleDarkFill = Color.FromRgba(0xFF, 0xFF, 0xFF, 0x24);
    private static readonly Color ZeroCapsuleLightFill = Color.FromRgba(0x0F, 0x17, 0x2A, 0x16);

    // Vibrant blue-indigo gradient fill matching Avalonia reference.
    private static readonly Color GradientDarkStart = Color.FromRgb(0x25, 0x63, 0xEB);
    private static readonly Color GradientDarkMid = Color.FromRgb(0x4F, 0x46, 0xE5);
    private static readonly Color GradientDarkEnd = Color.FromRgb(0x63, 0x66, 0xF1);
    private static readonly Color GradientLightStart = Color.FromRgb(0x3B, 0x82, 0xF6);
    private static readonly Color GradientLightMid = Color.FromRgb(0x4F, 0x46, 0xE5);
    private static readonly Color GradientLightEnd = Color.FromRgb(0x63, 0x66, 0xF1);

    private readonly Action<DrawingSurfacePaintContext> _drawTrack;
    private readonly PathBuilder _pathBuilder = new();

    private MotionValue? _visualFraction;
    private int _animGeneration;
    private int _paintVersion;
    private double _displayFraction;
    private float _lastTrackWidth = 240.0f;
    private bool _isDragging;
    private bool _isPointerHovering;
    private int _hoveredLabelIndex = -1;

    // Afterburner animation state (lazily allocated and auto-stopped when hidden/unmounted/reduced-motion).
    private IDisposable? _flameFrameSchedule;
    private List<AfterburnerParticle>? _particles;
    private long _lastFlameTick;
    private double _flameTime;
    private double _flameIntensity;
    private double _dragBoost;
    private double _shockwave;
    private double _ignitionKick;
    private double _overdrag;
    private bool _wasAtMax;

    public AwSteppedPillSlider()
    {
        _drawTrack = DrawTrack;
    }

    public IReadOnlyList<string> Labels { get; set; } = [];

    public int SelectedIndex { get; set; }

    public bool ShowLabels { get; set; } = true;

    public bool EnableMaxAfterburner { get; set; } = true;

    public bool SleekStyle { get; set; }

    public bool Disabled { get; set; }

    public Action<int>? SelectedIndexChanged { get; set; }

    public int StepCount => Labels.Count;

    public int ClampedIndex => StepCount <= 1 ? 0 : Math.Clamp(SelectedIndex, 0, StepCount - 1);

    public bool IsAtMaxStep => StepCount > 1 && ClampedIndex == StepCount - 1;

    public double DisplayFraction => _displayFraction;

    public bool IsAfterburnerTimerRunning => _flameFrameSchedule is not null;

    public int ActiveAfterburnerParticleCount => _particles?.Count ?? 0;

    public double AfterburnerIntensity => _flameIntensity;

    internal ThumbDynamics CurrentThumbDynamics => ComputeThumbDynamics(
        EnableMaxAfterburner && !Disabled && StepCount > 1
            ? (IsReduceMotionActive() ? (IsAtMaxStep ? 1.0 : 0.0) : _flameIntensity)
            : 0.0,
        _flameTime,
        _dragBoost,
        _ignitionKick,
        _overdrag,
        _isPointerHovering,
        _isDragging,
        IsReduceMotionActive());

    protected override void OnMount()
    {
        AwAgentGuiStyles.EnsureRegistered();
        ArcThemeManager.Changed += OnThemeChanged;
        _displayFraction = FractionForIndex(ClampedIndex);
        _wasAtMax = IsAtMaxStep;
        _flameIntensity = EnableMaxAfterburner && !Disabled && _wasAtMax ? 1.0 : 0.0;
        EnsureMotionValue(_displayFraction);
        UpdateAfterburnerLifecycle();
    }

    protected override void OnUnmount()
    {
        ArcThemeManager.Changed -= OnThemeChanged;
        ReleaseAfterburnerResources(keepStaticMaxState: false);
        DisposeMotionValue();
        _isDragging = false;
        _isPointerHovering = false;
        _hoveredLabelIndex = -1;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSteppedPillSlider)other;
        var prevIndex = ClampedIndex;
        var prevCount = StepCount;
        var prevAfterburner = EnableMaxAfterburner;
        var prevDisabled = Disabled;

        Labels = o.Labels;
        SelectedIndex = o.SelectedIndex;
        ShowLabels = o.ShowLabels;
        EnableMaxAfterburner = o.EnableMaxAfterburner;
        SleekStyle = o.SleekStyle;
        Disabled = o.Disabled;
        SelectedIndexChanged = o.SelectedIndexChanged;

        if (!IsMounted)
        {
            return;
        }

        var nextIndex = ClampedIndex;
        var nextCount = StepCount;
        var indexChanged = nextIndex != prevIndex;
        var countChanged = nextCount != prevCount;

        if (indexChanged || countChanged)
        {
            var target = FractionForIndex(nextIndex);
            var nowAtMax = IsAtMaxStep;
            var enteredMax = nowAtMax && !_wasAtMax && indexChanged;
            _wasAtMax = nowAtMax;

            if (!_isDragging)
            {
                if (indexChanged && !countChanged)
                {
                    AnimateFractionTo(target);
                }
                else
                {
                    JumpFractionTo(target);
                }
            }

            if (enteredMax && CanDisplayAfterburner() && !IsReduceMotionActive())
            {
                TriggerAfterburnerIgnition();
            }

            UpdateAfterburnerLifecycle();
            _paintVersion++;
        }
        else if (prevAfterburner != EnableMaxAfterburner || prevDisabled != Disabled)
        {
            UpdateAfterburnerLifecycle();
            _paintVersion++;
        }
    }

    public void SelectStep(int index)
    {
        if (Disabled || StepCount == 0)
        {
            return;
        }

        var next = Math.Clamp(index, 0, StepCount - 1);
        var alreadyAtMax = next == StepCount - 1 && IsAtMaxStep;
        CommitStep(next, animate: true);
        if (alreadyAtMax)
        {
            TriggerMaxRev(kick: 0.52, boostDelta: 0.45, sparkCount: 6);
        }
    }

    protected override Node Build()
    {
        var count = StepCount;
        var active = ClampedIndex;
        var afterburner = EnableMaxAfterburner && !Disabled && IsAtMaxStep;
        var isDark = ArcThemeManager.Appearance == ArcAppearance.Dark;
        var isAnimatedAfterburner = IsAfterburnerTimerRunning;

        var hc = new HashCode();
        hc.Add(_paintVersion);
        hc.Add(active);
        hc.Add(count);
        hc.Add(SleekStyle);
        hc.Add(Disabled);
        hc.Add(EnableMaxAfterburner);
        hc.Add(isDark);
        hc.Add(_isPointerHovering);
        hc.Add(_isDragging);

        var surface = new DrawingSurface(_drawTrack)
        {
            Height = TrackAreaHeight,
            PaintVersion = hc.ToHashCode(),
            AlwaysRepaint = isAnimatedAfterburner,
            ClipToBounds = false,
            Class = "aw-stepped-slider-surface",
            Style = "width:100%;height:28px;cursor:" + (Disabled ? "default" : "pointer") + ";",
            TabIndex = Disabled ? null : 0,
            OnContentBoxChanged = (box, _) =>
            {
                if (box.Width > 0f)
                {
                    _lastTrackWidth = box.Width;
                }
            },
            OnPointerEnter = HandlePointerEnter,
            OnPointerLeave = HandlePointerLeave,
            OnPointerDown = HandlePointerDown,
            OnPointerMove = HandlePointerMove,
            OnPointerUp = HandlePointerUp,
            OnPointerCancel = HandlePointerCancel,
            OnKeyDown = HandleKeyDown,
        };
        surface.Attributes["data-slot"] = "stepped-slider-track";
        surface.Attributes["data-afterburner"] = afterburner ? "true" : "false";
        surface.Attributes["data-sleek"] = SleekStyle ? "true" : "false";
        surface.Attributes["data-fraction"] = _displayFraction.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

        var rootChildren = new NodeList(ShowLabels && count > 0 ? 2 : 1) { surface };

        if (ShowLabels && count > 0)
        {
            var labelNodes = new NodeList(count);
            for (var i = 0; i < count; i++)
            {
                var stepIndex = i;
                var isActive = stepIndex == active;
                var isHovered = stepIndex == _hoveredLabelIndex;
                var isMaxRainbowLabel = isActive && stepIndex == count - 1 && afterburner;

                string color;
                if (isMaxRainbowLabel)
                {
                    var hue = ((_flameTime * 90.0) + 20.0) % 360.0;
                    var c = HslToColor(hue, 94.0, isDark ? 68.0 : 48.0, 1.0);
                    color = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                }
                else if (isActive)
                {
                    color = isDark ? "#F2F2F2" : "var(--arc-foreground)";
                }
                else if (isHovered)
                {
                    color = isDark ? "rgba(255, 255, 255, 0.85)" : "var(--arc-foreground)";
                }
                else
                {
                    // #FFFFFF9E (0x9E/255 ≈ 0.62) keeps 5-7 dark-mode stops sharp and legible.
                    color = isDark ? "rgba(255, 255, 255, 0.62)" : "var(--arc-text-secondary)";
                }

                var weight = isActive ? "700" : "500";
                var fontSize = count >= 6 ? "10.5px" : "11px";
                var align = stepIndex == 0 && count > 1
                    ? "text-align:left;"
                    : stepIndex == count - 1 && count > 1
                        ? "text-align:right;"
                        : "text-align:center;";

                var label = new Div
                {
                    Key = $"lbl-{stepIndex}",
                    Style = $"font-size:{fontSize};font-weight:{weight};color:{color};white-space:nowrap;cursor:{(Disabled ? "default" : "pointer")};user-select:none;{align}",
                    OnPointerEnter = _ =>
                    {
                        if (_hoveredLabelIndex != stepIndex)
                        {
                            _hoveredLabelIndex = stepIndex;
                            Invalidate();
                        }
                    },
                    OnPointerLeave = _ =>
                    {
                        if (_hoveredLabelIndex == stepIndex)
                        {
                            _hoveredLabelIndex = -1;
                            Invalidate();
                        }
                    },
                    OnClick = _ => SelectStep(stepIndex),
                    Children = [new Text(Labels[stepIndex])],
                };
                label.Attributes["data-slot"] = "stepped-slider-label";
                label.Attributes["data-step-index"] = stepIndex.ToString();
                label.Attributes["data-active"] = isActive ? "true" : "false";
                labelNodes.Add(label);
            }

            rootChildren.Add(new Div
            {
                Class = "aw-stepped-slider-labels",
                Children = labelNodes,
            });
        }

        var root = new Div
        {
            Class = "aw-stepped-slider",
            Children = rootChildren,
        };
        root.Attributes["data-slot"] = "stepped-pill-slider";
        root.Attributes["data-selected-index"] = active.ToString();
        return root;
    }

    private void OnThemeChanged(ArcThemeState _)
    {
        UpdateAfterburnerLifecycle();
        _paintVersion++;
        Invalidate();
    }

    private double FractionForIndex(int index) =>
        StepCount <= 1 ? 0.0 : Math.Clamp(index / (double)(StepCount - 1), 0.0, 1.0);

    private int IndexForFraction(double fraction) =>
        StepCount <= 1 ? 0 : Math.Clamp((int)Math.Round(Math.Clamp(fraction, 0.0, 1.0) * (StepCount - 1)), 0, StepCount - 1);

    private static double RawFractionFromX(double x, double width)
    {
        var usable = Math.Max(1.0, width - EdgePad * 2.0);
        return (x - EdgePad) / usable;
    }

    private static double FractionFromX(double x, double width) =>
        Math.Clamp(RawFractionFromX(x, width), 0.0, 1.0);

    private static float XForFraction(double fraction, float width)
    {
        var usable = MathF.Max(0.0f, width - EdgePad * 2.0f);
        return EdgePad + (float)Math.Clamp(fraction, 0.0, 1.0) * usable;
    }

    private void EnsureMotionValue(double initial)
    {
        if (_visualFraction is not null)
        {
            return;
        }

        _visualFraction = new MotionValue(initial)
        {
            OnUpdate = OnVisualFractionUpdated,
        };
    }

    private void DisposeMotionValue()
    {
        _animGeneration++;
        if (_visualFraction is null)
        {
            return;
        }

        _visualFraction.OnUpdate = null;
        _visualFraction.Dispose();
        _visualFraction = null;
    }

    private void OnVisualFractionUpdated(double value)
    {
        _displayFraction = Math.Clamp(value, 0.0, 1.0);
        _paintVersion++;
        Invalidate();
    }

    private void JumpFractionTo(double target)
    {
        _animGeneration++;
        _displayFraction = Math.Clamp(target, 0.0, 1.0);
        _visualFraction?.Jump(_displayFraction);
        _paintVersion++;
        Invalidate();
    }

    private void AnimateFractionTo(double target)
    {
        target = Math.Clamp(target, 0.0, 1.0);
        var clock = Root?.Clock;
        if (!IsMounted || IsReduceMotionActive() || clock is null)
        {
            JumpFractionTo(target);
            return;
        }

        EnsureMotionValue(_displayFraction);
        var generation = ++_animGeneration;
        _visualFraction!.AnimateTo(
            clock,
            target,
            ArcSpring.Snappy,
            initialVelocity: null,
            onSettled: () =>
            {
                if (!IsMounted || generation != _animGeneration)
                {
                    return;
                }

                _displayFraction = target;
                _paintVersion++;
                Invalidate();
            });
    }

    private void CommitStep(int index, bool animate)
    {
        if (StepCount <= 1)
        {
            return;
        }

        index = Math.Clamp(index, 0, StepCount - 1);
        var target = FractionForIndex(index);
        var prevIndex = ClampedIndex;
        var changed = index != prevIndex;

        if (changed)
        {
            SelectedIndex = index;
            SelectedIndexChanged?.Invoke(index);
        }

        var nowAtMax = IsAtMaxStep;
        var enteredMax = nowAtMax && !_wasAtMax && changed;
        _wasAtMax = nowAtMax;

        if (animate)
        {
            AnimateFractionTo(target);
        }
        else
        {
            JumpFractionTo(target);
        }

        if (enteredMax && CanDisplayAfterburner() && !IsReduceMotionActive())
        {
            TriggerAfterburnerIgnition();
        }

        UpdateAfterburnerLifecycle();
        _paintVersion++;
        Invalidate();
    }

    private void HandlePointerEnter(PointerEvent e)
    {
        if (!_isPointerHovering)
        {
            _isPointerHovering = true;
            _paintVersion++;
            Invalidate();
        }
    }

    private void HandlePointerLeave(PointerEvent e)
    {
        if (_isPointerHovering)
        {
            _isPointerHovering = false;
            _paintVersion++;
            Invalidate();
        }
    }

    private void HandlePointerDown(PointerEvent e)
    {
        if (Disabled || StepCount <= 1)
        {
            return;
        }

        if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left) && e.Button != PointerButtons.Left)
        {
            return;
        }

        var targetEl = e.CurrentTarget;
        targetEl?.Focus();
        targetEl?.SetPointerCapture(e.PointerId);

        var (localX, width) = ResolvePointerLocalX(e);
        var rawFraction = RawFractionFromX(localX, width);
        var fraction = Math.Clamp(rawFraction, 0.0, 1.0);

        _isDragging = true;
        _overdrag = EnableMaxAfterburner && rawFraction > 1.0
            ? Math.Clamp((rawFraction - 1.0) * 3.2, 0.0, 1.0)
            : 0.0;

        JumpFractionTo(fraction);
        var previewIndex = IndexForFraction(fraction);
        if (previewIndex != ClampedIndex)
        {
            var wasMax = _wasAtMax;
            SelectedIndex = previewIndex;
            _wasAtMax = IsAtMaxStep;
            SelectedIndexChanged?.Invoke(previewIndex);
            if (_wasAtMax && !wasMax && CanDisplayAfterburner() && !IsReduceMotionActive())
            {
                TriggerAfterburnerIgnition();
            }
        }
        else if (IsAtMaxStep)
        {
            TriggerMaxRev(kick: 0.42, boostDelta: 0.35, sparkCount: 5);
        }

        UpdateAfterburnerLifecycle();
        e.StopPropagation();
    }

    private void HandlePointerMove(PointerEvent e)
    {
        if (!_isDragging || Disabled || StepCount <= 1)
        {
            return;
        }

        var (localX, width) = ResolvePointerLocalX(e);
        var prevFraction = _displayFraction;
        var rawFraction = RawFractionFromX(localX, width);
        var fraction = Math.Clamp(rawFraction, 0.0, 1.0);
        var delta = fraction - prevFraction;

        if (delta > 0.0 && fraction > 0.72 && EnableMaxAfterburner)
        {
            _dragBoost = Math.Min(1.6, _dragBoost + delta * 4.5);
        }

        if (EnableMaxAfterburner && rawFraction > 1.0)
        {
            var nextOverdrag = Math.Clamp((rawFraction - 1.0) * 3.2, 0.0, 1.0);
            if (nextOverdrag > _overdrag)
            {
                _dragBoost = Math.Min(1.6, _dragBoost + (nextOverdrag - _overdrag) * 0.9);
            }

            _overdrag = nextOverdrag;
        }
        else if (_overdrag > 0.0)
        {
            _overdrag = 0.0;
        }

        JumpFractionTo(fraction);
        var previewIndex = IndexForFraction(fraction);
        if (previewIndex != ClampedIndex)
        {
            var wasMax = _wasAtMax;
            SelectedIndex = previewIndex;
            _wasAtMax = IsAtMaxStep;
            SelectedIndexChanged?.Invoke(previewIndex);
            if (_wasAtMax && !wasMax && CanDisplayAfterburner() && !IsReduceMotionActive())
            {
                TriggerAfterburnerIgnition();
            }
        }

        UpdateAfterburnerLifecycle();
        e.StopPropagation();
    }

    private void HandlePointerUp(PointerEvent e)
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);

        if (_overdrag > 0.15 && CanDisplayAfterburner() && !IsReduceMotionActive())
        {
            _ignitionKick = Math.Max(_ignitionKick, _overdrag * 0.65);
            _dragBoost = Math.Min(1.6, _dragBoost + _overdrag * 0.45);
        }

        var (localX, width) = ResolvePointerLocalX(e);
        var snapped = IndexForFraction(FractionFromX(localX, width));
        CommitStep(snapped, animate: true);
        e.StopPropagation();
    }

    private void HandlePointerCancel(PointerEvent e)
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        AnimateFractionTo(FractionForIndex(ClampedIndex));
        UpdateAfterburnerLifecycle();
    }

    private void HandleKeyDown(KeyEvent e)
    {
        if (Disabled || StepCount <= 1)
        {
            return;
        }

        if (e.PhysicalKey is PhysicalKey.ArrowLeft or PhysicalKey.ArrowDown
            || string.Equals(e.Key, "ArrowLeft", StringComparison.Ordinal)
            || string.Equals(e.Key, "ArrowDown", StringComparison.Ordinal))
        {
            e.PreventDefault();
            CommitStep(Math.Max(0, ClampedIndex - 1), animate: true);
        }
        else if (e.PhysicalKey is PhysicalKey.ArrowRight or PhysicalKey.ArrowUp
            || string.Equals(e.Key, "ArrowRight", StringComparison.Ordinal)
            || string.Equals(e.Key, "ArrowUp", StringComparison.Ordinal))
        {
            e.PreventDefault();
            if (IsAtMaxStep)
            {
                TriggerMaxRev();
            }
            else
            {
                CommitStep(Math.Min(StepCount - 1, ClampedIndex + 1), animate: true);
            }
        }
        else if (e.PhysicalKey == PhysicalKey.Home || string.Equals(e.Key, "Home", StringComparison.Ordinal))
        {
            e.PreventDefault();
            CommitStep(0, animate: true);
        }
        else if (e.PhysicalKey == PhysicalKey.End || string.Equals(e.Key, "End", StringComparison.Ordinal))
        {
            e.PreventDefault();
            if (IsAtMaxStep)
            {
                TriggerMaxRev();
            }
            else
            {
                CommitStep(StepCount - 1, animate: true);
            }
        }
    }

    private (double LocalX, double Width) ResolvePointerLocalX(PointerEvent e)
    {
        var rect = e.CurrentTarget?.GetBoundingClientRect() ?? default;
        var width = rect.Width > 1f ? rect.Width : _lastTrackWidth;
        var localX = rect.Width > 1f ? e.Position.X - rect.Left : e.Position.X;
        return (localX, Math.Max(28.0, width));
    }

    private bool CanDisplayAfterburner() =>
        IsMounted && EnableMaxAfterburner && !Disabled && StepCount > 1;

    private static bool IsReduceMotionActive() =>
        ArcThemeManager.MotionLevel != ArcMotionLevel.Full;

    private bool WantsAfterburnerTick()
    {
        if (!CanDisplayAfterburner() || IsReduceMotionActive())
        {
            return false;
        }

        if (IsAtMaxStep)
        {
            return true;
        }

        if (_isDragging && _displayFraction > 0.86)
        {
            return true;
        }

        return _flameIntensity > 0.003
            || _shockwave > 0.0
            || _ignitionKick > 0.003
            || _overdrag > 0.003
            || (_particles is { Count: > 0 });
    }

    private void UpdateAfterburnerLifecycle()
    {
        if (!CanDisplayAfterburner())
        {
            ReleaseAfterburnerResources(keepStaticMaxState: EnableMaxAfterburner && !Disabled && IsAtMaxStep);
            return;
        }

        if (IsReduceMotionActive())
        {
            ReleaseAfterburnerResources(keepStaticMaxState: IsAtMaxStep);
            _paintVersion++;
            Invalidate();
            return;
        }

        if (WantsAfterburnerTick())
        {
            if (IsAtMaxStep && _flameIntensity <= 0.001 && !_isDragging)
            {
                _flameIntensity = 1.0;
            }

            if (_flameFrameSchedule is null && Root?.Clock is { } clock)
            {
                _lastFlameTick = Stopwatch.GetTimestamp();
                _flameFrameSchedule = clock.Schedule(ActiveFrameInterval, OnFlameTick);
            }

            return;
        }

        ReleaseAfterburnerResources(keepStaticMaxState: false);
    }

    private void ReleaseAfterburnerResources(bool keepStaticMaxState)
    {
        StopFlameTimer();
        _particles?.Clear();
        _particles = null;
        _shockwave = 0.0;
        _dragBoost = 0.0;
        _ignitionKick = 0.0;
        _overdrag = 0.0;
        if (!keepStaticMaxState)
        {
            _flameIntensity = 0.0;
            _flameTime = 0.0;
        }
        else
        {
            _flameIntensity = 1.0;
        }
    }

    private void StopFlameTimer()
    {
        _flameFrameSchedule?.Dispose();
        _flameFrameSchedule = null;
    }

    private void TriggerAfterburnerIgnition()
    {
        _shockwave = 0.001;
        _ignitionKick = 1.0;
        _dragBoost = Math.Min(1.6, _dragBoost + 0.9);
        SpawnIgnitionBurst(count: 16);
    }

    private void TriggerMaxRev(double kick = 0.58, double boostDelta = 0.55, int sparkCount = 7)
    {
        if (!CanDisplayAfterburner() || IsReduceMotionActive())
        {
            return;
        }

        _ignitionKick = Math.Max(_ignitionKick, kick);
        _dragBoost = Math.Min(1.6, _dragBoost + boostDelta);
        if (sparkCount > 0)
        {
            SpawnIgnitionBurst(sparkCount);
        }

        UpdateAfterburnerLifecycle();
        _paintVersion++;
        Invalidate();
    }

    private void SpawnIgnitionBurst(int count)
    {
        var width = _lastTrackWidth;
        if (width < 28f)
        {
            return;
        }

        var cx = XForFraction(1.0, width);
        var cy = TrackTop + TrackHeight * 0.5f;
        _particles ??= new List<AfterburnerParticle>(24);

        var rng = Random.Shared;
        for (var i = 0; i < count && _particles.Count < MaxParticles; i++)
        {
            var angle = Math.PI + (rng.NextDouble() - 0.5) * 0.7;
            var speed = 95.0 + rng.NextDouble() * 90.0;
            _particles.Add(new AfterburnerParticle(
                X: (float)(cx - 4.0 + (rng.NextDouble() - 0.5) * 6.0),
                Y: (float)(cy + (rng.NextDouble() - 0.5) * 10.0),
                Vx: (float)(Math.Cos(angle) * speed),
                Vy: (float)(Math.Sin(angle) * speed),
                Life: 0f,
                MaxLife: (float)(0.42 + rng.NextDouble() * 0.42),
                Size: (float)(1.6 + rng.NextDouble() * 2.2),
                Hue: (float)(rng.NextDouble() * 360.0)));
        }
    }

    private void OnFlameTick()
    {
        _flameFrameSchedule = null;
        if (!CanDisplayAfterburner() || IsReduceMotionActive())
        {
            UpdateAfterburnerLifecycle();
            _paintVersion++;
            Invalidate();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp(Stopwatch.GetElapsedTime(_lastFlameTick, now).TotalSeconds, 0.001, 0.05);
        _lastFlameTick = now;
        _flameTime = (_flameTime + dt) % 10000.0;

        var atMax = IsAtMaxStep;
        var dragPreview = _isDragging ? Math.Clamp((_displayFraction - 0.86) / 0.14, 0.0, 1.0) : 0.0;
        var desired = atMax
            ? Math.Max(0.92, Math.Clamp((_displayFraction - 0.78) / 0.22, 0.0, 1.0))
            : dragPreview * 0.45;
        var rate = desired > _flameIntensity ? 8.5 : 5.5;
        _flameIntensity += (desired - _flameIntensity) * Math.Min(1.0, dt * rate);
        if (_flameIntensity < 0.003 && desired == 0.0)
        {
            _flameIntensity = 0.0;
        }

        _dragBoost *= Math.Exp(-3.4 * dt);
        if (_dragBoost < 0.002)
        {
            _dragBoost = 0.0;
        }

        _ignitionKick *= Math.Exp(-6.2 * dt);
        if (_ignitionKick < 0.003)
        {
            _ignitionKick = 0.0;
        }

        if (!_isDragging && _overdrag > 0.0)
        {
            _overdrag *= Math.Exp(-14.0 * dt);
            if (_overdrag < 0.003)
            {
                _overdrag = 0.0;
            }
        }

        if (_shockwave > 0.0)
        {
            _shockwave += dt * 2.1;
            if (_shockwave >= 1.0)
            {
                _shockwave = 0.0;
            }
        }

        var width = _lastTrackWidth;
        if (width >= 28f && _flameIntensity > 0.08)
        {
            var thumbX = XForFraction(_displayFraction, width);
            var thumbY = TrackTop + TrackHeight * 0.5f;
            var boost = 1.0 + _dragBoost * 0.9 + _overdrag * 0.7;
            var rng = Random.Shared;
            var spawnChance = dt * 52.0 * _flameIntensity * boost;
            var spawnCount = (int)spawnChance + (rng.NextDouble() < (spawnChance - Math.Floor(spawnChance)) ? 1 : 0);

            if (spawnCount > 0)
            {
                _particles ??= new List<AfterburnerParticle>(24);
                for (var i = 0; i < spawnCount && _particles.Count < MaxParticles; i++)
                {
                    var spread = (rng.NextDouble() - 0.5) * 14.0;
                    _particles.Add(new AfterburnerParticle(
                        X: (float)(thumbX - 10.0 - rng.NextDouble() * 24.0),
                        Y: (float)(thumbY + spread),
                        Vx: (float)(-(130.0 + rng.NextDouble() * 140.0) * boost),
                        Vy: (float)(spread * 1.4),
                        Life: 0f,
                        MaxLife: (float)(0.24 + rng.NextDouble() * 0.28),
                        Size: (float)(1.5 + rng.NextDouble() * 1.8),
                        Hue: (float)((_flameTime * 180.0 + rng.NextDouble() * 140.0) % 360.0)));
                }
            }
        }

        if (_particles is not null)
        {
            var dragDecay = (float)Math.Pow(0.25, dt);
            var fdt = (float)dt;
            for (var i = _particles.Count - 1; i >= 0; i--)
            {
                var p = _particles[i];
                var nextLife = p.Life + fdt;
                if (nextLife >= p.MaxLife)
                {
                    _particles.RemoveAt(i);
                    continue;
                }

                _particles[i] = p with
                {
                    X = p.X + p.Vx * fdt,
                    Y = p.Y + p.Vy * fdt,
                    Vx = p.Vx * dragDecay,
                    Life = nextLife,
                };
            }

            if (_particles.Count == 0 && !atMax && _flameIntensity <= 0.08)
            {
                _particles = null;
            }
        }

        _paintVersion++;
        Invalidate();
        UpdateAfterburnerLifecycle();
    }

    internal static ThumbDynamics ComputeThumbDynamics(
        double fi,
        double time,
        double dragBoost,
        double ignitionKick,
        double overdrag,
        bool isHovering,
        bool isDragging,
        bool reduceMotion)
    {
        if (reduceMotion || (fi <= 0.01 && ignitionKick <= 0.003 && overdrag <= 0.003))
        {
            return ThumbDynamics.Identity;
        }

        var env = fi * fi;
        var energy = env * (1.0
            + (isHovering ? 0.16 : 0.0)
            + dragBoost * 0.36
            + overdrag * 0.75
            + ignitionKick * 0.65);

        // Incommensurate harmonic oscillation produces organic mechanical tremor without random aliasing.
        var tremorX = Math.Sin(time * 53.0) * 0.46
                    + Math.Sin(time * 89.0 + 1.31) * 0.34
                    + Math.Cos(time * 137.0 + 0.73) * 0.20;
        var tremorY = Math.Cos(time * 61.0 + 0.47) * 0.46
                    + Math.Sin(time * 101.0 + 2.17) * 0.34
                    + Math.Sin(time * 149.0 + 1.91) * 0.20;

        var recoilX = ignitionKick * Math.Sin(time * 79.0) * 1.45;
        var recoilY = ignitionKick * Math.Cos(time * 71.0 + 0.4) * 0.95;
        var elasticX = overdrag * 2.1;

        var baseAmpX = (isDragging && overdrag <= 0.001 ? 0.72 : 1.05) * energy;
        var baseAmpY = 0.95 * energy;

        var offsetX = (float)Math.Clamp(tremorX * baseAmpX + recoilX + elasticX, -3.2, 4.0);
        var offsetY = (float)Math.Clamp(tremorY * baseAmpY + recoilY, -2.8, 2.8);

        var breathStretch = (Math.Sin(time * 47.0 + 0.6) * 0.022 + Math.Cos(time * 73.0) * 0.014) * env;
        var kickStretch = ignitionKick * Math.Sin(time * 62.0) * 0.085;
        var wallSquash = -overdrag * 0.065;
        var scaleX = (float)Math.Clamp(1.0 + breathStretch + kickStretch + wallSquash, 0.89, 1.12);
        var scaleY = (float)Math.Clamp(1.0 / scaleX, 0.89, 1.12);

        var tiltDeg = (float)Math.Clamp(
            Math.Sin(time * 41.0 + 0.9) * 3.2 * env + ignitionKick * Math.Cos(time * 68.0) * 6.5,
            -10.0,
            10.0);

        return new ThumbDynamics(offsetX, offsetY, scaleX, scaleY, tiltDeg, (float)Math.Clamp(energy, 0.0, 3.0));
    }

    private void DrawTrack(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        var width = box.Width;
        if (width < 28f || StepCount <= 0)
        {
            return;
        }

        _lastTrackWidth = width;
        var dc = ctx.DrawingContext;
        var isDark = ArcThemeManager.Appearance == ArcAppearance.Dark;
        var reduceMotion = IsReduceMotionActive();

        var trackLeft = box.Left;
        var trackTop = box.Top + TrackTop;
        var trackRadius = TrackHeight * 0.5f;
        var baseThumbY = trackTop + trackRadius;
        var baseThumbX = trackLeft + (StepCount == 1 ? width * 0.5f : XForFraction(_displayFraction, width));
        var fillWidth = Math.Clamp((baseThumbX - trackLeft) + trackRadius * 0.65f, TrackHeight, width);

        var fi = EnableMaxAfterburner && !Disabled && StepCount > 1
            ? (float)(reduceMotion ? (IsAtMaxStep ? 1.0 : 0.0) : _flameIntensity)
            : 0.0f;
        var hasDynamicJet = !reduceMotion && EnableMaxAfterburner && !Disabled && StepCount > 1
            && (fi > 0.01f || _shockwave > 0.0 || _ignitionKick > 0.003 || _overdrag > 0.003 || (_particles is { Count: > 0 }));

        var thumbRadius = _isDragging
            ? ThumbRadiusDrag
            : _isPointerHovering ? ThumbRadiusHover : ThumbRadiusRest;

        var dynamics = hasDynamicJet
            ? ComputeThumbDynamics(fi, _flameTime, _dragBoost, _ignitionKick, _overdrag, _isPointerHovering, _isDragging, reduceMotion: false)
            : ThumbDynamics.Identity;

        var drawThumbX = baseThumbX + dynamics.OffsetX;
        var drawThumbY = baseThumbY + dynamics.OffsetY;
        var jetOriginX = baseThumbX + dynamics.OffsetX * 0.65f;
        var jetOriginY = baseThumbY + dynamics.OffsetY * 0.65f;
        var jetBlend = isDark ? BlendMode.Plus : BlendMode.SrcOver;
        var time = (float)_flameTime;
        var dragBoost = (float)_dragBoost;
        var shockwave = (float)_shockwave;
        var ignitionKick = (float)_ignitionKick;
        var overdrag = (float)_overdrag;

        // 0. Soft rainbow back-glow behind track when afterburner is active.
        if (hasDynamicJet && fi > 0.01f)
        {
            var tailLen = MathF.Min(fillWidth * 0.78f, 220f + dragBoost * 45f);
            var x0 = MathF.Max(trackLeft, baseThumbX - tailLen);
            var x1 = drawThumbX + 10f;
            var alpha = (isDark ? 0.34 : 0.22) * fi;
            var shift = _flameTime * 110.0;

            ReadOnlySpan<GradientStop> bgStops =
            [
                new GradientStop(0.00f, HslToColor(shift + 270, 95, 58, 0.0)),
                new GradientStop(0.28f, HslToColor(shift + 220, 95, 58, alpha * 0.65)),
                new GradientStop(0.55f, HslToColor(shift + 135, 95, 52, alpha * 0.80)),
                new GradientStop(0.80f, HslToColor(shift + 45, 100, 56, alpha)),
                new GradientStop(1.00f, HslToColor(shift, 100, 58, alpha * 0.90)),
            ];

            var bgBrush = new LinearGradientBrush(new Point(x0, baseThumbY), new Point(x1, baseThumbY), bgStops, SpreadMode.Pad, null);
            var outerGlowRect = new RoundRect(new Rect(x0 - 4f, trackTop - 5f, (x1 - x0) + 10f, TrackHeight + 10f), trackRadius + 5f);
            dc.FillRoundRect(in outerGlowRect, new Paint(bgBrush, jetBlend));
        }

        // 1. Pill groove track.
        var trackRect = new Rect(trackLeft, trackTop, width, TrackHeight);
        var trackRr = new RoundRect(trackRect, trackRadius);
        dc.FillRoundRect(in trackRr, isDark ? TrackDarkFill : TrackLightFill);
        dc.StrokeRoundRect(in trackRr, isDark ? TrackDarkBorder : TrackLightBorder, new Stroke(1.0f, StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));

        // 2. Active track fill: clean subtle capsule at index 0; vibrant blue-indigo gradient whenever SelectedIndex > 0.
        var hasActiveFill = ClampedIndex > 0 || _displayFraction > 0.005;
        var fillRect = new Rect(trackLeft, trackTop, fillWidth, TrackHeight);
        var fillRr = new RoundRect(fillRect, trackRadius);
        if (hasActiveFill)
        {
            ReadOnlySpan<GradientStop> accentStops = isDark
                ?
                [
                    new GradientStop(0.00f, GradientDarkStart),
                    new GradientStop(0.52f, GradientDarkMid),
                    new GradientStop(1.00f, GradientDarkEnd),
                ]
                :
                [
                    new GradientStop(0.00f, GradientLightStart),
                    new GradientStop(0.52f, GradientLightMid),
                    new GradientStop(1.00f, GradientLightEnd),
                ];
            var accentBrush = new LinearGradientBrush(
                new Point(trackLeft, baseThumbY),
                new Point(trackLeft + fillWidth, baseThumbY),
                accentStops,
                SpreadMode.Pad,
                null);
            dc.FillRoundRect(in fillRr, new Paint(accentBrush));
        }
        else
        {
            dc.FillRoundRect(in fillRr, isDark ? ZeroCapsuleDarkFill : ZeroCapsuleLightFill);
        }

        // 2b. Flowing (or static reduced-motion) rainbow spectrum fill when at Max.
        if (fi > 0.01f)
        {
            var shift = reduceMotion ? 0.0 : _flameTime * 175.0;
            var lightness = isDark ? 56.0 : 53.0;
            ReadOnlySpan<GradientStop> rainbowStops =
            [
                new GradientStop(0.00f, HslToColor(275.0 - shift, 94, lightness, 0.92 * fi)),
                new GradientStop(0.20f, HslToColor(215.0 - shift, 94, lightness, 0.95 * fi)),
                new GradientStop(0.42f, HslToColor(145.0 - shift, 88, lightness - 4.0, 0.96 * fi)),
                new GradientStop(0.66f, HslToColor(48.0 - shift, 100, lightness + 2.0, 0.98 * fi)),
                new GradientStop(0.86f, HslToColor(18.0 - shift, 100, lightness + 2.0, 1.00 * fi)),
                new GradientStop(1.00f, HslToColor(348.0 - shift, 100, 58.0, 1.00 * fi)),
            ];
            var rainbowBrush = new LinearGradientBrush(
                new Point(trackLeft, baseThumbY),
                new Point(trackLeft + fillWidth, baseThumbY),
                rainbowStops,
                SpreadMode.Pad,
                null);
            dc.FillRoundRect(in fillRr, new Paint(rainbowBrush));

            // Sweeping white energy shimmer inside the active rainbow fill.
            if (hasDynamicJet && fillWidth > 16f)
            {
                var shimmerX = trackLeft + (((time * 140f) % (fillWidth + 120f)) - 60f);
                var shimmerRect = new Rect(shimmerX - 45f, trackTop, 90f, TrackHeight);
                ReadOnlySpan<GradientStop> shimmerStops =
                [
                    new GradientStop(0.0f, Color.FromRgba(255, 255, 255, 0)),
                    new GradientStop(0.5f, Color.FromRgba(255, 255, 255, (byte)Math.Clamp((int)(72f * fi), 0, 255))),
                    new GradientStop(1.0f, Color.FromRgba(255, 255, 255, 0)),
                ];
                var shimmerBrush = new LinearGradientBrush(
                    new Point(shimmerRect.Left, baseThumbY),
                    new Point(shimmerRect.Right, baseThumbY),
                    shimmerStops,
                    SpreadMode.Pad,
                    null);
                dc.Save();
                dc.ClipRoundRect(in fillRr, antiAlias: true);
                dc.FillRect(shimmerRect, new Paint(shimmerBrush));
                dc.Restore();
            }
        }

        // Subtle upper specular highlight inside the active fill.
        var sheenWidth = MathF.Max(0f, fillWidth - 10f);
        if ((hasActiveFill || fi > 0.01f) && sheenWidth > 2f)
        {
            var sheenColor = fi > 0.01f
                ? Color.FromRgba(255, 255, 255, (byte)Math.Clamp((int)((0.22f + fi * 0.22f) * 255f), 0, 255))
                : TopSheenFill;
            var sheenRr = new RoundRect(new Rect(trackLeft + 5f, trackTop + 1.2f, sheenWidth, 1.3f), 0.75f);
            dc.FillRoundRect(in sheenRr, sheenColor);
        }

        // 3. Concentric discrete tick dots.
        var restTickColor = isDark ? TickDarkRestFill : TickLightRestFill;
        var passedTickColor = fi > 0.01f
            ? Color.FromRgba(255, 255, 255, (byte)Math.Clamp((int)((0.60f + fi * 0.28f) * 255f), 0, 255))
            : TickPassedFill;

        for (var i = 0; i < StepCount; i++)
        {
            var tickX = trackLeft + (StepCount == 1 ? width * 0.5f : XForFraction(FractionForIndex(i), width));
            var passed = tickX <= baseThumbX + 0.5f;
            dc.FillCircle(new Point(tickX, baseThumbY), TickRadius, passed ? passedTickColor : restTickColor);
        }

        // 4. Dynamic afterburner FX layers (shockwave, plasma exhaust cone, Mach diamonds, spark streaks, aura, rim arcs).
        if (hasDynamicJet)
        {
            DrawAfterburnerEffects(
                dc,
                trackLeft,
                width,
                jetOriginX,
                jetOriginY,
                drawThumbX,
                drawThumbY,
                thumbRadius,
                fi,
                dragBoost,
                shockwave,
                ignitionKick,
                overdrag,
                time,
                isDark,
                jetBlend,
                dynamics);
        }

        // 5. Elevated circular white thumb with parallax drop shadow, 3D gloss, and afterburner core/rim.
        DrawThumb(
            dc,
            baseThumbX,
            baseThumbY,
            drawThumbX,
            drawThumbY,
            thumbRadius,
            fi,
            dragBoost,
            ignitionKick,
            overdrag,
            time,
            isDark,
            hasDynamicJet,
            dynamics);
    }

    private void DrawAfterburnerEffects(
        DrawingContext dc,
        float trackLeft,
        float trackWidth,
        float jetOriginX,
        float jetOriginY,
        float drawThumbX,
        float drawThumbY,
        float thumbRadius,
        float intensity,
        float dragBoost,
        float shockwave,
        float ignitionKick,
        float overdrag,
        float time,
        bool isDark,
        BlendMode jetBlend,
        ThumbDynamics dynamics)
    {
        // 4a. Ignition shockwave ring on entering Max.
        if (shockwave > 0f && shockwave < 1f)
        {
            var ease = 1f - MathF.Pow(1f - shockwave, 3f);
            var r = 13f + ease * 32f;
            var a = (1.0 - shockwave) * 0.85;
            var h = _flameTime * 200.0;
            ReadOnlySpan<GradientStop> swStops =
            [
                new GradientStop(0.0f, HslToColor(h, 100, 60, a)),
                new GradientStop(0.5f, HslToColor(h + 120, 100, 60, a)),
                new GradientStop(1.0f, HslToColor(h + 240, 100, 60, a)),
            ];
            var swBrush = new LinearGradientBrush(
                new Point(drawThumbX - r, drawThumbY),
                new Point(drawThumbX + r, drawThumbY),
                swStops,
                SpreadMode.Pad,
                null);
            var swRr = new RoundRect(new Rect(drawThumbX - r, drawThumbY - r, r * 2f, r * 2f), r);
            dc.StrokeRoundRect(in swRr, new Paint(swBrush), new Stroke((1f - shockwave) * 3.4f + 0.6f, StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));
        }

        // 4b. Plasma exhaust cone, hot inner core & Mach shock diamonds.
        if (intensity > 0.01f)
        {
            var boost = 1f + dragBoost * 0.65f + overdrag * 0.45f;
            var pulse = 1f + MathF.Sin(time * 28f) * 0.055f + MathF.Cos(time * 43f) * 0.035f;
            var maxLen = MathF.Max(80f, trackWidth * 0.68f);
            var jetLen = MathF.Min(maxLen, 152f * boost * pulse) * intensity;
            var tipX = jetOriginX - 8f - jetLen;
            var h = _flameTime * 200.0;

            // Soft wide feather plume.
            ReadOnlySpan<GradientStop> featherStops =
            [
                new GradientStop(0.00f, HslToColor(h + 270, 100, 58, 0.0)),
                new GradientStop(0.25f, HslToColor(h + 225, 100, 56, 0.24 * intensity)),
                new GradientStop(0.52f, HslToColor(h + 150, 96, 52, 0.34 * intensity)),
                new GradientStop(0.78f, HslToColor(h + 40, 100, 56, 0.42 * intensity)),
                new GradientStop(1.00f, HslToColor(h + 350, 100, 64, 0.48 * intensity)),
            ];
            var featherBrush = new LinearGradientBrush(
                new Point(tipX - 8f, jetOriginY),
                new Point(jetOriginX - 2f, jetOriginY),
                featherStops,
                SpreadMode.Pad,
                null);
            _pathBuilder.Clear();
            _pathBuilder.MoveTo(jetOriginX - 2f, jetOriginY - 15.2f);
            _pathBuilder.QuadTo(new Point(jetOriginX - jetLen * 0.44f, jetOriginY - 13.5f), new Point(tipX - 8f, jetOriginY));
            _pathBuilder.QuadTo(new Point(jetOriginX - jetLen * 0.44f, jetOriginY + 13.5f), new Point(jetOriginX - 2f, jetOriginY + 15.2f));
            _pathBuilder.Close();
            dc.FillPath(_pathBuilder.ToPath(), new Paint(featherBrush, jetBlend));

            // Bright main plasma cone.
            ReadOnlySpan<GradientStop> outerStops =
            [
                new GradientStop(0.00f, HslToColor(h + 270, 100, 58, 0.0)),
                new GradientStop(0.25f, HslToColor(h + 225, 100, 56, 0.52 * intensity)),
                new GradientStop(0.52f, HslToColor(h + 150, 96, 52, 0.72 * intensity)),
                new GradientStop(0.78f, HslToColor(h + 40, 100, 56, 0.86 * intensity)),
                new GradientStop(1.00f, HslToColor(h + 350, 100, 64, 0.94 * intensity)),
            ];
            var outerBrush = new LinearGradientBrush(
                new Point(tipX, jetOriginY),
                new Point(jetOriginX - 4f, jetOriginY),
                outerStops,
                SpreadMode.Pad,
                null);
            _pathBuilder.Clear();
            _pathBuilder.MoveTo(jetOriginX - 4f, jetOriginY - 11.8f);
            _pathBuilder.QuadTo(new Point(jetOriginX - jetLen * 0.42f, jetOriginY - 10.4f), new Point(tipX, jetOriginY));
            _pathBuilder.QuadTo(new Point(jetOriginX - jetLen * 0.42f, jetOriginY + 10.4f), new Point(jetOriginX - 4f, jetOriginY + 11.8f));
            _pathBuilder.Close();
            dc.FillPath(_pathBuilder.ToPath(), new Paint(outerBrush, jetBlend));

            // Crisp inner hot core needle (cyan -> gold -> white).
            var coreLen = jetLen * 0.62f;
            var coreTip = jetOriginX - 8f - coreLen;
            ReadOnlySpan<GradientStop> coreStops =
            [
                new GradientStop(0.00f, Color.FromRgba(255, 255, 255, 0)),
                new GradientStop(0.40f, HslToColor(195, 100, 74, 0.72 * intensity)),
                new GradientStop(0.75f, HslToColor(48, 100, 82, 0.90 * intensity)),
                new GradientStop(1.00f, Color.FromRgba(255, 255, 255, (byte)Math.Clamp((int)(250 * intensity), 0, 255))),
            ];
            var coreBrush = new LinearGradientBrush(
                new Point(coreTip, jetOriginY),
                new Point(jetOriginX - 6f, jetOriginY),
                coreStops,
                SpreadMode.Pad,
                null);
            _pathBuilder.Clear();
            _pathBuilder.MoveTo(jetOriginX - 6f, jetOriginY - 6.6f);
            _pathBuilder.QuadTo(new Point(jetOriginX - coreLen * 0.45f, jetOriginY - 5.0f), new Point(coreTip, jetOriginY));
            _pathBuilder.QuadTo(new Point(jetOriginX - coreLen * 0.45f, jetOriginY + 5.0f), new Point(jetOriginX - 6f, jetOriginY + 6.6f));
            _pathBuilder.Close();
            dc.FillPath(_pathBuilder.ToPath(), new Paint(coreBrush, jetBlend));

            // Pulsing Mach shock diamonds inside the jet stream.
            for (var d = 0; d < 4; d++)
            {
                var dx = jetOriginX - 24f - d * 24f * boost + MathF.Sin(time * 24f + d) * 2.2f;
                if (dx < tipX + 16f)
                {
                    continue;
                }

                var scale = (1f - d * 0.2f) * intensity;
                if (scale <= 0.05f)
                {
                    continue;
                }

                _pathBuilder.Clear();
                _pathBuilder.MoveTo(dx + 7f * scale, jetOriginY);
                _pathBuilder.LineTo(dx, jetOriginY - 4.0f * scale);
                _pathBuilder.LineTo(dx - 8f * scale, jetOriginY);
                _pathBuilder.LineTo(dx, jetOriginY + 4.0f * scale);
                _pathBuilder.Close();
                var dColor = Color.FromRgba(255, 255, 255, (byte)Math.Clamp((int)(166 * scale), 0, 255));
                dc.FillPath(_pathBuilder.ToPath(), new Paint(dColor, jetBlend));
            }
        }

        // 4c. High-velocity rainbow streak sparks.
        if (_particles is { Count: > 0 } particles)
        {
            var lightness = isDark ? 65.0 : 54.0;
            var minAlphaScale = MathF.Max(intensity, 0.35f);
            for (var i = 0; i < particles.Count; i++)
            {
                var p = particles[i];
                var prog = Math.Clamp(p.Life / MathF.Max(0.001f, p.MaxLife), 0f, 1f);
                var alpha = Math.Sin(prog * Math.PI) * minAlphaScale * 0.95;
                if (alpha <= 0.01)
                {
                    continue;
                }

                var r = p.Size * (1f - prog * 0.45f);
                var sparkColor = HslToColor(p.Hue, 100, lightness, alpha);
                var stroke = new Stroke(MathF.Max(1.2f, r * 0.85f), StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f);
                dc.DrawLine(
                    new Point(trackLeft + p.X, jetOriginY + (p.Y - (TrackTop + TrackHeight * 0.5f))),
                    new Point(trackLeft + p.X - p.Vx * 0.065f, jetOriginY + (p.Y - (TrackTop + TrackHeight * 0.5f)) - p.Vy * 0.065f),
                    new Paint(sparkColor, jetBlend),
                    stroke);
            }
        }

        // 4d. Soft radial rainbow aura behind vibrating thumb.
        if (intensity > 0.01f)
        {
            var haloR = thumbRadius + 13f + MathF.Min(4.5f, dynamics.Energy * 1.9f);
            var h = (_flameTime * 115.0) % 360.0;
            var alpha = (isDark ? 0.56 : 0.38) * intensity * Math.Min(1.25, 1.0 + ignitionKick * 0.25 + overdrag * 0.2);

            ReadOnlySpan<GradientStop> auraStops =
            [
                new GradientStop(Math.Clamp(thumbRadius * 0.7f / haloR, 0.1f, 0.6f), HslToColor(h, 100, 62, alpha)),
                new GradientStop(0.72f, HslToColor(h + 90, 96, 58, alpha * 0.45)),
                new GradientStop(1.00f, HslToColor(h + 180, 96, 58, 0.0)),
            ];
            var auraBrush = new RadialGradientBrush(new Point(drawThumbX, drawThumbY), haloR, auraStops, SpreadMode.Pad, null);
            dc.FillCircle(new Point(drawThumbX, drawThumbY), haloR, new Paint(auraBrush));
        }

        // 4e. Crackling plasma rim micro-arcs orbiting around the supercharged thumb.
        if (intensity > 0.35f)
        {
            var arcEnv = Math.Clamp((intensity - 0.35f) / 0.65f, 0f, 1f);
            var arcRadius = thumbRadius + 2.2f + MathF.Min(1.2f, overdrag * 0.9f + ignitionKick * 0.8f);
            var arcStroke = new Stroke(1.35f + MathF.Min(0.5f, ignitionKick * 0.4f + overdrag * 0.3f), StrokeCap.Round, StrokeJoin.Round, 4f, null, 0f);

            for (var a = 0; a < 3; a++)
            {
                var speed = a == 0 ? 290f : a == 1 ? -370f : 460f;
                var phase = a * 127f;
                var flicker = 0.45f + 0.55f * MathF.Sin(time * (19f + a * 7f) + a * 2.1f);
                var arcAlpha = arcEnv * flicker * (isDark ? 0.82f : 0.68f) * MathF.Min(1.3f, 0.9f + dragBoost * 0.35f + overdrag * 0.45f + ignitionKick * 0.4f);
                if (arcAlpha <= 0.05f)
                {
                    continue;
                }

                var startDeg = (time * speed + phase) % 360f;
                var sweepDeg = 20f + 16f * MathF.Sin(time * (13f + a * 5f) + a) + ignitionKick * 14f + overdrag * 10f;
                var startRad = startDeg * (MathF.PI / 180f);
                var sweepRad = sweepDeg * (MathF.PI / 180f);
                var arcColor = HslToColor(_flameTime * 220.0 + a * 115.0, 100, isDark ? 68 : 54, arcAlpha);

                _pathBuilder.Clear();
                _pathBuilder.AddArc(new Point(drawThumbX, drawThumbY), arcRadius, arcRadius, startRad, sweepRad);
                dc.StrokePath(_pathBuilder.ToPath(), new Paint(arcColor, jetBlend), arcStroke);

                var headRad = startRad + (speed >= 0f ? sweepRad : 0f);
                var headColor = Color.FromRgba(255, 255, 255, (byte)Math.Clamp((int)(arcAlpha * 235f), 0, 255));
                dc.FillCircle(
                    new Point(drawThumbX + MathF.Cos(headRad) * arcRadius, drawThumbY + MathF.Sin(headRad) * arcRadius),
                    1.15f + MathF.Min(0.45f, ignitionKick * 0.35f),
                    new Paint(headColor, jetBlend));
            }
        }
    }

    private void DrawThumb(
        DrawingContext dc,
        float baseThumbX,
        float baseThumbY,
        float drawThumbX,
        float drawThumbY,
        float thumbRadius,
        float intensity,
        float dragBoost,
        float ignitionKick,
        float overdrag,
        float time,
        bool isDark,
        bool hasDynamicJet,
        ThumbDynamics dynamics)
    {
        // Parallax drop shadows.
        var shadowX = baseThumbX + dynamics.OffsetX * 0.52f;
        var shadowY = baseThumbY + dynamics.OffsetY * 0.52f;
        var liftBias = MathF.Min(0.7f, dynamics.Energy * 0.35f);

        var outerRx = (thumbRadius + 1.0f) * dynamics.ScaleX;
        var outerRy = (thumbRadius + 1.0f) * dynamics.ScaleY;
        dc.FillEllipse(new Rect(shadowX - outerRx, shadowY + 2.2f + liftBias - outerRy, outerRx * 2f, outerRy * 2f), ShadowOuter);

        var innerRx = (thumbRadius + 0.3f) * dynamics.ScaleX;
        var innerRy = (thumbRadius + 0.3f) * dynamics.ScaleY;
        dc.FillEllipse(new Rect(shadowX - innerRx, shadowY + 1.0f + liftBias * 0.5f - innerRy, innerRx * 2f, innerRy * 2f), ShadowInner);

        // Transformed elevated circular white thumb orb.
        dc.Save();
        dc.Translate(drawThumbX, drawThumbY);
        if (MathF.Abs(dynamics.TiltDegrees) > 0.01f || MathF.Abs(dynamics.ScaleX - 1f) > 0.0005f || MathF.Abs(dynamics.ScaleY - 1f) > 0.0005f)
        {
            var mat = Matrix3x2.CreateScale(dynamics.ScaleX, dynamics.ScaleY)
                    * Matrix3x2.CreateRotation(dynamics.TiltDegrees * (MathF.PI / 180f));
            dc.Transform(in mat);
        }

        // Pure opaque white sphere body.
        dc.FillCircle(new Point(0f, 0f), thumbRadius, Color.White);

        // Clipped interior gloss, shading, rear flame bounce, and kinetic star core.
        var innerR = thumbRadius - 0.5f;
        var innerRect = new Rect(-innerR, -innerR, innerR * 2f, innerR * 2f);
        var innerRr = new RoundRect(innerRect, innerR);
        dc.Save();
        dc.ClipRoundRect(in innerRr, antiAlias: true);

        if (intensity > 0.08f)
        {
            var reflHue = hasDynamicJet ? (_flameTime * 130.0 + 30.0) % 360.0 : 28.0;
            var reflAlpha = Math.Min(0.46, (0.32 + dragBoost * 0.07 + overdrag * 0.09) * intensity);
            ReadOnlySpan<GradientStop> reflStops =
            [
                new GradientStop(0.0f, HslToColor(reflHue, 100, 62, reflAlpha)),
                new GradientStop(1.0f, HslToColor(reflHue + 45.0, 100, 62, 0.0)),
            ];
            var reflBrush = new RadialGradientBrush(new Point(-thumbRadius * 0.84f, 0f), thumbRadius * 1.35f, reflStops, SpreadMode.Pad, null);
            dc.FillRect(innerRect, new Paint(reflBrush));
        }

        // Living kinetic 4-point prismatic star core inside the orb while afterburner is live.
        if (hasDynamicJet && intensity > 0.35f)
        {
            var coreEnv = Math.Clamp((intensity - 0.35f) / 0.65f, 0f, 1f);
            var starHue = (_flameTime * 175.0 + 195.0) % 360.0;
            var ringR = thumbRadius * (0.60f + MathF.Sin(time * 26f) * 0.045f + ignitionKick * 0.09f);
            var ringRr = new RoundRect(new Rect(-ringR, -ringR, ringR * 2f, ringR * 2f), ringR);
            dc.StrokeRoundRect(
                in ringRr,
                HslToColor(starHue + 50.0, 96, 62, 0.16 * coreEnv * (1.0 + ignitionKick * 0.7 + overdrag * 0.5)),
                new Stroke(0.9f, StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));

            var starR = (4.2f + MathF.Sin(time * 22f) * 0.55f + ignitionKick * 1.9f + overdrag * 1.15f) * coreEnv;
            var starInner = starR * 0.30f;
            var starAngle = (time * 95f + dragBoost * 45f) * (MathF.PI / 180f);
            var coreAlpha = Math.Clamp(coreEnv * (0.52 + ignitionKick * 0.24 + overdrag * 0.20), 0.0, 0.84);

            _pathBuilder.Clear();
            for (var pt = 0; pt < 8; pt++)
            {
                var ang = starAngle + pt * (MathF.PI * 0.25f);
                var rad = (pt & 1) == 0 ? starR : starInner;
                var px = MathF.Cos(ang) * rad;
                var py = MathF.Sin(ang) * rad;
                if (pt == 0)
                {
                    _pathBuilder.MoveTo(px, py);
                }
                else
                {
                    _pathBuilder.LineTo(px, py);
                }
            }

            _pathBuilder.Close();
            ReadOnlySpan<GradientStop> starStops =
            [
                new GradientStop(0.0f, HslToColor(starHue, 100, 72, coreAlpha)),
                new GradientStop(0.5f, HslToColor(starHue + 95.0, 100, 62, coreAlpha * 0.72)),
                new GradientStop(1.0f, HslToColor(starHue + 190.0, 100, 58, 0.0)),
            ];
            var starBrush = new RadialGradientBrush(new Point(0f, 0f), MathF.Max(1f, starR), starStops, SpreadMode.Pad, null);
            dc.FillPath(_pathBuilder.ToPath(), new Paint(starBrush));

            dc.FillCircle(new Point(0f, 0f), MathF.Max(0.9f, starInner * 0.82f), Color.FromRgba(255, 255, 255, (byte)Math.Clamp((int)(coreAlpha * 255.0), 0, 255)));
        }

        // Whisper-subtle 3D spherical bottom-right depth + top-left sheen.
        var shadeX = thumbRadius * 0.32f - dynamics.OffsetX * 0.25f;
        var shadeY = thumbRadius * 0.36f - dynamics.OffsetY * 0.25f;
        ReadOnlySpan<GradientStop> shadeStops =
        [
            new GradientStop(0.0f, Color.FromRgba(150, 170, 210, 0x24)),
            new GradientStop(1.0f, Color.FromRgba(150, 170, 210, 0x00)),
        ];
        var shadeBrush = new RadialGradientBrush(new Point(shadeX, shadeY), thumbRadius * 0.95f, shadeStops, SpreadMode.Pad, null);
        dc.FillRect(innerRect, new Paint(shadeBrush));

        var specX = -thumbRadius * 0.26f - dynamics.OffsetX * 0.32f;
        var specY = -thumbRadius * 0.34f - dynamics.OffsetY * 0.32f;
        ReadOnlySpan<GradientStop> specStops =
        [
            new GradientStop(0.0f, Color.FromRgba(255, 255, 255, 0xE6)),
            new GradientStop(1.0f, Color.FromRgba(255, 255, 255, 0x00)),
        ];
        var specBrush = new RadialGradientBrush(new Point(specX, specY), thumbRadius * 0.55f, specStops, SpreadMode.Pad, null);
        dc.FillCircle(new Point(specX, specY), thumbRadius * 0.55f, new Paint(specBrush));

        dc.Restore(); // end interior orb clip

        // Thumb border / spinning prismatic sweep-gradient rim at Max.
        var thumbRr = new RoundRect(new Rect(-thumbRadius, -thumbRadius, thumbRadius * 2f, thumbRadius * 2f), thumbRadius);
        if (intensity > 0.2f)
        {
            var rimSpin = hasDynamicJet ? (float)((_flameTime * 165.0 + dragBoost * 50.0) % 360.0) : 15f;
            var rimAlpha = Math.Clamp(0.72 * intensity + ignitionKick * 0.18 + overdrag * 0.15, 0.0, 0.96);
            var c0 = HslToColor(0.0, 98, 60, rimAlpha);
            ReadOnlySpan<GradientStop> rimStops =
            [
                new GradientStop(0.00f, c0),
                new GradientStop(0.25f, HslToColor(90.0, 95, 54, rimAlpha * 0.88)),
                new GradientStop(0.50f, HslToColor(180.0, 98, 56, rimAlpha)),
                new GradientStop(0.75f, HslToColor(270.0, 98, 62, rimAlpha * 0.92)),
                new GradientStop(1.00f, c0),
            ];
            var rimBrush = new ConicGradientBrush(new Point(0f, 0f), rimSpin, rimStops, null);
            dc.StrokeRoundRect(
                in thumbRr,
                new Paint(rimBrush),
                new Stroke(1.45f + MathF.Min(0.45f, overdrag * 0.35f + ignitionKick * 0.30f), StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));
        }
        else
        {
            dc.StrokeRoundRect(
                in thumbRr,
                isDark ? ThumbBorderDark : ThumbBorderLight,
                new Stroke(0.85f, StrokeCap.Butt, StrokeJoin.Round, 4f, null, 0f));
        }

        dc.Restore();
    }

    private static Color HslToColor(double hueDeg, double satPct, double lightPct, double alpha)
    {
        var h = ((hueDeg % 360.0) + 360.0) % 360.0;
        var s = Math.Clamp(satPct, 0.0, 100.0) / 100.0;
        var l = Math.Clamp(lightPct, 0.0, 100.0) / 100.0;

        var c = (1.0 - Math.Abs(2.0 * l - 1.0)) * s;
        var x = c * (1.0 - Math.Abs((h / 60.0) % 2.0 - 1.0));
        var m = l - c * 0.5;

        double r1, g1, b1;
        if (h < 60.0) { r1 = c; g1 = x; b1 = 0; }
        else if (h < 120.0) { r1 = x; g1 = c; b1 = 0; }
        else if (h < 180.0) { r1 = 0; g1 = c; b1 = x; }
        else if (h < 240.0) { r1 = 0; g1 = x; b1 = c; }
        else if (h < 300.0) { r1 = x; g1 = 0; b1 = c; }
        else { r1 = c; g1 = 0; b1 = x; }

        var r = (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255);
        var b = (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255);
        var a = (byte)Math.Clamp((int)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0), 0, 255);
        return Color.FromRgba(r, g, b, a);
    }

    internal readonly record struct ThumbDynamics(
        float OffsetX,
        float OffsetY,
        float ScaleX,
        float ScaleY,
        float TiltDegrees,
        float Energy)
    {
        public static readonly ThumbDynamics Identity = new(0f, 0f, 1f, 1f, 0f, 0f);
    }

    private readonly record struct AfterburnerParticle(
        float X,
        float Y,
        float Vx,
        float Vy,
        float Life,
        float MaxLife,
        float Size,
        float Hue);
}
