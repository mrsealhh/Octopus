using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SkiaSharp;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using TKCode.Arc.Motion;

namespace Octopus.App.Common;

/// <summary>
/// Native Apple-style stepped pill slider with discrete tick dots, vibrant accent fill, elevated circular white
/// thumb with spring snap physics, clickable step labels, pointer drag capture, Left/Right keyboard support,
/// and an afterburner rainbow jet trailing flame when dragged to the maximum step.
/// </summary>
public sealed partial class SteppedPillSlider : Control
{
    public static readonly StyledProperty<IReadOnlyList<string>?> LabelsProperty =
        AvaloniaProperty.Register<SteppedPillSlider, IReadOnlyList<string>?>(nameof(Labels));

    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<SteppedPillSlider, int>(
            nameof(SelectedIndex),
            defaultValue: 0,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> ShowLabelsProperty =
        AvaloniaProperty.Register<SteppedPillSlider, bool>(nameof(ShowLabels), defaultValue: true);

    public static readonly StyledProperty<bool> EnableMaxAfterburnerProperty =
        AvaloniaProperty.Register<SteppedPillSlider, bool>(nameof(EnableMaxAfterburner), defaultValue: true);

    public static readonly StyledProperty<bool> SleekStyleProperty =
        AvaloniaProperty.Register<SteppedPillSlider, bool>(nameof(SleekStyle), defaultValue: false);

    private const double TrackHeight = 22.0;
    private const double TrackTop = 3.0;
    private const double TrackAreaHeight = 28.0;
    private const double LabelAreaHeight = 18.0;
    private const double EdgePad = 13.0;
    private const double ThumbRadiusRest = 13.0;
    private const double ThumbRadiusHover = 13.7;
    private const double ThumbRadiusDrag = 14.3;
    private const double TickRadius = 2.5;
    private const int MaxParticles = 36;

    private static readonly TimeSpan ActiveFrameInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan InactiveFrameInterval = TimeSpan.FromMilliseconds(67);

    // Delay after the slider becomes displayable before the hidden warm-up frame is recorded, so it never
    // lands on the popover's own open animation.
    private static readonly TimeSpan AfterburnerWarmupDelay = TimeSpan.FromMilliseconds(280);

    // Half side of the warm-up clip square. It sits inside the opaque white thumb (radius >= 13, inscribed
    // square half side ~9.19) so every warm-up pixel is overdrawn by the thumb in the same frame.
    private const double WarmupClipHalf = 7.5;

    private static readonly SKMaskFilter BackGlowBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 6.5f);

    private static readonly float[] Stops2 = [0f, 1f];
    private static readonly float[] Stops3Mid = [0f, 0.5f, 1f];
    private static readonly float[] Stops4Core = [0f, 0.40f, 0.75f, 1f];
    private static readonly float[] Stops5BackGlow = [0f, 0.28f, 0.55f, 0.80f, 1f];
    private static readonly float[] Stops5Plume = [0f, 0.25f, 0.52f, 0.78f, 1f];
    private static readonly float[] Stops5Sweep = [0f, 0.25f, 0.50f, 0.75f, 1f];
    private static readonly float[] Stops6Rainbow = [0.00f, 0.20f, 0.42f, 0.66f, 0.86f, 1.00f];

