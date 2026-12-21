using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI.Desktop;
#if OCTOPUS_ENABLE_DEVTOOLS
using AwAUI.DevTools;
#endif
using AwAUI.Media.Desktop;
using AwAUI.UI;
using AwAUI.WebView.Desktop;
using Octopus.App.Composition;
using Octopus.App.Services;

namespace Octopus.App;

internal static class Program
{
    private const long MiB = 1024L * 1024L;

    [STAThread]
    public static int Main(string[] args)
    {
        if (UninstallHookCleanup.TryHandleCommandLine(args))
        {
            return 0;
        }

        _ = AwCrashLog.Install();

        AwSingleInstanceGuard? instanceGuard = null;
        if (!AwSingleInstanceGuard.ShouldBypass(args)
            && !AwSingleInstanceGuard.TryAcquireOrForward(args, out instanceGuard))
        {
            return 0;
        }

        using var instanceGuardScope = instanceGuard;

#if OCTOPUS_ENABLE_DEVTOOLS
        var openDevTools = Array.IndexOf(args, "--devtools") >= 0;
        var enableDevTools = openDevTools
            || string.Equals(Environment.GetEnvironmentVariable("OCTOPUS_DEVTOOLS"), "1", StringComparison.Ordinal);
#endif
        var initialDark = Array.IndexOf(args, "--dark") >= 0;

        var application = OctopusAwApplication.CreateLive(
            initialDarkOverride: initialDark,
            shutdownMode: ShutdownMode.OnLastWindowClose);

        using var builder = AwAppBuilder.Create()
            .UseRenderCacheOptions(static options =>
            {
                options.MaxGpuResourceBytes = 40 * MiB;
                options.MaxGpuImageCacheBytes = 16 * MiB;
                options.MaxGpuLayerCacheBytes = 12 * MiB;
                options.MaxRasterImageCacheBytes = 16 * MiB;
                options.MaxGlyphCacheBytes = 4 * MiB;
            })
            .ConfigureFonts(fonts => fonts.UseArcFonts())
            .UseMedia()
            .UseWebView()
            .UseAppId("dev.octopus.desktop")
            .ConfigureHost((host, ctx) =>
            {
                host.Root.UseArcFonts();
                application.AttachPlatform(ctx.Platform, host.Root, ctx.Renderer);
                if (application.ThemeService is not null)
                {
                    application.ThemeService.Attach(host.Root);
                }
                else
                {
                    ArcTheme.Attach(host.Root);
                }

#if OCTOPUS_ENABLE_DEVTOOLS
                if (enableDevTools)
                {
                    var panel = DevToolsPanel.Attach(host, ctx.Platform, ctx.Renderer, ctx.TextEngine);
                    if (openDevTools)
                    {
                        panel.Open();
                    }
                }
#endif
            });

        try
        {
            return builder.RunApplication(application, args);
        }
        catch (Exception ex)
        {
            _ = AwCrashLog.WriteCrash("Main", ex, isTerminating: true);
            throw;
        }
        finally
        {
            AwAppHost.Reset();
        }
    }
}
