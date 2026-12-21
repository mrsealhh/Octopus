using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using Octopus.App.Appearance.Overlays;
using Component = AwAUI.UI.Component;

namespace Octopus.App.Onboarding;

/// <summary>
/// Fullscreen animated ambient backdrop for <see cref="AwOnboardingView"/>:
/// <list type="bullet">
/// <item>Stage 0 (Welcome): silky GPU-drawn smoky ink-fluid currents + dual-tone warm coral / cool indigo aurora +
/// interactive cursor wake swirls (zero <c>Bitmap</c> pixel-copy allocations, zero GC pressure).</item>
/// <item>Steps 1..5 (Wizard): subtle dual-tone radial aurora veil layered cleanly over
/// <see cref="AwA.Arc.Special.DotGrid"/>.</item>
/// </list>
/// Runs on AwAUI's native frame clock and stops automatically under reduced motion or unmount.
/// </summary>
public sealed class AwOnboardingBackdrop : Component
{
    private const int TrailCapacity = 24;

    private struct FluidTrailNode
    {
        public float X;
        public float Y;
        public float Vx;
        public float Vy;
        public float Age;
        public float MaxAge;
        public float BaseRadius;
        public bool IsWarm;
        public bool Active;
    }

    private readonly Action<DrawingSurfacePaintContext> _draw;
    private readonly FluidTrailNode[] _trails = new FluidTrailNode[TrailCapacity];
    private int _trailCursor;
    private float _lastPointerX;
    private float _lastPointerY;
    private bool _hasLastPointer;
    private float _elapsed;
    private float _lastSimElapsed;
    private int _paintVersion;

    public AwOnboardingBackdrop()
    {
        _draw = DrawCore;
    }

    private MotionHandle ElapsedMotion => __GetMotionHandle(0, 1);

    protected override void __WriteMotionSlotField(int slot, float value)
    {
        if (slot == 0)
        {
            _elapsed = value;
            StepTrails(value);
            return;
        }

        base.__WriteMotionSlotField(slot, value);
    }

    protected override float __ReadMotionSlotField(int slot) =>
        slot == 0 ? _elapsed : base.__ReadMotionSlotField(slot);

    public bool IsWelcomeMode { get; set; } = true;

    public bool IsDarkTheme { get; set; } = true;

    public bool ReduceMotion { get; set; }

    public Action<AwOnboardingBackdrop>? OnReady { get; set; }

    /// <summary>Injects an interactive pointer fluid swirl at the given stage-relative coordinates.</summary>
    public void PushPointerSwirl(float x, float y)
    {
        if (!IsWelcomeMode || !NeedsAnimation())
        {
            return;
        }

        var dx = _hasLastPointer ? (x - _lastPointerX) : 0f;
        var dy = _hasLastPointer ? (y - _lastPointerY) : 0f;
        var distSq = dx * dx + dy * dy;
        if (_hasLastPointer && distSq < 36f)
        {
            return;
        }

        _lastPointerX = x;
        _lastPointerY = y;
        _hasLastPointer = true;

        var speed = MathF.Min(MathF.Sqrt(distSq), 80f);
        var inv = speed > 0.01f ? (1f / speed) : 0f;
        ref var slot = ref _trails[_trailCursor];
        _trailCursor = (_trailCursor + 1) % TrailCapacity;
        slot = new FluidTrailNode
        {
            X = x,
            Y = y,
            Vx = dx * inv * MathF.Min(speed * 1.4f, 55f),
            Vy = dy * inv * MathF.Min(speed * 1.4f, 55f),
            Age = 0f,
            MaxAge = 1.65f,
            BaseRadius = 96f + MathF.Min(speed * 1.5f, 72f),
            IsWarm = (_trailCursor & 1) == 0,
            Active = true,
        };
        _paintVersion++;
    }

    protected override void OnMount()
    {
        _lastSimElapsed = _elapsed;
        OnReady?.Invoke(this);
        SyncMotion();
    }

    protected override void OnUnmount()
    {
        ElapsedMotion.Stop();
        ClearTrails();
    }

    protected override bool PropsEqual(Component other) =>
        other is AwOnboardingBackdrop o
        && o.IsWelcomeMode == IsWelcomeMode
        && o.IsDarkTheme == IsDarkTheme
        && o.ReduceMotion == ReduceMotion;

    protected override void AdoptProps(Component other)
    {
        var next = (AwOnboardingBackdrop)other;
        var changed = IsWelcomeMode != next.IsWelcomeMode
            || IsDarkTheme != next.IsDarkTheme
            || ReduceMotion != next.ReduceMotion;
        IsWelcomeMode = next.IsWelcomeMode;
        IsDarkTheme = next.IsDarkTheme;
        ReduceMotion = next.ReduceMotion;
        OnReady = next.OnReady;
        if (changed && IsMounted)
        {
            if (!IsWelcomeMode)
            {
                ClearTrails();
            }

            _paintVersion++;
            SyncMotion();
            Invalidate();
        }
    }

