using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Sessions;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Voice;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileNavigationAndTabsTests
{
    [Fact]
    public void FourTabs_SwitchBetweenActivityBotsDevicesAndMe()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);
        Assert.Equal(MainTabsPage.TabActivityId, mainTabs.ActiveTabId);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "activity-tab-view"));

        mainTabs.SelectTab(MainTabsPage.TabBotsId);
        session.PumpFrames(3);
        phone.Host.RunFrame();
        Assert.Equal(MainTabsPage.TabBotsId, mainTabs.ActiveTabId);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "bots-tab-view"));

        mainTabs.SelectTab(MainTabsPage.TabHostsId);
        session.PumpFrames(3);
        phone.Host.RunFrame();
        Assert.Equal(MainTabsPage.TabHostsId, mainTabs.ActiveTabId);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "devices-tab-view"));

        mainTabs.SelectTab(MainTabsPage.TabAccountId);
        session.PumpFrames(3);
        phone.Host.RunFrame();
        Assert.Equal(MainTabsPage.TabAccountId, mainTabs.ActiveTabId);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "account-tab-view"));
    }

    [Fact]
    public async Task WelcomePage_TransitionsToMainTabs_AfterSignInOrLocalMode()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: false, localOnly: false);
        using var phone = session.LaunchPhone();

        Assert.Null(phone.Shell.MainTabs);
        Assert.IsType<WelcomePage>(phone.Shell.TopPage);

        await session.Account.SignInAsync("https://octoterm.si", ct);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        Assert.NotNull(phone.Shell.MainTabs);
        Assert.IsType<MainTabsPage>(phone.Shell.TopPage);

        await session.Account.SignOutAsync(ct);
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.IsType<WelcomePage>(phone.Shell.TopPage);

        session.Account.UseLocalOnly();
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.IsType<MainTabsPage>(phone.Shell.TopPage);
    }

    [Fact]
    public void NavigationStack_PushesAndPopsAllCoreMobilePages()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var shell = phone.Shell;
        var host = session.Workspace.Hosts[0];
        var project = host.Projects[0];
        var sessionItem = project.Sessions[0];
        var bot = host.Bots[0];
        var passwordHost = session.Workspace.Hosts.First(static h => h.AcceptsPassword);

        shell.ShowHost(host);
        session.PumpFrames(2);
        Assert.IsType<HostPage>(shell.TopPage);

        shell.ShowProjectHub(project);
        session.PumpFrames(2);
        Assert.IsType<ProjectHubPage>(shell.TopPage);

        shell.ShowSessionDetails(sessionItem);
        session.PumpFrames(2);
        Assert.IsType<SessionDetailPage>(shell.TopPage);

        shell.ShowBot(bot);
        session.PumpFrames(2);
        Assert.IsType<BotDetailPage>(shell.TopPage);

        shell.ShowBotCalendar(bot);
        session.PumpFrames(2);
        Assert.IsType<BotCalendarPage>(shell.TopPage);

        shell.ShowFiles(project);
        session.PumpFrames(2);
        Assert.IsType<FilesPage>(shell.TopPage);

        shell.ShowChanges(project);
        session.PumpFrames(2);
        Assert.IsType<ChangesPage>(shell.TopPage);

        shell.ShowAddHost("192.168.1.20:7420");
        session.PumpFrames(2);
        Assert.IsType<AddHostPage>(shell.TopPage);

        shell.ShowPairing(host);
        session.PumpFrames(2);
        Assert.IsType<PairingPage>(shell.TopPage);

        shell.ShowAccessPassword(passwordHost);
        session.PumpFrames(2);
        Assert.IsType<AccessPasswordPage>(shell.TopPage);

        shell.ShowCustomServer("https://relay.example.com");
        session.PumpFrames(2);
        Assert.IsType<CustomServerPage>(shell.TopPage);

        shell.ShowSettings();
        session.PumpFrames(2);
        Assert.IsType<SettingsPage>(shell.TopPage);

        shell.ShowVoiceSettings();
        session.PumpFrames(2);
        Assert.IsType<VoiceSettingsPage>(shell.TopPage);

        shell.ShowUpdates();
        session.PumpFrames(2);
        Assert.IsType<UpdatesPage>(shell.TopPage);

        shell.ShowWallet();
        session.PumpFrames(2);
        Assert.IsType<WalletPage>(shell.TopPage);
        Assert.True(shell.StackDepth >= 16);

        Assert.True(shell.Back());
        Assert.IsType<UpdatesPage>(shell.TopPage);

        shell.ShowFirst();
        session.PumpFrames(2);
        Assert.Equal(1, shell.StackDepth);
        Assert.IsType<MainTabsPage>(shell.TopPage);
    }

    [Fact]
    public void DeepLinks_RouteToTabsPairingAndQuickDispatch()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        MobileHost.HandleDeepLink(new Uri("octopus://bots"));
        session.PumpFrames(2);
        Assert.Equal(MainTabsPage.TabBotsId, phone.Shell.MainTabs!.ActiveTabId);

        MobileHost.HandleDeepLink(new Uri("octopus://devices"));
        session.PumpFrames(2);
        Assert.Equal(MainTabsPage.TabHostsId, phone.Shell.MainTabs!.ActiveTabId);

        MobileHost.HandleDeepLink(new Uri("octopus://dispatch"));
        session.PumpFrames(2);
        Assert.Equal(MainTabsPage.TabActivityId, phone.Shell.MainTabs!.ActiveTabId);
        Assert.True(phone.Shell.MainTabs.IsQuickDispatchOpen);

        MobileHost.HandleDeepLink(new Uri("octopus://pair?addr=192.168.1.99:7420"));
        session.PumpFrames(2);
        Assert.IsType<AddHostPage>(phone.Shell.TopPage);
    }
}
