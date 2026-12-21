using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ApplicationBootstrapTests
{
    [Fact]
    public void OctopusAwApplication_starts_under_DesktopApplicationLifetime_and_mounts_shell()
    {
        using var session = AwTestApp.Fresh();

        var exitCode = session.RunDesktop(ctx =>
        {
            Assert.NotNull(ctx.Lifetime.MainWindow);
            Assert.Equal("Octopus", ctx.Lifetime.MainWindow!.Options.Title);
            Assert.NotNull(ctx.Application.ThemeService);
            Assert.NotNull(ctx.Application.PlatformServices);

            var shellElement = FindByAttribute(ctx.MainHost.Root.RootElement, "data-slot", "octopus-shell");
            Assert.NotNull(shellElement);
            Assert.NotNull(FindByAttribute(ctx.MainHost.Root.RootElement, "data-slot", "octopus-topbar"));
            Assert.NotNull(FindByAttribute(ctx.MainHost.Root.RootElement, "data-slot", "octopus-rail"));
            Assert.NotNull(FindByAttribute(ctx.MainHost.Root.RootElement, "data-slot", "octopus-workspace"));
            Assert.True(ctx.MainHost.Root.FrameNumber > 0);
        });

        Assert.Equal(0, exitCode);
        Assert.Null(Application.Current);
    }

    [Fact]
    public void OctopusAwApplication_starts_under_SingleViewApplicationLifetime_and_mounts_shell()
    {
        using var session = AwTestApp.Fresh();
        using var handle = session.AttachSingleView(initialDark: true);

        Assert.NotNull(handle.Application.ThemeService);
        Assert.True(handle.Application.ThemeService!.IsDark);
        Assert.Equal("dark", handle.Root.RootElement.GetAttribute("data-arc-theme"));
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "octopus-shell"));
        Assert.True(handle.Root.FrameNumber > 0);
    }

    [Fact]
    public async Task Platform_service_adapters_work_against_HeadlessPlatform_test_doubles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var services = session.PlatformServices;

        // Dispatcher
        Assert.True(services.Dispatcher.CheckAccess());
        var ran = false;
        await services.Dispatcher.InvokeAsync(() => ran = true, ct);
        Assert.True(ran);

        // Clipboard
        Assert.True(services.Clipboard.IsSupported);
        Assert.True(await services.Clipboard.SetTextAsync("hello awaui", ct));
        Assert.Equal("hello awaui", await services.Clipboard.GetTextAsync(ct));

        // Storage picker
        Assert.True(services.StoragePicker.IsSupported);
        session.Platform.HeadlessStorageProvider.EnqueueOpenFile(new HeadlessStorageFile("sample.txt", "octopus"));
        var picked = await services.StoragePicker.OpenFileAsync(new FilePickerOptions { Title = "Pick" }, ct);
        Assert.NotNull(picked);
        Assert.Equal("sample.txt", picked!.Name);

        // Launcher
        Assert.True(services.Launcher.IsSupported);
        var uri = new Uri("https://octoterm.si/");
        Assert.True(services.Launcher.CanLaunchUri(uri));
        Assert.True(await services.Launcher.LaunchUriAsync(uri, ct));
        Assert.Single(session.Platform.HeadlessLauncher.LaunchUriCalls, uri);

        // Tray
        Assert.True(services.Tray.IsSupported);
        Assert.True(services.Tray.Show(toolTip: "Octopus"));
        Assert.True(services.Tray.IsVisible);
        services.Tray.Hide();
        Assert.False(services.Tray.IsVisible);

        // Notifications
        Assert.True(services.Notifications.IsSupported);
        var id = await services.Notifications.ShowAsync("Build", "Passed", "notif-1", ct);
        Assert.Equal("notif-1", id);
        Assert.Single(session.Platform.HeadlessNotifications.ActiveNotifications);
    }

    [Fact]
    public void TempAppPaths_is_isolated_outside_real_user_octopus_folder()
    {
        using var session = AwTestApp.Fresh();
        var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
        Assert.False(session.Paths.DataDirectory.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));
        Assert.False(session.Paths.Home.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));
    }

    private static Element? FindByAttribute(Element root, string name, string expectedValue)
    {
        if (string.Equals(root.GetAttribute(name), expectedValue, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expectedValue) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
