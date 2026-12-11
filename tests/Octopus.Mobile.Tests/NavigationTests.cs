using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Octopus.Mobile.Account;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using TKCode.Arc.Mobile;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>The hierarchy of layout A: hosts, one host's projects and sessions, one session's terminal.</summary>
public class NavigationTests
{
    [AvaloniaFact]
    public void Only_the_pages_keep_clear_of_the_system_bars_so_the_safe_area_is_not_counted_twice()
    {
        // Avalonia pads a top level's content by the safe area unless told not to; Page.SafeArea already does it.
        using var phone = new Phone();
        Assert.False(TopLevel.GetAutoSafeAreaPadding(phone.Shell));
    }

    [AvaloniaFact]
    public void The_first_page_groups_the_hosts_and_says_what_waits()
    {
        using var phone = new Phone();
        var hosts = (HostsViewModel)phone.Top<HostsPage>().DataContext!;

        Assert.Equal(["MacBook Pro", "工作站"], hosts.Online.Select(row => row.Name));
        // Offline, paired or only of the account: named, faded, and nothing happens on a tap.
        Assert.Equal(["Mac mini", "旧笔记本"], hosts.Offline.Select(row => row.Name));
        Assert.All(hosts.Offline, row => Assert.True(row.IsDimmed));
        Assert.Equal("3 天前在线", hosts.Offline[1].Summary);
        Assert.Equal(["Windows 台式机", "Linux 服务器"], hosts.Unpaired.Select(row => row.Name));

        var mac = hosts.Online[0];
        Assert.Equal("局域网 · 3 个项目", mac.Summary);
        Assert.True(mac.IsWaiting);
        Assert.Equal("1 等你", mac.PillText);
        // Nothing waits or works on the second one.
        Assert.True(hosts.Online[1].IsIdle);
        Assert.False(hosts.Offline[0].OpenCommand.CanExecute(null));
        // One takes its access password (a lock), the other only pairs.
        Assert.Equal(("密码", true, "中转 · 可用访问密码进入"), (hosts.Unpaired[0].PillText, hosts.Unpaired[0].IsPasswordAction, hosts.Unpaired[0].Summary));
        Assert.Equal(("配对", false), (hosts.Unpaired[1].PillText, hosts.Unpaired[1].IsPasswordAction));

        // Scheme A: legacy 4-tab bar is removed; Devices hub surfaces cross-host attention + online device cards + unpaired/offline/phones.
        Assert.Equal(2, hosts.AttentionSessions.Count);
        Assert.True(hosts.HasAnyAttention);
        Assert.Null(phone.Top<HostsPage>().FindControl<Control>("MainTabbar"));
        var devicesView = phone.Top<HostsPage>().GetVisualDescendants().OfType<DevicesTabView>().Single();
        Assert.NotNull(devicesView.FindControl<Control>("OnlineLocalSection"));
        Assert.NotNull(devicesView.FindControl<Control>("UnpairedGroup"));
        Assert.NotNull(devicesView.FindControl<Control>("OfflineGroup"));
        Assert.NotNull(devicesView.FindControl<Control>("OtherDevicesSection"));
        Assert.False(hosts.IsEmpty);
        Assert.Equal("Demo", hosts.AccountName);
        hosts.OpenAccountCommand.Execute(null);
        Assert.True(hosts.IsAccountOpen);
        Assert.False(hosts.IsLocalOpen);
    }

