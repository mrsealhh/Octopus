using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using Octopus.Plugins.Themes;
using SkiaSharp;
using TKCode.Arc;

namespace Octopus.App.Appearance;

/// <summary>
/// Renders declarative winter snowfall, an undulating top-edge snowdrift cap, and inner corner frost crystals
/// around a composer input card (<see cref="ComposerSnowEffect"/>).
/// Does zero work and allocates no timer when no active theme or plugin override enables <c>effects.composerSnow</c>.
/// </summary>
public sealed class ThemeSnowOverlay : Control
{
    private const int MaxParticles = 72;

    public static readonly StyledProperty<bool> IsAgentWorkingProperty =
        AvaloniaProperty.Register<ThemeSnowOverlay, bool>(nameof(IsAgentWorking));

    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<ThemeSnowOverlay, double>(nameof(CornerRadius), defaultValue: 10.0);

    private readonly List<Visual> _ancestors = [];
    private readonly SnowParticle[] _particles = CreateInitialParticles();
    private DispatcherTimer? _timer;
    private Window? _window;
    private bool _attached;
    private ComposerSnowEffect? _effect;
    private double _elapsedSeconds;
    private long _lastTick;
    private GeometryCacheHandle? _geometryCache;
    private StaticLayerHandle? _staticLayerCache;

    static ThemeSnowOverlay()
    {
        AffectsRender<ThemeSnowOverlay>(CornerRadiusProperty);
    }

    public ThemeSnowOverlay()
    {
        IsHitTestVisible = false;
        ClipToBounds = false;
    }

