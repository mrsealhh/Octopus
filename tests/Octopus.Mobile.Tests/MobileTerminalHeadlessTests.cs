using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileTerminalHeadlessTests
{
    [Fact]
    public void TerminalPage_MountsOctopusTerminalControl_ReceivesOutputAndSendsShortcuts()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var termSession = session.Workspace.Hosts[0].Projects[0].Sessions
            .First(static s => s.Kind == SessionKind.Terminal);

        phone.Shell.ShowTerminal(termSession);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var page = Assert.IsType<TerminalPage>(phone.Shell.TopPage);
        var terminal = page.Terminal;

        Assert.True(session.PumpUntil(() => terminal.IsMounted && terminal.IsRunning, host: phone.Host));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "mobile-terminal-host"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "terminal-shortcut-bar"));

        // Verify remote PTY banner arrived on screen.
        Assert.True(session.PumpUntil(
            () => terminal.ReadScreenText().Contains("MacBook Pro", StringComparison.Ordinal),
            host: phone.Host));

        // Verify virtual shortcut toolbar state & key dispatch.
        page.SendShortcut("CTRL");
        Assert.True(page.IsCtrlSticky);
        page.SendShortcut("CTRL+C");
        Assert.False(page.IsCtrlSticky);
        page.SendShortcut("ESC");
        page.SendShortcut("UP");

        // Verify direct terminal text input echoes back from DemoTerminalConnection.
        terminal.SendText("echo mobile-awaui\r");
        Assert.True(session.PumpUntil(
            () => terminal.ReadScreenText().Contains("mobile-awaui", StringComparison.Ordinal),
            host: phone.Host));

        // Verify popping terminal closes cleanly via IClosablePage.
        Assert.True(phone.Shell.Back());
        session.PumpFrames(2);
    }
}
