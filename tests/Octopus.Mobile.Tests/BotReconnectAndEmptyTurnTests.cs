using Avalonia.Headless.XUnit;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Remote.Tests;
using Xunit;

namespace Octopus.Mobile.Tests;

public class BotReconnectAndEmptyTurnTests
{
    private sealed class StubConversation(RemoteSession session) : RemoteConversation(session)
    {
        public override Task SendAsync(string text, IReadOnlyList<string>? attachments = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task RespondAsync(ConversationPermissionEntry card, string optionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task AnswerAsync(ConversationQuestionEntry card, IReadOnlyDictionary<string, IReadOnlyList<string>> answers, IReadOnlyDictionary<string, string> freeText, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public override Task SetOptionAsync(ConversationOptionKind kind, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public void Empty_turn_completing_notifies_ShowLegacyWorkArea_and_hides_stale_work_header()
    {
        var host = new RemoteHost("h1", "Cloud", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Bot", "/home/octo/.octopus/bots/spacedeck");
        var session = new RemoteSession(project, "s1", SessionKind.Agent, "Antigravity") { IsGui = true };
        using var conv = new StubConversation(session);
        var timeline = conv.Timeline;

        timeline.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "s1",
            Sequence = 1,
            State = AcpStates.Working,
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "反编译的可靠吗" },
                new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, IsStreaming = true },
            ],
        });

        var assistant = Assert.Single(conv.Entries.OfType<ConversationAssistantEntry>());
        Assert.True(assistant.IsStreaming);
        Assert.True(assistant.ShowLegacyWorkArea);
        Assert.False(assistant.ShowStandaloneDuration);

        var changedProps = new List<string?>();
        assistant.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        // Agent finishes with 0 steps, 0 text, 0 errors, and a duration (like Screenshot 2).
        timeline.Apply(new AcpUpdateMessage
        {
            ItemId = "s1",
            Sequence = 2,
            State = AcpStates.Ready,
            Upserts =
            [
                new AcpEntryMessage
                {
                    Id = "a1",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = false,
                    Duration = "17s",
                },
            ],
        });

        Assert.False(assistant.IsStreaming);
        Assert.False(assistant.HasWorkArea);
        Assert.False(assistant.ShowLegacyWorkArea);
        Assert.True(assistant.ShowStandaloneDuration);
        Assert.Contains(nameof(ConversationAssistantEntry.ShowLegacyWorkArea), changedProps);
        Assert.Contains(nameof(ConversationAssistantEntry.ShowStandaloneDuration), changedProps);
    }

    [AvaloniaFact]
    public async Task Mobile_open_and_reload_send_reconnect_true_so_dead_host_acp_sessions_recover()
    {
        await using var relay = new FakeRelay();
        await using var cloud = await Computer.StartAsync(relay);
        var project = cloud.Workspace.AddProject("Bot", "/home/octo/.octopus/bots/octopus");
        var guiItem = cloud.Workspace.AddItem(project, "Home Chat", "codex", surface: ItemSurfaces.Gui);

        using var phone = new RealPhone(relay);
        phone.SignIn(relay);
        phone.Pair(cloud);
        phone.Model<HostsViewModel>().Online.Single().OpenCommand.Execute(null);
        Assert.True(Phone.Until(() => phone.Shell.Top is HostPage));
        var hostVm = phone.Model<HostViewModel>();
        Assert.True(Phone.Until(() => hostVm.Host.Projects.Count == 1 && hostVm.Host.Projects[0].Sessions.Count == 1));
        var gui = hostVm.Host.Projects[0].Sessions.Single();

        phone.Shell.ShowSession(gui);
        Assert.True(Phone.Until(() => phone.Shell.Top is ConversationPage));
        var vm = phone.Model<ConversationViewModel>();
        Assert.True(Phone.Until(() => vm.IsLoaded), "initial snapshot loaded: " + vm.ErrorText);

        // Initial open should request reconnect: true (safe no-op on healthy sessions, auto-heals dead ACP sessions).
        Assert.True(cloud.Workspace.AttachCalls.TryDequeue(out var firstAttach));
        Assert.Equal(guiItem.Id, firstAttach.ItemId);
        Assert.True(firstAttach.Reconnect);

        // Tapping "重新载入对话" (ReloadCommand) must send reconnect: true so the host restarts a closed ACP child.
        await vm.ReloadCommand.ExecuteAsync(null);
        Assert.True(Phone.Until(() => !cloud.Workspace.AttachCalls.IsEmpty));
        Assert.True(cloud.Workspace.AttachCalls.TryDequeue(out var reloadAttach));
        Assert.Equal(guiItem.Id, reloadAttach.ItemId);
        Assert.True(reloadAttach.Reconnect);
    }
}
