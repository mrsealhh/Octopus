using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.Desktop;
using AwAUI.DevTools;
using AwAUI.Media.Desktop;
using AwAUI.WebView.Desktop;

namespace Octopus.Poc;

internal static class Program
{
    public static int Main(string[] args)
    {
        var preferGpu = Array.IndexOf(args, "--software") < 0;
        var openDevTools = Array.IndexOf(args, "--devtools") >= 0;

        return AwAppBuilder.Create()
            .UsePlatformDetect()
            .UseGpuRenderer(preferGpu)
            .UseDefaultTextEngine()
            .ConfigureFonts(static fonts => fonts.UseArcFonts())
            .UseMedia()
            .UseWebView()
            .ConfigureHost((host, ctx) =>
            {
                ArcTheme.Attach(host.Root);
                var panel = DevToolsPanel.Attach(host, ctx.Platform, ctx.Renderer, ctx.TextEngine);
                if (openDevTools)
                {
                    panel.Open();
                }
            })
            .Run<PocApplication>(args);
    }
}
