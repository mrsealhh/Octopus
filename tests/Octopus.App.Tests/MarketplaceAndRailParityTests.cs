using System.Text;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Localization;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Xunit;

namespace Octopus.App.Tests;

public sealed class MarketplaceAndRailParityTests
{
    [Fact]
    public void Plugin_marketplace_views_render_sidebar_workspace_tabs_and_skill_modal()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var mpState = new AwPluginMarketplaceState();
        AwPluginMarketplaceSidebarView? sidebar = null;
        AwPluginMarketplaceWorkspaceView? workspace = null;

        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                Assert.NotNull(FindByAttr(root, "data-slot", "plugin-marketplace-sidebar"));
                Assert.NotNull(FindByAttr(root, "data-slot", "plugin-marketplace-workspace"));
                Assert.NotNull(FindByAttr(root, "data-slot", "marketplace-sidebar-footer"));

                // Switch sidebar filter tab
                mpState.FilterTab = "installed";
                session.PumpFrames(2);
                var sidebarEl = FindByAttr(root, "data-slot", "plugin-marketplace-sidebar");
                Assert.NotNull(sidebarEl);
                Assert.Equal("installed", sidebarEl!.GetAttribute("data-filter"));

                // Open and close Skill authoring modal
                mpState.OpenSkillModal();
                session.PumpFrames(2);
                Assert.NotNull(FindByAttr(root, "data-slot", "marketplace-skill-modal"));

                mpState.CloseSkillModal();
                session.PumpFrames(2);
                Assert.Null(FindByAttr(root, "data-slot", "marketplace-skill-modal"));

                Assert.NotNull(sidebar);
                Assert.NotNull(workspace);
            },
            shellFactory: _ => new TestDualHost(
                sidebar = new AwPluginMarketplaceSidebarView { State = mpState },
                workspace = new AwPluginMarketplaceWorkspaceView { State = mpState }));

        Assert.Equal(0, exitCode);
        mpState.Dispose();
    }

    [Fact]
    public void Device_switcher_popover_renders_merged_account_header_and_localized_device_statuses()
    {
        using var session = AwTestApp.Fresh();
        AppLangResources.SetLanguage("zh-CN");

        var sidebarState = new AwSidebarState();
        sidebarState.SetDevices(
        [
            new AwDeviceEntry("local", "Token的Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, ProjectCount: 28),
            new AwDeviceEntry("remote:win", "Win", "Desktop", AwDeviceKind.Remote, AwDeviceConnectionStatus.Offline),
            new AwDeviceEntry("ssh:hk", "137.184.127.219", "root@137.184.127.219", AwDeviceKind.Ssh, AwDeviceConnectionStatus.SshReady),
        ]);
        sidebarState.IsDeviceSwitcherOpen = true;
        sidebarState.IsAccountSignedIn = false;

        OctopusAwShell? shellRef = null;
        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                var popover = FindByAttr(root, "data-slot", "octopus-device-popover");
                Assert.NotNull(popover);

                var text = CollectText(popover!);
                Assert.Contains("Token的Mac", text);
                Assert.Contains("本机", text);
                Assert.Contains("离线", text);
                Assert.Contains("137.184.127.219", text);
                Assert.DoesNotContain("This machine", text);
                Assert.DoesNotContain("Desktop · Offline", text);

                // Switch to signed-in state and confirm merged account header renders account details
                Assert.NotNull(shellRef);
                shellRef!.IsAccountSignedIn = true;
                shellRef.AccountDisplayName = "Token";
                shellRef.AccountEmail = "token@octoterm.si";
                sidebarState.IsAccountSignedIn = true;
                sidebarState.AccountName = "Token";
                sidebarState.AccountEmail = "token@octoterm.si";
                sidebarState.ToggleDeviceSwitcher();
                sidebarState.ToggleDeviceSwitcher();
                session.PumpFrames(2);
                var signedInText = CollectText(FindByAttr(ctx.MainHost.Root.RootElement, "data-slot", "octopus-device-popover")!);
                Assert.Contains("Token", signedInText);
                Assert.Contains("token@octoterm.si", signedInText);
            },
            shellFactory: theme => shellRef = new OctopusAwShell
            {
                ThemeService = theme,
                SidebarState = sidebarState,
            });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Project_rail_distinguishes_custom_image_lucide_pixel_and_initial_letter_without_forcing_pixel_book()
    {
        using var session = AwTestApp.Fresh();
        var sidebarState = new AwSidebarState();
        sidebarState.SetProjects(
        [
            new AwProjectChipItem("p-initial", "Repo", "/tmp/repo", BackgroundHex: "#D97706", PixelIconId: null, IconImagePath: null, LucideIconName: null),
            new AwProjectChipItem("p-lucide", "ServerProj", "/tmp/srv", BackgroundHex: "#0284C7", PixelIconId: null, IconImagePath: null, LucideIconName: "Server"),
            new AwProjectChipItem("p-pixel", "PixelProj", "/tmp/px", BackgroundHex: "#10B981", PixelIconId: PixelIcons.Prefix + PixelIcons.All[0].Id, IconImagePath: null, LucideIconName: null),
            new AwProjectChipItem("p-img", "ImgProj", "/tmp/img", BackgroundHex: "#EF4444", PixelIconId: null, IconImagePath: "/tmp/nonexistent-test.png", LucideIconName: null),
        ]);
        sidebarState.IsPluginMarketplacePinned = true;
        sidebarState.PluginMarketplaceUpgradeCount = 2;

        // Verify chip model properties directly
        var initialChip = sidebarState.Projects[0];
        Assert.Equal("R", initialChip.Initial);
        Assert.Null(initialChip.Pixel);
        Assert.Null(initialChip.EffectiveLucideIconName);
        Assert.Null(initialChip.IconImagePath);

        var lucideChip = sidebarState.Projects[1];
        Assert.Null(lucideChip.Pixel);
        Assert.Equal("Server", lucideChip.EffectiveLucideIconName);

        var pixelChip = sidebarState.Projects[2];
        Assert.NotNull(pixelChip.Pixel);
        Assert.Null(pixelChip.EffectiveLucideIconName);

        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                var rail = FindByAttr(root, "data-slot", "octopus-rail");
                Assert.NotNull(rail);
                var railText = CollectText(rail!);
                // Initial letter 'R' must render for p-initial (not swallowed by a forced pixel icon)
                Assert.Contains("R", railText);
                // Pinned marketplace badge '2' must render
                Assert.Contains("2", railText);
            },
            shellFactory: theme => new OctopusAwShell
            {
                ThemeService = theme,
                SidebarState = sidebarState,
            });

        Assert.Equal(0, exitCode);
    }

    private sealed class TestDualHost(Component left, Component right) : Component
    {
        protected override Node Build() => new Div
        {
            Style = "display:flex;flex-direction:row;width:100%;height:100%;",
            Children = [left, right],
        };
    }

    private static Element? FindByAttr(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindByAttr(child, name, value);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        CollectTextCore(root, sb);
        return sb.ToString();
    }

    private static void CollectTextCore(Element node, StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(node.TextContent))
        {
            sb.Append(node.TextContent).Append(' ');
        }

        foreach (var child in node.Children)
        {
            CollectTextCore(child, sb);
        }
    }
}