    private bool NeedsAnimation() =>
        IsMounted && IsWelcomeMode && !ReduceMotion && !AwThemeEffectsState.Current.IsReduceMotionEnabled;

    private void SyncMotion()
    {
        if (!NeedsAnimation())
        {
            ElapsedMotion.Stop();
            return;
        }

        if (!ElapsedMotion.IsAnimating)
        {
            StartNextCycle();
        }
    }

    private void StartNextCycle()
    {
        if (!NeedsAnimation())
        {
            return;
        }

        ElapsedMotion.TweenTo(ElapsedMotion.Peek() + 24f, 24f, StartNextCycle);
    }

    private void ClearTrails()
    {
        Array.Clear(_trails, 0, _trails.Length);
        _hasLastPointer = false;
    }

    private void StepTrails(float currentElapsed)
    {
        var dt = Math.Clamp(currentElapsed - _lastSimElapsed, 0f, 0.08f);
        _lastSimElapsed = currentElapsed;
        if (dt <= 0f)
        {
            return;
        }

        for (var i = 0; i < _trails.Length; i++)
        {
            ref var node = ref _trails[i];
            if (!node.Active)
            {
                continue;
            }

            node.Age += dt;
            if (node.Age >= node.MaxAge)
            {
                node.Active = false;
                continue;
            }

            // Gentle fluid curl & viscous damping
            var curlAngle = MathF.Sin((node.X * 0.008f) + currentElapsed * 0.9f) * 0.65f;
            var cos = MathF.Cos(curlAngle * dt);
            var sin = MathF.Sin(curlAngle * dt);
            var nvx = node.Vx * cos - node.Vy * sin;
            var nvy = node.Vx * sin + node.Vy * cos;
            var damp = MathF.Pow(0.28f, dt);
            node.Vx = nvx * damp;
            node.Vy = nvy * damp;
            node.X += node.Vx * dt;
            node.Y += node.Vy * dt - 8f * dt;
        }
    }

    protected override Node Build()
    {
        var tBucket = NeedsAnimation() ? (int)MathF.Floor(_elapsed * 30f) : 0;
        var paintVersion = HashCode.Combine(IsWelcomeMode, IsDarkTheme, ReduceMotion, _paintVersion, tBucket);
        var surface = new DrawingSurface(_draw)
        {
            PaintVersion = paintVersion,
            AlwaysRepaint = NeedsAnimation(),
            ClipToBounds = true,
            Class = "octo-onb-backdrop-surface",
        };
        surface.Attributes["data-slot"] = IsWelcomeMode ? "onboarding-backdrop-fluid" : "onboarding-aurora-wizard";
        surface.Attributes["aria-hidden"] = "true";
        return surface;
    }

    private void DrawCore(DrawingSurfacePaintContext ctx)
    {
        var box = ctx.ContentBox;
        var w = box.Width;
        var h = box.Height;
        if (w <= 4f || h <= 4f)
        {
            return;
        }

        var dc = ctx.DrawingContext;
        var isWelcome = IsWelcomeMode;
        var isDark = IsDarkTheme;
        var maxDim = MathF.Max(w, h);
        var t = (double)_elapsed;

        if (isWelcome)
        {
            DrawSmokyInkFluid(dc, box, w, h, maxDim, isDark, t);
        }

        // Dual-tone radial aurora matching Avalonia OctopusOnboardingAuroraOrange + AuroraBlue
        var driftX = isWelcome ? (float)(Math.Sin(t * 0.32) * w * 0.022) : 0f;
        var driftY = isWelcome ? (float)(Math.Cos(t * 0.25) * h * 0.018) : 0f;
        var orangeAlpha = (byte)(isDark ? (isWelcome ? 36 : 24) : (isWelcome ? 28 : 20));
        var blueAlpha = (byte)(isDark ? (isWelcome ? 30 : 22) : (isWelcome ? 24 : 18));

        DrawRadialGlow(
            dc,
            box,
            new Point(box.X + w * 0.74f + driftX, box.Y + h * 0.42f + driftY),
            maxDim * (isWelcome ? 0.48f : 0.42f),
            Color.FromRgba(0xFF, 0x7A, 0x38, orangeAlpha));

        DrawRadialGlow(
            dc,
            box,
            new Point(box.X + w * 0.18f - driftX, box.Y + h * 0.24f - driftY),
            maxDim * (isWelcome ? 0.46f : 0.40f),
            Color.FromRgba(0x52, 0x7E, 0xFF, blueAlpha));
    }

