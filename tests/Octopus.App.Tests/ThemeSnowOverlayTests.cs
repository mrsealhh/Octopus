using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using Octopus.Core.Plugins;
using SkiaSharp;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ThemeSnowOverlayTests
{
    [Fact]
    public void Skia_renderer_draws_falling_snow_top_drift_and_corner_frost()
    {
        var effect = new ComposerSnowEffect(
            Enabled: true,
            Density: 0.75,
            FallSpeed: 1.0,
            DriftHeight: 7.0,
            SkyHeight: 88.0,
            FrostIntensity: 0.85,
            Wind: 0.2,
            Opacity: 1.0);

        const int canvasW = 720;
        const int canvasH = 220;
        const float cardX = 24f;
        const float cardY = 100f;
        const float cardW = 672f;
        const float cardH = 96f;
        const float radius = 16f;

        using var bitmap = new SKBitmap(canvasW, canvasH);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(0x09, 0x0B, 0x10));

        // Draw mock dark composer card
        using (var cardFill = new SKPaint { Color = new SKColor(0x13, 0x16, 0x1E), IsAntialias = true })
        using (var cardBorder = new SKPaint { Color = new SKColor(0x2A, 0x30, 0x3E), Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true })
        using (var rr = new SKRoundRect(new SKRect(cardX, cardY, cardX + cardW, cardY + cardH), radius))
        {
            canvas.DrawRoundRect(rr, cardFill);
            canvas.DrawRoundRect(rr, cardBorder);
        }

        using var geometry = ThemeSnowOverlay.GeometryCacheHandle.Build(
            new ThemeSnowOverlay.GeometryCacheKey((int)(cardW * 2), (int)(cardH * 2), (int)(radius * 2), (int)(effect.DriftHeight * 10), IncludeFrost: true),
            cardW,
            cardH,
            radius,
            (float)effect.DriftHeight);

        var rng = new Random(42);
        var flakes = new ThemeSnowOverlay.SnowFlakeDraw[54];
        for (var i = 0; i < flakes.Length; i++)
        {
            var layer = (byte)(i % 3);
            var y = -10f - (float)(rng.NextDouble() * 76.0);
            var topFade = Math.Clamp((y + 88f) / 28f, 0.15f, 1f);
            flakes[i] = new ThemeSnowOverlay.SnowFlakeDraw(
                X: 16f + (float)(rng.NextDouble() * (cardW - 32f)),
                Y: y,
                Radius: layer == 2 ? 1.3f + (float)rng.NextDouble() * 0.7f : layer == 1 ? 0.85f + (float)rng.NextDouble() * 0.45f : 0.5f + (float)rng.NextDouble() * 0.35f,
                Alpha: (layer == 2 ? 0.82f : layer == 1 ? 0.56f : 0.32f) * topFade,
                DepthLayer: layer);
        }

        canvas.Save();
        canvas.Translate(cardX, cardY);
        ThemeSnowOverlay.RenderToCanvas(canvas, new Rect(0, 0, cardW, cardH), radius, isDark: true, effect, geometry, flakes);
        canvas.Restore();

        // 1. Snowdrift above card top center must have bright snow pixels.
        var driftBrightPixels = 0;
        for (var x = (int)(cardX + 40); x < (int)(cardX + cardW - 40); x += 4)
        {
            var px = bitmap.GetPixel(x, (int)(cardY - 2));
            if (px.Red > 180 && px.Green > 185 && px.Blue > 195) driftBrightPixels++;
        }
        Assert.True(driftBrightPixels > 30, $"Expected bright snowdrift pixels along top edge, got {driftBrightPixels}");

        // 2. Falling snow band above card must have visible flakes.
        var skyBrightPixels = 0;
        for (var y = 16; y < (int)(cardY - 10); y += 2)
        {
            for (var x = (int)(cardX + 10); x < (int)(cardX + cardW - 10); x += 2)
            {
                var px = bitmap.GetPixel(x, y);
                if (px.Red > 90 && px.Blue > 95) skyBrightPixels++;
            }
        }
        Assert.True(skyBrightPixels > 10, $"Expected visible snow particles above card, got {skyBrightPixels}");

        // 3. Top-right inner corner must have frosty luminance above plain card fill (#13161E).
        var frostPixels = 0;
        for (var y = (int)(cardY + 2); y < (int)(cardY + 42); y++)
        {
            for (var x = (int)(cardX + cardW - 70); x < (int)(cardX + cardW - 4); x++)
            {
                var px = bitmap.GetPixel(x, y);
                if (px.Blue > 0x28 && px.Green > 0x22) frostPixels++;
            }
        }
        Assert.True(frostPixels > 40, $"Expected frost pixels in top-right corner, got {frostPixels}");

        var outPath = Environment.GetEnvironmentVariable("OCTOPUS_SNOW_PREVIEW_PNG");
        if (!string.IsNullOrEmpty(outPath))
        {
            var dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = File.Create(outPath);
            data.SaveTo(fs);
        }
    }

    [Fact]
    public void Skia_renderer_honors_rrggbbaa_alpha_and_cached_static_layers()
    {
        const int canvasW = 720;
        const int canvasH = 220;
        const float cardX = 24f;
        const float cardY = 100f;
        const float cardW = 672f;
        const float cardH = 96f;
        const float radius = 16f;
        var bg = new SKColor(0x09, 0x0B, 0x10);

        var flakes = new ThemeSnowOverlay.SnowFlakeDraw[36];
        for (var i = 0; i < flakes.Length; i++)
        {
            flakes[i] = new ThemeSnowOverlay.SnowFlakeDraw(
                X: 32f + (i * 17f % (cardW - 64f)),
                Y: -14f - (i % 6) * 11f,
                Radius: 1.8f,
                Alpha: 0.9f,
                DepthLayer: (byte)(i % 3));
        }

        static (long DriftDelta, long SkyDelta, long FrostDelta) RenderAndMeasure(
            ComposerSnowEffect effect,
            bool isDark,
            bool useStaticCache,
            SKColor clearColor,
            ThemeSnowOverlay.SnowFlakeDraw[] snowFlakes)
        {
            using var bitmap = new SKBitmap(canvasW, canvasH);
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(clearColor);

            var geomKey = new ThemeSnowOverlay.GeometryCacheKey((int)(cardW * 2), (int)(cardH * 2), (int)(radius * 2), (int)(effect.DriftHeight * 10), IncludeFrost: true);
            using var geometry = ThemeSnowOverlay.GeometryCacheHandle.Build(geomKey, cardW, cardH, radius, (float)effect.DriftHeight);
            ThemeSnowOverlay.StaticLayerHandle? staticLayer = null;
            try
            {
                if (useStaticCache)
                {
                    var snowBase = ThemeSnowOverlay.ResolveSnowColor(effect, isDark);
                    var frostBase = ThemeSnowOverlay.ResolveFrostColor(effect, isDark);
                    var staticKey = new ThemeSnowOverlay.StaticLayerCacheKey(
                        geomKey,
                        isDark,
                        snowBase,
                        frostBase,
                        (int)Math.Round(effect.FrostIntensity * 1000.0),
                        (int)Math.Round(effect.Opacity * 255.0));
                    staticLayer = ThemeSnowOverlay.StaticLayerHandle.Build(
                        staticKey,
                        cardW,
                        cardH,
                        (float)effect.DriftHeight,
                        (float)effect.FrostIntensity,
                        (float)effect.Opacity,
                        isDark,
                        snowBase,
                        frostBase,
                        geometry);
                }

                canvas.Save();
                canvas.Translate(cardX, cardY);
                ThemeSnowOverlay.RenderToCanvas(canvas, new Rect(0, 0, cardW, cardH), radius, isDark, effect, geometry, snowFlakes, staticLayer: staticLayer);
                canvas.Restore();
            }
            finally
            {
                staticLayer?.Dispose();
            }

            long ChannelDiff(int x, int y)
            {
                var px = bitmap.GetPixel(x, y);
                return Math.Abs(px.Red - clearColor.Red) + Math.Abs(px.Green - clearColor.Green) + Math.Abs(px.Blue - clearColor.Blue);
            }

            var driftDelta = 0L;
            for (var x = (int)(cardX + 40); x < (int)(cardX + cardW - 40); x += 4)
            {
                driftDelta += ChannelDiff(x, (int)(cardY - 2));
            }

            var skyDelta = 0L;
            for (var y = 16; y < (int)(cardY - 10); y += 2)
            {
                for (var x = (int)(cardX + 10); x < (int)(cardX + cardW - 10); x += 2)
                {
                    skyDelta += ChannelDiff(x, y);
                }
            }

            var frostDelta = 0L;
            for (var y = (int)(cardY + 2); y < (int)(cardY + 42); y += 2)
            {
                for (var x = (int)(cardX + cardW - 70); x < (int)(cardX + cardW - 4); x += 2)
                {
                    frostDelta += ChannelDiff(x, y);
                }
            }

            return (driftDelta, skyDelta, frostDelta);
        }

        // 1. Zero-alpha #RRGGBBAA renders completely transparent on both dark and light themes (direct and cached).
        var transparentEffect = new ComposerSnowEffect(
            Enabled: true,
            Density: 0.75,
            FallSpeed: 1.0,
            DriftHeight: 7.0,
            SkyHeight: 88.0,
            FrostIntensity: 0.85,
            Wind: 0.2,
            Opacity: 1.0,
            SnowColor: "#FFFFFF00",
            FrostColor: "#D8ECFF00");

        foreach (var isDark in new[] { true, false })
        {
            foreach (var cached in new[] { false, true })
            {
                var clear = isDark ? bg : new SKColor(0xF6, 0xF8, 0xFC);
                var (drift, sky, frost) = RenderAndMeasure(transparentEffect, isDark, cached, clear, flakes);
                Assert.Equal(0L, drift);
                Assert.Equal(0L, sky);
                Assert.Equal(0L, frost);
            }
        }

        // 2. Translucent #RRGGBBAA scales visibility proportionally below full-alpha rendering (direct and cached).
        var opaqueEffect = transparentEffect with { SnowColor = "#FFFFFFFF", FrostColor = "#D8ECFFFF" };
        var halfAlphaEffect = transparentEffect with { SnowColor = "#FFFFFF66", FrostColor = "#D8ECFF66" };

        foreach (var cached in new[] { false, true })
        {
            var (opaqueDrift, opaqueSky, opaqueFrost) = RenderAndMeasure(opaqueEffect, isDark: true, cached, bg, flakes);
            var (halfDrift, halfSky, halfFrost) = RenderAndMeasure(halfAlphaEffect, isDark: true, cached, bg, flakes);

            Assert.True(opaqueDrift > 0 && opaqueSky > 0 && opaqueFrost > 0);
            Assert.True(halfDrift > 0 && halfSky > 0 && halfFrost > 0);
            Assert.True(halfDrift < opaqueDrift * 0.65, $"Expected translucent drift ({halfDrift}) dimmer than opaque ({opaqueDrift})");
            Assert.True(halfSky < opaqueSky * 0.65, $"Expected translucent snow ({halfSky}) dimmer than opaque ({opaqueSky})");
            Assert.True(halfFrost < opaqueFrost * 0.65, $"Expected translucent frost ({halfFrost}) dimmer than opaque ({opaqueFrost})");
        }

        // 3. Programmatically constructed extreme/invalid values are defensively clamped without throwing.
        var extremeEffect = new ComposerSnowEffect(
            Enabled: true,
            Density: -4.0,
            FallSpeed: -10.0,
            DriftHeight: 1e20,
            SkyHeight: -50.0,
            FrostIntensity: double.PositiveInfinity,
            Wind: double.NaN,
            Opacity: 1.0);
        var extremeKey = new ThemeSnowOverlay.GeometryCacheKey((int)(cardW * 2), (int)(cardH * 2), (int)(radius * 2), 140, IncludeFrost: false);
        using var extremeGeom = ThemeSnowOverlay.GeometryCacheHandle.Build(extremeKey, cardW, cardH, radius, (float)extremeEffect.DriftHeight);
        using var extremeBitmap = new SKBitmap(canvasW, canvasH);
        using var extremeCanvas = new SKCanvas(extremeBitmap);
        ThemeSnowOverlay.RenderToCanvas(extremeCanvas, new Rect(0, 0, cardW, cardH), radius, isDark: true, extremeEffect, extremeGeom, flakes);
    }

    [AvaloniaFact]
    public void Runtime_override_lifecycle_and_reduced_motion_control_snow_timer()
    {
        PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Dark));
        var themes = AppHost.Get<PluginThemes>();
        const string pluginId = "test.composer-snow";

        var overlay = new ThemeSnowOverlay { CornerRadius = 14 };
        var panel = new Panel { Children = { overlay } };
        var window = new Window { Width = 600, Height = 240, Content = panel };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.False(overlay.IsHitTestVisible);
            Assert.False(overlay.IsTimerRunning);

            // Applying runtime override activates snowfall timer.
            themes.SetOverride(pluginId, "snow", JsonNode.Parse("""{"effects":{"composerSnow":{"enabled":true,"density":0.65,"fallSpeed":1.0}}}"""));
            themes.Apply();
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsTimerRunning);

            // Hiding parent stops the timer; showing resumes it.
            panel.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(overlay.IsTimerRunning);
            panel.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsTimerRunning);

            // Reduced motion stops the timer; disabling reduced motion resumes it.
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, true);
            Assert.False(overlay.IsTimerRunning);
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
            Assert.True(overlay.IsTimerRunning);

            // Drift-only mode (density = 0) holds static snow/frost with zero timer.
            themes.SetOverride(pluginId, "snow", JsonNode.Parse("""{"effects":{"composerSnow":{"enabled":true,"density":0,"driftHeight":6,"frostIntensity":0.8}}}"""));
            themes.Apply();
            Assert.False(overlay.IsTimerRunning);

            // Re-enabling flakes and then removing override cleanly stops timer.
            themes.SetOverride(pluginId, "snow", JsonNode.Parse("""{"effects":{"composerSnow":{"enabled":true,"density":0.7,"fallSpeed":1.0}}}"""));
            themes.Apply();
            Assert.True(overlay.IsTimerRunning);

            themes.Forget(pluginId);
            themes.Apply();
            Assert.False(overlay.IsTimerRunning);
        }
        finally
        {
            themes.Forget(pluginId);
            themes.Apply();
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
            window.Close();
            Assert.False(overlay.IsTimerRunning);
        }
    }

    [AvaloniaFact]
    public void Timer_pauses_on_detach_minimize_unfocus_small_bounds_and_inactive_effect_settings()
    {
        PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
        ArcTheme.Apply(b => b.Appearance(ArcAppearance.Dark));
        var themes = AppHost.Get<PluginThemes>();
        const string pluginId = "test.composer-snow-pause";

        var overlay = new ThemeSnowOverlay { CornerRadius = 14 };
        var panel = new Panel { Children = { overlay } };
        var window = new Window { Width = 600, Height = 240, Content = panel };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            themes.SetOverride(pluginId, "snow", JsonNode.Parse("""{"effects":{"composerSnow":{"enabled":true,"density":0.65,"fallSpeed":1.0,"opacity":1.0}}}"""));
            themes.Apply();
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsTimerRunning);

            // Detaching from visual tree stops timer; re-attaching resumes it.
            window.Content = null;
            Dispatcher.UIThread.RunJobs();
            Assert.False(overlay.IsTimerRunning);
            window.Content = panel;
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsTimerRunning);

            // Minimizing window stops timer; restoring resumes it.
            window.WindowState = WindowState.Minimized;
            Dispatcher.UIThread.RunJobs();
            Assert.False(overlay.IsTimerRunning);
            window.WindowState = WindowState.Normal;
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsTimerRunning);

            // Unfocusing window stops timer; re-activating resumes it.
            typeof(WindowBase)
                .GetMethod("HandleDeactivated", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(window, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsActive);
            Assert.False(overlay.IsTimerRunning);
            window.Activate();
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsActive);
            Assert.True(overlay.IsTimerRunning);

            // Bounds below minimum drawable threshold pause timer; valid bounds resume it.
            overlay.Width = 10;
            overlay.Height = 10;
            Dispatcher.UIThread.RunJobs();
            Assert.False(overlay.IsTimerRunning);
            overlay.Width = double.NaN;
            overlay.Height = double.NaN;
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsTimerRunning);

            // Zero fallSpeed, enabled: false, and opacity: 0 each stop the timer.
            themes.SetOverride(pluginId, "snow", JsonNode.Parse("""{"effects":{"composerSnow":{"enabled":true,"density":0.7,"fallSpeed":0}}}"""));
            themes.Apply();
            Assert.False(overlay.IsTimerRunning);

            themes.SetOverride(pluginId, "snow", JsonNode.Parse("""{"effects":{"composerSnow":{"enabled":false,"density":0.7,"fallSpeed":1.0}}}"""));
            themes.Apply();
            Assert.False(overlay.IsTimerRunning);

            themes.SetOverride(pluginId, "snow", JsonNode.Parse("""{"effects":{"composerSnow":{"enabled":true,"density":0.7,"fallSpeed":1.0,"opacity":0}}}"""));
            themes.Apply();
            Assert.False(overlay.IsTimerRunning);

            // Restoring active settings resumes the timer.
            themes.SetOverride(pluginId, "snow", JsonNode.Parse("""{"effects":{"composerSnow":{"enabled":true,"density":0.7,"fallSpeed":1.0,"opacity":1.0}}}"""));
            themes.Apply();
            Assert.True(overlay.IsTimerRunning);
        }
        finally
        {
            themes.Forget(pluginId);
            themes.Apply();
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
            window.Close();
            Assert.False(overlay.IsTimerRunning);
        }
    }
}
