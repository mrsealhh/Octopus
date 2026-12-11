using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Plugins;
using SkiaSharp;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PluginOverlayAndComposerTests
{
    [Fact]
    public void Skia_generic_overlay_renders_particles_gradient_border_and_svg_canvas_ops()
    {
        var aboveSpec = PluginOverlays.ParseSpec("acme.sakura", "petals", JsonNode.Parse("""
            {
              "anchor": "composer.above",
              "layers": [
                { "kind": "particles", "shape": "petal", "count": 48, "colors": ["#F9A8D4", "#FFFFFF"], "minSize": 2.0, "maxSize": 4.0, "bandHeight": 80, "opacity": 0.95 }
              ]
            }
            """))!;

        var insideSpec = PluginOverlays.ParseSpec("acme.sakura", "glow", JsonNode.Parse("""
            {
              "anchor": "composer.inside",
              "layers": [
                {
                  "kind": "canvas",
                  "coords": "relative",
                  "ops": [
                    { "op": "radialGlow", "x": 0.95, "y": 0.15, "radius": 90, "color": "#F9A8D4", "opacity": 0.5 },
                    { "op": "path", "d": "M 0 0.05 L 1 0.05", "stroke": "#FFFFFF", "strokeWidth": 2.0, "opacity": 0.8 }
                  ]
                }
              ]
            }
            """))!;

        var borderSpec = PluginOverlays.ParseSpec("acme.sakura", "rim", JsonNode.Parse("""
            {
              "anchor": "composer.border",
              "layers": [
                { "kind": "gradientBorder", "colors": ["#F472B6", "#38BDF8"], "thickness": 2.0, "glow": 0.8, "animated": true }
              ]
            }
            """))!;

        const int canvasW = 640;
        const int canvasH = 200;
        const float cardX = 20f;
        const float cardY = 96f;
        const float cardW = 600f;
        const float cardH = 84f;

        using var bitmap = new SKBitmap(canvasW, canvasH);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(0x0B, 0x0E, 0x14));

        canvas.Save();
        canvas.Translate(cardX, cardY);
        PluginOverlayLayer.RenderToCanvas(
            canvas,
            new Rect(0, 0, cardW, cardH),
            cornerRadius: 14,
            isDark: true,
            isAgentWorking: false,
            elapsedSeconds: 1.25,
            overlays: [aboveSpec, insideSpec, borderSpec]);
        canvas.Restore();

        // 1. Petals above the card must produce visible pink/white pixels.
        var petalPixels = 0;
        for (var y = 20; y < (int)(cardY - 4); y += 2)
        {
            for (var x = (int)(cardX + 8); x < (int)(cardX + cardW - 8); x += 2)
            {
                var px = bitmap.GetPixel(x, y);
                if (px.Red > 80 && px.Blue > 60) petalPixels++;
            }
        }
        Assert.True(petalPixels > 20, $"Expected visible petal pixels above composer, got {petalPixels}");

        // 2. Top-right inside corner radialGlow must brighten over dark background (#0B0E14).
        var cornerPx = bitmap.GetPixel((int)(cardX + cardW - 18), (int)(cardY + 14));
        Assert.True(cornerPx.Red > 0x25, $"Expected pink radial glow in top-right corner, got R={cornerPx.Red}");
    }

    [AvaloniaFact]
    public void Plugin_overlay_layer_respects_per_plugin_cap_timer_lifecycle_and_reduced_motion()
    {
        PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
        var overlays = AppHost.Get<PluginOverlays>();
        const string pluginId = "test.overlays";

        var layer = new PluginOverlayLayer { CornerRadius = 12 };
        var panel = new Panel { Children = { layer } };
        var window = new Window { Width = 500, Height = 200, Content = panel };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.False(layer.IsHitTestVisible);
            Assert.False(layer.IsTimerRunning);

            // Static canvas-only overlay allocates zero timer.
            Assert.True(overlays.Set(pluginId, "static", JsonNode.Parse("""
                {"anchor":"composer.inside","layers":[{"kind":"canvas","coords":"pixels","ops":[{"op":"circle","x":20,"y":20,"radius":8,"fill":"#38BDF8"}]}]}
                """)));
            Dispatcher.UIThread.RunJobs();
            Assert.False(layer.IsTimerRunning);

            // Animated particle overlay starts timer.
            Assert.True(overlays.Set(pluginId, "anim", JsonNode.Parse("""
                {"anchor":"composer.above","layers":[{"kind":"particles","shape":"spark","count":16,"speed":1.0}]}
                """)));
            Dispatcher.UIThread.RunJobs();
            Assert.True(layer.IsTimerRunning);

            // Per-plugin cap enforced (MaxOverlaysPerPlugin == 4).
            Assert.True(overlays.Set(pluginId, "o3", JsonNode.Parse("""{"anchor":"composer.above","layers":[{"kind":"particles","count":4,"speed":0}]}""")));
            Assert.True(overlays.Set(pluginId, "o4", JsonNode.Parse("""{"anchor":"composer.above","layers":[{"kind":"particles","count":4,"speed":0}]}""")));
            Assert.False(overlays.Set(pluginId, "o5", JsonNode.Parse("""{"anchor":"composer.above","layers":[{"kind":"particles","count":4,"speed":0}]}""")));

            // Reduce Motion stops timer.
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, true);
            Assert.False(layer.IsTimerRunning);
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
            Assert.True(layer.IsTimerRunning);

            // Hiding parent stops timer; removing all stops timer cleanly.
            panel.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(layer.IsTimerRunning);
            panel.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(layer.IsTimerRunning);

            overlays.RemoveAll(pluginId);
            Dispatcher.UIThread.RunJobs();
            Assert.False(layer.IsTimerRunning);
        }
        finally
        {
            overlays.RemoveAll(pluginId);
            PluginThemes.UpdateWindowGlassRuntime(false, true, false, false);
            window.Close();
            Assert.False(layer.IsTimerRunning);
        }
    }
}