    private void DrawSmokyInkFluid(DrawingContext dc, Rect box, float w, float h, float maxDim, bool isDark, double t)
    {
        // 7 smoothly drifting smoky fluid plumes creating living InkFluid ambiance across the dark obsidian canvas
        var smokeR = isDark ? (byte)168 : (byte)92;
        var smokeG = isDark ? (byte)184 : (byte)112;
        var smokeB = isDark ? (byte)214 : (byte)146;
        var smokeBaseAlpha = isDark ? 20f : 16f;

        // Rising central-bottom misty plume (signature LobeHub/Avalonia InkFluid silhouette)
        var p1x = box.X + w * (0.48f + 0.09f * (float)Math.Sin(t * 0.27));
        var p1y = box.Y + h * (0.78f + 0.06f * (float)Math.Cos(t * 0.21));
        DrawRadialGlow(dc, box, new Point(p1x, p1y), maxDim * 0.36f, Color.FromRgba(smokeR, smokeG, smokeB, (byte)(smokeBaseAlpha * 1.15f)));

        var p2x = box.X + w * (0.34f + 0.11f * (float)Math.Cos(t * 0.23 + 1.1));
        var p2y = box.Y + h * (0.58f + 0.09f * (float)Math.Sin(t * 0.19 + 0.6));
        DrawRadialGlow(dc, box, new Point(p2x, p2y), maxDim * 0.30f, Color.FromRgba(0x7C, 0x9E, 0xFF, (byte)(isDark ? 19 : 15)));

        var p3x = box.X + w * (0.64f + 0.08f * (float)Math.Sin(t * 0.31 + 2.4));
        var p3y = box.Y + h * (0.66f + 0.08f * (float)Math.Cos(t * 0.24 + 1.7));
        DrawRadialGlow(dc, box, new Point(p3x, p3y), maxDim * 0.32f, Color.FromRgba(0xFF, 0x8A, 0x4C, (byte)(isDark ? 22 : 16)));

        var p4x = box.X + w * (0.20f + 0.07f * (float)Math.Sin(t * 0.18 + 3.5));
        var p4y = box.Y + h * (0.84f + 0.05f * (float)Math.Cos(t * 0.26 + 0.9));
        DrawRadialGlow(dc, box, new Point(p4x, p4y), maxDim * 0.28f, Color.FromRgba(smokeR, smokeG, smokeB, (byte)(smokeBaseAlpha * 0.95f)));

        var p5x = box.X + w * (0.82f + 0.06f * (float)Math.Cos(t * 0.20 + 4.1));
        var p5y = box.Y + h * (0.22f + 0.07f * (float)Math.Sin(t * 0.29 + 2.0));
        DrawRadialGlow(dc, box, new Point(p5x, p5y), maxDim * 0.26f, Color.FromRgba(0xFF, 0x7A, 0x38, (byte)(isDark ? 18 : 14)));

        var p6x = box.X + w * (0.52f + 0.12f * (float)Math.Cos(t * 0.16 + 0.4));
        var p6y = box.Y + h * (0.26f + 0.08f * (float)Math.Sin(t * 0.22 + 3.1));
        DrawRadialGlow(dc, box, new Point(p6x, p6y), maxDim * 0.25f, Color.FromRgba(smokeR, smokeG, smokeB, (byte)(smokeBaseAlpha * 0.85f)));

        // Interactive cursor fluid wake trails
        for (var i = 0; i < _trails.Length; i++)
        {
            ref readonly var node = ref _trails[i];
            if (!node.Active)
            {
                continue;
            }

            var life = node.Age / node.MaxAge;
            var fade = (1f - life) * (1f - life);
            var radius = node.BaseRadius * (0.72f + life * 0.85f);
            var peak = (byte)Math.Clamp((int)MathF.Round((isDark ? 34f : 26f) * fade), 1, 44);
            var tint = node.IsWarm
                ? Color.FromRgba(0xFF, 0x86, 0x48, peak)
                : Color.FromRgba(0x6E, 0x98, 0xFF, peak);
            DrawRadialGlow(dc, box, new Point(box.X + node.X, box.Y + node.Y), radius, tint);
        }
    }

    private static void DrawRadialGlow(DrawingContext dc, Rect bounds, Point center, float radius, Color peakColor)
    {
        if (peakColor.A == 0 || radius <= 1f)
        {
            return;
        }

        ReadOnlySpan<GradientStop> stops =
        [
            new GradientStop(0f, peakColor),
            new GradientStop(0.48f, peakColor.WithAlpha(peakColor.A * 0.34f)),
            new GradientStop(1f, peakColor.WithAlpha(0f)),
        ];
        var brush = new RadialGradientBrush(center, radius, stops, SpreadMode.Pad, null);
        dc.FillRect(bounds, new Paint(brush));
    }
}