    [AvaloniaFact]
    public void A_host_opens_its_projects_and_a_session_opens_its_terminal()
    {
        using var phone = new Phone();
        var hosts = (HostsViewModel)phone.Top<HostsPage>().DataContext!;

        hosts.Online[0].OpenCommand.Execute(null);
        Phone.Settle();
        var host = (HostViewModel)phone.Top<HostPage>().DataContext!;
        Assert.Equal("MacBook Pro", host.Title);
        Assert.Equal(["Octopus · ~/code/Octopus", "OctopusServer · ~/code/OctopusServer", "TKCode.Arc · ~/code/TKCode.Arc"], host.Sections.Select(s => s.Header));
        var waiting = host.Sections[0].Sessions[0];
        Assert.Equal("远程协议握手实现", waiting.Title);
        Assert.True(waiting.IsWaiting);
        Assert.Equal("等你", waiting.StatusText);
        Assert.Equal("要运行 dotnet test 吗？", waiting.Preview);
        // Five sessions on this host, each a row.
        Assert.Equal(5, phone.Shell.Top!.GetVisualDescendants().OfType<ListItem>().Count(row => row.DataContext is Octopus.Mobile.Common.SessionRowViewModel));

        waiting.OpenCommand.Execute(null);
        Phone.Settle();
        var terminal = (TerminalViewModel)phone.Top<TerminalPage>().DataContext!;
        Assert.Equal("远程协议握手实现", terminal.Title);
        Assert.Equal("Octopus · MacBook Pro · 局域网", terminal.Location);
        Assert.Equal(3, phone.Shell.Stack!.Depth);

        terminal.BackCommand.Execute(null);
        Phone.Settle();
        phone.Top<HostPage>();
        host.BackCommand.Execute(null);
        Phone.Settle();
        phone.Top<HostsPage>();
    }

    [AvaloniaFact]
    public void Leaving_a_terminal_ends_its_connection_but_covering_it_does_not()
    {
        using var phone = new Phone();
        var session = phone.Workspace.Hosts[0].Projects[0].Sessions[0];
        phone.Shell.ShowHost(session.Project.Host);
        phone.Shell.ShowSession(session);
        Assert.True(Phone.Until(() => phone.Workspace.ConnectionOf(session) is not null));
        var connection = phone.Workspace.ConnectionOf(session)!;

        phone.Shell.Back();
        Assert.True(Phone.Until(() => connection.Exited.IsCompleted));
    }

    [AvaloniaFact]
    public void The_new_sheet_starts_an_agent_or_a_terminal_in_the_chosen_project()
    {
        using var phone = new Phone();
        var mac = phone.Workspace.Hosts[0];
        phone.Shell.ShowHost(mac);
        Phone.Settle();
        var host = (HostViewModel)phone.Top<HostPage>().DataContext!;
        var sheet = host.NewSession;

        host.OpenNewSessionCommand.Execute(null);
        Phone.Settle();
        Assert.True(sheet.IsOpen);
        Assert.Equal(["Claude", "Codex", "终端"], sheet.Kinds);
        Assert.True(sheet.Projects[0].IsSelected);
        Assert.True(sheet.IsAgent);
        Assert.Equal(["Fable 5.2", "Opus 5.5", "Sonnet 5.5"], sheet.Models);
        Assert.Equal("智能体默认", sheet.ModelText);
        // The model sheet lists the default and the agent's models.
        var models = phone.Top<HostPage>().FindControl<ActionSheet>("ModelSheet")!;
        Assert.Equal(4, models.Actions.Count);

        // An agent in the second project, with a model and a prompt.
        sheet.Projects[1].ChooseCommand.Execute(null);
        Assert.False(sheet.Projects[0].IsSelected);
        sheet.SelectedKind = 1;
        Assert.Equal(["GPT-6", "GPT-6 mini"], sheet.Models);
        Assert.Equal(3, models.Actions.Count);
        sheet.SelectModelCommand.Execute("GPT-6 mini");
        sheet.Prompt = "给控制连接加设备签名校验\n先写测试";
        sheet.CreateCommand.Execute(null);
        Phone.Settle();

        Assert.False(sheet.IsOpen);
        var created = mac.Projects[1].Sessions[^1];
        Assert.Equal(SessionKind.Agent, created.Kind);
        Assert.Equal("codex", created.AgentId);
        Assert.Equal("给控制连接加设备签名校验", created.Title);
        Assert.Equal("GPT-6 mini · 高", created.Detail);
        // The new session's terminal is on top, and going back shows it in its project.
        var terminal = (TerminalViewModel)phone.Top<TerminalPage>().DataContext!;
        Assert.Same(created, terminal.Session);
        terminal.BackCommand.Execute(null);
        Phone.Settle();
        Assert.Equal(2, host.Sections[1].Sessions.Count);

        // A plain terminal has no model, effort or prompt.
        host.OpenNewSessionCommand.Execute(null);
        sheet.SelectedKind = 2;
        Assert.False(sheet.IsAgent);
        sheet.CreateCommand.Execute(null);
        Phone.Settle();
        var shell = mac.Projects[0].Sessions[^1];
        Assert.Equal(SessionKind.Terminal, shell.Kind);
        Assert.Null(shell.AgentId);
    }

