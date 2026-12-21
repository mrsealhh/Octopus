using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using AwA.Arc;
using AwA.Arc.Fonts;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.DevTools;
using AwAUI.Media.Desktop;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Remote;

namespace Octopus.Mobile.Desktop;

/// <summary>
/// Phone-sized (390x844) desktop preview host for <see cref="MobileAwApplication"/> with F12 DevTools.
/// Supports <c>--software</c>, <c>--devtools</c>, <c>--dark</c>, <c>--light</c>, <c>--demo</c>,
/// <c>--width &lt;px&gt;</c>, and <c>--height &lt;px&gt;</c>.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var dataDirectory = ResolveDataDirectory();
        Directory.CreateDirectory(dataDirectory);
        MobilePreferences.Current.Load(dataDirectory);

        var openDevTools = HasFlag(args, "--devtools");
        var forceDark = HasFlag(args, "--dark");
        var forceLight = HasFlag(args, "--light");
        var demoMode = HasFlag(args, "--demo") || MobileHost.IsDemoEnvironmentRequested();
        var width = ParseDimension(args, "--width", (float)MobileAwApplication.PreviewWidth, min: 320, max: 1440);
        var height = ParseDimension(args, "--height", (float)MobileAwApplication.PreviewHeight, min: 568, max: 2560);

        ConfigurePreviewHost(dataDirectory, demoMode, forceDark, forceLight);

        var application = new MobileAwApplication();

        using var builder = AwAppBuilder.Create()
            .ConfigureFonts(static fonts => fonts.UseArcFonts())
            .UseMedia()
            .UseAppId("dev.octopus.mobile.preview")
            .UseShutdownMode(ShutdownMode.OnMainWindowClose)
            .UseWindow(options =>
            {
                options.Title = "Octopus Mobile";
                options.Size = new Size(width, height);
                options.MinWidth = 320;
                options.MinHeight = 568;
                options.Resizable = true;
                options.StartupLocation = WindowStartupLocation.CenterScreen;
            })
            .ConfigureHost((host, ctx) =>
            {
                host.Root.UseArcFonts();
                ArcTheme.Attach(host.Root);

                if (application.PlatformBridge is { } bridge)
                {
                    bridge.AttachWindow(host.Window);
                    host.SafeAreaChanged += bridge.SafeArea.UpdateSafeArea;
                }

                // F12 toggles DevTools automatically once attached.
                var panel = DevToolsPanel.Attach(host, ctx.Platform, ctx.Renderer, ctx.TextEngine);
                if (openDevTools)
                {
                    panel.Open();
                }
            });

        return builder.RunApplication(application, args);
    }

    private static void ConfigurePreviewHost(string dataDirectory, bool demoMode, bool forceDark, bool forceLight)
    {
        if (forceDark)
        {
            MobilePreferences.Current.ThemeMode = MobileThemeMode.Dark;
        }
        else if (forceLight)
        {
            MobilePreferences.Current.ThemeMode = MobileThemeMode.Light;
        }

        MobileHost.DeviceName = $"{Environment.MachineName} (Mobile Preview)";
        if (demoMode)
        {
            MobileHost.Workspace = new DemoWorkspace();
            MobileHost.Account = new DemoAccount();
        }
        else
        {
            MobileHost.RemoteStore = new FileMobileRemoteStore(dataDirectory);
        }

        MobileHost.OpenBrowser = OpenBrowser;
        MobileHost.SupportsAppleSignIn = false;
        MobileHost.SupportsExternalTopUp = true;
    }

    private static string ResolveDataDirectory() =>
        Environment.GetEnvironmentVariable("OCTOPUS_MOBILE_DATA_DIR") is { Length: > 0 } given
            ? given
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Octopus", "mobile-awaui-preview");

    private static bool HasFlag(string[] args, string flag)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static float ParseDimension(string[] args, string flag, float fallback, float min, float max)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)
                && float.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                && float.IsFinite(parsed))
            {
                return Math.Clamp(parsed, min, max);
            }
        }
        return fallback;
    }

    private static void OpenBrowser(Uri address)
    {
        if (address.Scheme is not ("https" or "http")) return;
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                Process.Start("open", [address.AbsoluteUri])?.Dispose();
            }
            else if (OperatingSystem.IsWindows())
            {
                Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            }
            else
            {
                Process.Start("xdg-open", [address.AbsoluteUri])?.Dispose();
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
        }
    }
}
