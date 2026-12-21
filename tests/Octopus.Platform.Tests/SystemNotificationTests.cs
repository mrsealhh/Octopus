using Microsoft.Extensions.DependencyInjection;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public sealed class SystemNotificationTests
{
    [Fact]
    public void Platform_extensions_register_expected_system_notification_service()
    {
        using var mac = new ServiceCollection().AddMacOSPlatform().BuildServiceProvider();
        Assert.IsType<MacSystemNotificationService>(mac.GetRequiredService<ISystemNotificationService>());

        using var win = new ServiceCollection().AddWindowsPlatform().BuildServiceProvider();
        Assert.IsType<NoSystemNotificationService>(win.GetRequiredService<ISystemNotificationService>());

        using var linux = new ServiceCollection().AddLinuxPlatform().BuildServiceProvider();
        Assert.IsType<NoSystemNotificationService>(linux.GetRequiredService<ISystemNotificationService>());
    }

    [Fact]
    public void MacSystemNotificationService_builds_positional_osascript_arguments_without_injection()
    {
        var withSound = MacSystemNotificationService.BuildStartInfo("Project \"A\"", "Task 'done'\nnow", playSound: true);
        Assert.Equal("/usr/bin/osascript", withSound.FileName);
        Assert.False(withSound.UseShellExecute);
        Assert.Equal(5, withSound.ArgumentList.Count);
        Assert.Equal("-e", withSound.ArgumentList[0]);
        Assert.Contains("sound name \"default\"", withSound.ArgumentList[1], StringComparison.Ordinal);
        Assert.Equal("--", withSound.ArgumentList[2]);
        Assert.Equal("Project \"A\"", withSound.ArgumentList[3]);
        Assert.Equal("Task 'done'\nnow", withSound.ArgumentList[4]);

        var silent = MacSystemNotificationService.BuildStartInfo("Title", "Body", playSound: false);
        Assert.DoesNotContain("sound name", silent.ArgumentList[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("si.octoterm.octopus", "/Applications/Octopus.app", true)]
    [InlineData("si.octoterm.octopus", "/Applications/Octopus.app/", true)]
    [InlineData("si.octoterm.octopus", "/Users/dev/Build/Octopus.APP", true)]
    [InlineData(null, "/Applications/Octopus.app", false)]
    [InlineData("", "/Applications/Octopus.app", false)]
    [InlineData("si.octoterm.octopus", "/Users/dev/bin/Debug/net11.0", false)]
    [InlineData("si.octoterm.octopus", null, false)]
    public void MacSystemNotificationService_detects_app_bundle_for_native_notifications(string? bundleId, string? bundlePath, bool expected)
    {
        Assert.Equal(expected, MacSystemNotificationService.IsValidAppBundle(bundleId, bundlePath));
    }

    [Fact]
    public void MacSystemNotificationService_initialize_is_safe_outside_app_bundle()
    {
        var service = new MacSystemNotificationService();
        service.Initialize();
    }

    [Fact]
    public void MacSystemNotificationService_loads_native_user_notifications_primitives_on_macos()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        Assert.True(MacSystemNotificationService.AreUserNotificationsClassesLoaded());
        Assert.NotEqual(IntPtr.Zero, MacSystemNotificationService.EnsureDelegateClass());
        Assert.NotEqual(IntPtr.Zero, MacSystemNotificationService.EnsureAuthBlock());
    }
}