    [AvaloniaFact]
    public void Pairing_shows_the_number_and_the_host_joins_the_list_once_it_allows()
    {
        // Long enough that the number is seen before the host allows, even on a slow machine.
        using var phone = new Phone(pairingDelay: TimeSpan.FromSeconds(1));
        var hosts = (HostsViewModel)phone.Top<HostsPage>().DataContext!;
        var linux = phone.Workspace.Hosts.Single(host => host.Id == "linux");

        hosts.Unpaired.Single(row => row.Host == linux).OpenCommand.Execute(null);
        var pairing = (PairingViewModel)phone.Top<PairingPage>().DataContext!;
        Assert.Equal("Linux 服务器", pairing.HostName);
        Assert.True(Phone.Until(() => pairing.HasCode));
        Assert.Equal("482 913", pairing.Code);
        Assert.True(pairing.IsComparing);

        // The made-up host allows after a moment: the page leaves by itself.
        Assert.True(Phone.Until(() => linux.IsPaired && phone.Shell.Top is HostsPage));
        Assert.DoesNotContain(hosts.Unpaired, row => row.Host == linux);
        Assert.Contains(hosts.Online, row => row.Name == "Linux 服务器");
    }

    [AvaloniaFact]
    public void Cancelling_a_pairing_leaves_the_host_unpaired()
    {
        using var phone = new Phone(pairingDelay: TimeSpan.FromSeconds(2));
        var linux = phone.Workspace.Hosts.Single(host => host.Id == "linux");
        phone.Shell.ShowPairing(linux);
        var pairing = (PairingViewModel)phone.Top<PairingPage>().DataContext!;

        pairing.CancelCommand.Execute(null);
        Phone.Settle(400);

        phone.Top<HostsPage>();
        Assert.False(linux.IsPaired);
        Assert.False(pairing.HasFailed);
    }

    [AvaloniaFact]
    public void Signed_out_the_first_page_is_the_login_page_with_only_email_and_third_party_sign_in()
    {
        var prevApple = MobileHost.SupportsAppleSignIn;
        try
        {
            MobileHost.SupportsAppleSignIn = false;
            using var phone = new Phone(signedIn: false);
            var page = phone.Top<WelcomePage>();
            var welcome = (WelcomeViewModel)page.DataContext!;
            Assert.True(Phone.Until(() => welcome.IsReady));
            Assert.Equal(1, phone.Shell.Stack!.Depth);
            Assert.False(welcome.IsOnTop);
            Assert.Null(page.Header);

            // Mandatory login: no local-network or custom-server rows exist on the login page.
            Assert.Empty(page.GetVisualDescendants().OfType<ListItem>());
            Assert.True(welcome.ShowEmailLogin);
            Assert.True(welcome.ShowGitHubLogin);
            Assert.True(welcome.ShowGoogleLogin);
            Assert.False(welcome.ShowAppleLogin);

            // Email verification-code flow signs in and replaces the stack with HostsPage.
            welcome.Email = "ada@example.com";
            welcome.SendCodeCommand.Execute(null);
            Assert.True(Phone.Until(() => welcome.IsCodeStep));
            Assert.Equal("ada@example.com", welcome.NormalizedEmailDisplay);

            welcome.Code = "123456";
            Assert.True(Phone.Until(() => phone.Shell.Top is HostsPage));
            Assert.True(phone.Account.IsSignedIn);
        }
        finally
        {
            MobileHost.SupportsAppleSignIn = prevApple;
        }
    }

    [AvaloniaFact]
    public void A_third_party_sign_in_that_is_cancelled_brings_the_login_options_back()
    {
        using var phone = new Phone(signedIn: false, signInDelay: TimeSpan.FromMinutes(1));
        var welcome = (WelcomeViewModel)phone.Top<WelcomePage>().DataContext!;
        Assert.True(Phone.Until(() => welcome.IsReady));

        welcome.SignInWithGitHubCommand.Execute(null);
        Assert.True(Phone.Until(() => welcome.IsOAuthWaiting));
        Assert.Equal("GitHub", welcome.ActiveOAuthProviderName);
        Assert.Equal("octopus.example", phone.Opened?.Host);

        welcome.CancelOAuthCommand.Execute(null);
        Assert.False(welcome.IsOAuthWaiting);
        Assert.False(welcome.HasError);
        Assert.True(welcome.IsEmailStep);
        Assert.False(phone.Account.IsSignedIn);
    }