    private static readonly SolidColorBrush TrackLightFill = new(Color.FromArgb(0x2B, 0x78, 0x7C, 0x88));
    private static readonly Pen TrackLightBorder = new(new SolidColorBrush(Color.FromArgb(0x16, 0x0F, 0x17, 0x2A)), 1.0);
    private static readonly SolidColorBrush TrackDarkFill = new(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
    private static readonly Pen TrackDarkBorder = new(new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)), 1.0);
    private static readonly SolidColorBrush SleekTrackDarkFill = new(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF));
    private static readonly Pen SleekTrackDarkBorder = new(new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), 1.0);
    private static readonly SolidColorBrush SleekTrackLightFill = new(Color.FromArgb(0x16, 0x0F, 0x17, 0x2A));
    private static readonly Pen SleekTrackLightBorder = new(new SolidColorBrush(Color.FromArgb(0x1C, 0x0F, 0x17, 0x2A)), 1.0);
    private static readonly SolidColorBrush TickPassedFill = new(Color.FromArgb(0x96, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush TickLightRestFill = new(Color.FromArgb(0x45, 0x0F, 0x17, 0x2A));
    private static readonly SolidColorBrush TickDarkRestFill = new(Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush ThumbFill = new(Colors.White);
    private static readonly Pen ThumbBorderLight = new(new SolidColorBrush(Color.FromArgb(0x26, 0x0F, 0x17, 0x2A)), 0.8);
    private static readonly Pen ThumbBorderDark = new(new SolidColorBrush(Color.FromArgb(0x38, 0x00, 0x00, 0x00)), 0.8);
    private static readonly SolidColorBrush ShadowOuter = new(Color.FromArgb(0x16, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush ShadowInner = new(Color.FromArgb(0x22, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush TopSheenFill = new(Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));

    private MotionValue<double>? _visualFraction;
    private int _animGeneration;
    private bool _attached;
    private bool _isDragging;
    private bool _isPointerHovering;
    private int _hoveredLabelIndex = -1;
    private double _displayFraction;

    // Afterburner jet animation & resource lifecycle (lazily allocated only while visible & active).
    private List<Visual>? _trackedAncestors;
    private Popover? _hostPopover;
    private Popup? _hostPopup;
    private Window? _hostWindow;
    private DispatcherTimer? _flameTimer;
    private List<AfterburnerParticle>? _particles;
    private long _lastFlameTick;
    private double _flameTime;
    private double _flameIntensity;
    private double _dragBoost;
    private double _shockwave;
    private double _ignitionKick;
    private double _overdrag;
    private bool _wasAtMax;

    // One-shot hidden warm-up of every Max-only draw (JIT, Skia shader programs, glyph atlas) so the first
    // drag into Max does not hitch.
    private IDisposable? _afterburnerWarmupSchedule;
    private bool _afterburnerWarmupPending;
    private bool _afterburnerWarmedUp;

    private LabelTextCacheEntry[]? _labelTextCache;
    private RainbowLabelCacheEntry _rainbowLabelCache;
    private Color _cachedAccentColor;
    private LinearGradientBrush? _cachedAccentFillBrush;
    private bool _cachedSleekDark;
    private Color _cachedSleekAccentColor;
    private LinearGradientBrush? _cachedSleekFillBrush;

    static SteppedPillSlider()
    {
        FocusableProperty.OverrideDefaultValue<SteppedPillSlider>(true);
        ClipToBoundsProperty.OverrideDefaultValue<SteppedPillSlider>(false);
        AffectsMeasure<SteppedPillSlider>(ShowLabelsProperty, LabelsProperty);
        AffectsRender<SteppedPillSlider>(
            LabelsProperty,
            SelectedIndexProperty,
            ShowLabelsProperty,
            IsEnabledProperty,
            EnableMaxAfterburnerProperty,
            SleekStyleProperty);
    }

    public SteppedPillSlider()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
    }

    public IReadOnlyList<string>? Labels
    {
        get => GetValue(LabelsProperty);
        set => SetValue(LabelsProperty, value);
    }

    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public bool ShowLabels
    {
        get => GetValue(ShowLabelsProperty);
        set => SetValue(ShowLabelsProperty, value);
    }

    public bool EnableMaxAfterburner
    {
        get => GetValue(EnableMaxAfterburnerProperty);
        set => SetValue(EnableMaxAfterburnerProperty, value);
    }

    /// <summary>Uses the refined luminous indigo-tint pill groove and inset rounded-square thumb from the model picker.</summary>
    public bool SleekStyle
    {
        get => GetValue(SleekStyleProperty);
        set => SetValue(SleekStyleProperty, value);
    }

    internal bool IsAtMaxStep => StepCount > 1 && ClampedIndex == StepCount - 1;
    internal bool IsAfterburnerTimerRunning => _flameTimer?.IsEnabled == true;
    internal bool HasAllocatedAfterburnerParticles => _particles is not null;
    internal int ActiveAfterburnerParticleCount => _particles?.Count ?? 0;
    internal double AfterburnerIntensity => _flameIntensity;
    internal double AfterburnerShockwave => _shockwave;
    internal double AfterburnerIgnitionKick => _ignitionKick;
    internal double AfterburnerOverdrag => _overdrag;
    internal bool IsAfterburnerWarmedUp => _afterburnerWarmedUp;
    internal ThumbDynamics CurrentThumbDynamics => ComputeThumbDynamics(
        EnableMaxAfterburner && IsEnabled && StepCount > 1
            ? (IsReduceMotionActive() ? (IsAtMaxStep ? 1.0 : 0.0) : _flameIntensity)
            : 0.0,
        _flameTime,
        _dragBoost,
        _ignitionKick,
        _overdrag,
        _isPointerHovering,
        _isDragging,
        _hostWindow?.IsActive != false,
        IsReduceMotionActive());

    private int StepCount => Labels?.Count ?? 0;

    private int ClampedIndex => StepCount <= 1 ? 0 : Math.Clamp(SelectedIndex, 0, StepCount - 1);

    private double FractionForIndex(int index) =>
        StepCount <= 1 ? 0.0 : Math.Clamp(index / (double)(StepCount - 1), 0.0, 1.0);

    private int IndexForFraction(double fraction) =>
        StepCount <= 1 ? 0 : Math.Clamp((int)Math.Round(fraction * (StepCount - 1)), 0, StepCount - 1);

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 240.0 : Math.Max(80.0, availableSize.Width);
        var height = ShowLabels && StepCount > 0 ? TrackAreaHeight + LabelAreaHeight : TrackAreaHeight;
        return new Size(width, height);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ArcTheme.Manager.StateChanged += OnThemeStateChanged;
        AttachLifecycleTrackers();
        _displayFraction = FractionForIndex(ClampedIndex);
        _wasAtMax = IsAtMaxStep;
        _flameIntensity = EnableMaxAfterburner && _wasAtMax ? 1.0 : 0.0;
        EnsureMotionValue(_displayFraction);
        UpdateAfterburnerLifecycle();
        if (_attached && EnableMaxAfterburner && IsAtMaxStep && _flameTimer is null)
        {
            Dispatcher.UIThread.Post(UpdateAfterburnerLifecycle, DispatcherPriority.Render);
        }
        ScheduleAfterburnerWarmup();
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ArcTheme.Manager.StateChanged -= OnThemeStateChanged;
        DetachLifecycleTrackers();
        ReleaseAfterburnerResources(keepStaticMaxState: false);
        CancelAfterburnerWarmup();
        _afterburnerWarmedUp = false;
        _labelTextCache = null;
        _rainbowLabelCache = default;
        _cachedAccentFillBrush = null;
        _cachedSleekFillBrush = null;
        _isDragging = false;
        _isPointerHovering = false;
        _hoveredLabelIndex = -1;
        DisposeMotionValue();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnThemeStateChanged(object? sender, ArcThemeChangedEventArgs e)
    {
        _labelTextCache = null;
        _rainbowLabelCache = default;
        _cachedAccentFillBrush = null;
        _cachedSleekFillBrush = null;
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedIndexProperty || change.Property == LabelsProperty)
        {
            if (change.Property == LabelsProperty)
            {
                _labelTextCache = null;
                _rainbowLabelCache = default;
            }
            var target = FractionForIndex(ClampedIndex);
            var nowAtMax = IsAtMaxStep;
            var enteredMax = nowAtMax && !_wasAtMax && change.Property == SelectedIndexProperty;
            _wasAtMax = nowAtMax;

            if (!_isDragging)
            {
                if (this.IsAttachedToVisualTree() && change.Property == SelectedIndexProperty)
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
        }
        else if (change.Property == IsVisibleProperty
            || change.Property == IsEnabledProperty
            || change.Property == EnableMaxAfterburnerProperty
            || change.Property == ArcMotion.LevelProperty)
        {
            UpdateAfterburnerLifecycle();
            InvalidateVisual();
        }
    }

    private void AttachLifecycleTrackers()
    {
        DetachLifecycleTrackers();

        _trackedAncestors = new List<Visual>();
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _trackedAncestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorPropertyChanged;

            if (_hostPopover is null && ancestor is Popover vp) _hostPopover = vp;
            if (_hostPopup is null && ancestor is Popup vpop) _hostPopup = vpop;
        }

        // Logical ancestors cross out of PopupRoot to reach the owning Popover, Popup, and Window.
        _hostWindow = TopLevel.GetTopLevel(this) as Window;
        foreach (var logical in this.GetLogicalAncestors())
        {
            if (_hostPopover is null && logical is Popover lp) _hostPopover = lp;
            if (_hostPopup is null && logical is Popup lpop) _hostPopup = lpop;
            if (_hostWindow is null && logical is Window lw) _hostWindow = lw;
        }

        _hostPopover?.PropertyChanged += OnHostPopoverChanged;
        _hostPopup?.PropertyChanged += OnHostPopupChanged;
        _hostWindow?.PropertyChanged += OnHostWindowChanged;
        AttachExternalLifecycleTrackers();
    }

    private void DetachLifecycleTrackers()
    {
        DetachExternalLifecycleTrackers();
        if (_trackedAncestors is not null)
        {
            foreach (var ancestor in _trackedAncestors)
            {
                ancestor.PropertyChanged -= OnAncestorPropertyChanged;
            }
            _trackedAncestors.Clear();
            _trackedAncestors = null;
        }

        _hostPopover?.PropertyChanged -= OnHostPopoverChanged;
        _hostPopover = null;

        _hostPopup?.PropertyChanged -= OnHostPopupChanged;
        _hostPopup = null;

        _hostWindow?.PropertyChanged -= OnHostWindowChanged;
        _hostWindow = null;
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty || e.Property == ArcMotion.LevelProperty)
        {
            // Effective visibility propagates after a parent's IsVisible notification.
            Dispatcher.UIThread.Post(UpdateAfterburnerLifecycle, DispatcherPriority.Render);
        }
    }

    private void OnHostPopoverChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Popover.IsOpenProperty)
        {
            UpdateAfterburnerLifecycle();
            ScheduleAfterburnerWarmup();
        }
    }

    private void OnHostPopupChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Popup.IsOpenProperty)
        {
            UpdateAfterburnerLifecycle();
            ScheduleAfterburnerWarmup();
        }
    }

    private void OnHostWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsActiveProperty || e.Property == Window.WindowStateProperty)
        {
            UpdateAfterburnerLifecycle();
        }
    }

    private bool CanDisplayAfterburner()
    {
        if (!_attached || !EnableMaxAfterburner || !IsEnabled || StepCount <= 1) return false;
        if (!IsEffectivelyVisible) return false;
        if (_hostPopover is { IsOpen: false }) return false;
        if (_hostPopup is { IsOpen: false }) return false;
        if (_hostWindow is { WindowState: WindowState.Minimized }) return false;
        var canDisplay = true;
        QueryExternalCanDisplay(ref canDisplay);
        return canDisplay;
    }

    private bool IsReduceMotionActive()
    {
        if (ArcMotion.GetEffectiveLevel(this) != ArcMotionLevel.Full) return true;
        var reduceMotion = false;
        QueryExternalReduceMotion(ref reduceMotion);
        return reduceMotion;
    }

    partial void AttachExternalLifecycleTrackers();
    partial void DetachExternalLifecycleTrackers();
    partial void QueryExternalCanDisplay(ref bool canDisplay);
    partial void QueryExternalReduceMotion(ref bool reduceMotion);

    private bool WantsAfterburnerTick()
    {
        if (!CanDisplayAfterburner() || IsReduceMotionActive()) return false;
        if (IsAtMaxStep) return true;
        if (_isDragging && _displayFraction > 0.86) return true;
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
            ReleaseAfterburnerResources(keepStaticMaxState: EnableMaxAfterburner && IsAtMaxStep);
            return;
        }

        if (IsReduceMotionActive())
        {
            ReleaseAfterburnerResources(keepStaticMaxState: IsAtMaxStep);
            InvalidateVisual();
            return;
        }

        if (WantsAfterburnerTick())
        {
            if (IsAtMaxStep && _flameIntensity <= 0.001 && !_isDragging)
            {
                _flameIntensity = 1.0;
            }
            var interval = _hostWindow?.IsActive == false ? InactiveFrameInterval : ActiveFrameInterval;
            if (_flameTimer is null)
            {
                _lastFlameTick = Stopwatch.GetTimestamp();
                _flameTimer = new DispatcherTimer(interval, DispatcherPriority.Render, OnFlameTick);
                _flameTimer.Start();
            }
            else if (_flameTimer.Interval != interval)
            {
                _flameTimer.Interval = interval;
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

    private void ScheduleAfterburnerWarmup()
    {
        if (_afterburnerWarmedUp || _afterburnerWarmupPending || !_attached) return;
        _afterburnerWarmupSchedule?.Dispose();
        _afterburnerWarmupSchedule = DispatcherTimer.RunOnce(
            () =>
            {
                _afterburnerWarmupSchedule = null;
                RequestAfterburnerWarmup();
            },
            AfterburnerWarmupDelay,
            DispatcherPriority.Background);
    }

    /// <summary>
    /// Asks the next frame to record the Max-only draws once, hidden under the thumb. Called shortly after the
    /// slider becomes displayable and again on pointer enter / focus, i.e. before the user can reach Max.
    /// </summary>
    internal void RequestAfterburnerWarmup()
    {
        if (_afterburnerWarmedUp || _afterburnerWarmupPending) return;
        if (!CanDisplayAfterburner() || IsReduceMotionActive() || IsAtMaxStep) return;
        _afterburnerWarmupSchedule?.Dispose();
        _afterburnerWarmupSchedule = null;
        _afterburnerWarmupPending = true;
        InvalidateVisual();
    }

    private void CancelAfterburnerWarmup()
    {
        _afterburnerWarmupSchedule?.Dispose();
        _afterburnerWarmupSchedule = null;
        _afterburnerWarmupPending = false;
    }

    private void StopFlameTimer()
    {
        if (_flameTimer is null) return;
        _flameTimer.Stop();
        _flameTimer.Tick -= OnFlameTick;
        _flameTimer = null;
    }

    private void TriggerAfterburnerIgnition()
    {
        _shockwave = 0.001;
        _ignitionKick = 1.0;
        _dragBoost = Math.Min(1.6, _dragBoost + 0.9);
        SpawnIgnitionBurst(count: 18);
    }

    private void TriggerMaxRev(double kick = 0.58, double boostDelta = 0.55, int sparkCount = 7)
    {
        if (!CanDisplayAfterburner() || IsReduceMotionActive()) return;
        _ignitionKick = Math.Max(_ignitionKick, kick);
        _dragBoost = Math.Min(1.6, _dragBoost + boostDelta);
        if (sparkCount > 0)
        {
            SpawnIgnitionBurst(sparkCount);
        }
        UpdateAfterburnerLifecycle();
        InvalidateVisual();
    }

    private void SpawnIgnitionBurst(int count)
    {
        var width = Bounds.Width;
        if (width < 28) return;

        var cx = XForFraction(1.0, width);
        var cy = TrackTop + TrackHeight * 0.5;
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

    internal static ThumbDynamics ComputeThumbDynamics(
        double fi,
        double time,
        double dragBoost,
        double ignitionKick,
        double overdrag,
        bool isHovering,
        bool isDragging,
        bool isWindowActive,
        bool reduceMotion)
    {
        if (reduceMotion || (fi <= 0.01 && ignitionKick <= 0.003 && overdrag <= 0.003))
        {
            return ThumbDynamics.Identity;
        }

        // Quadratic envelope keeps approach subtle and lets full redline rumble bloom smoothly at Max.
        var env = fi * fi;
        var activity = isWindowActive ? 1.0 : 0.25;
        var energy = env * activity * (1.0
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

        var recoilX = ignitionKick * Math.Sin(time * 79.0) * 1.45 * activity;
        var recoilY = ignitionKick * Math.Cos(time * 71.0 + 0.4) * 0.95 * activity;
        var elasticX = overdrag * 2.1 * activity;

        var baseAmpX = (isDragging && overdrag <= 0.001 ? 0.72 : 1.05) * energy;
        var baseAmpY = 0.95 * energy;

        var offsetX = (float)Math.Clamp(tremorX * baseAmpX + recoilX + elasticX, -3.2, 4.0);
        var offsetY = (float)Math.Clamp(tremorY * baseAmpY + recoilY, -2.8, 2.8);

        // Area-preserving elastic squash & stretch: turbine breathing + ignition wobble + wall compression on overdrag.
        var breathStretch = (Math.Sin(time * 47.0 + 0.6) * 0.022 + Math.Cos(time * 73.0) * 0.014) * env * activity;
        var kickStretch = ignitionKick * Math.Sin(time * 62.0) * 0.085 * activity;
        var wallSquash = -overdrag * 0.065 * activity;
        var scaleX = (float)Math.Clamp(1.0 + breathStretch + kickStretch + wallSquash, 0.89, 1.12);
        var scaleY = (float)Math.Clamp(1.0 / scaleX, 0.89, 1.12);

        var tiltDeg = (float)Math.Clamp(
            (Math.Sin(time * 41.0 + 0.9) * 3.2 * env + ignitionKick * Math.Cos(time * 68.0) * 6.5) * activity,
            -10.0,
            10.0);

        return new ThumbDynamics(offsetX, offsetY, scaleX, scaleY, tiltDeg, (float)Math.Clamp(energy, 0.0, 3.0));
    }

    private void OnFlameTick(object? sender, EventArgs e)
    {
        if (!CanDisplayAfterburner() || IsReduceMotionActive())
        {
            UpdateAfterburnerLifecycle();
            InvalidateVisual();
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
        if (_dragBoost < 0.002) _dragBoost = 0.0;

        _ignitionKick *= Math.Exp(-6.2 * dt);
        if (_ignitionKick < 0.003) _ignitionKick = 0.0;

        if (!_isDragging && _overdrag > 0.0)
        {
            _overdrag *= Math.Exp(-14.0 * dt);
            if (_overdrag < 0.003) _overdrag = 0.0;
        }

        if (_shockwave > 0.0)
        {
            _shockwave += dt * 2.1;
            if (_shockwave >= 1.0) _shockwave = 0.0;
        }

        var width = Bounds.Width;
        if (width >= 28 && _flameIntensity > 0.08)
        {
            var thumbX = XForFraction(_displayFraction, width);
            var thumbY = TrackTop + TrackHeight * 0.5;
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

        InvalidateVisual();
        UpdateAfterburnerLifecycle();
    }

    private void EnsureMotionValue(double initial)
    {
        if (_visualFraction is not null) return;
        _visualFraction = new MotionValue<double>(this, initial, MotionVectors.Double);
        _visualFraction.Changed += OnVisualFractionChanged;
    }

    private void DisposeMotionValue()
    {
        _animGeneration++;
        if (_visualFraction is null) return;
        _visualFraction.Changed -= OnVisualFractionChanged;
        _visualFraction.Dispose();
        _visualFraction = null;
    }

    private void OnVisualFractionChanged(double value)
    {
        _displayFraction = Math.Clamp(value, 0.0, 1.0);
        InvalidateVisual();
    }

    private void JumpFractionTo(double target)
    {
        _animGeneration++;
        _displayFraction = Math.Clamp(target, 0.0, 1.0);
        _visualFraction?.Jump(_displayFraction);
        InvalidateVisual();
    }

    private async void AnimateFractionTo(double target)
    {
        target = Math.Clamp(target, 0.0, 1.0);
        if (!this.IsAttachedToVisualTree())
        {
            JumpFractionTo(target);
            return;
        }
        EnsureMotionValue(_displayFraction);
        var generation = ++_animGeneration;
        var level = ArcMotion.GetEffectiveLevel(this);
        if (level != ArcMotionLevel.Full)
        {
            _visualFraction!.Jump(target);
            return;
        }
        await _visualFraction!.AnimateTo(target, MotionSpec.Spring(ArcSpring.Snappy));
        if (generation == _animGeneration)
        {
            _displayFraction = target;
            InvalidateVisual();
        }
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _isPointerHovering = true;
        RequestAfterburnerWarmup();
        UpdateHoveredLabel(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        RequestAfterburnerWarmup();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _isPointerHovering = false;
        _hoveredLabelIndex = -1;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEnabled || StepCount <= 1
            || (e.Pointer.Type != PointerType.Touch && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed))
        {
            return;
        }

        Focus();
        var pos = e.GetPosition(this);
        var rawFraction = RawFractionFromX(pos.X);
        var fraction = Math.Clamp(rawFraction, 0.0, 1.0);
        if (pos.Y > TrackAreaHeight)
        {
            var snapped = IndexForFraction(fraction);
            var alreadyAtMax = snapped == StepCount - 1 && IsAtMaxStep;
            CommitStep(snapped, animate: true);
            if (alreadyAtMax)
            {
                TriggerMaxRev(kick: 0.52, boostDelta: 0.45, sparkCount: 6);
            }
            e.Handled = true;
            return;
        }

        _isDragging = true;
        _overdrag = EnableMaxAfterburner && rawFraction > 1.0
            ? Math.Clamp((rawFraction - 1.0) * 3.2, 0.0, 1.0)
            : 0.0;
        e.Pointer.Capture(this);
        JumpFractionTo(fraction);
        var previewIndex = IndexForFraction(fraction);
        if (previewIndex != ClampedIndex)
        {
            SelectedIndex = previewIndex;
        }
        else if (IsAtMaxStep)
        {
            TriggerMaxRev(kick: 0.42, boostDelta: 0.35, sparkCount: 5);
        }
        UpdateAfterburnerLifecycle();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        if (_isDragging && StepCount > 1)
        {
            var prevFraction = _displayFraction;
            var rawFraction = RawFractionFromX(pos.X);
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
                SelectedIndex = previewIndex;
            }
            UpdateAfterburnerLifecycle();
            e.Handled = true;
            return;
        }

        UpdateHoveredLabel(pos);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isDragging) return;
        _isDragging = false;
        if (ReferenceEquals(e.Pointer.Captured, this))
        {
            e.Pointer.Capture(null);
        }
        if (_overdrag > 0.15 && CanDisplayAfterburner() && !IsReduceMotionActive())
        {
            // Release stored over-drag tension into an elastic snap-back tremor.
            _ignitionKick = Math.Max(_ignitionKick, _overdrag * 0.65);
            _dragBoost = Math.Min(1.6, _dragBoost + _overdrag * 0.45);
        }
        if (e.Pointer.Type == PointerType.Touch)
        {
            _isPointerHovering = false;
            _hoveredLabelIndex = -1;
        }
        var snapped = IndexForFraction(FractionFromX(e.GetPosition(this).X));
        CommitStep(snapped, animate: true);
        UpdateAfterburnerLifecycle();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (!_isDragging) return;
        _isDragging = false;
        if (e.Pointer.Type == PointerType.Touch)
        {
            _isPointerHovering = false;
            _hoveredLabelIndex = -1;
        }
        if (_overdrag > 0.15 && CanDisplayAfterburner() && !IsReduceMotionActive())
        {
            _ignitionKick = Math.Max(_ignitionKick, _overdrag * 0.55);
        }
        AnimateFractionTo(FractionForIndex(ClampedIndex));
        UpdateAfterburnerLifecycle();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!IsEnabled || StepCount <= 1) return;
        switch (e.Key)
        {
            case Key.Left or Key.Down:
                CommitStep(Math.Max(0, ClampedIndex - 1), animate: true);
                e.Handled = true;
                break;
            case Key.Right or Key.Up:
                if (IsAtMaxStep)
                {
                    TriggerMaxRev();
                }
                else
                {
                    CommitStep(Math.Min(StepCount - 1, ClampedIndex + 1), animate: true);
                }
                e.Handled = true;
                break;
            case Key.Home:
                CommitStep(0, animate: true);
                e.Handled = true;
                break;
            case Key.End:
                if (IsAtMaxStep)
                {
                    TriggerMaxRev();
                }
                else
                {
                    CommitStep(StepCount - 1, animate: true);
                }
                e.Handled = true;
                break;
        }
    }

    private void CommitStep(int index, bool animate)
    {
        if (StepCount <= 1) return;
        index = Math.Clamp(index, 0, StepCount - 1);
        var target = FractionForIndex(index);
        if (SelectedIndex != index)
        {
            SelectedIndex = index;
        }
        if (animate)
        {
            AnimateFractionTo(target);
        }
        else
        {
            JumpFractionTo(target);
        }
    }

    private double RawFractionFromX(double x)
    {
        var usable = Math.Max(1.0, Bounds.Width - EdgePad * 2);
        return (x - EdgePad) / usable;
    }

    private double FractionFromX(double x) => Math.Clamp(RawFractionFromX(x), 0.0, 1.0);

    private double XForFraction(double fraction, double width)
    {
        var usable = Math.Max(0.0, width - EdgePad * 2);
        return EdgePad + Math.Clamp(fraction, 0.0, 1.0) * usable;
    }

    private void UpdateHoveredLabel(Point pos)
    {
        var next = pos.Y > TrackAreaHeight && StepCount > 0 ? IndexForFraction(FractionFromX(pos.X)) : -1;
        if (next != _hoveredLabelIndex)
        {
            _hoveredLabelIndex = next;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        if (width < 28 || StepCount <= 0) return;

        var isDark = ArcTheme.Manager.IsDark;
        var accentColor = ResolveColor(ArcDesignTokenKind.Accent, isDark ? Color.FromRgb(0x0A, 0x84, 0xFF) : Color.FromRgb(0x00, 0x7A, 0xFF));
        var accentLight = Color.FromArgb(
            accentColor.A,
            (byte)Math.Min(255, accentColor.R + 40),
            (byte)Math.Min(255, accentColor.G + 36),
            (byte)Math.Min(255, accentColor.B + 12));

        var trackRect = new Rect(0, TrackTop, width, TrackHeight);
        var trackRadius = TrackHeight * 0.5;
        var thumbCenterY = TrackTop + trackRadius;
        var thumbCenterX = StepCount == 1 ? width * 0.5 : XForFraction(_displayFraction, width);
        var fillWidth = Math.Clamp(thumbCenterX + trackRadius * 0.65, TrackHeight, width);
        var fillRect = new Rect(0, TrackTop, fillWidth, TrackHeight);

        var reduceMotion = IsReduceMotionActive();
        var fi = EnableMaxAfterburner && IsEnabled && StepCount > 1
            ? (reduceMotion ? (IsAtMaxStep ? 1.0 : 0.0) : _flameIntensity)
            : 0.0;
        var hasDynamicJet = !reduceMotion && EnableMaxAfterburner && IsEnabled && StepCount > 1
            && (fi > 0.01 || _shockwave > 0.0 || _ignitionKick > 0.003 || _overdrag > 0.003 || (_particles is { Count: > 0 }));
        var thumbRadius = _isDragging
            ? ThumbRadiusDrag
            : _isPointerHovering ? ThumbRadiusHover : ThumbRadiusRest;

        // Transparent full-bounds hit target keeps the entire track, vibrating thumb, and label strip
        // reliably pointer-interactive even when the track & thumb are rendered via the Skia custom draw op.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, width, Math.Max(TrackAreaHeight, Bounds.Height)));

        using (IsEnabled ? default : context.PushOpacity(0.45))
        {
            if (hasDynamicJet)
            {
                // Single-lease Skia composite path: renders back-glow, track, flowing rainbow fill, shimmer,
                // ticks, jet plume, sparks, aura, and the supercharged vibrating thumb with zero per-frame
                // Avalonia Brush/Pen/Clip allocations.
                var dynamics = ComputeThumbDynamics(
                    fi,
                    _flameTime,
                    _dragBoost,
                    _ignitionKick,
                    _overdrag,
                    _isPointerHovering,
                    _isDragging,
                    _hostWindow?.IsActive != false,
                    reduceMotion: false);

                AfterburnerParticle[]? rented = null;
                var particleCount = _particles?.Count ?? 0;
                if (particleCount > 0)
                {
                    rented = ArrayPool<AfterburnerParticle>.Shared.Rent(particleCount);
                    _particles!.CopyTo(rented, 0);
                }

                context.Custom(new AfterburnerSceneOp(
                    new Rect(-24, TrackTop - 36, width + 64, TrackHeight + 72),
                    (float)width,
                    StepCount,
                    (float)thumbCenterX,
                    (float)thumbCenterY,
                    (float)thumbRadius,
                    (float)fillWidth,
                    (float)fi,
                    (float)_dragBoost,
                    (float)_shockwave,
                    (float)_ignitionKick,
                    (float)_overdrag,
                    (float)_flameTime,
                    isDark,
                    ToSkColor(accentLight),
                    ToSkColor(accentColor),
                    dynamics,
                    rented,
                    particleCount));

                // The real effect is on screen, so its programs and glyphs are already warm.
                _afterburnerWarmedUp = true;
                _afterburnerWarmupPending = false;
            }
            else
            {
                var sleek = SleekStyle;
                var effectiveTrackHeight = sleek ? 26.0 : TrackHeight;
                var effectiveTrackTop = sleek ? 1.0 : TrackTop;
                var effectiveTrackRadius = effectiveTrackHeight * 0.5;
                var effectiveTrackRect = sleek ? new Rect(0, effectiveTrackTop, width, effectiveTrackHeight) : trackRect;
                var effectiveFillWidth = sleek
                    ? Math.Clamp(thumbCenterX + effectiveTrackRadius * 0.65, effectiveTrackHeight, width)
                    : fillWidth;
                var effectiveFillRect = sleek ? new Rect(0, effectiveTrackTop, effectiveFillWidth, effectiveTrackHeight) : fillRect;
                var effectiveCenterY = effectiveTrackTop + effectiveTrackRadius;

                // 1. Pill groove track
                context.DrawRectangle(
                    sleek
                        ? (isDark ? SleekTrackDarkFill : SleekTrackLightFill)
                        : (isDark ? TrackDarkFill : TrackLightFill),
                    sleek
                        ? (isDark ? SleekTrackDarkBorder : SleekTrackLightBorder)
                        : (isDark ? TrackDarkBorder : TrackLightBorder),
                    effectiveTrackRect,
                    effectiveTrackRadius,
                    effectiveTrackRadius);

                // 2. Active accent fill spanning left cap to thumb center
                var activeFillBrush = sleek
                    ? GetCachedSleekFillBrush(accentColor, isDark)
                    : GetCachedAccentFillBrush(accentColor, accentLight);
                context.DrawRectangle(activeFillBrush, null, effectiveFillRect, effectiveTrackRadius, effectiveTrackRadius);

                // 2b. Static rainbow spectrum fill when at Max under Reduced Motion
                if (fi > 0.01)
                {
                    context.DrawRectangle(CreateRainbowFillBrush(fi, 0.0, isDark), null, effectiveFillRect, effectiveTrackRadius, effectiveTrackRadius);
                }

                // Subtle upper specular highlight inside the active fill
                if (!sleek || fi > 0.01)
                {
                    var sheenRect = new Rect(4, effectiveTrackTop + 1, Math.Max(0, effectiveFillWidth - 8), 1.2);
                    if (sheenRect.Width > 2)
                    {
                        var sheenBrush = fi > 0.01
                            ? new SolidColorBrush(Color.FromArgb((byte)Math.Clamp((int)((0.22 + fi * 0.22) * 255), 0, 255), 255, 255, 255))
                            : TopSheenFill;
                        context.DrawRectangle(sheenBrush, null, sheenRect, 1, 1);
                    }
                }

                // 3. Concentric discrete tick dots
                var restTickBrush = isDark ? TickDarkRestFill : TickLightRestFill;
                var passedTickBrush = fi > 0.01
                    ? new SolidColorBrush(Color.FromArgb((byte)Math.Clamp((int)((0.60 + fi * 0.28) * 255), 0, 255), 255, 255, 255))
                    : TickPassedFill;
                var dotRadius = sleek ? 2.0 : TickRadius;
                for (var i = 0; i < StepCount; i++)
                {
                    var tickX = StepCount == 1 ? width * 0.5 : XForFraction(FractionForIndex(i), width);
                    var passed = tickX <= thumbCenterX + 0.5;
                    context.DrawEllipse(passed ? passedTickBrush : restTickBrush, null, new Point(tickX, effectiveCenterY), dotRadius, dotRadius);
                }

                var thumbCenter = new Point(thumbCenterX, effectiveCenterY);
                if (_afterburnerWarmupPending && !reduceMotion && EnableMaxAfterburner && IsEnabled && StepCount > 1)
                {
                    // Must run right before the opaque thumb so the thumb overdraws every warm-up pixel.
                    RenderAfterburnerWarmup(context, width, fillWidth, thumbCenter, thumbRadius, isDark, accentLight, accentColor);
                    _afterburnerWarmedUp = true;
                    _afterburnerWarmupPending = false;
                }

                // 5. Tactile white thumb (inset rounded squircle for SleekStyle, circular pill otherwise)
                var thumbPen = fi > 0.2
                    ? CreateRimPen(fi, 15.0)
                    : (isDark ? ThumbBorderDark : ThumbBorderLight);

                if (sleek)
                {
                    var thumbSize = _isDragging ? 22.8 : _isPointerHovering ? 22.2 : 21.4;
                    var half = thumbSize * 0.5;
                    var corner = 8.5;
                    var shadowOuterRect = new Rect(thumbCenter.X - half - 0.6, thumbCenter.Y - half + 1.4, thumbSize + 1.2, thumbSize + 1.2);
                    var shadowInnerRect = new Rect(thumbCenter.X - half, thumbCenter.Y - half + 0.7, thumbSize, thumbSize);
                    var sleekThumbRect = new Rect(thumbCenter.X - half, thumbCenter.Y - half, thumbSize, thumbSize);
                    context.DrawRectangle(ShadowOuter, null, shadowOuterRect, corner + 0.5, corner + 0.5);
                    context.DrawRectangle(ShadowInner, null, shadowInnerRect, corner, corner);
                    context.DrawRectangle(ThumbFill, thumbPen, sleekThumbRect, corner, corner);

                    if (fi > 0.08)
                    {
                        using (context.PushClip(new RoundedRect(sleekThumbRect, corner)))
                        {
                            context.DrawRectangle(CreateReflectionBrush(fi, 28.0), null, sleekThumbRect);
                        }
                    }
                }
                else
                {
                    context.DrawEllipse(ShadowOuter, null, new Point(thumbCenter.X, thumbCenter.Y + 2.2), thumbRadius + 1.0, thumbRadius + 1.0);
                    context.DrawEllipse(ShadowInner, null, new Point(thumbCenter.X, thumbCenter.Y + 1.0), thumbRadius + 0.3, thumbRadius + 0.3);
                    context.DrawEllipse(ThumbFill, thumbPen, thumbCenter, thumbRadius, thumbRadius);

                    // Subtle warm/rainbow edge bounce on the rear side of the white thumb (reduced motion static Max)
                    if (fi > 0.08)
                    {
                        var thumbRect = new Rect(thumbCenter.X - thumbRadius + 0.5, thumbCenter.Y - thumbRadius + 0.5, (thumbRadius - 0.5) * 2.0, (thumbRadius - 0.5) * 2.0);
                        using (context.PushClip(new RoundedRect(thumbRect, thumbRadius)))
                        {
                            context.DrawRectangle(CreateReflectionBrush(fi, 28.0), null, thumbRect);
                        }
                    }
                }
            }

            // 6. Clickable step labels aligned below each tick
            if (ShowLabels && Labels is { Count: > 0 } labels)
            {
                var activeIndex = ClampedIndex;
                var fgBrush = ResolveBrush(ArcDesignTokenKind.Foreground, isDark ? Brushes.White : Brushes.Black);
                var secondaryBrush = ResolveBrush(ArcDesignTokenKind.TextSecondary, Brushes.Gray);
                var mutedBrush = ResolveBrush(ArcDesignTokenKind.TextMuted, Brushes.Gray);
                var fontFamily = ResolveFontFamily();
                var labelTop = TrackAreaHeight + 2.0;

                for (var i = 0; i < labels.Count; i++)
                {
                    var isActive = i == activeIndex;
                    var isHovered = i == _hoveredLabelIndex;
                    var isMaxRainbowLabel = isActive && i == labels.Count - 1 && fi > 0.25;

                    var weight = isActive ? FontWeight.SemiBold : FontWeight.Medium;
                    FormattedText formatted;
                    if (isMaxRainbowLabel)
                    {
                        var shift = reduceMotion ? 0.0 : _flameTime * 90.0;
                        formatted = GetCachedRainbowLabelText(labels[i], fontFamily, weight, shift, isDark);
                    }
                    else
                    {
                        var brush = isActive ? fgBrush : isHovered ? secondaryBrush : mutedBrush;
                        formatted = GetCachedLabelText(i, labels.Count, labels[i], fontFamily, weight, brush);
                    }

                    var tickX = labels.Count == 1 ? width * 0.5 : XForFraction(FractionForIndex(i), width);
                    double textX;
                    if (i == 0 && labels.Count > 1)
                    {
                        textX = Math.Max(2.0, tickX - EdgePad + 2.0);
                    }
                    else if (i == labels.Count - 1 && labels.Count > 1)
                    {
                        textX = Math.Min(width - formatted.Width - 2.0, width - formatted.Width - 2.0);
                    }
                    else
                    {
                        textX = Math.Clamp(tickX - formatted.Width * 0.5, 2.0, Math.Max(2.0, width - formatted.Width - 2.0));
                    }

                    context.DrawText(formatted, new Point(textX, labelTop));
                }
            }
        }
    }

    /// <summary>
    /// Records every Max-only draw once with full intensity, clipped to a square inside the thumb that the opaque
    /// thumb overdraws in the same frame. Nothing becomes visible, but the CLR JIT, SkiaSharp interop stubs,
    /// Skia GPU shader programs (blurred RRect, multi-stop linear/radial/sweep gradients, Plus blending, gradient
    /// text) and the SemiBold glyphs of the Max label are all created here instead of on the first drag into Max.
    /// </summary>
    private void RenderAfterburnerWarmup(
        DrawingContext context,
        double width,
        double fillWidth,
        Point thumbCenter,
        double thumbRadius,
        bool isDark,
        Color accentLight,
        Color accentColor)
    {
        const float fi = 1.0f;
        var hidden = new Rect(
            thumbCenter.X - WarmupClipHalf,
            thumbCenter.Y - WarmupClipHalf,
            WarmupClipHalf * 2,
            WarmupClipHalf * 2);

        using (context.PushClip(hidden))
        {
            var rented = ArrayPool<AfterburnerParticle>.Shared.Rent(1);
            rented[0] = new AfterburnerParticle(
                X: (float)thumbCenter.X,
                Y: (float)thumbCenter.Y,
                Vx: -40f,
                Vy: 0f,
                Life: 0.1f,
                MaxLife: 0.4f,
                Size: 2f,
                Hue: 0f);

            context.Custom(new AfterburnerSceneOp(
                new Rect(-24, TrackTop - 36, width + 64, TrackHeight + 72),
                (float)width,
                StepCount,
                (float)thumbCenter.X,
                (float)thumbCenter.Y,
                (float)thumbRadius,
                (float)fillWidth,
                fi,
                dragBoost: 0.5f,
                shockwave: 0.5f,
                ignitionKick: 0.5f,
                overdrag: 0.25f,
                time: 0.25f,
                isDark,
                ToSkColor(accentLight),
                ToSkColor(accentColor),
                ThumbDynamics.Identity,
                rented,
                particleCount: 1,
                warmup: true));

            if (ShowLabels && Labels is { Count: > 1 } labels)
            {
                var text = CreateLabelText(labels[^1], ResolveFontFamily(), FontWeight.SemiBold, CreateRainbowLabelBrush(0.0, isDark));
                context.DrawText(text, new Point(thumbCenter.X - text.Width * 0.5, thumbCenter.Y - text.Height * 0.5));
            }
        }
    }

    private LinearGradientBrush GetCachedAccentFillBrush(Color accentColor, Color accentLight)
    {
        if (_cachedAccentFillBrush is not null && _cachedAccentColor == accentColor)
        {
            return _cachedAccentFillBrush;
        }

        _cachedAccentColor = accentColor;
        _cachedAccentFillBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(accentLight, 0.0),
                new GradientStop(accentColor, 1.0),
            },
        };
        return _cachedAccentFillBrush;
    }

    private LinearGradientBrush GetCachedSleekFillBrush(Color accentColor, bool isDark)
    {
        if (_cachedSleekFillBrush is not null && _cachedSleekDark == isDark && _cachedSleekAccentColor == accentColor)
        {
            return _cachedSleekFillBrush;
        }

        _cachedSleekDark = isDark;
        _cachedSleekAccentColor = accentColor;
        var start = isDark
            ? Color.FromArgb(0x2E, 0x5B, 0x73, 0xA8)
            : Color.FromArgb(0x28, accentColor.R, accentColor.G, accentColor.B);
        var mid = isDark
            ? Color.FromArgb(0x52, 0x5A, 0x76, 0xB8)
            : Color.FromArgb(0x52, accentColor.R, accentColor.G, accentColor.B);
        var end = isDark
            ? Color.FromArgb(0x7A, 0x6A, 0x89, 0xCF)
            : Color.FromArgb(0x88, accentColor.R, accentColor.G, accentColor.B);

        _cachedSleekFillBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(start, 0.0),
                new GradientStop(mid, 0.55),
                new GradientStop(end, 1.0),
            },
        };
        return _cachedSleekFillBrush;
    }

    private FormattedText GetCachedRainbowLabelText(string text, FontFamily fontFamily, FontWeight weight, double rawShift, bool isDark)
    {
        // Quantize hue drift to 4.5-degree steps (~20 Hz at 90 deg/s) so HarfBuzz shaping runs 3x less often
        // while keeping the gradient motion visually seamless and thread-safe (immutable FormattedText per step).
        var normalized = ((rawShift % 360.0) + 360.0) % 360.0;
        var quantizedStep = (int)Math.Floor(normalized / 4.5);
        var culture = CultureInfo.CurrentUICulture;
        var cached = _rainbowLabelCache;
        if (cached.Value is not null
            && cached.QuantizedStep == quantizedStep
            && cached.IsDark == isDark
            && cached.Weight == weight
            && ReferenceEquals(cached.Culture, culture)
            && Equals(cached.FontFamily, fontFamily)
            && string.Equals(cached.Text, text, StringComparison.Ordinal))
        {
            return cached.Value;
        }

        var formatted = CreateLabelText(text, fontFamily, weight, CreateRainbowLabelBrush(quantizedStep * 4.5, isDark));
        _rainbowLabelCache = new RainbowLabelCacheEntry(text, fontFamily, weight, culture, quantizedStep, isDark, formatted);
        return formatted;
    }

    private FormattedText GetCachedLabelText(int index, int count, string text, FontFamily fontFamily, FontWeight weight, IBrush brush)
    {
        if (_labelTextCache is null || _labelTextCache.Length != count)
        {
            _labelTextCache = new LabelTextCacheEntry[count];
        }

        var culture = CultureInfo.CurrentUICulture;
        var entry = _labelTextCache[index];
        if (entry.Value is not null
            && entry.Weight == weight
            && ReferenceEquals(entry.Brush, brush)
            && ReferenceEquals(entry.Culture, culture)
            && Equals(entry.FontFamily, fontFamily)
            && string.Equals(entry.Text, text, StringComparison.Ordinal))
        {
            return entry.Value;
        }

        var formatted = CreateLabelText(text, fontFamily, weight, brush);
        _labelTextCache[index] = new LabelTextCacheEntry(text, fontFamily, weight, brush, culture, formatted);
        return formatted;
    }

    private static FormattedText CreateLabelText(string text, FontFamily fontFamily, FontWeight weight, IBrush brush) =>
        new(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(fontFamily, FontStyle.Normal, weight),
            10.8,
            brush);

    private static LinearGradientBrush CreateRainbowFillBrush(double fi, double shift, bool isDark)
    {
        var lightness = isDark ? 56.0 : 53.0;
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(HslToColor(275.0 - shift, 94, lightness, 0.92 * fi), 0.00),
                new GradientStop(HslToColor(215.0 - shift, 94, lightness, 0.95 * fi), 0.20),
                new GradientStop(HslToColor(145.0 - shift, 88, lightness - 4.0, 0.96 * fi), 0.42),
                new GradientStop(HslToColor(48.0 - shift, 100, lightness + 2.0, 0.98 * fi), 0.66),
                new GradientStop(HslToColor(18.0 - shift, 100, lightness + 2.0, 1.00 * fi), 0.86),
                new GradientStop(HslToColor(348.0 - shift, 100, 58.0, 1.00 * fi), 1.00),
            },
        };
    }

    private static Pen CreateRimPen(double fi, double h0) =>
        new(
            new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(HslToColor(h0, 95, 60, 0.65 * fi), 0.0),
                    new GradientStop(HslToColor(h0 + 120.0, 95, 55, 0.55 * fi), 0.5),
                    new GradientStop(HslToColor(h0 + 240.0, 95, 60, 0.65 * fi), 1.0),
                },
            },
            1.25);

    private static RadialGradientBrush CreateReflectionBrush(double fi, double reflHue) =>
        new()
        {
            Center = new RelativePoint(0.08, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.05, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.65, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.65, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(HslToColor(reflHue, 100, 62, 0.32 * fi), 0.0),
                new GradientStop(HslToColor(reflHue + 40.0, 100, 62, 0.0), 1.0),
            },
        };

    private static LinearGradientBrush CreateRainbowLabelBrush(double shift, bool isDark) =>
        new()
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(HslToColor(345.0 + shift, 92, isDark ? 68 : 48, 1.0), 0.0),
                new GradientStop(HslToColor(35.0 + shift, 96, isDark ? 65 : 44, 1.0), 0.5),
                new GradientStop(HslToColor(265.0 + shift, 92, isDark ? 72 : 52, 1.0), 1.0),
            },
        };

    private readonly record struct LabelTextCacheEntry(
        string Text,
        FontFamily FontFamily,
        FontWeight Weight,
        IBrush Brush,
        CultureInfo Culture,
        FormattedText Value);

    private readonly record struct RainbowLabelCacheEntry(
        string Text,
        FontFamily FontFamily,
        FontWeight Weight,
        CultureInfo Culture,
        int QuantizedStep,
        bool IsDark,
        FormattedText Value);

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

    private Color ResolveColor(ArcDesignTokenKind kind, Color fallback)
    {
        if (Application.Current is { } app
            && app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var val))
        {
            if (val is Color c) return c;
            if (val is ISolidColorBrush b) return b.Color;
        }
        return fallback;
    }

    private IBrush ResolveBrush(ArcDesignTokenKind kind, IBrush fallback)
    {
        if (Application.Current is { } app
            && app.TryGetResource(ArcDesignTokens.Key(kind), app.ActualThemeVariant, out var val))
        {
            if (val is IBrush b) return b;
            if (val is Color c) return new SolidColorBrush(c);
        }
        return fallback;
    }

    private FontFamily ResolveFontFamily() => TextElement.GetFontFamily(this);

    private static SKColor ToSkColor(Color c) => new(c.R, c.G, c.B, c.A);

    private static void HslToRgb(double hueDeg, double satPct, double lightPct, out byte r, out byte g, out byte b)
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

        r = (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255);
        g = (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255);
        b = (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255);
    }

    private static Color HslToColor(double hueDeg, double satPct, double lightPct, double alpha)
    {
        HslToRgb(hueDeg, satPct, lightPct, out var r, out var g, out var b);
        var a = (byte)Math.Clamp((int)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0), 0, 255);
        return Color.FromArgb(a, r, g, b);
    }

    private static SKColor HslToSkColor(double hueDeg, double satPct, double lightPct, double alpha)
    {
        HslToRgb(hueDeg, satPct, lightPct, out var r, out var g, out var b);
        var a = (byte)Math.Clamp((int)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0), 0, 255);
        return new SKColor(r, g, b, a);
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

    /// <summary>
    /// Render-thread-local scratch objects so 60fps afterburner frames avoid per-frame SKPaint, SKPath,
    /// SKRoundRect, and gradient stop array allocations.
    /// </summary>
    private sealed class SkiaScratch
    {
        [ThreadStatic]
        private static SkiaScratch? s_current;

        public static SkiaScratch Current => s_current ??= new SkiaScratch();

        public readonly SKPaint FillPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
        public readonly SKPaint StrokePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke };
        public readonly SKPath Path = new();
        public readonly SKRoundRect RoundRect = new();
        public readonly SKPoint[] Radii4 = new SKPoint[4];
        public readonly SKColor[] Colors2 = new SKColor[2];
        public readonly SKColor[] Colors3 = new SKColor[3];
        public readonly SKColor[] Colors4 = new SKColor[4];
        public readonly SKColor[] Colors5 = new SKColor[5];
        public readonly SKColor[] Colors6 = new SKColor[6];
        public readonly float[] Stops3Dyn = new float[3];
    }

    private sealed class AfterburnerSceneOp(
        Rect bounds,
        float trackWidth,
        int stepCount,
        float baseThumbX,
        float baseThumbY,
        float thumbRadius,
        float fillWidth,
        float intensity,
        float dragBoost,
        float shockwave,
        float ignitionKick,
        float overdrag,
        float time,
        bool isDark,
        SKColor accentLight,
        SKColor accentColor,
        ThumbDynamics dynamics,
        AfterburnerParticle[]? rentedParticles,
        int particleCount,
        bool warmup = false) : ICustomDrawOperation
    {
        private static readonly SKColor SkTrackLightFill = new(0x78, 0x7C, 0x88, 0x2B);
        private static readonly SKColor SkTrackLightBorder = new(0x0F, 0x17, 0x2A, 0x16);
        private static readonly SKColor SkTrackDarkFill = new(0xFF, 0xFF, 0xFF, 0x1E);
        private static readonly SKColor SkTrackDarkBorder = new(0xFF, 0xFF, 0xFF, 0x18);
        private static readonly SKColor SkTickLightRest = new(0x0F, 0x17, 0x2A, 0x45);
        private static readonly SKColor SkTickDarkRest = new(0xFF, 0xFF, 0xFF, 0x48);
        private static readonly SKColor SkThumbBorderLight = new(0x0F, 0x17, 0x2A, 0x26);
        private static readonly SKColor SkThumbBorderDark = new(0x00, 0x00, 0x00, 0x38);
        private static readonly SKColor SkShadowOuter = new(0x00, 0x00, 0x00, 0x16);
        private static readonly SKColor SkShadowInner = new(0x00, 0x00, 0x00, 0x22);

        private AfterburnerParticle[]? _rentedParticles = rentedParticles;

        public Rect Bounds => bounds;
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) =>
            !warmup
            && p.X >= -4.0
            && p.X <= trackWidth + 4.0
            && p.Y >= 0.0
            && p.Y <= TrackAreaHeight;

        public void Dispose()
        {
            var rented = Interlocked.Exchange(ref _rentedParticles, null);
            if (rented is not null)
            {
                ArrayPool<AfterburnerParticle>.Shared.Return(rented);
            }
        }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;
            var s = SkiaScratch.Current;
            var fillPaint = s.FillPaint;
            var strokePaint = s.StrokePaint;
            var path = s.Path;

            var trackTop = (float)TrackTop;
            var trackHeight = (float)TrackHeight;
            var trackRadius = trackHeight * 0.5f;
            var jetBlend = isDark ? SKBlendMode.Plus : SKBlendMode.SrcOver;

            var drawThumbX = baseThumbX + dynamics.OffsetX;
            var drawThumbY = baseThumbY + dynamics.OffsetY;
            // Jet nozzle tracks 65% of the thumb tremor so the exhaust visibly rattles with the engine.
            var jetOriginX = baseThumbX + dynamics.OffsetX * 0.65f;
            var jetOriginY = baseThumbY + dynamics.OffsetY * 0.65f;

            // 0. Soft rainbow back-glow behind track (analytical Gaussian RRect shader in Skia GPU)
            if (intensity > 0.01f)
            {
                var tailLen = MathF.Min(fillWidth * 0.78f, 220f + dragBoost * 45f);
                var x0 = MathF.Max(0f, baseThumbX - tailLen);
                var x1 = drawThumbX + 10f;
                var alpha = (isDark ? 0.38 : 0.26) * intensity;
                var shift = time * 110.0;

                s.Colors5[0] = HslToSkColor(shift + 270, 95, 58, 0.0);
                s.Colors5[1] = HslToSkColor(shift + 220, 95, 58, alpha * 0.65);
                s.Colors5[2] = HslToSkColor(shift + 135, 95, 52, alpha * 0.80);
                s.Colors5[3] = HslToSkColor(shift + 45, 100, 56, alpha);
                s.Colors5[4] = HslToSkColor(shift, 100, 58, alpha * 0.90);

                using var bgShader = SKShader.CreateLinearGradient(
                    new SKPoint(x0, baseThumbY),
                    new SKPoint(x1, baseThumbY),
                    s.Colors5,
                    Stops5BackGlow,
                    SKShaderTileMode.Clamp);

                fillPaint.BlendMode = SKBlendMode.SrcOver;
                fillPaint.Shader = bgShader;
                fillPaint.MaskFilter = BackGlowBlur;
                var bgRect = new SKRect(x0, trackTop - 2f, x1 + 2f, trackTop + trackHeight + 2f);
                canvas.DrawRoundRect(bgRect, trackRadius + 2f, trackRadius + 2f, fillPaint);
                fillPaint.Shader = null;
                fillPaint.MaskFilter = null;
            }

            // 1. Pill groove track
            var trackRect = new SKRect(0f, trackTop, trackWidth, trackTop + trackHeight);
            fillPaint.BlendMode = SKBlendMode.SrcOver;
            fillPaint.Color = isDark ? SkTrackDarkFill : SkTrackLightFill;
            canvas.DrawRoundRect(trackRect, trackRadius, trackRadius, fillPaint);

            strokePaint.BlendMode = SKBlendMode.SrcOver;
            strokePaint.StrokeCap = SKStrokeCap.Butt;
            strokePaint.StrokeWidth = 1f;
            strokePaint.Color = isDark ? SkTrackDarkBorder : SkTrackLightBorder;
            canvas.DrawRoundRect(trackRect, trackRadius, trackRadius, strokePaint);

            // 2. Vibrant active accent fill spanning left cap to thumb center
            var fillRect = new SKRect(0f, trackTop, fillWidth, trackTop + trackHeight);
            s.Colors2[0] = accentLight;
            s.Colors2[1] = accentColor;
            using (var accentShader = SKShader.CreateLinearGradient(
                new SKPoint(0f, baseThumbY),
                new SKPoint(fillWidth, baseThumbY),
                s.Colors2,
                Stops2,
                SKShaderTileMode.Clamp))
            {
                fillPaint.Shader = accentShader;
                canvas.DrawRoundRect(fillRect, trackRadius, trackRadius, fillPaint);
                fillPaint.Shader = null;
            }

            // 2b. Flowing rainbow spectrum fill + sweeping energy shimmer
            if (intensity > 0.01f)
            {
                var shift = time * 175.0;
                var lightness = isDark ? 56.0 : 53.0;
                s.Colors6[0] = HslToSkColor(275.0 - shift, 94, lightness, 0.92 * intensity);
                s.Colors6[1] = HslToSkColor(215.0 - shift, 94, lightness, 0.95 * intensity);
                s.Colors6[2] = HslToSkColor(145.0 - shift, 88, lightness - 4.0, 0.96 * intensity);
                s.Colors6[3] = HslToSkColor(48.0 - shift, 100, lightness + 2.0, 0.98 * intensity);
                s.Colors6[4] = HslToSkColor(18.0 - shift, 100, lightness + 2.0, 1.00 * intensity);
                s.Colors6[5] = HslToSkColor(348.0 - shift, 100, 58.0, 1.00 * intensity);

                using (var rainbowShader = SKShader.CreateLinearGradient(
                    new SKPoint(0f, baseThumbY),
                    new SKPoint(fillWidth, baseThumbY),
                    s.Colors6,
                    Stops6Rainbow,
                    SKShaderTileMode.Clamp))
                {
                    fillPaint.Shader = rainbowShader;
                    canvas.DrawRoundRect(fillRect, trackRadius, trackRadius, fillPaint);
                    fillPaint.Shader = null;
                }

                if (fillWidth > 16f)
                {
                    var shimmerX = warmup
                        ? baseThumbX
                        : (((time * 140f) % (fillWidth + 120f)) - 60f);
                    var shimmerRect = new SKRect(shimmerX - 45f, trackTop, shimmerX + 45f, trackTop + trackHeight);
                    s.Colors3[0] = new SKColor(255, 255, 255, 0);
                    s.Colors3[1] = new SKColor(255, 255, 255, (byte)Math.Clamp((int)(72f * intensity), 0, 255));
                    s.Colors3[2] = new SKColor(255, 255, 255, 0);

                    canvas.Save();
                    var corner = new SKPoint(trackRadius, trackRadius);
                    s.Radii4[0] = corner;
                    s.Radii4[1] = corner;
                    s.Radii4[2] = corner;
                    s.Radii4[3] = corner;
                    s.RoundRect.SetRectRadii(fillRect, s.Radii4);
                    canvas.ClipRoundRect(s.RoundRect, antialias: true);
                    using (var shimmerShader = SKShader.CreateLinearGradient(
                        new SKPoint(shimmerRect.Left, baseThumbY),
                        new SKPoint(shimmerRect.Right, baseThumbY),
                        s.Colors3,
                        Stops3Mid,
                        SKShaderTileMode.Clamp))
                    {
                        fillPaint.Shader = shimmerShader;
                        canvas.DrawRect(shimmerRect, fillPaint);
                        fillPaint.Shader = null;
                    }
                    canvas.Restore();
                }
            }

            // Subtle upper specular highlight inside the active fill
            var sheenWidth = MathF.Max(0f, fillWidth - 8f);
            if (sheenWidth > 2f)
            {
                var sheenAlpha = intensity > 0.01f
                    ? (byte)Math.Clamp((int)((0.22f + intensity * 0.22f) * 255f), 0, 255)
                    : (byte)0x36;
                fillPaint.Color = new SKColor(255, 255, 255, sheenAlpha);
                canvas.DrawRoundRect(new SKRect(4f, trackTop + 1f, 4f + sheenWidth, trackTop + 2.2f), 1f, 1f, fillPaint);
            }

            // 3. Concentric discrete tick dots
            var restTickColor = isDark ? SkTickDarkRest : SkTickLightRest;
            var passedTickAlpha = intensity > 0.01f
                ? (byte)Math.Clamp((int)((0.60f + intensity * 0.28f) * 255f), 0, 255)
                : (byte)0x96;
            var passedTickColor = new SKColor(255, 255, 255, passedTickAlpha);
            var usableWidth = MathF.Max(0f, trackWidth - (float)(EdgePad * 2.0));
            for (var i = 0; i < stepCount; i++)
            {
                var tickX = stepCount == 1
                    ? trackWidth * 0.5f
                    : (float)EdgePad + (i / (float)(stepCount - 1)) * usableWidth;
                fillPaint.Color = tickX <= baseThumbX + 0.5f ? passedTickColor : restTickColor;
                canvas.DrawCircle(tickX, baseThumbY, (float)TickRadius, fillPaint);
            }

            // 4a. Ignition shockwave ring on entering Max
            if (shockwave > 0f && shockwave < 1f)
            {
                var ease = 1f - MathF.Pow(1f - shockwave, 3f);
                var r = 13f + ease * 34f;
                var a = (1.0 - shockwave) * 0.85;
                var h = time * 200.0;

                s.Colors3[0] = HslToSkColor(h, 100, 60, a);
                s.Colors3[1] = HslToSkColor(h + 120, 100, 60, a);
                s.Colors3[2] = HslToSkColor(h + 240, 100, 60, a);

                using var swShader = SKShader.CreateLinearGradient(
                    new SKPoint(drawThumbX - r, drawThumbY),
                    new SKPoint(drawThumbX + r, drawThumbY),
                    s.Colors3,
                    Stops3Mid,
                    SKShaderTileMode.Clamp);
                strokePaint.BlendMode = SKBlendMode.SrcOver;
                strokePaint.StrokeCap = SKStrokeCap.Butt;
                strokePaint.StrokeWidth = (1f - shockwave) * 3.6f + 0.6f;
                strokePaint.Shader = swShader;
                canvas.DrawCircle(drawThumbX, drawThumbY, r, strokePaint);
                strokePaint.Shader = null;
            }

            // 4b. Afterburner plasma exhaust cone, hot inner core & Mach shock diamonds
            if (intensity > 0.01f)
            {
                var boost = 1f + dragBoost * 0.65f + overdrag * 0.45f;
                var pulse = 1f + MathF.Sin(time * 28f) * 0.055f + MathF.Cos(time * 43f) * 0.035f;
                var maxLen = MathF.Max(80f, trackWidth * 0.68f);
                var jetLen = MathF.Min(maxLen, 158f * boost * pulse) * intensity;
                var tipX = jetOriginX - 8f - jetLen;
                var h = time * 200.0;

                // Two-layer analytical plume (soft wide feather + bright main cone) avoids per-frame
                // GPU blur-mask cache misses on the continuously deforming flame path.
                s.Colors5[0] = HslToSkColor(h + 270, 100, 58, 0.0);
                s.Colors5[1] = HslToSkColor(h + 225, 100, 56, 0.24 * intensity);
                s.Colors5[2] = HslToSkColor(h + 150, 96, 52, 0.34 * intensity);
                s.Colors5[3] = HslToSkColor(h + 40, 100, 56, 0.42 * intensity);
                s.Colors5[4] = HslToSkColor(h + 350, 100, 64, 0.48 * intensity);

                using (var featherShader = SKShader.CreateLinearGradient(
                    new SKPoint(tipX - 8f, jetOriginY),
                    new SKPoint(jetOriginX - 2f, jetOriginY),
                    s.Colors5,
                    Stops5Plume,
                    SKShaderTileMode.Clamp))
                {
                    path.Rewind();
                    path.MoveTo(jetOriginX - 2f, jetOriginY - 15.8f);
                    path.QuadTo(jetOriginX - jetLen * 0.44f, jetOriginY - 14.0f, tipX - 8f, jetOriginY);
                    path.QuadTo(jetOriginX - jetLen * 0.44f, jetOriginY + 14.0f, jetOriginX - 2f, jetOriginY + 15.8f);
                    path.Close();

                    fillPaint.BlendMode = jetBlend;
                    fillPaint.Shader = featherShader;
                    canvas.DrawPath(path, fillPaint);
                    fillPaint.Shader = null;
                }

                s.Colors5[0] = HslToSkColor(h + 270, 100, 58, 0.0);
                s.Colors5[1] = HslToSkColor(h + 225, 100, 56, 0.52 * intensity);
                s.Colors5[2] = HslToSkColor(h + 150, 96, 52, 0.72 * intensity);
                s.Colors5[3] = HslToSkColor(h + 40, 100, 56, 0.86 * intensity);
                s.Colors5[4] = HslToSkColor(h + 350, 100, 64, 0.94 * intensity);

                using (var outerShader = SKShader.CreateLinearGradient(
                    new SKPoint(tipX, jetOriginY),
                    new SKPoint(jetOriginX - 4f, jetOriginY),
                    s.Colors5,
                    Stops5Plume,
                    SKShaderTileMode.Clamp))
                {
                    path.Rewind();
                    path.MoveTo(jetOriginX - 4f, jetOriginY - 12.2f);
                    path.QuadTo(jetOriginX - jetLen * 0.42f, jetOriginY - 10.8f, tipX, jetOriginY);
                    path.QuadTo(jetOriginX - jetLen * 0.42f, jetOriginY + 10.8f, jetOriginX - 4f, jetOriginY + 12.2f);
                    path.Close();

                    fillPaint.BlendMode = jetBlend;
                    fillPaint.Shader = outerShader;
                    canvas.DrawPath(path, fillPaint);
                    fillPaint.Shader = null;
                }

                // Crisp inner hot core needle (cyan -> gold -> white)
                var coreLen = jetLen * 0.62f;
                var coreTip = jetOriginX - 8f - coreLen;
                s.Colors4[0] = new SKColor(255, 255, 255, 0);
                s.Colors4[1] = HslToSkColor(195, 100, 74, 0.72 * intensity);
                s.Colors4[2] = HslToSkColor(48, 100, 82, 0.90 * intensity);
                s.Colors4[3] = new SKColor(255, 255, 255, (byte)Math.Clamp((int)(250 * intensity), 0, 255));

                using (var coreShader = SKShader.CreateLinearGradient(
                    new SKPoint(coreTip, jetOriginY),
                    new SKPoint(jetOriginX - 6f, jetOriginY),
                    s.Colors4,
                    Stops4Core,
                    SKShaderTileMode.Clamp))
                {
                    path.Rewind();
                    path.MoveTo(jetOriginX - 6f, jetOriginY - 6.8f);
                    path.QuadTo(jetOriginX - coreLen * 0.45f, jetOriginY - 5.2f, coreTip, jetOriginY);
                    path.QuadTo(jetOriginX - coreLen * 0.45f, jetOriginY + 5.2f, jetOriginX - 6f, jetOriginY + 6.8f);
                    path.Close();

                    fillPaint.BlendMode = jetBlend;
                    fillPaint.Shader = coreShader;
                    canvas.DrawPath(path, fillPaint);
                    fillPaint.Shader = null;
                }

                // Pulsing Mach shock diamonds inside the jet stream
                fillPaint.BlendMode = jetBlend;
                var diamondCount = warmup ? 1 : 4;
                var diamondBase = warmup ? baseThumbX : jetOriginX - 24f;
                for (var d = 0; d < diamondCount; d++)
                {
                    var dx = diamondBase - d * 24f * boost + MathF.Sin(time * 24f + d) * 2.2f;
                    if (!warmup && dx < tipX + 16f) continue;
                    var scale = (1f - d * 0.2f) * intensity;
                    if (scale <= 0.05f) continue;

                    path.Rewind();
                    path.MoveTo(dx + 7f * scale, jetOriginY);
                    path.LineTo(dx, jetOriginY - 4.2f * scale);
                    path.LineTo(dx - 8f * scale, jetOriginY);
                    path.LineTo(dx, jetOriginY + 4.2f * scale);
                    path.Close();

                    fillPaint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)(166 * scale), 0, 255));
                    canvas.DrawPath(path, fillPaint);
                }
                fillPaint.BlendMode = SKBlendMode.SrcOver;
            }

            // 4c. High-velocity rainbow streak sparks
            var particles = _rentedParticles;
            if (particles is not null && particleCount > 0)
            {
                var l = isDark ? 65.0 : 54.0;
                var minAlphaScale = MathF.Max(intensity, 0.35f);
                strokePaint.BlendMode = jetBlend;
                strokePaint.StrokeCap = SKStrokeCap.Round;

                for (var i = 0; i < particleCount; i++)
                {
                    var p = particles[i];
                    var prog = Math.Clamp(p.Life / MathF.Max(0.001f, p.MaxLife), 0f, 1f);
                    var alpha = Math.Sin(prog * Math.PI) * minAlphaScale * 0.95;
                    if (alpha <= 0.01) continue;

                    var r = p.Size * (1f - prog * 0.45f);
                    strokePaint.Color = HslToSkColor(p.Hue, 100, l, alpha);
                    strokePaint.StrokeWidth = MathF.Max(1.2f, r * 0.85f);
                    canvas.DrawLine(p.X, p.Y, p.X - p.Vx * 0.065f, p.Y - p.Vy * 0.065f, strokePaint);
                }
                strokePaint.BlendMode = SKBlendMode.SrcOver;
            }

            // 4d. Soft radial rainbow aura behind the vibrating white thumb
            if (intensity > 0.01f)
            {
                var haloR = thumbRadius + 13f + MathF.Min(4.5f, dynamics.Energy * 1.9f);
                var h = (time * 115.0) % 360.0;
                var alpha = (isDark ? 0.56 : 0.38) * intensity * Math.Min(1.25, 1.0 + ignitionKick * 0.25 + overdrag * 0.2);

                s.Colors3[0] = HslToSkColor(h, 100, 62, alpha);
                s.Colors3[1] = HslToSkColor(h + 90, 96, 58, alpha * 0.45);
                s.Colors3[2] = HslToSkColor(h + 180, 96, 58, 0.0);
                s.Stops3Dyn[0] = Math.Clamp(thumbRadius * 0.7f / haloR, 0.1f, 0.6f);
                s.Stops3Dyn[1] = 0.72f;
                s.Stops3Dyn[2] = 1f;

                using var auraShader = SKShader.CreateRadialGradient(
                    new SKPoint(drawThumbX, drawThumbY),
                    haloR,
                    s.Colors3,
                    s.Stops3Dyn,
                    SKShaderTileMode.Clamp);
                fillPaint.BlendMode = SKBlendMode.SrcOver;
                fillPaint.Shader = auraShader;
                canvas.DrawCircle(drawThumbX, drawThumbY, haloR, fillPaint);
                fillPaint.Shader = null;
            }

            // 5a. Crackling plasma rim micro-arcs orbiting tightly around the supercharged thumb
            if (intensity > 0.35f)
            {
                var arcEnv = Math.Clamp((intensity - 0.35f) / 0.65f, 0f, 1f);
                var arcRadius = warmup ? 4.5f : (thumbRadius + 2.2f + MathF.Min(1.2f, overdrag * 0.9f + ignitionKick * 0.8f));
                var arcRect = new SKRect(
                    drawThumbX - arcRadius,
                    drawThumbY - arcRadius,
                    drawThumbX + arcRadius,
                    drawThumbY + arcRadius);
                strokePaint.BlendMode = jetBlend;
                strokePaint.StrokeCap = SKStrokeCap.Round;
                strokePaint.StrokeWidth = 1.35f + MathF.Min(0.5f, ignitionKick * 0.4f + overdrag * 0.3f);

                for (var a = 0; a < 3; a++)
                {
                    var speed = a == 0 ? 290f : a == 1 ? -370f : 460f;
                    var phase = a * 127f;
                    var flicker = 0.45f + 0.55f * MathF.Sin(time * (19f + a * 7f) + a * 2.1f);
                    var arcAlpha = arcEnv * flicker * (isDark ? 0.82f : 0.68f) * MathF.Min(1.3f, 0.9f + dragBoost * 0.35f + overdrag * 0.45f + ignitionKick * 0.4f);
                    if (arcAlpha <= 0.05f) continue;

                    var startDeg = (time * speed + phase) % 360f;
                    var sweepDeg = 20f + 16f * MathF.Sin(time * (13f + a * 5f) + a) + ignitionKick * 14f + overdrag * 10f;
                    var arcColor = HslToSkColor(time * 220.0 + a * 115.0, 100, isDark ? 68 : 54, arcAlpha);
                    strokePaint.Color = arcColor;
                    path.Rewind();
                    path.AddArc(arcRect, startDeg, sweepDeg);
                    canvas.DrawPath(path, strokePaint);

                    // Crisp leading spark head skimming along the orbiting rim arc
                    var headRad = (startDeg + (speed >= 0 ? sweepDeg : 0f)) * (MathF.PI / 180f);
                    fillPaint.BlendMode = jetBlend;
                    fillPaint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)(arcAlpha * 235f), 0, 255));
                    canvas.DrawCircle(
                        drawThumbX + MathF.Cos(headRad) * arcRadius,
                        drawThumbY + MathF.Sin(headRad) * arcRadius,
                        1.15f + MathF.Min(0.45f, ignitionKick * 0.35f),
                        fillPaint);
                }
                strokePaint.BlendMode = SKBlendMode.SrcOver;
                fillPaint.BlendMode = SKBlendMode.SrcOver;
            }

            // 5b. Parallax drop shadows (track 52% of thumb tremor for tangible elevated vibration depth)
            var shadowX = baseThumbX + dynamics.OffsetX * 0.52f;
            var shadowY = baseThumbY + dynamics.OffsetY * 0.52f;
            var liftBias = MathF.Min(0.7f, dynamics.Energy * 0.35f);
            fillPaint.BlendMode = SKBlendMode.SrcOver;
            fillPaint.Color = SkShadowOuter;
            canvas.DrawOval(
                shadowX,
                shadowY + 2.2f + liftBias,
                (thumbRadius + 1.0f) * dynamics.ScaleX,
                (thumbRadius + 1.0f) * dynamics.ScaleY,
                fillPaint);
            fillPaint.Color = SkShadowInner;
            canvas.DrawOval(
                shadowX,
                shadowY + 1.0f + liftBias * 0.5f,
                (thumbRadius + 0.3f) * dynamics.ScaleX,
                (thumbRadius + 0.3f) * dynamics.ScaleY,
                fillPaint);

            // 5c. Elevated tactile white orb with elastic squash-stretch, micro-tilt, living star core & sweep rim
            canvas.Save();
            canvas.Translate(drawThumbX, drawThumbY);
            if (MathF.Abs(dynamics.TiltDegrees) > 0.01f)
            {
                canvas.RotateDegrees(dynamics.TiltDegrees);
            }
            if (MathF.Abs(dynamics.ScaleX - 1f) > 0.0005f || MathF.Abs(dynamics.ScaleY - 1f) > 0.0005f)
            {
                canvas.Scale(dynamics.ScaleX, dynamics.ScaleY);
            }

            // Pure opaque white sphere body
            fillPaint.Color = SKColors.White;
            canvas.DrawCircle(0f, 0f, thumbRadius, fillPaint);

            // Clipped interior surface effects
            var innerR = thumbRadius - 0.5f;
            var innerRect = new SKRect(-innerR, -innerR, innerR, innerR);
            canvas.Save();
            s.RoundRect.SetOval(innerRect);
            canvas.ClipRoundRect(s.RoundRect, antialias: true);

            // Rear exhaust flame bounce reflection entering from the left side of the orb
            if (intensity > 0.08f)
            {
                var reflHue = (time * 130.0 + 30.0) % 360.0;
                var reflAlpha = Math.Min(0.46, (0.32 + dragBoost * 0.07 + overdrag * 0.09) * intensity);
                s.Colors2[0] = HslToSkColor(reflHue, 100, 62, reflAlpha);
                s.Colors2[1] = HslToSkColor(reflHue + 45.0, 100, 62, 0.0);
                using var reflShader = SKShader.CreateRadialGradient(
                    new SKPoint(-thumbRadius * 0.84f, 0f),
                    thumbRadius * 1.35f,
                    s.Colors2,
                    Stops2,
                    SKShaderTileMode.Clamp);
                fillPaint.Shader = reflShader;
                canvas.DrawRect(innerRect, fillPaint);
                fillPaint.Shader = null;
            }

            // Living kinetic core: faint inner pressure ring + rotating 4-point prismatic star glint
            if (intensity > 0.35f)
            {
                var coreEnv = Math.Clamp((intensity - 0.35f) / 0.65f, 0f, 1f);
                var starHue = (time * 175.0 + 195.0) % 360.0;

                // Delicate breathing concentric energy ring inside the white orb
                var ringR = thumbRadius * (0.60f + MathF.Sin(time * 26f) * 0.045f + ignitionKick * 0.09f);
                strokePaint.BlendMode = SKBlendMode.SrcOver;
                strokePaint.StrokeCap = SKStrokeCap.Butt;
                strokePaint.StrokeWidth = 0.9f;
                strokePaint.Color = HslToSkColor(starHue + 50.0, 96, 62, 0.16 * coreEnv * (1.0 + ignitionKick * 0.7 + overdrag * 0.5));
                canvas.DrawCircle(0f, 0f, ringR, strokePaint);

                // Playful 4-point prismatic spark star right in the heart of the pressurized orb
                var starR = (4.2f + MathF.Sin(time * 22f) * 0.55f + ignitionKick * 1.9f + overdrag * 1.15f) * coreEnv;
                var starInner = starR * 0.30f;
                var starAngle = (time * 95f + dragBoost * 45f) * (MathF.PI / 180f);
                var coreAlpha = Math.Clamp(coreEnv * (0.52 + ignitionKick * 0.24 + overdrag * 0.20), 0.0, 0.84);

                s.Colors3[0] = HslToSkColor(starHue, 100, 72, coreAlpha);
                s.Colors3[1] = HslToSkColor(starHue + 95.0, 100, 62, coreAlpha * 0.72);
                s.Colors3[2] = HslToSkColor(starHue + 190.0, 100, 58, 0.0);

                path.Rewind();
                for (var pt = 0; pt < 8; pt++)
                {
                    var ang = starAngle + pt * (MathF.PI * 0.25f);
                    var rad = (pt & 1) == 0 ? starR : starInner;
                    var px = MathF.Cos(ang) * rad;
                    var py = MathF.Sin(ang) * rad;
                    if (pt == 0) path.MoveTo(px, py);
                    else path.LineTo(px, py);
                }
                path.Close();

                using var starShader = SKShader.CreateRadialGradient(
                    SKPoint.Empty,
                    MathF.Max(1f, starR),
                    s.Colors3,
                    Stops3Mid,
                    SKShaderTileMode.Clamp);
                fillPaint.Shader = starShader;
                canvas.DrawPath(path, fillPaint);
                fillPaint.Shader = null;

                // Bright pinpoint spark nucleus at the center of the 4-point star
                fillPaint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp((int)(coreAlpha * 255.0), 0, 255));
                canvas.DrawCircle(0f, 0f, MathF.Max(0.9f, starInner * 0.82f), fillPaint);
            }

            // Whisper-subtle 3D spherical shading (bottom-right depth + opposite-parallax top-left gloss)
            var shadeX = thumbRadius * 0.32f - dynamics.OffsetX * 0.25f;
            var shadeY = thumbRadius * 0.36f - dynamics.OffsetY * 0.25f;
            s.Colors2[0] = new SKColor(150, 170, 210, 0x20);
            s.Colors2[1] = new SKColor(150, 170, 210, 0x00);
            using (var shadeShader = SKShader.CreateRadialGradient(
                new SKPoint(shadeX, shadeY),
                thumbRadius * 0.95f,
                s.Colors2,
                Stops2,
                SKShaderTileMode.Clamp))
            {
                fillPaint.Shader = shadeShader;
                canvas.DrawRect(innerRect, fillPaint);
                fillPaint.Shader = null;
            }

            var specX = -thumbRadius * 0.26f - dynamics.OffsetX * 0.32f;
            var specY = -thumbRadius * 0.34f - dynamics.OffsetY * 0.32f;
            s.Colors2[0] = new SKColor(255, 255, 255, 0xE6);
            s.Colors2[1] = new SKColor(255, 255, 255, 0x00);
            using (var specShader = SKShader.CreateRadialGradient(
                new SKPoint(specX, specY),
                thumbRadius * 0.55f,
                s.Colors2,
                Stops2,
                SKShaderTileMode.Clamp))
            {
                fillPaint.Shader = specShader;
                canvas.DrawCircle(specX, specY, thumbRadius * 0.55f, fillPaint);
                fillPaint.Shader = null;
            }

            canvas.Restore(); // End interior orb clip

            // 5d. Spinning seamless prismatic sweep-gradient rim around the orb
            if (intensity > 0.2f)
            {
                var rimSpin = (float)((time * 165.0 + dragBoost * 50.0) % 360.0);
                var rimAlpha = Math.Clamp(0.72 * intensity + ignitionKick * 0.18 + overdrag * 0.15, 0.0, 0.96);
                s.Colors5[0] = HslToSkColor(0.0, 98, 60, rimAlpha);
                s.Colors5[1] = HslToSkColor(90.0, 95, 54, rimAlpha * 0.88);
                s.Colors5[2] = HslToSkColor(180.0, 98, 56, rimAlpha);
                s.Colors5[3] = HslToSkColor(270.0, 98, 62, rimAlpha * 0.92);
                s.Colors5[4] = s.Colors5[0];

                using var rimShader = SKShader.CreateSweepGradient(
                    SKPoint.Empty,
                    s.Colors5,
                    Stops5Sweep,
                    SKMatrix.CreateRotationDegrees(rimSpin));
                strokePaint.BlendMode = SKBlendMode.SrcOver;
                strokePaint.StrokeCap = SKStrokeCap.Butt;
                strokePaint.StrokeWidth = 1.45f + MathF.Min(0.45f, overdrag * 0.35f + ignitionKick * 0.30f);
                strokePaint.Shader = rimShader;
                canvas.DrawCircle(0f, 0f, thumbRadius, strokePaint);
                strokePaint.Shader = null;
            }
            else
            {
                strokePaint.BlendMode = SKBlendMode.SrcOver;
                strokePaint.StrokeCap = SKStrokeCap.Butt;
                strokePaint.StrokeWidth = 0.8f;
                strokePaint.Color = isDark ? SkThumbBorderDark : SkThumbBorderLight;
                canvas.DrawCircle(0f, 0f, thumbRadius, strokePaint);
            }

            canvas.Restore(); // End thumb transform
        }
    }
}