    public bool IsAgentWorking
    {
        get => GetValue(IsAgentWorkingProperty);
        set => SetValue(IsAgentWorkingProperty, value);
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    internal bool IsTimerRunning => _timer?.IsEnabled == true;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        PluginThemes.ActiveEffectsChanged += OnEffectsChanged;
        _window = TopLevel.GetTopLevel(this) as Window;
        _window?.PropertyChanged += OnWindowChanged;
        Reload();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _effect = null;
        PluginThemes.ActiveEffectsChanged -= OnEffectsChanged;
        DetachAncestors();
        _window?.PropertyChanged -= OnWindowChanged;
        _window = null;
        StopTimer();
        ReleaseStaticLayerCache();
        ReleaseGeometryCache();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == BoundsProperty)
        {
            UpdateTimer();
        }
    }

    private void AttachAncestorsIfNeeded()
    {
        if (_ancestors.Count > 0 || !_attached || _effect is null) return;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _ancestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorChanged;
        }
    }

    private void DetachAncestors()
    {
        if (_ancestors.Count == 0) return;
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged -= OnAncestorChanged;
        _ancestors.Clear();
    }

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) Dispatcher.UIThread.Post(UpdateTimer, DispatcherPriority.Render);
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.IsActiveProperty || e.Property == Window.WindowStateProperty) UpdateTimer();
    }

    private void OnEffectsChanged(object? sender, EventArgs e)
    {
        var next = ResolveActiveEffect();
        if (Equals(next, _effect))
        {
            UpdateTimer();
            InvalidateVisual();
            return;
        }
        Reload();
    }

    private static ComposerSnowEffect? ResolveActiveEffect()
    {
        var snow = PluginThemes.CurrentEffects?.ComposerSnow;
        return snow is { Enabled: true } && ClampOpacity(snow.Opacity) > 0.005 ? snow : null;
    }

    private void Reload()
    {
        _effect = ResolveActiveEffect();
        if (_attached && _effect is not null)
        {
            AttachAncestorsIfNeeded();
        }
        else
        {
            DetachAncestors();
            ReleaseStaticLayerCache();
            ReleaseGeometryCache();
        }
        UpdateTimer();
        InvalidateVisual();
    }

    private void ReleaseGeometryCache()
    {
        _geometryCache?.Release();
        _geometryCache = null;
    }

    private void ReleaseStaticLayerCache()
    {
        _staticLayerCache?.Release();
        _staticLayerCache = null;
    }

    private bool NeedsAnimation() =>
        _attached
        && IsEffectivelyVisible
        && Bounds.Width >= 24
        && Bounds.Height >= 20
        && _window?.WindowState != WindowState.Minimized
        && _window?.IsActive != false
        && !PluginThemes.IsReduceMotionEnabled
        && _effect is { Enabled: true } effect
        && ClampOpacity(effect.Opacity) > 0.005
        && ClampDensity(effect.Density) > 0.005
        && ClampFallSpeed(effect.FallSpeed) > 0.005;

    private void UpdateTimer()
    {
        if (!NeedsAnimation())
        {
            StopTimer();
            return;
        }
        var interval = TimeSpan.FromMilliseconds(33);
        if (_timer is null)
        {
            _lastTick = Stopwatch.GetTimestamp();
            _timer = new DispatcherTimer(interval, DispatcherPriority.Render, OnTick);
            _timer.Start();
        }
        else if (_timer.Interval != interval)
        {
            _timer.Interval = interval;
        }
    }

    private void StopTimer()
    {
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _timer = null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        UpdateTimer();
        if (_timer is null || _effect is not { } effect) return;

        var now = Stopwatch.GetTimestamp();
        var dt = Math.Clamp(Stopwatch.GetElapsedTime(_lastTick, now).TotalSeconds, 0.004, 0.12);
        _lastTick = now;
        _elapsedSeconds += dt;

        var w = Math.Max(160.0, double.IsFinite(Bounds.Width) ? Bounds.Width : 160.0);
        var sky = ClampSkyHeight(effect.SkyHeight);
        var speedMul = ClampFallSpeed(effect.FallSpeed) * (IsAgentWorking ? 1.16 : 1.0);
        var windPxPerSec = ClampWind(effect.Wind) * 28.0;
        var activeCount = ComputeActiveParticleCount(effect.Density, w);

        for (var i = 0; i < activeCount; i++)
        {
            ref var p = ref _particles[i];
            p.V += (p.Speed * speedMul * dt) / sky;
            if (p.V >= 1.0)
            {
                p.V -= Math.Floor(p.V);
                p.U = (p.U + 0.3719 + (i * 0.0731)) % 1.0;
            }
            p.U += (windPxPerSec * (0.42 + 0.58 * p.DepthFactor) * dt) / w;
            if (p.U < 0) p.U += 1.0;
            else if (p.U >= 1.0) p.U -= 1.0;
        }

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (!_attached) return;
        var effect = _effect;
        if (effect is null || !effect.Enabled) return;

        var opacity = ClampOpacity(effect.Opacity);
        if (opacity <= 0.005) return;

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (!double.IsFinite(w) || !double.IsFinite(h) || w < 24 || h < 20) return;

        var radius = ClampFinite(CornerRadius, 0.0, Math.Min(w, h) * 0.5, 0.0);
        var driftHeight = ClampDriftHeight(effect.DriftHeight);
        var skyHeight = ClampSkyHeight(effect.SkyHeight);
        var frostIntensity = ClampFrostIntensity(effect.FrostIntensity);
        var isDark = ArcTheme.Manager.IsDark;
        var snowBase = ResolveSnowColor(effect, isDark);
        var frostBase = ResolveFrostColor(effect, isDark);

        var geometry = EnsureGeometryCache(w, h, radius, driftHeight, frostIntensity);
        var staticLayer = EnsureStaticLayerCache(geometry, w, h, driftHeight, frostIntensity, opacity, isDark, snowBase, frostBase);

        var activeCount = ComputeActiveParticleCount(effect.Density, w);
        var flakes = BuildFlakeSnapshot(activeCount, w, skyHeight, driftHeight);
        var topExtent = Math.Max(skyHeight, driftHeight + 8.0) + 6.0;
        var drawBounds = new Rect(-4, -topExtent, w + 8, h + topExtent + 6);

        context.Custom(new SnowDrawOperation(drawBounds, isDark, (float)opacity, snowBase, staticLayer, flakes));
    }

    private GeometryCacheHandle EnsureGeometryCache(double width, double height, double radius, double driftHeight, double frostIntensity)
    {
        var key = new GeometryCacheKey(
            (int)Math.Clamp(Math.Round(width * 2), 0, 1_000_000),
            (int)Math.Clamp(Math.Round(height * 2), 0, 1_000_000),
            (int)Math.Clamp(Math.Round(radius * 2), 0, 1_000_000),
            (int)Math.Clamp(Math.Round(driftHeight * 10), 0, 1_000),
            frostIntensity > 0.005);

        if (_geometryCache is not null && _geometryCache.Key == key)
        {
            return _geometryCache;
        }

        ReleaseStaticLayerCache();
        ReleaseGeometryCache();
        _geometryCache = GeometryCacheHandle.Build(key, (float)width, (float)height, (float)radius, (float)driftHeight);
        return _geometryCache;
    }

    private StaticLayerHandle EnsureStaticLayerCache(
        GeometryCacheHandle geometry,
        double width,
        double height,
        double driftHeight,
        double frostIntensity,
        double effectOpacity,
        bool isDark,
        SKColor snowBase,
        SKColor frostBase)
    {
        var key = new StaticLayerCacheKey(
            geometry.Key,
            isDark,
            snowBase,
            frostBase,
            (int)Math.Round(frostIntensity * 1000.0),
            (int)Math.Round(effectOpacity * 255.0));

        if (_staticLayerCache is not null && _staticLayerCache.Key == key)
        {
            return _staticLayerCache;
        }

        ReleaseStaticLayerCache();
        _staticLayerCache = StaticLayerHandle.Build(
            key,
            (float)width,
            (float)height,
            (float)driftHeight,
            (float)frostIntensity,
            (float)effectOpacity,
            isDark,
            snowBase,
            frostBase,
            geometry);
        return _staticLayerCache;
    }

    private SnowFlakeDraw[] BuildFlakeSnapshot(int count, double width, double sky, double drift)
    {
        if (count <= 0) return [];
        var result = new SnowFlakeDraw[count];
        var settleSpan = Math.Max(8.0, drift + 6.0);
        var marginFade = Math.Min(22.0, width * 0.06);

        for (var i = 0; i < count; i++)
        {
            ref readonly var p = ref _particles[i];
            var sway = Math.Sin(_elapsedSeconds * p.SwayFreq + p.Phase) * p.SwayAmp;
            var x = (p.U * width + sway) % width;
            if (x < 0) x += width;

            var y = -sky + p.V * (sky + 1.5);

            // Fade smoothly in at top of sky band and dissolve softly as flakes meet the snowdrift.
            var topAlpha = SmoothStep(0.0, 0.30, p.V);
            var distAboveBase = -y;
            var bottomAlpha = SmoothStep(-1.5, settleSpan, distAboveBase);
            var edgeAlpha = Math.Min(SmoothStep(0.0, marginFade, x), SmoothStep(0.0, marginFade, width - x));
            var alpha = (float)(p.BaseAlpha * topAlpha * bottomAlpha * edgeAlpha);
            result[i] = new SnowFlakeDraw((float)x, (float)y, (float)p.Radius, alpha, p.DepthLayer);
        }
        return result;
    }

    internal static int ComputeActiveParticleCount(double density, double width)
    {
        var clampedDensity = ClampDensity(density);
        if (clampedDensity <= 0.005) return 0;
        var widthScale = ClampFinite(width / 540.0, 0.45, 1.35, 0.45);
        return Math.Clamp((int)Math.Round(MaxParticles * clampedDensity * widthScale), 6, MaxParticles);
    }

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static double ClampDensity(double value) => ClampFinite(value, 0.0, 1.0, 0.0);
    private static double ClampFallSpeed(double value) => ClampFinite(value, 0.0, 3.0, 0.0);
    private static double ClampDriftHeight(double value) => ClampFinite(value, 0.0, 14.0, 0.0);
    private static double ClampSkyHeight(double value) => ClampFinite(value, 24.0, 160.0, 24.0);
    private static double ClampFrostIntensity(double value) => ClampFinite(value, 0.0, 1.0, 0.0);
    private static double ClampWind(double value) => ClampFinite(value, -1.0, 1.0, 0.0);
    private static double ClampOpacity(double value) => ClampFinite(value, 0.0, 1.0, 0.0);

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        if (edge1 <= edge0) return x >= edge1 ? 1.0 : 0.0;
        var t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    private static SnowParticle[] CreateInitialParticles()
    {
        var list = new SnowParticle[MaxParticles];
        var rng = new DeterministicRng(0x5EED_5A01u);
        for (var i = 0; i < MaxParticles; i++)
        {
            var layerRoll = rng.NextDouble();
            byte layer;
            double radius, speed, alpha, swayAmp, depthFactor;
            if (layerRoll < 0.24)
            {
                // Foreground crisp flakes
                layer = 2;
                depthFactor = 1.0;
                radius = 1.35 + rng.NextDouble() * 0.75;
                speed = 24.0 + rng.NextDouble() * 12.0;
                alpha = 0.68 + rng.NextDouble() * 0.27;
                swayAmp = 8.0 + rng.NextDouble() * 8.0;
            }
            else if (layerRoll < 0.64)
            {
                // Midground flakes
                layer = 1;
                depthFactor = 0.62;
                radius = 0.85 + rng.NextDouble() * 0.50;
                speed = 15.0 + rng.NextDouble() * 10.0;
                alpha = 0.40 + rng.NextDouble() * 0.28;
                swayAmp = 5.0 + rng.NextDouble() * 6.0;
            }
            else
            {
                // Distant fine snow dust
                layer = 0;
                depthFactor = 0.30;
                radius = 0.48 + rng.NextDouble() * 0.38;
                speed = 9.0 + rng.NextDouble() * 7.0;
                alpha = 0.18 + rng.NextDouble() * 0.22;
                swayAmp = 3.0 + rng.NextDouble() * 4.0;
            }

            list[i] = new SnowParticle
            {
                U = rng.NextDouble(),
                V = rng.NextDouble(),
                Radius = radius,
                Speed = speed,
                BaseAlpha = alpha,
                SwayAmp = swayAmp,
                SwayFreq = 0.55 + rng.NextDouble() * 1.15,
                Phase = rng.NextDouble() * Math.PI * 2.0,
                DepthFactor = depthFactor,
                DepthLayer = layer,
            };
        }
        return list;
    }

    /// <summary>Direct Skia renderer entry point used by headless unit tests (and optional static-layer replay verification).</summary>
    internal static void RenderToCanvas(
        SKCanvas canvas,
        Rect cardRect,
        double cornerRadius,
        bool isDark,
        ComposerSnowEffect effect,
        GeometryCacheHandle geometry,
        SnowFlakeDraw[] flakes,
        float inheritedOpacity = 1f,
        StaticLayerHandle? staticLayer = null)
    {
        if (!effect.Enabled) return;

        var clampedInherited = (float)ClampFinite(inheritedOpacity, 0.0, 1.0, 1.0);
        var effectOpacity = (float)ClampOpacity(effect.Opacity);
        var masterOpacity = Math.Clamp(effectOpacity * clampedInherited, 0f, 1f);
        if (masterOpacity <= 0.005f) return;

        if (!double.IsFinite(cardRect.Width) || !double.IsFinite(cardRect.Height) || cardRect.Width < 24 || cardRect.Height < 20)
        {
            return;
        }

        var snowBase = ResolveSnowColor(effect, isDark);
        if (staticLayer is not null)
        {
            RenderCachedToCanvas(canvas, isDark, effectOpacity, snowBase, staticLayer, flakes, clampedInherited);
            return;
        }

        var w = (float)cardRect.Width;
        var h = (float)cardRect.Height;
        var driftHeight = (float)ClampDriftHeight(effect.DriftHeight);
        var frostIntensity = (float)ClampFrostIntensity(effect.FrostIntensity);
        var frostBase = ResolveFrostColor(effect, isDark);

        var snowOpacity = masterOpacity * (snowBase.Alpha / 255f);
        var frostOpacity = frostIntensity * masterOpacity * (frostBase.Alpha / 255f);

        // 1. Inside the composer card: delicate corner frost haze, dendritic ice crystals, and rime dust.
        if (frostOpacity > 0.005f && geometry.HasFrost)
        {
            RenderInnerFrost(canvas, w, h, isDark, frostOpacity, frostBase, geometry);
        }

        // 2. Above the composer card: gentle falling snow particles.
        if (flakes.Length > 0 && snowOpacity > 0.005f)
        {
            RenderFallingSnow(canvas, isDark, snowOpacity, snowBase, flakes);
        }

        // 3. Resting along the rounded top border: organic undulating snowdrift cap.
        if (driftHeight > 0.25f && snowOpacity > 0.005f && geometry.DriftFillPath is not null && geometry.DriftCrestPath is not null)
        {
            RenderSnowdriftCap(canvas, w, driftHeight, isDark, snowOpacity, snowBase, geometry);
        }
    }

    internal static void RenderCachedToCanvas(
        SKCanvas canvas,
        bool isDark,
        float effectOpacity,
        SKColor snowBase,
        StaticLayerHandle staticLayer,
        SnowFlakeDraw[] flakes,
        float inheritedOpacity = 1f)
    {
        var clampedInherited = (float)ClampFinite(inheritedOpacity, 0.0, 1.0, 1.0);
        var masterOpacity = (float)Math.Clamp(ClampOpacity(effectOpacity) * clampedInherited, 0.0, 1.0);
        if (masterOpacity <= 0.005f) return;

        // 1. Inside the composer card: replay cached corner frost picture.
        DrawCachedPicture(canvas, staticLayer.FrostPicture, clampedInherited);

        // 2. Above the composer card: gentle falling snow particles.
        var snowOpacity = masterOpacity * (snowBase.Alpha / 255f);
        if (flakes.Length > 0 && snowOpacity > 0.005f)
        {
            RenderFallingSnow(canvas, isDark, snowOpacity, snowBase, flakes);
        }

        // 3. Resting along the rounded top border: replay cached snowdrift cap picture.
        DrawCachedPicture(canvas, staticLayer.DriftPicture, clampedInherited);
    }

    private static void DrawCachedPicture(SKCanvas canvas, SKPicture? picture, float inheritedOpacity)
    {
        if (picture is null) return;
        if (inheritedOpacity >= 0.999f)
        {
            canvas.DrawPicture(picture, paint: null);
            return;
        }

        using var opacityPaint = new SKPaint
        {
            Color = SKColors.White.WithAlpha(ToByte(inheritedOpacity)),
        };
        canvas.DrawPicture(picture, opacityPaint);
    }

    private static void RenderInnerFrost(
        SKCanvas canvas,
        float w,
        float h,
        bool isDark,
        float intensity,
        SKColor frostColor,
        GeometryCacheHandle geometry)
    {
        canvas.Save();
        try
        {
            canvas.ClipRoundRect(geometry.CardRoundRect, SKClipOperation.Intersect, antialias: true);

            // Corner frosted glass haze (heaviest at top-right and bottom-left, matching winter frosted glass).
            var hazeScale = isDark ? 0.28f : 0.19f;
            DrawCornerHaze(canvas, w + 2f, -2f, Math.Min(155f, w * 0.32f), frostColor, intensity * hazeScale * 1.0f);
            DrawCornerHaze(canvas, -2f, h + 2f, Math.Min(115f, w * 0.24f), frostColor, intensity * hazeScale * 0.80f);
            DrawCornerHaze(canvas, w + 2f, h + 2f, Math.Min(110f, w * 0.23f), frostColor, intensity * hazeScale * 0.65f);
            DrawCornerHaze(canvas, -2f, -2f, Math.Min(68f, w * 0.14f), frostColor, intensity * hazeScale * 0.28f);

            // Delicate gossamer dendritic frost filaments at each corner with smooth radial fade into the card.
            foreach (var cluster in geometry.FrostClusters)
            {
                if (cluster.PrimaryPath is null) continue;
                var clusterAlpha = Math.Clamp(intensity * cluster.Weight, 0f, 1f);
                if (clusterAlpha <= 0.01f) continue;

                // Subtle frosty halo along main veins (thin and soft, never heavy sticks)
                using (var glowShader = SKShader.CreateRadialGradient(
                    cluster.Origin,
                    cluster.FadeRadius,
                    [
                        frostColor.WithAlpha(ToByte(clusterAlpha * (isDark ? 0.18f : 0.14f))),
                        frostColor.WithAlpha(ToByte(clusterAlpha * (isDark ? 0.06f : 0.04f))),
                        frostColor.WithAlpha(0),
                    ],
                    [0f, 0.45f, 1f],
                    SKShaderTileMode.Clamp))
                using (var glowPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.25f,
                    StrokeCap = SKStrokeCap.Round,
                    IsAntialias = true,
                    Shader = glowShader,
                })
                {
                    canvas.DrawPath(cluster.PrimaryPath, glowPaint);
                }

                // Gossamer primary crystal veins
                var crispColor = isDark ? Mix(frostColor, SKColors.White, 0.62f) : Mix(frostColor, new SKColor(0x52, 0x8F, 0xC8), 0.35f);
                using (var mainShader = SKShader.CreateRadialGradient(
                    cluster.Origin,
                    cluster.FadeRadius,
                    [
                        crispColor.WithAlpha(ToByte(clusterAlpha * (isDark ? 0.50f : 0.36f))),
                        crispColor.WithAlpha(ToByte(clusterAlpha * (isDark ? 0.18f : 0.12f))),
                        crispColor.WithAlpha(0),
                    ],
                    [0f, 0.48f, 1f],
                    SKShaderTileMode.Clamp))
                using (var mainPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 0.52f,
                    StrokeCap = SKStrokeCap.Round,
                    IsAntialias = true,
                    Shader = mainShader,
                })
                {
                    canvas.DrawPath(cluster.PrimaryPath, mainPaint);
                }

                // Whisper-fine feathery frost side-needles
                if (cluster.FinePath is not null)
                {
                    using var fineShader = SKShader.CreateRadialGradient(
                        cluster.Origin,
                        cluster.FadeRadius,
                        [
                            crispColor.WithAlpha(ToByte(clusterAlpha * (isDark ? 0.36f : 0.24f))),
                            crispColor.WithAlpha(ToByte(clusterAlpha * (isDark ? 0.10f : 0.07f))),
                            crispColor.WithAlpha(0),
                        ],
                        [0f, 0.46f, 1f],
                        SKShaderTileMode.Clamp);
                    using var finePaint = new SKPaint
                    {
                        Style = SKPaintStyle.Stroke,
                        StrokeWidth = 0.34f,
                        StrokeCap = SKStrokeCap.Round,
                        IsAntialias = true,
                        Shader = fineShader,
                    };
                    canvas.DrawPath(cluster.FinePath, finePaint);
                }
            }

            // Rich powdery frost rime mist concentrated along the frosted corners.
            if (geometry.RimeSpeckles.Length > 0)
            {
                var speckleColor = isDark ? Mix(frostColor, SKColors.White, 0.72f) : Mix(frostColor, new SKColor(0x60, 0x99, 0xCE), 0.30f);
                using var specklePaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
                foreach (var s in geometry.RimeSpeckles)
                {
                    var a = ToByte(s.Alpha * intensity * (isDark ? 0.85f : 0.56f));
                    if (a == 0) continue;
                    specklePaint.Color = speckleColor.WithAlpha(a);
                    canvas.DrawCircle(s.X, s.Y, s.Radius, specklePaint);
                }
            }

            // Subtle icy top-edge chill rim right below where the snowdrift rests
            using (var chillShader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(0, Math.Min(16f, h * 0.25f)),
                [
                    frostColor.WithAlpha(ToByte(intensity * (isDark ? 0.14f : 0.10f))),
                    frostColor.WithAlpha(0),
                ],
                SKShaderTileMode.Clamp))
            using (var chillPaint = new SKPaint { Shader = chillShader, IsAntialias = true })
            {
                canvas.DrawRect(new SKRect(0, 0, w, Math.Min(16f, h * 0.25f)), chillPaint);
            }
        }
        finally
        {
            canvas.Restore();
        }
    }

    private static void DrawCornerHaze(SKCanvas canvas, float cx, float cy, float radius, SKColor color, float alpha)
    {
        if (radius < 10f || alpha <= 0.005f) return;
        using var shader = SKShader.CreateRadialGradient(
            new SKPoint(cx, cy),
            radius,
            [
                color.WithAlpha(ToByte(alpha)),
                color.WithAlpha(ToByte(alpha * 0.34f)),
                color.WithAlpha(0),
            ],
            [0f, 0.45f, 1f],
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { Shader = shader, IsAntialias = true };
        canvas.DrawCircle(cx, cy, radius, paint);
    }

    private static void RenderFallingSnow(
        SKCanvas canvas,
        bool isDark,
        float masterOpacity,
        SKColor snowColor,
        SnowFlakeDraw[] flakes)
    {
        using var fillPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true };
        var lightHaloColor = new SKColor(0x7A, 0xAC, 0xDC);
        var coreColor = isDark ? snowColor : Mix(snowColor, new SKColor(0xE8, 0xF3, 0xFF), 0.35f);

        for (var i = 0; i < flakes.Length; i++)
        {
            var f = flakes[i];
            var alpha = f.Alpha * masterOpacity;
            if (alpha <= 0.01f) continue;

            if (f.DepthLayer == 2)
            {
                // Soft luminous halo on foreground flakes (or cool ice rim on light theme for crisp visibility)
                var haloColor = isDark ? snowColor : lightHaloColor;
                fillPaint.Color = haloColor.WithAlpha(ToByte(alpha * (isDark ? 0.24f : 0.36f)));
                canvas.DrawCircle(f.X, f.Y, f.Radius * 1.95f, fillPaint);
            }
            else if (!isDark)
            {
                // Subtle cool backing so smaller snow flakes remain legible over light backgrounds
                fillPaint.Color = lightHaloColor.WithAlpha(ToByte(alpha * 0.30f));
                canvas.DrawCircle(f.X, f.Y, f.Radius * 1.35f, fillPaint);
            }

            fillPaint.Color = coreColor.WithAlpha(ToByte(alpha));
            canvas.DrawCircle(f.X, f.Y, f.Radius, fillPaint);
        }
    }

    private static void RenderSnowdriftCap(
        SKCanvas canvas,
        float w,
        float driftHeight,
        bool isDark,
        float masterOpacity,
        SKColor snowColor,
        GeometryCacheHandle geometry)
    {
        // Soft contact shadow sitting right beneath the snow on top of the composer border
        canvas.Save();
        try
        {
            canvas.ClipRoundRect(geometry.CardClip, SKClipOperation.Intersect, antialias: true);
            using var shadowShader = SKShader.CreateLinearGradient(
                new SKPoint(0, 0),
                new SKPoint(0, 4.5f),
                [
                    (isDark ? new SKColor(0x00, 0x05, 0x10) : new SKColor(0x5A, 0x7A, 0x9C)).WithAlpha(ToByte(masterOpacity * (isDark ? 0.42f : 0.20f))),
                    SKColors.Transparent,
                ],
                SKShaderTileMode.Clamp);
            using var shadowPaint = new SKPaint { Shader = shadowShader, IsAntialias = true };
            canvas.DrawRect(new SKRect(0, 0, w, 4.5f), shadowPaint);
        }
        finally
        {
            canvas.Restore();
        }

        // Main snowdrift body with gentle top-to-bottom glacier snow shading
        var topTone = Mix(snowColor, SKColors.White, 0.35f).WithAlpha(ToByte(masterOpacity * (isDark ? 0.96f : 0.98f)));
        var midTone = Mix(snowColor, new SKColor(0xE8, 0xF1, 0xFA), 0.32f).WithAlpha(ToByte(masterOpacity * (isDark ? 0.94f : 0.96f)));
        var baseTone = Mix(snowColor, isDark ? new SKColor(0xC6, 0xD8, 0xEC) : new SKColor(0xC2, 0xD6, 0xEA), 0.48f)
            .WithAlpha(ToByte(masterOpacity * (isDark ? 0.92f : 0.94f)));

        using (var fillShader = SKShader.CreateLinearGradient(
            new SKPoint(0, -driftHeight),
            new SKPoint(0, 2.5f),
            [topTone, midTone, baseTone],
            [0f, 0.58f, 1f],
            SKShaderTileMode.Clamp))
        using (var fillPaint = new SKPaint
        {
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
            Shader = fillShader,
        })
        {
            canvas.DrawPath(geometry.DriftFillPath!, fillPaint);
        }

        // On light themes, add a delicate glacial contour along the snow crest so the white drift pops cleanly.
        if (!isDark)
        {
            using var outlinePaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 0.85f,
                StrokeJoin = SKStrokeJoin.Round,
                StrokeCap = SKStrokeCap.Round,
                IsAntialias = true,
                Color = new SKColor(0x94, 0xB4, 0xD4).WithAlpha(ToByte(masterOpacity * 0.55f)),
            };
            canvas.DrawPath(geometry.DriftCrestPath!, outlinePaint);
        }

        // Crisp bright specular snow highlight tracing the upper crest
        using (var crestPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 0.8f,
            StrokeJoin = SKStrokeJoin.Round,
            StrokeCap = SKStrokeCap.Round,
            IsAntialias = true,
            Color = SKColors.White.WithAlpha(ToByte(masterOpacity * (isDark ? 0.78f : 0.92f))),
        })
        {
            canvas.DrawPath(geometry.DriftCrestPath!, crestPaint);
        }
    }

    internal static SKColor ResolveSnowColor(ComposerSnowEffect effect, bool isDark) =>
        ResolveColor(effect.SnowColor, isDark ? new SKColor(0xFF, 0xFF, 0xFF) : new SKColor(0xFC, 0xFE, 0xFF));

    internal static SKColor ResolveFrostColor(ComposerSnowEffect effect, bool isDark) =>
        ResolveColor(effect.FrostColor, isDark ? new SKColor(0xD8, 0xEC, 0xFF) : new SKColor(0x74, 0xAF, 0xE2));

    private static SKColor ResolveColor(string? hex, SKColor fallback) =>
        ThemeColor.TryParse(hex, out var parsed)
            ? new SKColor(parsed.R, parsed.G, parsed.B, parsed.A)
            : fallback;

    private static SKColor Mix(SKColor a, SKColor b, float t) =>
        new(
            (byte)Math.Clamp(Math.Round(a.Red + (b.Red - a.Red) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.Green + (b.Green - a.Green) * t), 0, 255),
            (byte)Math.Clamp(Math.Round(a.Blue + (b.Blue - a.Blue) * t), 0, 255),
            255);

    private static byte ToByte(float unit) =>
        float.IsFinite(unit) ? (byte)Math.Clamp((int)Math.Round(unit * 255f), 0, 255) : (byte)0;

    private struct SnowParticle
    {
        public double U;
        public double V;
        public double Radius;
        public double Speed;
        public double BaseAlpha;
        public double SwayAmp;
        public double SwayFreq;
        public double Phase;
        public double DepthFactor;
        public byte DepthLayer;
    }

    internal readonly record struct SnowFlakeDraw(float X, float Y, float Radius, float Alpha, byte DepthLayer);
    internal readonly record struct RimeSpeckle(float X, float Y, float Radius, float Alpha);

    internal readonly record struct GeometryCacheKey(
        int WidthHalfPx,
        int HeightHalfPx,
        int RadiusHalfPx,
        int DriftTenthPx,
        bool IncludeFrost);

    internal readonly record struct StaticLayerCacheKey(
        GeometryCacheKey GeometryKey,
        bool IsDark,
        SKColor SnowBase,
        SKColor FrostBase,
        int FrostIntensityMilli,
        int OpacityBucket);

    internal sealed class FrostCluster(SKPoint origin, float fadeRadius, float weight, SKPath primaryPath, SKPath finePath) : IDisposable
    {
        public SKPoint Origin { get; } = origin;
        public float FadeRadius { get; } = fadeRadius;
        public float Weight { get; } = weight;
        public SKPath PrimaryPath { get; } = primaryPath;
        public SKPath FinePath { get; } = finePath;

        public void Dispose()
        {
            PrimaryPath.Dispose();
            FinePath.Dispose();
        }
    }

    /// <summary>Reference-counted cached static Skia pictures (inner frost + snowdrift cap) safe across render-thread frames.</summary>
    internal sealed class StaticLayerHandle : IDisposable
    {
        private int _references = 1;

        private StaticLayerHandle(StaticLayerCacheKey key, SKPicture? frostPicture, SKPicture? driftPicture)
        {
            Key = key;
            FrostPicture = frostPicture;
            DriftPicture = driftPicture;
        }

        public StaticLayerCacheKey Key { get; }
        public SKPicture? FrostPicture { get; }
        public SKPicture? DriftPicture { get; }

        public void AddReference() => Interlocked.Increment(ref _references);

        public void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0) Dispose();
        }

        public void Dispose()
        {
            FrostPicture?.Dispose();
            DriftPicture?.Dispose();
        }

        public static StaticLayerHandle Build(
            StaticLayerCacheKey key,
            float width,
            float height,
            float driftHeight,
            float frostIntensity,
            float effectOpacity,
            bool isDark,
            SKColor snowBase,
            SKColor frostBase,
            GeometryCacheHandle geometry)
        {
            var clampedW = Math.Max(1f, float.IsFinite(width) ? width : 1f);
            var clampedH = Math.Max(1f, float.IsFinite(height) ? height : 1f);
            var clampedDrift = (float)ClampDriftHeight(driftHeight);
            var clampedFrost = (float)ClampFrostIntensity(frostIntensity);
            var clampedOpacity = (float)ClampOpacity(effectOpacity);

            SKPicture? frostPicture = null;
            var frostOpacity = clampedFrost * clampedOpacity * (frostBase.Alpha / 255f);
            if (frostOpacity > 0.005f && geometry.HasFrost)
            {
                using var recorder = new SKPictureRecorder();
                var rec = recorder.BeginRecording(new SKRect(0f, 0f, clampedW, clampedH));
                RenderInnerFrost(rec, clampedW, clampedH, isDark, frostOpacity, frostBase, geometry);
                frostPicture = recorder.EndRecording();
            }

            SKPicture? driftPicture = null;
            var snowOpacity = clampedOpacity * (snowBase.Alpha / 255f);
            if (clampedDrift > 0.25f && snowOpacity > 0.005f && geometry.DriftFillPath is not null && geometry.DriftCrestPath is not null)
            {
                using var recorder = new SKPictureRecorder();
                var rec = recorder.BeginRecording(new SKRect(-4f, -clampedDrift * 1.15f - 4f, clampedW + 4f, Math.Max(8f, clampedH)));
                RenderSnowdriftCap(rec, clampedW, clampedDrift, isDark, snowOpacity, snowBase, geometry);
                driftPicture = recorder.EndRecording();
            }

            return new StaticLayerHandle(key, frostPicture, driftPicture);
        }
    }

    /// <summary>Reference-counted cached Skia geometry so in-flight render thread draw operations never see disposed paths.</summary>
    internal sealed class GeometryCacheHandle : IDisposable
    {
        private int _references = 1;

        private GeometryCacheHandle(
            GeometryCacheKey key,
            SKRoundRect cardRoundRect,
            SKRoundRect cardClip,
            SKPath? driftFillPath,
            SKPath? driftCrestPath,
            FrostCluster[] frostClusters,
            RimeSpeckle[] rimeSpeckles)
        {
            Key = key;
            CardRoundRect = cardRoundRect;
            CardClip = cardClip;
            DriftFillPath = driftFillPath;
            DriftCrestPath = driftCrestPath;
            FrostClusters = frostClusters;
            RimeSpeckles = rimeSpeckles;
        }

        public GeometryCacheKey Key { get; }
        public SKRoundRect CardRoundRect { get; }
        public SKRoundRect CardClip { get; }
        public SKPath? DriftFillPath { get; }
        public SKPath? DriftCrestPath { get; }
        public FrostCluster[] FrostClusters { get; }
        public RimeSpeckle[] RimeSpeckles { get; }
        public bool HasFrost => FrostClusters.Length > 0 || RimeSpeckles.Length > 0;

        public void AddReference() => Interlocked.Increment(ref _references);

        public void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0) Dispose();
        }

        public void Dispose()
        {
            CardRoundRect.Dispose();
            CardClip.Dispose();
            DriftFillPath?.Dispose();
            DriftCrestPath?.Dispose();
            foreach (var c in FrostClusters) c.Dispose();
        }

        public static GeometryCacheHandle Build(GeometryCacheKey key, float width, float height, float radius, float driftHeight)
        {
            var clampedW = Math.Max(1f, float.IsFinite(width) ? width : 1f);
            var clampedH = Math.Max(1f, float.IsFinite(height) ? height : 1f);
            var clampedR = float.IsFinite(radius) ? Math.Clamp(radius, 0f, Math.Min(clampedW, clampedH) * 0.5f) : 0f;
            var clampedDrift = (float)ClampDriftHeight(driftHeight);

            var cardRoundRect = new SKRoundRect(new SKRect(0.5f, 0.5f, clampedW - 0.5f, clampedH - 0.5f), Math.Max(0f, clampedR - 0.5f));
            var cardClip = new SKRoundRect(new SKRect(0f, 0f, clampedW, clampedH), clampedR);

            SKPath? fillPath = null;
            SKPath? crestPath = null;
            if (clampedDrift > 0.25f)
            {
                (fillPath, crestPath) = BuildSnowdriftPaths(clampedW, clampedR, clampedDrift);
            }

            FrostCluster[] clusters = [];
            RimeSpeckle[] speckles = [];
            if (key.IncludeFrost)
            {
                (clusters, speckles) = BuildFrostGeometry(clampedW, clampedH);
            }

            return new GeometryCacheHandle(key, cardRoundRect, cardClip, fillPath, crestPath, clusters, speckles);
        }

        private static (SKPath Fill, SKPath Crest) BuildSnowdriftPaths(float w, float r, float driftHeight)
        {
            var clampedR = Math.Clamp(r, 0f, w * 0.45f);
            var inset = Math.Max(1.5f, clampedR * 0.22f);
            var xStart = inset;
            var xEnd = Math.Max(xStart + 4f, w - inset);
            var span = xEnd - xStart;
            var taper = Math.Min(span * 0.28f, Math.Max(16f, clampedR * 1.45f));
            var steps = Math.Clamp((int)Math.Ceiling(span / 2.2f), 24, 480);

            var topPoints = new SKPoint[steps + 1];
            var basePoints = new SKPoint[steps + 1];

            for (var i = 0; i <= steps; i++)
            {
                var x = xStart + (span * i / steps);
                var yBase = TopCurveY(x, w, clampedR);

                var leftEnv = (float)SmoothStep(0.0, taper, x - xStart);
                var rightEnv = (float)SmoothStep(0.0, taper, xEnd - x);
                var env = Math.Min(leftEnv, rightEnv);

                // Layered harmonics create organic, natural snow mounds and crisp micro-crests along the top edge.
                var ridge = 0.62
                    + Math.Sin(x * 0.025 + 0.7) * 0.19
                    + Math.Sin(x * 0.064 + 2.1) * 0.15
                    + Math.Sin(x * 0.145 + 4.3) * 0.115
                    + Math.Sin(x * 0.31 + 1.2) * 0.085
                    + Math.Cos(x * 0.62 + 0.4) * 0.055;
                var h = driftHeight * (float)Math.Clamp(ridge, 0.22, 1.06) * env;

                topPoints[i] = new SKPoint(x, yBase - h);
                basePoints[i] = new SKPoint(x, yBase + 0.75f);
            }

            var crest = new SKPath();
            crest.MoveTo(topPoints[0]);
            for (var i = 1; i < topPoints.Length; i++)
            {
                crest.LineTo(topPoints[i]);
            }

            var fill = new SKPath();
            fill.MoveTo(topPoints[0]);
            for (var i = 1; i < topPoints.Length; i++)
            {
                fill.LineTo(topPoints[i]);
            }
            for (var i = basePoints.Length - 1; i >= 0; i--)
            {
                fill.LineTo(basePoints[i]);
            }
            fill.Close();

            return (fill, crest);
        }

        private static float TopCurveY(float x, float w, float r)
        {
            if (r <= 0.5f) return 0.5f;
            if (x < r)
            {
                var dx = r - x;
                return r - MathF.Sqrt(Math.Max(0f, r * r - dx * dx)) + 0.5f;
            }
            if (x > w - r)
            {
                var dx = x - (w - r);
                return r - MathF.Sqrt(Math.Max(0f, r * r - dx * dx)) + 0.5f;
            }
            return 0.5f;
        }

        private static (FrostCluster[] Clusters, RimeSpeckle[] Speckles) BuildFrostGeometry(float w, float h)
        {
            var rng = new DeterministicRng(0xF057_1CE5u);
            var scale = Math.Clamp(Math.Min(w / 520f, h / 82f), 0.55f, 1.15f);
            var speckles = new List<RimeSpeckle>(320);

            // 1. Top-right corner: strongest crystalline frost fan + dense frosty dust.
            var trRadius = Math.Min(132f * scale, w * 0.30f);
            var trCluster = BuildCornerCrystalCluster(
                ref rng,
                origin: new SKPoint(w - 1f, 1f),
                fadeRadius: trRadius,
                weight: 1.0f,
                stems:
                [
                    (new SKPoint(w - 2f, 2f), 142f, trRadius * 0.76f),
                    (new SKPoint(w - 16f, 1f), 118f, trRadius * 0.62f),
                    (new SKPoint(w - 42f, 1f), 104f, trRadius * 0.44f),
                    (new SKPoint(w - 72f, 1f), 124f, trRadius * 0.34f),
                    (new SKPoint(w - 1f, 16f), 158f, trRadius * 0.66f),
                    (new SKPoint(w - 1f, 36f), 174f, trRadius * 0.48f),
                ],
                speckles,
                speckleCount: 145,
                w,
                h);

            // 2. Bottom-left corner: prominent delicate frost crystals & frost dust.
            var blRadius = Math.Min(96f * scale, w * 0.22f);
            var blCluster = BuildCornerCrystalCluster(
                ref rng,
                origin: new SKPoint(1f, h - 1f),
                fadeRadius: blRadius,
                weight: 0.80f,
                stems:
                [
                    (new SKPoint(2f, h - 2f), -38f, blRadius * 0.74f),
                    (new SKPoint(18f, h - 1f), -62f, blRadius * 0.56f),
                    (new SKPoint(40f, h - 1f), -74f, blRadius * 0.38f),
                    (new SKPoint(1f, h - 18f), -18f, blRadius * 0.54f),
                ],
                speckles,
                speckleCount: 88,
                w,
                h);

            // 3. Bottom-right corner: subtle accent frost crystals & dust.
            var brRadius = Math.Min(84f * scale, w * 0.20f);
            var brCluster = BuildCornerCrystalCluster(
                ref rng,
                origin: new SKPoint(w - 1f, h - 1f),
                fadeRadius: brRadius,
                weight: 0.62f,
                stems:
                [
                    (new SKPoint(w - 2f, h - 2f), -138f, brRadius * 0.68f),
                    (new SKPoint(w - 22f, h - 1f), -118f, brRadius * 0.46f),
                    (new SKPoint(w - 1f, h - 20f), -162f, brRadius * 0.48f),
                ],
                speckles,
                speckleCount: 64,
                w,
                h);

            // 4. Top-left corner: light whisper of frost.
            var tlRadius = Math.Min(54f * scale, w * 0.13f);
            var tlCluster = BuildCornerCrystalCluster(
                ref rng,
                origin: new SKPoint(1f, 1f),
                fadeRadius: tlRadius,
                weight: 0.32f,
                stems:
                [
                    (new SKPoint(2f, 2f), 42f, tlRadius * 0.64f),
                    (new SKPoint(16f, 1f), 64f, tlRadius * 0.42f),
                ],
                speckles,
                speckleCount: 24,
                w,
                h);

            return ([trCluster, blCluster, brCluster, tlCluster], [.. speckles]);
        }

        private static FrostCluster BuildCornerCrystalCluster(
            ref DeterministicRng rng,
            SKPoint origin,
            float fadeRadius,
            float weight,
            (SKPoint Start, float AngleDeg, float Length)[] stems,
            List<RimeSpeckle> speckles,
            int speckleCount,
            float w,
            float h)
        {
            var primary = new SKPath();
            var fine = new SKPath();

            foreach (var (start, angleDeg, length) in stems)
            {
                if (length < 6f) continue;
                var jitterDeg = (float)((rng.NextDouble() - 0.5) * 8.0);
                AddDendrite(ref rng, primary, fine, start.X, start.Y, (angleDeg + jitterDeg) * MathF.PI / 180f, length, depth: 0);
            }

            // Scatter powdery frost dust near this corner with radial falloff
            var dirX = origin.X > w * 0.5f ? -1f : 1f;
            var dirY = origin.Y > h * 0.5f ? -1f : 1f;
            for (var i = 0; i < speckleCount; i++)
            {
                var u = (float)rng.NextDouble();
                var v = (float)rng.NextDouble();
                // Bias strongly toward the corner edge
                var dist = MathF.Pow(u, 1.55f) * fadeRadius * 0.95f;
                var theta = v * (MathF.PI * 0.5f);
                var sx = origin.X + dirX * MathF.Cos(theta) * dist;
                var sy = origin.Y + dirY * MathF.Sin(theta) * dist;
                if (sx < 1f || sx > w - 1f || sy < 1f || sy > h - 1f) continue;

                var falloff = Math.Clamp(1f - dist / fadeRadius, 0f, 1f);
                var alpha = falloff * falloff * weight * (0.28f + (float)rng.NextDouble() * 0.58f);
                var rad = 0.42f + (float)rng.NextDouble() * 0.72f;
                speckles.Add(new RimeSpeckle(sx, sy, rad, alpha));
            }

            return new FrostCluster(origin, fadeRadius, weight, primary, fine);
        }

        private static void AddDendrite(
            ref DeterministicRng rng,
            SKPath primary,
            SKPath fine,
            float x,
            float y,
            float angleRad,
            float length,
            int depth)
        {
            if (length < 4.5f || depth > 2) return;

            var dx = MathF.Cos(angleRad) * length;
            var dy = MathF.Sin(angleRad) * length;
            var midBend = (float)((rng.NextDouble() - 0.5) * length * 0.11);
            var mx = x + dx * 0.5f - MathF.Sin(angleRad) * midBend;
            var my = y + dy * 0.5f + MathF.Cos(angleRad) * midBend;
            var ex = x + dx;
            var ey = y + dy;

            var target = depth == 0 ? primary : fine;
            target.MoveTo(x, y);
            target.QuadTo(mx, my, ex, ey);

            if (depth >= 2) return;

            var branches = depth == 0 ? 3 : 2;
            for (var i = 0; i < branches; i++)
            {
                var t = (i + 1f) / (branches + 0.65f);
                var bx = x + dx * t;
                var by = y + dy * t;
                var branchLen = length * (0.46f - t * 0.14f) * (0.85f + (float)rng.NextDouble() * 0.30f);
                // Hexagonal-inspired frost branching (~50-64 degrees)
                var spread = (48f + (float)rng.NextDouble() * 16f) * MathF.PI / 180f;
                AddDendrite(ref rng, primary, fine, bx, by, angleRad + spread, branchLen, depth + 1);
                AddDendrite(ref rng, primary, fine, bx, by, angleRad - spread, branchLen * 0.92f, depth + 1);
            }
        }
    }

    private struct DeterministicRng(uint seed)
    {
        private uint _state = seed == 0 ? 1u : seed;

        public double NextDouble()
        {
            var x = _state;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _state = x;
            return (x & 0x00FF_FFFFu) / (double)0x0100_0000u;
        }
    }

    private sealed class SnowDrawOperation : ICustomDrawOperation
    {
        private readonly bool _isDark;
        private readonly float _effectOpacity;
        private readonly SKColor _snowBase;
        private readonly StaticLayerHandle _staticLayer;
        private readonly SnowFlakeDraw[] _flakes;
        private bool _disposed;

        internal SnowDrawOperation(
            Rect bounds,
            bool isDark,
            float effectOpacity,
            SKColor snowBase,
            StaticLayerHandle staticLayer,
            SnowFlakeDraw[] flakes)
        {
            Bounds = bounds;
            _isDark = isDark;
            _effectOpacity = effectOpacity;
            _snowBase = snowBase;
            _staticLayer = staticLayer;
            _flakes = flakes;
            staticLayer.AddReference();
        }

        public Rect Bounds { get; }
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => false;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _staticLayer.Release();
        }

        public void Render(ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            RenderCachedToCanvas(
                lease.SkCanvas,
                _isDark,
                _effectOpacity,
                _snowBase,
                _staticLayer,
                _flakes,
                (float)lease.CurrentOpacity);
        }
    }
}