    [AvaloniaFact]
    public void Local_only_cannot_bypass_mandatory_login()
    {
        using var phone = new Phone(signedIn: false);
        phone.Account.UseLocalOnly();
        Phone.Pump();

        Assert.False(phone.Account.IsLocalOnly);
        Assert.False(phone.Account.IsSignedIn);
        phone.Top<WelcomePage>();
        Assert.Equal(1, phone.Shell.Stack!.Depth);
    }

    [AvaloniaFact]
    public void An_empty_list_says_what_is_missing_and_offers_to_add_a_computer()
    {
        using var signedIn = new Phone();
        signedIn.Workspace.Hosts.Clear();
        Phone.Pump();
        var account = (HostsViewModel)signedIn.Top<HostsPage>().DataContext!;
        Assert.True(account.IsEmpty);
        Assert.Equal("这个账号下还没有开启远程访问的电脑。", account.EmptyText);
        Assert.True(signedIn.Top<HostsPage>().GetVisualDescendants().OfType<DevicesTabView>().Single().FindControl<Control>("AddHostButton")!.IsEffectivelyVisible);
        Assert.True(signedIn.Top<HostsPage>().FindControl<Control>("NavAddHostButton")!.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void Signing_out_closes_every_page()
    {
        // The made-up account confirms a new sign-in by itself: slowly here, so the welcome page is still there to see.
        using var phone = new Phone(signInDelay: TimeSpan.FromMinutes(1));
        var session = phone.Workspace.Hosts[0].Projects[0].Sessions[0];
        phone.Shell.ShowHost(session.Project.Host);
        phone.Shell.ShowSession(session);
        Assert.True(Phone.Until(() => phone.Workspace.ConnectionOf(session) is not null));
        var connection = phone.Workspace.ConnectionOf(session)!;

        phone.Account.SignOut();
        Phone.Pump();

        phone.Top<WelcomePage>();
        Assert.Equal(1, phone.Shell.Stack!.Depth);
        Assert.True(Phone.Until(() => connection.Exited.IsCompleted));
    }

    [AvaloniaFact]
    public void SchemeA_activity_inbox_jumps_to_terminal_and_account_tab_manages_web_and_custom_server()
    {
        using var phone = new Phone();
        var page = phone.Top<HostsPage>();
        var hosts = (HostsViewModel)page.DataContext!;

        // Tab 0 (Activity): waiting + error sessions surface at top and jump straight to TerminalPage.
        Assert.Equal(HostsViewModel.TabActivity, hosts.SelectedTab);
        Assert.Equal("动态", hosts.CurrentTabTitle);
        Assert.Equal(2, hosts.AttentionSessions.Count);
        var attention = hosts.AttentionSessions[0];
        Assert.Equal("远程协议握手实现", attention.Title);
        Assert.Contains("MacBook Pro", attention.ContextLine);

        attention.OpenCommand.Execute(null);
        Phone.Settle();
        var terminal = (TerminalViewModel)phone.Top<TerminalPage>().DataContext!;
        Assert.Same(attention.Session, terminal.Session);
        terminal.BackCommand.Execute(null);
        Phone.Settle();
        phone.Top<HostsPage>();

        // Tab 2 (Me): displays signed-in profile, opens web /account and custom server page.
        hosts.SelectAccountTabCommand.Execute(null);
        Phone.Pump();
        Assert.True(hosts.IsAccountTab);
        Assert.Equal("我的", hosts.CurrentTabTitle);
        Assert.Equal("D", hosts.AccountInitial);
        Assert.Equal("octopus.example", hosts.ServerHostDisplay);
        Assert.True(hosts.HasAccountWeb);
        hosts.OpenAccountWebCommand.Execute(null);
        Assert.Equal("https://octopus.example/account", phone.Opened?.ToString());

        hosts.OpenCustomServerCommand.Execute(null);
        Phone.Settle();
        phone.Top<CustomServerPage>();
    }

    [AvaloniaFact]
    public void Ios_login_shows_apple_button_and_email_code_step_can_change_email()
    {
        var prevApple = MobileHost.SupportsAppleSignIn;
        try
        {
            MobileHost.SupportsAppleSignIn = true;
            using var phone = new Phone(signedIn: false);
            var page = phone.Top<WelcomePage>();
            var welcome = (WelcomeViewModel)page.DataContext!;
            Assert.True(Phone.Until(() => welcome.IsReady));

            Assert.True(welcome.ShowAppleLogin);
            Assert.True(page.FindControl<Avalonia.Controls.Button>("AppleSignInButton")!.IsVisible);
            Assert.True(page.FindControl<Avalonia.Controls.Button>("GitHubSignInButton")!.IsVisible);
            Assert.True(page.FindControl<Avalonia.Controls.Button>("GoogleSignInButton")!.IsVisible);

            welcome.Email = "ada@example.com";
            welcome.SendCodeCommand.Execute(null);
            Assert.True(Phone.Until(() => welcome.IsCodeStep));
            Assert.True(welcome.IsResendWaiting);

            welcome.ChangeEmailCommand.Execute(null);
            Assert.False(welcome.IsCodeStep);
            Assert.True(welcome.IsEmailStep);
            Assert.Equal("", welcome.Code);
        }
        finally
        {
            MobileHost.SupportsAppleSignIn = prevApple;
        }
    }

    [AvaloniaFact]
    public void System_back_gesture_dismisses_nested_overlays_pops_pages_and_exits_only_at_root()
    {
        using var phone = new Phone();
        var topLevel = TopLevel.GetTopLevel(phone.Shell)!;

        bool RaiseSystemBack()
        {
            var args = new RoutedEventArgs(TopLevel.BackRequestedEvent);
            topLevel.RaiseEvent(args);
            Phone.Settle();
            return args.Handled;
        }

        // At root with no open overlays: leave unhandled so Android can background/exit the app.
        Assert.False(RaiseSystemBack());
        phone.Top<HostsPage>();

        // Open HostPage -> NewSheet -> ModelSheet (nested ActionSheet on top of Sheet).
        var hosts = (HostsViewModel)phone.Top<HostsPage>().DataContext!;
        hosts.Online[0].OpenCommand.Execute(null);
        Phone.Settle();
        var hostPage = phone.Top<HostPage>();
        var host = (HostViewModel)hostPage.DataContext!;
        host.OpenNewSessionCommand.Execute(null);
        Phone.Settle();
        host.NewSession.OpenModelMenuCommand.Execute(null);
        Phone.Settle();
        Assert.True(host.NewSession.IsOpen);
        Assert.True(host.NewSession.IsModelMenuOpen);

        // First back closes the topmost ModelSheet while keeping NewSheet open.
        Assert.True(RaiseSystemBack());
        Assert.False(host.NewSession.IsModelMenuOpen);
        Assert.True(host.NewSession.IsOpen);
        phone.Top<HostPage>();

        // Second back closes NewSheet while staying on HostPage.
        Assert.True(RaiseSystemBack());
        Assert.False(host.NewSession.IsOpen);
        phone.Top<HostPage>();

        // Push TerminalPage and open the workspace popover overlay.
        host.Sections[0].Sessions[0].OpenCommand.Execute(null);
        Phone.Settle();
        var terminalPage = phone.Top<TerminalPage>();
        var terminal = (TerminalViewModel)terminalPage.DataContext!;
        terminal.WorkspaceMenu.ToggleMenuCommand.Execute(null);
        Phone.Pump();
        Assert.True(terminal.WorkspaceMenu.IsPopoverOpen);

        // Back closes the popover first, then pops TerminalPage -> HostPage -> HostsPage.
        Assert.True(RaiseSystemBack());
        Assert.False(terminal.WorkspaceMenu.IsPopoverOpen);
        phone.Top<TerminalPage>();

        Assert.True(RaiseSystemBack());
        phone.Top<HostPage>();

        Assert.True(RaiseSystemBack());
        phone.Top<HostsPage>();

        // Back at root again: unhandled so the OS handles exit.
        Assert.False(RaiseSystemBack());
    }
}
