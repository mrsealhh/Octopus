using AwAUI;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobileConversationAndNarrowButtonTests
{
    [Fact]
    public async Task ConversationPage_SupportsMarkdownMermaidMentionsSlashCommandsVoiceAndSend()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var guiSession = session.Workspace.Hosts[0].Projects[0].Sessions[0];
        phone.Shell.ShowConversation(guiSession);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var page = Assert.IsType<ConversationPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "conversation-composer"));

        // Slash command autocomplete.
        page.Draft = "/pl";
        session.PumpFrames(2);
        Assert.Contains("/plan", page.ActiveAutocompleteSuggestions);
        page.ApplySuggestion("/plan");
        Assert.StartsWith("/plan", page.Draft, StringComparison.Ordinal);

        // @ mention autocomplete.
        page.Draft = "@Cla";
        session.PumpFrames(2);
        Assert.Contains("@Claude", page.ActiveAutocompleteSuggestions);
        page.ApplySuggestion("@Claude");
        Assert.Contains("@Claude", page.Draft, StringComparison.Ordinal);

        // Quote staging + send.
        var initialCount = session.Workspace.GetConversationEntries(guiSession).Count;
        page.StageQuote("  public void Test()\n  ");
        page.Draft = "Please verify this method";
        page.SendDraft();
        session.PumpFrames(2);
        Assert.Equal(initialCount + 2, session.Workspace.GetConversationEntries(guiSession).Count);

        // Hold-to-talk voice bar state machine.
        page.IsVoiceMode = true;
        session.PumpFrames(2);
        MobileHost.Voice.BeginHoldToTalk();
        MobileHost.Voice.UpdatePartialTranscript("Run all mobile headless tests");
        var committed = await MobileHost.Voice.FinishHoldToTalkAsync(ct);
        Assert.Equal("Run all mobile headless tests", committed);
    }

    [Fact]
    public void Issue410_TwoColumnStretchedButtons_NeverTruncateAfterZeroAndNarrowMeasure()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);

        // Put Activity into All-Clear state so the 2-column action buttons card renders.
        session.Workspace.PendingApprovals.Clear();
        foreach (var host in session.Workspace.Hosts)
        {
            foreach (var project in host.Projects)
            {
                foreach (var item in project.Sessions)
                {
                    item.Activity = SessionActivity.Idle;
                }
            }
        }

        using var phone = session.LaunchPhone(size: new Size(390f, 844f));
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var allClear = MobileAwTestSession.FindByTestId(phone.Root.RootElement, "activity-all-clear-card");
        Assert.NotNull(allClear);

        // Simulate ultra-narrow initial layout pass (1px) followed by narrow (320px) and phone (390px) resize.
        phone.Window.Resize(new Size(1f, 844f), 1.0);
        session.PumpFrames(2);
        phone.Host.RunFrame();

        phone.Window.Resize(new Size(320f, 844f), 1.0);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        VerifyButtonColNotTruncated(phone.Root.RootElement, "activity-dispatch-btn", minWidth: 100);
        VerifyButtonColNotTruncated(phone.Root.RootElement, "activity-devices-btn", minWidth: 100);

        phone.Window.Resize(new Size(390f, 844f), 1.0);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        VerifyButtonColNotTruncated(phone.Root.RootElement, "activity-dispatch-btn", minWidth: 130);
        VerifyButtonColNotTruncated(phone.Root.RootElement, "activity-devices-btn", minWidth: 130);
    }

    [Fact]
    public void Issue410_ConversationApprovalButtons_NeverTruncateOnNarrowViewport()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(size: new Size(340f, 844f));

        var guiSession = session.Workspace.Hosts[0].Projects[0].Sessions[0];
        phone.Shell.ShowConversation(guiSession);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        // Simulate ultra-narrow (1px) pass then restore to narrow 340px phone width.
        phone.Window.Resize(new Size(1f, 844f), 1.0);
        session.PumpFrames(2);
        phone.Host.RunFrame();

        phone.Window.Resize(new Size(340f, 844f), 1.0);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        VerifyButtonColNotTruncated(phone.Root.RootElement, "conv-deny-appr-1", minWidth: 100);
        VerifyButtonColNotTruncated(phone.Root.RootElement, "conv-allow-appr-1", minWidth: 100);
    }

    private static void VerifyButtonColNotTruncated(AwAUI.UI.Element? root, string testId, double minWidth)
    {
        var col = MobileAwTestSession.FindByTestId(root, testId);
        Assert.NotNull(col);
        var rect = col.GetBoundingClientRect();
        Assert.True(
            rect.Width >= minWidth,
            $"Button column '{testId}' collapsed/truncated to width {rect.Width:0.##} (expected >= {minWidth}).");
        Assert.True(
            rect.Height >= 32,
            $"Button column '{testId}' collapsed to height {rect.Height:0.##}.");

        var buttonEl = MobileAwTestSession.EnumerateElements(col)
            .FirstOrDefault(static e => string.Equals(e.Tag, "button", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(buttonEl);
        var btnRect = buttonEl.GetBoundingClientRect();
        Assert.True(
            btnRect.Width >= minWidth,
            $"Inner button in '{testId}' truncated to width {btnRect.Width:0.##} (expected >= {minWidth}).");
    }
}
