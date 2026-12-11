using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Settings.Remote;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// End-to-end desktop remote GUI (ACP) conversation support for paired remote hosts and Octopus Cloud:
/// launcher GUI option &amp; dual buttons, CreateItem surface forwarding, Sync surface preservation,
/// TabContentRegistry routing to <see cref="RemoteAgentGuiTabView"/>, and live streaming/options/permissions.
/// </summary>
public class RemoteAgentGuiTests
{
    private sealed class RemoteHostFixture : IAsyncDisposable
    {
        public DeviceIdentity Identity { get; } = DeviceIdentity.Create();
        public ProjectService Projects { get; }
        public TerminalSessionRegistry Sessions { get; } = new();
        public TabContentRegistry HostTabs { get; }
        public PairedPeerStore Devices { get; } = new(null);
        public HostWorkspace Workspace { get; }
        public RemoteHostService Service { get; }

        public RemoteHostFixture(HelloMessage? hello = null)
        {
            Projects = new ProjectService(new InMemoryProjectStore(), AppHost.Get<PathComparer>());
            HostTabs = new TabContentRegistry(
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<IDialogService>(),
                AppHost.Services,
                Sessions);
            Workspace = new HostWorkspace(
                Projects,
                AppHost.Get<IItemLaunchService>(),
                AppHost.Get<ITerminalConnectionFactory>(),
                Sessions,
                HostTabs,
                AppHost.Get<IItemActivityService>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<ISettingsStore>(),
                AppHost.Get<IShellResolver>(),
                AppHost.Get<Octopus.FileSystem.IFileTreeService>(),
                AppHost.Get<Octopus.Git.IGitService>(),
                AppHost.Get<PathComparer>());
            Service = new RemoteHostService(
                Identity,
                () => new DeviceDescription("Cloud Server", DeviceKind.Desktop),
                Devices,
                Workspace,
                hello ?? RemoteHostRuntime.Hello);
        }

        public Task<IMessageTransport> Dial(Uri address, CancellationToken cancellationToken)
        {
            var (device, host) = InMemoryTransport.CreatePair();
            _ = Service.ServeAsync(host);
            return Task.FromResult<IMessageTransport>(device);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            Workspace.Dispose();
            await HostTabs.ReleaseAllAsync();
            await Sessions.CloseAllAsync();
            Identity.Dispose();
        }
    }

    private static async Task<T> Wait<T>(Task<T> task, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!task.IsCompleted && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(task.IsCompleted, "The operation did not finish in time.");
        return await task;
    }

    private static Task Wait(Task task, int milliseconds = 8000) =>
        Wait(task.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }), milliseconds);

    private static async Task Until(Func<bool> done, string what, int milliseconds = 8000)
    {
        var end = Environment.TickCount64 + milliseconds;
        while (!done() && Environment.TickCount64 < end)
        {
            Frames.Pump();
            await Task.Delay(5);
        }
        Assert.True(done(), what);
    }

    private static async Task<string> PairAsync(RemoteHostFixture other)
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        runtime.Dial = other.Dial;
        using var page = ActivatorUtilities.CreateInstance<RemoteHostsSettingsViewModel>(AppHost.Services);
        other.Service.OpenPairing(TimeSpan.FromMinutes(5));
        page.Target = "192.168.1.9";
        page.PairCommand.Execute(null);
        await Until(() => other.Service.PairingRequests.Count == 1 && page.HasSas, "both sides show pairing code");
        other.Service.PairingRequests[0].Allow();
        await Wait(page.Pairing);
        other.Service.ClosePairing();
        return other.Identity.Id;
    }

    [AvaloniaFact]
    public async Task Launcher_enables_gui_launch_on_remote_host_and_opens_remote_gui_tab()
    {
        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        fakes.ConfigureNext = session =>
        {
            session.MutableCommands =
            [
                new AcpAvailableCommand { Name = "review", Description = "Review the diff", IsSkill = true },
            ];
            session.Models = new AcpSessionModelState
            {
                CurrentModelId = "claude-sonnet-4",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "claude-sonnet-4", Name = "Claude Sonnet 4" },
                    new AcpModelInfo { ModelId = "claude-opus-4", Name = "Claude Opus 4" },
                ],
            };
            session.PromptHandler = (s, prompt, _, _) =>
            {
                s.Emit(new AcpTextDeltaEvent("reasoning", "Thinking remotely", null));
                s.Emit(new AcpTextDeltaEvent("assistant", $"Echo from remote: {prompt}", null));
                s.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-remote-1",
                    Kind = "execute",
                    Title = "Run uname",
                    Command = "uname -a",
                    Status = "completed",
                    Stdout = "Linux cloud-sandbox",
                }));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        };

        await using var other = new RemoteHostFixture();
        var hostId = await PairAsync(other);
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var remoteProjects = AppHost.Get<RemoteProjects>();
        var folder = Path.Combine(Directory.CreateTempSubdirectory("octopus-remote-gui-").FullName, "app");
        var project = await Wait(remoteProjects.AddAsync(hostId, folder, "RemoteApp"));
        await Until(() => runtime.AgentsOf(hostId).Count > 0, "remote agent catalog loaded");

        // Launcher should enable GUI (ACP) for ACP-capable remote agents (claude, opencode, codex).
        var launcher = AppHost.Get<LauncherViewModel>();
        launcher.Refresh();
        var claude = Assert.Single(launcher.Agents, a => a.Id == "claude");
        Assert.True(claude.SupportsAcp);
        var opencode = Assert.Single(launcher.Agents, a => a.Id == "opencode");
        Assert.True(opencode.SupportsAcp);

        launcher.Expand(opencode);
        Assert.NotNull(launcher.Panel);
        Assert.True(launcher.Panel!.SupportsAcp);
        Assert.True(launcher.Panel.ShowDualLaunchButtons);

        // Launch in GUI mode from the launcher panel.
        launcher.Panel.LaunchGuiCommand.Execute(null);
        await Until(() => project.Items.Count == 1, "remote GUI item synced to desktop");
        var remoteItem = project.Items[0];
        Assert.Equal(ProjectItemKind.Agent, remoteItem.Kind);
        Assert.Equal("opencode", remoteItem.AgentId);
        Assert.Equal(AgentSurface.Gui, remoteItem.Surface);

        // Host item should also have Surface == Gui.
        var hostItem = Assert.Single(other.Projects.Projects.Single().Items);
        Assert.Equal(AgentSurface.Gui, hostItem.Surface);

        // TabContentRegistry must create RemoteAgentGuiTabView (not TerminalTabView).
        var tabs = AppHost.Get<ITabContentRegistry>();
        var control = tabs.GetOrCreate(project, remoteItem);
        var view = Assert.IsType<RemoteAgentGuiTabView>(control);
        var vm = Assert.IsType<RemoteAgentGuiTabViewModel>(view.DataContext);

        vm.EnsureStarted();
        await Until(() => vm.State == AgentGuiState.Ready, $"remote GUI tab attaches and becomes ready (state={vm.State}, error={vm.ErrorBanner})");
        await Until(() => vm.ModelChoices.Count == 2 && vm.SelectedModelId == "claude-sonnet-4", "composer models synced from host");

        // Send a prompt from the desktop remote GUI tab and verify streamed response + tool call.
        vm.InputText = "hello cloud";
        Assert.True(vm.CanSend);
        await Wait(vm.SendPromptAsync());

        await Until(
            () => vm.Timeline.OfType<AssistantTurnItem>().Any(t => !t.IsStreaming && t.MarkdownText.Contains("Echo from remote: hello cloud")),
            "assistant reply streamed into desktop RemoteAgentGuiTabViewModel");
        Assert.Contains(vm.Timeline.OfType<UserTurnItem>(), u => u.Text == "hello cloud");
        var assistant = vm.Timeline.OfType<AssistantTurnItem>().Last();
        Assert.Contains("Thinking remotely", assistant.ThoughtText);
        var tool = Assert.Single(assistant.ToolCalls);
        Assert.Equal("uname -a", tool.CommandText);
        Assert.Contains("Linux cloud-sandbox", tool.OutputText);

        // Switch model from the remote GUI composer and verify it propagates to the host.
        var opus = vm.ModelChoices.Single(c => c.Id == "claude-opus-4");
        opus.SelectCommand.Execute(null);
        await Until(() => fakes.Created[^1].SetModels.Contains("claude-opus-4"), "model switch reached host ACP session");

        // Keep editing the paired desktop draft as the host publishes a new skill catalog.
        var editor = view.FindControl<TextBox>("ComposerInput")!;
        editor.Text = "please /rev then test";
        editor.CaretIndex = "please /rev".Length;
        await Until(() => vm.IsCommandPopupOpen && vm.FilteredCommands.Any(c => c.Name == "review"), "the initial host skill is selectable");
        var session = fakes.Created[^1];
        session.MutableCommands =
        [
            new AcpAvailableCommand { Name = "review-pr", Description = "Review the pull request", IsSkill = true },
        ];
        var pickerClosed = false;
        void WatchPicker(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(vm.IsCommandPopupOpen) && !vm.IsCommandPopupOpen) pickerClosed = true;
        }
        vm.PropertyChanged += WatchPicker;
        session.Emit(new AcpCommandsUpdatedEvent(session.AvailableCommands));
        await Until(() => vm.IsCommandPopupOpen && vm.FilteredCommands.Any(c => c.Name == "review-pr"), "the open picker shows the live host catalog");
        vm.PropertyChanged -= WatchPicker;
        Assert.False(pickerClosed);
        vm.InsertSlashCommandCommand.Execute(Assert.Single(vm.FilteredCommands));
        Assert.Equal("please /review-pr then test", editor.Text);
        await Wait(vm.SendPromptAsync());
        await Until(() => session.SentPrompts.Any(p => p.Text == "please /review-pr then test"), "the selected skill reaches the host ACP session");

        await Wait(tabs.ReleaseAsync(remoteItem.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Host_marks_ordinary_completion_and_a_manual_stop_on_the_wire()
    {
        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        var prompts = 0;
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = async (_, _, _, token) =>
            {
                if (Interlocked.Increment(ref prompts) == 1) return new AcpPromptResult { StopReason = "end_turn" };
                secondStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new AcpPromptResult { StopReason = "cancelled" };
            };
        };

        await using var host = new RemoteHostFixture();
        var project = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-host-stop-wire-").FullName);
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Host GUI", Surface = AgentSurface.Gui };
        host.Projects.AddItem(project, item);

        var vm = Assert.IsType<AgentGuiTabViewModel>(host.HostTabs.GetOrCreate(project, item).DataContext);
        await vm.ConnectAsync();
        await Until(() => vm.State == AgentGuiState.Ready, "host GUI connects to the fake agent");
        Frames.Pump();

        var liveUpdates = new List<AcpUpdateMessage>();
        using var liveProbe = await Wait(host.Workspace.AttachConversationAsync(item.Id, update =>
        {
            lock (liveUpdates) liveUpdates.Add(update);
        }));

        static string Wire(AcpEntryMessage entry) =>
            System.Text.Json.JsonSerializer.Serialize(entry, RemoteJsonContext.Default.AcpEntryMessage);
        static AcpEntryMessage LastAnswer(IAcpAttachment attachment) =>
            attachment.Snapshot.Entries.Last(e => e.Kind == AcpEntryKinds.Assistant);

        // An ordinary turn ends with end_turn, and its delivery identity stays on the wire beside the stop kind.
        await host.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "ordinary", CollabDeliveryId = "dlv-wire-1" });
        await Until(() => vm.Timeline.OfType<AssistantTurnItem>().Any(t => !t.IsStreaming), "the ordinary turn finishes");
        using (var attachment = await Wait(host.Workspace.AttachConversationAsync(item.Id, _ => { })))
        {
            var wire = Wire(LastAnswer(attachment));
            Assert.Contains("\"stopKind\":\"end_turn\"", wire, StringComparison.Ordinal);
            Assert.Contains("\"deliveryId\":\"dlv-wire-1\"", wire, StringComparison.Ordinal);
        }

        // A reporting tool attaches its typed result to the turn: it reaches the next snapshot beside the correlation.
        var completed = vm.Timeline.OfType<AssistantTurnItem>().Last();
        completed.StructuredResult = new AcpStructuredResultMessage
        {
            Outcome = "agreed",
            Summary = "built and checked",
            Artifacts = ["opaque://artifact-1"],
            ModifiedFiles = ["src/App.cs"],
            DeliveryId = "dlv-wire-1",
            ExitReason = "agreed",
        };
        await Task.Delay(200);
        Frames.Pump();
        using (var attachment = await Wait(host.Workspace.AttachConversationAsync(item.Id, _ => { })))
        {
            var wire = Wire(LastAnswer(attachment));
            Assert.Contains("\"structuredResult\":{", wire, StringComparison.Ordinal);
            Assert.Contains("\"outcome\":\"agreed\"", wire, StringComparison.Ordinal);
            Assert.Contains("\"artifacts\":[\"opaque://artifact-1\"]", wire, StringComparison.Ordinal);
            Assert.Contains("\"modifiedFiles\":[\"src/App.cs\"]", wire, StringComparison.Ordinal);
            Assert.Contains("\"deliveryId\":\"dlv-wire-1\"", wire, StringComparison.Ordinal);
        }
        lock (liveUpdates)
        {
            Assert.Contains(liveUpdates.SelectMany(u => u.Upserts ?? []),
                e => e.StructuredResult?.Outcome == "agreed");
        }

        vm.CancelGraceTimeout = TimeSpan.FromMilliseconds(80);
        await host.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "manual stop", CollabDeliveryId = "dlv-wire-2" });
        await Wait(secondStarted.Task);
        await Wait(vm.CancelTurnAsync());
        await Until(() => vm.Timeline.OfType<AssistantTurnItem>().Count(t => !t.IsStreaming) == 2, "the stopped turn finishes");
        using (var attachment = await Wait(host.Workspace.AttachConversationAsync(item.Id, _ => { })))
        {
            var wire = Wire(LastAnswer(attachment));
            Assert.Contains("\"stopKind\":\"manual_stop\"", wire, StringComparison.Ordinal);
            Assert.Contains("\"deliveryId\":\"dlv-wire-2\"", wire, StringComparison.Ordinal);
        }
        lock (liveUpdates)
        {
            Assert.Contains(liveUpdates.SelectMany(u => u.Upserts ?? []),
                e => e.StopKind == AcpStopKinds.ManualStop);
        }
        fakes.ConfigureNext = null;
    }

    [AvaloniaFact, FreshApp]
    public async Task Host_sends_a_full_upsert_when_metadata_changes_during_a_block_append()
    {
        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        var release = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fakes.ConfigureNext = session => session.PromptHandler = async (_, _, _, token) =>
        {
            session.Emit(new AcpTextDeltaEvent("assistant", "prefix", "md-one"));
            return await release.Task.WaitAsync(token);
        };

        await using var host = new RemoteHostFixture();
        var project = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-host-inplace-").FullName);
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Host GUI", Surface = AgentSurface.Gui };
        host.Projects.AddItem(project, item);
        var vm = Assert.IsType<AgentGuiTabViewModel>(host.HostTabs.GetOrCreate(project, item).DataContext);
        await vm.ConnectAsync();
        await Until(() => vm.State == AgentGuiState.Ready, "host GUI connects");

        var updates = new List<AcpUpdateMessage>();
        using var attachment = await Wait(host.Workspace.AttachConversationAsync(item.Id, update =>
        {
            lock (updates) updates.Add(update);
        }));
        await host.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "in place", CollabDeliveryId = "dlv-inplace" });
        await Until(() => vm.Timeline.OfType<AssistantTurnItem>().Any(t => t.IsStreaming), "assistant turn starts");
        var turn = vm.Timeline.OfType<AssistantTurnItem>().Last(t => t.IsStreaming);
        turn.StructuredResult = new AcpStructuredResultMessage { Outcome = "continue", DeliveryId = "dlv-inplace", Summary = "old" };
        await Task.Delay(100);
        turn.StructuredResult.Summary = "new progress";
        fakes.Created[^1].Emit(new AcpTextDeltaEvent("assistant", " appended", "md-one"));
        await Until(() =>
        {
            lock (updates)
            {
                return updates.SelectMany(u => u.Upserts ?? []).Any(e => e.StructuredResult?.Summary == "new progress");
            }
        }, "a metadata change accompanies the append as a full upsert");
        release.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        fakes.ConfigureNext = null;
    }

    [AvaloniaFact]
    public void Remote_gui_view_model_applies_snapshots_updates_and_detects_sequence_gaps()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Cloud", Path = "/home/octo/workspace", RemoteHost = "cloud-1", RemoteId = "p1" };
        var item = new ProjectItem { Id = "item-1", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code", Surface = AgentSurface.Gui };
        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);

        Assert.True(vm.IsCloudHost);

        // Snapshot with one user entry, one streaming assistant entry, and workflow tasks.
        var applied = vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "item-1",
            Sequence = 10,
            State = AcpStates.Working,
            AgentName = "Claude Code",
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Fix bug" },
                new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, Text = "Working", IsStreaming = true },
            ],
            Tasks =
            [
                new AcpWorkflowTaskMessage { Id = "1", Title = "Inspect", Status = "completed" },
                new AcpWorkflowTaskMessage { Id = "2", Title = "Patch", Status = "in_progress" },
            ],
        });
        Assert.True(applied);
        Assert.Equal(AgentGuiState.Working, vm.State);
        Assert.Equal(2, vm.Timeline.Count);
        Assert.Equal(2, vm.WorkflowTasks.Count);
        Assert.Equal("1/2", vm.WorkflowProgressRatioText);

        // Sequential update (11) appends answer and completes turn.
        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "item-1",
            Sequence = 11,
            State = AcpStates.Ready,
            Upserts =
            [
                new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, Text = "Working on it — done!", IsStreaming = false, Duration = "2s" },
            ],
        }));
        Assert.Equal(AgentGuiState.Ready, vm.State);
        var turn = Assert.IsType<AssistantTurnItem>(vm.Timeline[1]);
        Assert.False(turn.IsStreaming);
        Assert.Equal("Working on it — done!", turn.MarkdownText);
        Assert.Equal("2s", turn.DurationText);

        // Sequence gap (15 after 11) signals caller to re-attach.
        Assert.False(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "item-1",
            Sequence = 15,
            State = AcpStates.Ready,
        }));
    }

    [AvaloniaFact]
    public void Remote_gui_slash_commands_filter_insert_and_update_live()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Cloud", Path = "/home/octo/workspace", RemoteHost = "cloud-1", RemoteId = "p1" };
        var item = new ProjectItem { Id = "item-1", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code", Surface = AgentSurface.Gui };
        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);

        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = "item-1",
            Sequence = 1,
            State = AcpStates.Ready,
            Composer = new AcpComposerMessage
            {
                Commands =
                [
                    new AcpSlashCommandMessage { Name = "review", Description = "Review the diff", InputHint = "[path]", IsSkill = true },
                    new AcpSlashCommandMessage { Name = "compact", Description = "Compact context" },
                ],
            },
        }));

        Assert.True(vm.SupportsSlashCommands);
        vm.IsMentionPopupOpen = true;
        vm.InputText = "/";
        Assert.True(vm.IsCommandPopupOpen);
        Assert.False(vm.IsMentionPopupOpen);
        Assert.Equal(2, vm.FilteredCommands.Count);
        Assert.True(vm.FilteredCommands[0].IsSelected);
        Assert.Contains(vm.FilteredCommands, c => c.Name == "review" && c.IsSkill && c.InputHint == "[path]");

        vm.InputText = "/diff";
        Assert.True(vm.IsCommandPopupOpen);
        var review = Assert.Single(vm.FilteredCommands);
        Assert.Equal("review", review.Name);
        Assert.True(vm.MovePickerSelection(1));
        Assert.True(vm.CommitSelectedPickerItem());
        Assert.Equal("/review ", vm.InputText);
        Assert.Equal(vm.InputText.Length, vm.ComposerCaretIndex);
        Assert.False(vm.IsCommandPopupOpen);

        vm.InputText = "check /compact";
        Assert.False(vm.IsCommandPopupOpen);

        vm.InputText = "/";
        Assert.True(vm.IsCommandPopupOpen);
        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "item-1",
            Sequence = 2,
            Composer = new AcpComposerMessage
            {
                Commands = [new AcpSlashCommandMessage { Name = "release-notes", Description = "Draft release notes", InputHint = "<version>", IsSkill = true }],
            },
        }));
        Assert.True(vm.IsCommandPopupOpen);
        var releaseNotes = Assert.Single(vm.FilteredCommands);
        Assert.Equal(("release-notes", "<version>", true), (releaseNotes.Name, releaseNotes.InputHint, releaseNotes.IsSkill));

        vm.InsertSlashCommandCommand.Execute(releaseNotes);
        Assert.Equal("/release-notes ", vm.InputText);
        Assert.Equal(vm.InputText.Length, vm.ComposerCaretIndex);
        Assert.False(vm.IsCommandPopupOpen);
    }

    [AvaloniaFact]
    public void Remote_slash_picker_reopens_after_retyping_a_dismissed_trigger()
    {
        using var vm = OpenRemoteSkillComposer();
        vm.InputText = "use /rev";
        Assert.True(vm.IsCommandPopupOpen);
        vm.DismissInlinePickers();
        vm.InputText = "use /revi";
        Assert.False(vm.IsCommandPopupOpen);
        vm.InputText = "use ";
        vm.InputText = "use /rev";
        Assert.True(vm.IsCommandPopupOpen);

        vm.InputText = "use /rev ";
        Assert.False(vm.IsCommandPopupOpen);
        vm.InputText = "use /rev";
        Assert.True(vm.IsCommandPopupOpen);
    }

    [AvaloniaFact]
    public void Remote_picker_can_reopen_when_typing_resumes_after_hiding_the_tab()
    {
        using var vm = OpenRemoteSkillComposer();
        var view = new RemoteAgentGuiTabView { DataContext = vm };
        vm.InputText = "use /re";
        Assert.True(vm.IsCommandPopupOpen);

        view.SetHostVisible(false);
        Assert.False(vm.IsCommandPopupOpen);
        view.SetHostVisible(true);
        vm.InputText += "v";

        Assert.True(vm.IsCommandPopupOpen);
        Assert.Equal("review", Assert.Single(vm.FilteredCommands).Name);
    }

    [AvaloniaFact]
    public void Remote_slash_toolbar_can_insert_into_an_empty_draft()
    {
        using var vm = OpenRemoteSkillComposer();
        var view = new RemoteAgentGuiTabView { DataContext = vm };
        var button = view.FindControl<Button>("SlashCommandsButton");
        Assert.NotNull(button);
        Assert.True(button.IsVisible);
        Assert.NotNull(button.Command);
        button.Command.Execute(button.CommandParameter);
        Assert.True(vm.IsCommandPopupOpen);
        vm.InsertSlashCommandCommand.Execute(Assert.Single(vm.FilteredCommands));
        Assert.Equal("/review ", vm.InputText);
        Assert.False(vm.IsCommandPopupOpen);
    }

    [AvaloniaFact]
    public void Remote_model_changes_keep_the_open_catalog_selection()
    {
        using var vm = OpenRemoteSkillComposer();
        vm.InputText = "use /rev";
        var existing = Assert.Single(vm.FilteredCommands);
        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = "remote-slash",
            Sequence = 2,
            Composer = new AcpComposerMessage { Model = "next-model", Commands = [ReviewSkill()] },
        }));
        Assert.True(vm.IsCommandPopupOpen);
        Assert.Same(existing, Assert.Single(vm.FilteredCommands));
    }

    [AvaloniaFact]
    public void Remote_skill_insertion_keeps_the_editing_caret_before_the_remaining_prompt()
    {
        using var vm = OpenRemoteSkillComposer();
        var view = new RemoteAgentGuiTabView { DataContext = vm };
        var editor = view.FindControl<TextBox>("ComposerInput")!;
        vm.InputText = "use /rev then test";
        vm.ComposerCaretIndex = "use /rev".Length;
        Dispatcher.UIThread.RunJobs();
        Assert.True(vm.IsCommandPopupOpen);

        vm.InsertSlashCommandCommand.Execute(Assert.Single(vm.FilteredCommands));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("use /review then test", editor.Text);
        Assert.Equal("use /review ".Length, editor.CaretIndex);
    }

    private static RemoteAgentGuiTabViewModel OpenRemoteSkillComposer()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Cloud", Path = "/repo", RemoteHost = "cloud-1", RemoteId = "p1" };
        var item = new ProjectItem { Id = "remote-slash", Kind = ProjectItemKind.Agent, AgentId = "codex", Surface = AgentSurface.Gui };
        var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);
        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 1,
            State = AcpStates.Ready,
            Composer = new AcpComposerMessage { Commands = [ReviewSkill()] },
        }));
        return vm;
    }

    private static AcpSlashCommandMessage ReviewSkill() => new()
    {
        Name = "review",
        Description = "Review changes",
        IsSkill = true,
    };

    private sealed class DirectRemoteHostAdapter : ICollabRemoteHost
    {
        private readonly RemoteHostClient _client;
        public DirectRemoteHostAdapter(RemoteHostClient client)
        {
            _client = client;
            _client.AcpUpdated += update => AcpUpdated?.Invoke(update);
        }
        public bool SupportsAcpGui => _client.SupportsAcpGui;
        public bool SupportsScopedCancel => _client.SupportsAcpCollabCancel;
        public bool SupportsCollabRemote => _client.SupportsCollabRemote;
        public bool SupportsCollabStopReasons => _client.SupportsCollabStopReasons;
        public Task Completion => _client.Completion;
        public event Action<AcpUpdateMessage>? AcpUpdated;
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) => _client.CreateItemAsync(request, ct);
        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct) => _client.AttachConversationAsync(itemId, ct);
        public Task DetachConversationAsync(string itemId, CancellationToken ct) => _client.DetachConversationAsync(itemId, ct);
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => _client.SendPromptAsync(itemId, text, null, ct);
        public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct) => _client.SendPromptAsync(itemId, text, attachments: null, mentions: null, immediate: false, collabDeliveryId, ct);
        public Task CancelTurnAsync(string itemId, CancellationToken ct) => _client.CancelTurnAsync(itemId, ct);
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) => _client.CancelTurnAsync(itemId, collabThreadId, collabTaskId, collabDeliveryId, ct);
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => _client.RespondAsync(answer, ct);
    }

    private sealed class DirectRemoteHosts(string hostId, string name, RemoteHostClient client) : ICollabRemoteHosts
    {
        private readonly DirectRemoteHostAdapter _adapter = new(client);
        public Task<ICollabRemoteHost> ConnectAsync(string id, CancellationToken ct) =>
            id == hostId ? Task.FromResult<ICollabRemoteHost>(_adapter) : Task.FromException<ICollabRemoteHost>(new IOException("unknown host"));
        public string HostName(string id) => name;
        public void RequestSync(string id) { }
    }

    private sealed class RecordingOriginBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public List<string> Prompts { get; } = [];
        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            lock (Prompts) Prompts.Add(promptText);
            return Task.FromResult(true);
        }
        public string ReadRecentSummary(int maxTurns = 5) => "";
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paired_remote_collab_ordinary_and_shared_thread_flows_hold_over_acp_v1_and_v2(bool useAcpV2)
    {
        var ct = TestContext.Current.CancellationToken;
        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        var releases = new Queue<TaskCompletionSource<AcpPromptResult>>(
        [
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
            new(TaskCreationOptions.RunContinuationsAsynchronously),
        ]);
        var turnGates = releases.ToArray();
        fakes.ConfigureNext = session => session.PromptHandler = async (_, prompt, _, token) =>
        {
            var gate = releases.Dequeue();
            session.Emit(new AcpTextDeltaEvent("assistant", "working:" + prompt.Length, "md-1"));
            return await gate.Task.WaitAsync(token);
        };

        var caps = new List<string>
        {
            RemoteMethods.CapabilityWorkspace,
            RemoteMethods.CapabilityAcpGui,
            RemoteMethods.CapabilityAcpCollabCancel,
            RemoteMethods.CapabilityCollabRemote,
            RemoteMethods.CapabilityCollabStopReasons,
        };
        if (useAcpV2) caps.Add(RemoteMethods.CapabilityAcpV2);
        var hello = new HelloMessage { AppVersion = "test", Capabilities = caps, TerminalBuild = "build-1" };

        await using var host = new RemoteHostFixture(hello);
        var hostProject = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-paired-host-").FullName);
        using var device = DeviceIdentity.Create();
        var laptop = new DeviceDescription("Origin", DeviceKind.Desktop);
        host.Devices.Add(device.PublicKey, laptop);

        var (a, b) = InMemoryTransport.CreatePair();
        _ = host.Service.ServeAsync(b);
        await using var client = await Wait(RemoteHostClient.ConnectAsync(
            a, device, laptop, PeerExpectation.Paired(host.Identity.PublicKey), hello));
        Assert.Equal(useAcpV2, client.SupportsAcpV2);
        Assert.True(client.SupportsCollabRemote);
        Assert.True(client.SupportsCollabStopReasons);

        var originProjects = AppHost.Get<IProjectService>();
        var localProject = originProjects.AddProject(Directory.CreateTempSubdirectory("octopus-paired-origin-").FullName);
        var owner = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Owner", Surface = AgentSurface.Gui };
        var contributor = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Contributor", Surface = AgentSurface.Gui };
        originProjects.AddItem(localProject, owner);
        originProjects.AddItem(localProject, contributor, activate: false);

        var mirroredProject = originProjects.AddProject(Directory.CreateTempSubdirectory("octopus-paired-mirror-").FullName);
        mirroredProject.RemoteHost = "paired-host";
        mirroredProject.RemoteId = hostProject.Id;
        mirroredProject.Name = "Paired Host Project";
        originProjects.SetCurrent(localProject.Id);

        using var coordinator = new CollabCoordinator(
            originProjects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            remoteHostsFactory: () => new DirectRemoteHosts("paired-host", "Cloud Server", client));
        var ownerBridge = new RecordingOriginBridge(owner.Id, "claude", owner.Title, localProject.Path);
        var contributorBridge = new RecordingOriginBridge(contributor.Id, "agy", contributor.Title, localProject.Path);
        coordinator.RegisterGuiSession(ownerBridge);
        coordinator.RegisterGuiSession(contributorBridge);

        static JsonObject Body(JsonObject toolResult) =>
            JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

        // 1. Owner delegates to the paired host; host turn emits needs_input with exact refs.
        var delegated = Body(await Wait(coordinator.CallToolAsync(owner.Id, "delegate_task", new JsonObject
        {
            ["target"] = "claude",
            ["goal"] = "Audit paired protocol",
            ["project_id"] = mirroredProject.Id,
            ["remote_guarantees"] = new JsonArray("reply_correlation", "stop_reasons"),
        }, ct)));
        var childId = delegated["session_id"]!.GetValue<string>();
        var taskId = delegated["task_id"]!.GetValue<string>();
        var threadId = delegated["thread_id"]!.GetValue<string>();
        var ownerDelivery = delegated["delivery_id"]!.GetValue<string>();

        var hostItem = host.Projects.FindItem(childId)!;
        var hostVm = Assert.IsType<AgentGuiTabViewModel>(host.HostTabs.GetOrCreate(hostProject, hostItem).DataContext);
        await Until(() => hostVm.Timeline.OfType<AssistantTurnItem>().Count() == 1 && hostVm.Timeline.OfType<AssistantTurnItem>().Last().IsStreaming, "initial host turn starts");
        var ownerRefs = new[] { "  opaque://paired-q  ", "opaque://paired-q" };
        var turn1 = hostVm.Timeline.OfType<AssistantTurnItem>().Last();
        turn1.StructuredResult = new AcpStructuredResultMessage
        {
            Outcome = "needs_input",
            Summary = "Which document?",
            Artifacts = [.. ownerRefs],
            ModifiedFiles = ["  src/Doc.cs  "],
            DeliveryId = ownerDelivery,
            ExitReason = "needs_input",
        };
        turnGates[0].TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await Until(() => coordinator.GetTasksForItem(owner.Id).Single(t => t.TaskId == taskId).Outcome == CollabResults.NeedsInput, "origin receives needs_input");

        // 2. Second participant sends on the shared thread; contributor progress must NOT overwrite owner's task.
        Assert.Null((await Wait(coordinator.CallToolAsync(contributor.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = childId,
            ["thread_id"] = threadId,
            ["message"] = "Check changelog too",
            ["expect_reply"] = true,
        }, ct)))["isError"]);
        await Until(() => hostVm.Timeline.OfType<AssistantTurnItem>().Count() == 2 && hostVm.Timeline.OfType<AssistantTurnItem>().Last().IsStreaming, "contributor host turn starts");
        var turn2 = hostVm.Timeline.OfType<AssistantTurnItem>().Last();
        var contribDelivery = turn2.CollabCorrelation!.DeliveryId!;
        Assert.NotEqual(ownerDelivery, contribDelivery);
        turn2.StructuredResult = new AcpStructuredResultMessage
        {
            Outcome = "continue",
            Summary = "Contributor-only progress",
            Artifacts = ["opaque://contrib-progress"],
            DeliveryId = contribDelivery,
        };
        turnGates[1].TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await Until(() => coordinator.FindThread(threadId)!.Messages.Any(m => m.DeliveryId == contribDelivery), "shared thread receives contributor progress");

        var ownerTaskOnly = Body(await Wait(coordinator.CallToolAsync(owner.Id, "await_events", new JsonObject
        {
            ["ids"] = new JsonArray(taskId),
            ["timeout_seconds"] = 1,
        }, ct)));
        var ownerTaskNode = Assert.Single(ownerTaskOnly["tasks"]!.AsArray())!.AsObject();
        Assert.Equal("running", ownerTaskNode["status"]!.GetValue<string>());
        Assert.Equal(CollabResults.NeedsInput, ownerTaskNode["outcome"]!.GetValue<string>());
        Assert.Equal("Which document?", ownerTaskNode["result"]!.GetValue<string>());
        Assert.Equal(ownerDelivery, ownerTaskNode["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(ownerRefs, ownerTaskNode["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

        var contribRead = Body(await Wait(coordinator.CallToolAsync(contributor.Id, "await_events", new JsonObject
        {
            ["ids"] = new JsonArray(threadId),
            ["timeout_seconds"] = 1,
        }, ct)));
        Assert.Empty(contribRead["tasks"]!.AsArray());
        var contribThreadNode = Assert.Single(contribRead["threads"]!.AsArray())!.AsObject();
        Assert.Equal(contribDelivery, contribThreadNode["delivery_id"]!.GetValue<string>());
        Assert.Equal("Contributor-only progress", contribThreadNode["latest_message"]!.GetValue<string>());
        Assert.Equal(contributor.Id, coordinator.FindThread(threadId)!.Messages.Last().ToItemId);

        // 3. Owner answers via ordinary follow-up; final agreed settles both origin task and thread cleanly.
        Assert.Null((await Wait(coordinator.CallToolAsync(owner.Id, "send_message", new JsonObject
        {
            ["target_session_id"] = childId,
            ["thread_id"] = threadId,
            ["message"] = "Use README.md",
            ["expect_reply"] = true,
        }, ct)))["isError"]);
        await Until(() => hostVm.Timeline.OfType<AssistantTurnItem>().Count() == 3 && hostVm.Timeline.OfType<AssistantTurnItem>().Last().IsStreaming, "owner follow-up host turn starts");
        var turn3 = hostVm.Timeline.OfType<AssistantTurnItem>().Last();
        var followupDelivery = turn3.CollabCorrelation!.DeliveryId!;
        Assert.NotEqual(ownerDelivery, followupDelivery);
        Assert.NotEqual(contribDelivery, followupDelivery);
        var finalRefs = new[] { "  opaque://readme-final  ", "opaque://readme-2", "  opaque://readme-final  " };
        turn3.StructuredResult = new AcpStructuredResultMessage
        {
            Outcome = "agreed",
            Summary = "README audited.",
            Artifacts = [.. finalRefs],
            ModifiedFiles = ["  README.md  "],
            DeliveryId = followupDelivery,
            ExitReason = "agreed",
        };
        turnGates[2].TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await Until(() => coordinator.GetTasksForItem(owner.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed, "origin settles owner follow-up");

        var finalRead = Body(await Wait(coordinator.CallToolAsync(owner.Id, "await_events", new JsonObject
        {
            ["ids"] = new JsonArray(taskId, threadId),
            ["timeout_seconds"] = 1,
        }, ct)));
        var finalTask = finalRead["tasks"]!.AsArray().Single(t => t!["task_id"]!.GetValue<string>() == taskId)!.AsObject();
        var finalThread = finalRead["threads"]!.AsArray().Single(t => t!["thread_id"]!.GetValue<string>() == threadId)!.AsObject();
        Assert.Equal("completed", finalTask["status"]!.GetValue<string>());
        Assert.Equal("agreed", finalThread["status"]!.GetValue<string>());
        Assert.Equal(ownerDelivery, finalTask["delivery_id"]!.GetValue<string>());
        Assert.Equal(followupDelivery, finalTask["result_delivery_id"]!.GetValue<string>());
        Assert.Equal(followupDelivery, finalThread["delivery_id"]!.GetValue<string>());
        Assert.Equal(finalRefs, finalTask["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        Assert.Equal(finalRefs, finalThread["structured_result"]!["artifacts"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        fakes.ConfigureNext = null;
    }

    [AvaloniaFact]
    public void Disconnect_during_working_turn_and_reconnect_to_unfinished_ready_shows_interruption_banner()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Octopus", Path = "/home/octo/Octopus", RemoteHost = "cloud-host-1" };
        var item = new ProjectItem { Id = "item-interrupt-1", Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Fix #182", Surface = AgentSurface.Gui };

        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);

        // 1. Session is actively working with tool calls and no final reply yet.
        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 42,
            State = AcpStates.Working,
            AgentName = "Antigravity CLI",
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Fix Issue #182" },
                new AcpEntryMessage
                {
                    Id = "a1",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = true,
                    Tools = [new AcpToolMessage { Id = "t1", Kind = "execute", Title = "dotnet test", Status = "running" }],
                },
            ],
        }));
        Assert.Equal(AgentGuiState.Working, vm.State);
        Assert.Null(vm.ErrorBanner);

        // 2. Host crashes/disconnects mid-turn, then restarts and reloads the unfinished turn as Ready with no ErrorText.
        vm.HandleHostDisconnected();
        Assert.Equal(AgentGuiState.Connecting, vm.State);

        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 1,
            State = AcpStates.Ready,
            AgentName = "Antigravity CLI",
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Fix Issue #182" },
                new AcpEntryMessage
                {
                    Id = "a1",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = false,
                    Tools = [new AcpToolMessage { Id = "t1", Kind = "execute", Title = "dotnet test", Status = "completed" }],
                },
            ],
        }));
        Assert.Equal(AgentGuiState.Ready, vm.State);
        Assert.True(vm.HasError);
        Assert.False(string.IsNullOrWhiteSpace(vm.ErrorBanner));

        // 3. A redundant Ready -> Ready metadata update must not wipe out the interruption banner.
        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = item.Id,
            Sequence = 2,
            State = AcpStates.Ready,
        }));
        Assert.True(vm.HasError);

        // 4. Starting a new turn clears the interruption banner.
        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = item.Id,
            Sequence = 3,
            State = AcpStates.Working,
        }));
        Assert.False(vm.HasError);
        Assert.Null(vm.ErrorBanner);
    }

    [AvaloniaFact]
    public void Disconnect_during_working_turn_and_reconnect_via_connecting_then_ready_shows_interruption_banner()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Octopus", Path = "/home/octo/Octopus", RemoteHost = "cloud-host-2" };
        var item = new ProjectItem { Id = "item-interrupt-2", Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Fix #189", Surface = AgentSurface.Gui };

        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);

        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 20,
            State = AcpStates.Working,
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Implement fonts" },
                new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, IsStreaming = true },
            ],
        }));

        vm.HandleHostDisconnected();

        // Reconnected host is still reloading its ACP session (Connecting), then settles into Ready without a reply.
        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 0,
            State = AcpStates.Connecting,
            Entries = [],
        }));
        Assert.Null(vm.ErrorBanner);

        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = item.Id,
            Sequence = 1,
            State = AcpStates.Ready,
            Upserts =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Implement fonts" },
                new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, IsStreaming = false },
            ],
        }));
        Assert.Equal(AgentGuiState.Ready, vm.State);
        Assert.True(vm.HasError);
    }

    [AvaloniaFact]
    public void Disconnect_during_working_turn_that_finished_cleanly_does_not_show_interruption_banner()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Octopus", Path = "/home/octo/Octopus", RemoteHost = "cloud-host-3" };
        var item = new ProjectItem { Id = "item-interrupt-3", Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Done task", Surface = AgentSurface.Gui };

        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);

        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 10,
            State = AcpStates.Working,
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Summarize" },
                new AcpEntryMessage { Id = "a1", Kind = AcpEntryKinds.Assistant, IsStreaming = true },
            ],
        }));

        vm.HandleHostDisconnected();

        // Brief network blip: host did not crash and the agent finished with EndTurn + reply text.
        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 15,
            State = AcpStates.Ready,
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Summarize" },
                new AcpEntryMessage
                {
                    Id = "a1",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = false,
                    Text = "All done.",
                    StopKind = AcpStopKinds.EndTurn,
                },
            ],
        }));
        Assert.Equal(AgentGuiState.Ready, vm.State);
        Assert.False(vm.HasError);
        Assert.Null(vm.ErrorBanner);
    }

    private sealed class StubCollabTasks(IReadOnlyList<CollabTaskRecord> tasks) : ICollabCoordinator
    {
        public event Action<string?>? Changed { add { } remove { } }
        public CollabMcpServer Server => throw new NotSupportedException();
        public bool IsEnabled => true;
        public AcpMcpServerConfig? BuildAcpMcpServer(string itemId) => null;
        public void RegisterGuiSession(ICollabSessionBridge bridge) { }
        public void UnregisterGuiSession(string itemId) { }
        public void NotifyTurnCompleted(string itemId, string? finalAssistantText) { }
        public void NotifyTurnAborted(string itemId, string reason, bool failed, DateTimeOffset? cancelDelegationsSince = null, CollabAbortKind? kind = null) { }
        public string? FindBatchOwnerForItem(string itemId) => null;
        public Task<bool> CancelTaskAsync(string taskId, string reason, CancellationToken ct = default) => Task.FromResult(false);
        public void ReportChildApproval(CollabBubbledApproval approval) { }
        public void ClearChildApproval(string childItemId, string? approvalId = null) { }
        public IReadOnlyList<CollabBubbledApproval> GetBubbledApprovalsForParent(string parentItemId) => [];
        public IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group") => [];
        public IReadOnlyList<CollabAvailableAgentInfo> ListAvailableAgents(string? callerItemId = null) => [];
        public IReadOnlyList<ProjectItem> GetSpawnedChildren(string parentItemId) => [];
        public string? HostNameOf(string itemId) => null;
        public IReadOnlyList<CollabThreadRecord> GetThreadsForItem(string itemId) => [];
        public IReadOnlyList<CollabTaskRecord> GetTasksForItem(string itemId) => tasks;
        public CollabThreadRecord? FindThread(string threadId) => null;
        public Task<CollabThreadRecord?> SendUserDirectMessageAsync(string fromItemId, string targetItemId, string text, CancellationToken ct = default) => Task.FromResult<CollabThreadRecord?>(null);
        public Task<CollabThreadRecord?> SendUserBroadcastAsync(string fromItemId, IReadOnlyList<string> targetItemIds, string text, CancellationToken ct = default) => Task.FromResult<CollabThreadRecord?>(null);
        public Task<bool> InterjectInThreadAsync(string threadId, string text, bool extendBudget = false, CancellationToken ct = default) => Task.FromResult(false);
        public string FormatMentionContextBlock(string callerItemId, IReadOnlyList<CollabMentionReference> mentions) => "";
        public string? ResolveAgentAlias(string input) => null;
    }

    [AvaloniaFact]
    public void Opening_tab_after_collab_connect_failed_surfaces_interruption_banner_when_turn_unfinished()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Octopus", Path = "/home/octo/Octopus", RemoteHost = "cloud-host-4" };
        var item = new ProjectItem { Id = "item-interrupt-4", Kind = ProjectItemKind.Agent, AgentId = "agy", Title = "Fix #182", Surface = AgentSurface.Gui };
        var failedTask = new CollabTaskRecord
        {
            TaskId = "task_605_d34a",
            CallerItemId = "parent-1",
            TargetItemId = item.Id,
            TargetAgentId = "agy",
            Title = "Fix #182",
            Goal = "Fix layout",
            Isolation = CollabIsolationMode.Worktree,
            Status = CollabTaskStatus.Failed,
            ExitReason = CollabExitReasons.ConnectFailed,
            ResultSummary = "Lost the connection to Octopus Cloud; the agent may still be running there.",
        };
        var collab = new StubCollabTasks([failedTask]);

        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true, collab: collab);

        // User opens the tab AFTER the cloud host already crashed and restarted into Ready with unfinished steps.
        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 1,
            State = AcpStates.Ready,
            Entries =
            [
                new AcpEntryMessage { Id = "u1", Kind = AcpEntryKinds.User, Text = "Fix layout" },
                new AcpEntryMessage
                {
                    Id = "a1",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = false,
                    Tools = [new AcpToolMessage { Id = "t1", Kind = "execute", Title = "dotnet test", Status = "completed" }],
                },
            ],
        }));
        Assert.Equal(AgentGuiState.Ready, vm.State);
        Assert.True(vm.HasError);

        // Once a new turn starts on the tab, the historical failed-task notice is dismissed and stays cleared.
        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage { ItemId = item.Id, Sequence = 2, State = AcpStates.Working }));
        Assert.False(vm.HasError);
        Assert.True(vm.ApplyUpdate(new AcpUpdateMessage
        {
            ItemId = item.Id,
            Sequence = 3,
            State = AcpStates.Ready,
            Upserts =
            [
                new AcpEntryMessage
                {
                    Id = "a2",
                    Kind = AcpEntryKinds.Assistant,
                    IsStreaming = false,
                    Text = "Resumed and fixed.",
                    StopKind = AcpStopKinds.EndTurn,
                },
            ],
        }));
        Assert.False(vm.HasError);
    }

    [AvaloniaFact, FreshApp]
    public async Task Host_stays_busy_after_remote_client_disconnects_while_agent_turn_runs()
    {
        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishTurn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakes.ConfigureNext = session =>
        {
            session.PromptHandler = async (_, _, _, token) =>
            {
                turnStarted.TrySetResult();
                await finishTurn.Task.WaitAsync(token);
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        await using var host = new RemoteHostFixture();
        var project = host.Projects.AddProject(Directory.CreateTempSubdirectory("octopus-host-busy-disconnect-").FullName);
        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Cloud Worker", Surface = AgentSurface.Gui };
        host.Projects.AddItem(project, item);

        var vm = Assert.IsType<AgentGuiTabViewModel>(host.HostTabs.GetOrCreate(project, item).DataContext);
        await vm.ConnectAsync();
        await Until(() => vm.State == AgentGuiState.Ready, "host GUI connects to fake agent");
        Assert.False(await Task.Run(() => host.Workspace.HasActiveAgentTurns));

        // Desktop attaches, starts a long-running delegated turn, and then crashes/disconnects.
        var attachment = await Wait(host.Workspace.AttachConversationAsync(item.Id, _ => { }));
        await host.Workspace.PromptAsync(new AcpPromptMessage { ItemId = item.Id, Text = "Run long task on cloud" });
        await Wait(turnStarted.Task);
        await Until(() => vm.IsTurnActive, "host agent enters Working state");
        Assert.True(await Task.Run(() => host.Workspace.HasActiveAgentTurns));

        attachment.Dispose();
        Frames.Pump();

        // Even with zero attached clients, CloudActivityReporter's background poll must still see busy=true.
        Assert.True(await Task.Run(() => host.Workspace.HasActiveAgentTurns));

        finishTurn.TrySetResult();
        await Until(() => !vm.IsTurnActive && !vm.IsBusy, "host agent finishes turn");
        Assert.False(await Task.Run(() => host.Workspace.HasActiveAgentTurns));
    }

    [AvaloniaFact]
    public void Remote_gui_unifies_tasks_tray_queued_prompts_and_composer_capabilities_with_local_view()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Cloud", Path = "/home/octo/workspace", RemoteHost = "cloud-1", RemoteId = "p1" };
        var item = new ProjectItem { Id = "item-unify-1", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude Code", Surface = AgentSurface.Gui };
        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);

        // Apply snapshot with tasks (including ActiveForm, Owner, BlockedBy), queued prompts, dedicated permissions,
        // fast/thinking toggles, custom options, and multi-provider models.
        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 1,
            State = AcpStates.Working,
            AgentName = "Claude Code",
            QueuedCount = 2,
            QueuedPrompts =
            [
                new AcpQueuedPromptMessage { Id = "q1", Text = "Run full test suite", Attachments = ["screenshot.png"] },
                new AcpQueuedPromptMessage { Id = "q2", Text = "Summarize diff" },
            ],
            Tasks =
            [
                new AcpWorkflowTaskMessage { Id = "1", Title = "Inspect files", Status = "completed" },
                new AcpWorkflowTaskMessage
                {
                    Id = "2",
                    Title = "Unify composer components",
                    ActiveForm = "Unifying composer components...",
                    Status = "in_progress",
                    Owner = "worker-1",
                },
                new AcpWorkflowTaskMessage { Id = "3", Title = "Run tests", Status = "pending", BlockedBy = ["2"] },
            ],
            Composer = new AcpComposerMessage
            {
                Model = "anthropic/claude-sonnet-4",
                Models =
                [
                    new AcpOptionMessage { Id = "anthropic/claude-sonnet-4", Label = "Claude Sonnet 4", Meta = "Anthropic" },
                    new AcpOptionMessage { Id = "anthropic/claude-opus-4", Label = "Claude Opus 4", Meta = "Anthropic" },
                    new AcpOptionMessage { Id = "openai/gpt-5", Label = "GPT-5", Meta = "OpenAI" },
                    new AcpOptionMessage { Id = "google/gemini-2.5-pro", Label = "Gemini 2.5 Pro", Meta = "Google" },
                ],
                // Host mirrors permissions in Modes for legacy clients alongside dedicated Permissions.
                Mode = PermissionModes.Full,
                Modes =
                [
                    new AcpOptionMessage { Id = PermissionModes.Default, Label = "Default" },
                    new AcpOptionMessage { Id = PermissionModes.Full, Label = "Full Access" },
                ],
                Permission = PermissionModes.Full,
                Permissions =
                [
                    new AcpOptionMessage { Id = PermissionModes.Default, Label = "Default" },
                    new AcpOptionMessage { Id = PermissionModes.Full, Label = "Full Access" },
                ],
                Effort = "high",
                Efforts =
                [
                    new AcpOptionMessage { Id = "low", Label = "Low" },
                    new AcpOptionMessage { Id = "high", Label = "High" },
                ],
                ShowFastToggle = true,
                FastMode = true,
                ShowThinkingToggle = true,
                ThinkingEnabled = true,
                CustomOptions =
                [
                    new AcpCustomOptionMessage { Id = "web_search", Name = "Web Search", IsBoolean = true, BoolValue = true },
                ],
            },
        }));

        // 1. Unified Tasks Tray state (matches local AgentGuiTabViewModel).
        Assert.True(vm.HasWorkflowTasks);
        Assert.True(vm.HasRunningWorkflowTasks);
        Assert.False(vm.HasFailedWorkflowTasks);
        Assert.False(vm.HasCompletedWorkflowTasks);
        Assert.Equal("Unifying composer components...", vm.ActiveWorkflowTaskTitle);
        Assert.True(vm.ShowCollapsedActiveTaskPreview);
        Assert.Equal("1/3", vm.WorkflowProgressRatioText);
        Assert.Equal("worker-1", vm.WorkflowTasks[1].Owner);
        Assert.True(vm.WorkflowTasks[2].HasBlockedBy);

        // 2. Unified Queued Prompts Tray state (docked tray active, legacy header badge suppressed).
        Assert.True(vm.HasQueuedPrompts);
        Assert.False(vm.HasQueued);
        Assert.Equal(2, vm.QueuedPrompts.Count);
        Assert.Equal("1", vm.QueuedPrompts[0].PositionText);
        Assert.True(vm.QueuedPrompts[0].HasAttachments);
        Assert.Equal("Run full test suite", vm.FirstQueuedPreview);

        // 3. Unified Composer capabilities via shared AgentComposerCapabilities.
        Assert.False(vm.Composer.ShowModeSelector); // Not duplicated when Modes mirrors Permissions
        Assert.True(vm.Composer.ShowPermissionSelector);
        Assert.Equal(PermissionModes.Full, vm.Composer.SelectedPermissionId);
        Assert.True(vm.Composer.IsPermissionDanger);
        Assert.True(vm.Composer.ShowModelSelector);
        Assert.True(vm.Composer.ShowModelSearch); // Threshold >= 4, same as local
        Assert.True(vm.Composer.ShowModelProviderTags);
        Assert.True(vm.Composer.ShowSplitEffortInCapsule);
        Assert.True(vm.Composer.ShowFastToggle);
        Assert.True(vm.Composer.FastMode);
        Assert.True(vm.Composer.ShowThinkingToggle);
        Assert.True(vm.Composer.ThinkingEnabled);
        Assert.True(vm.Composer.ShowCustomOptionsButton);
        Assert.Single(vm.Composer.CustomConfigOptions);
        Assert.NotEmpty(vm.ComposerFooterShortcutHint);

        // 4. Visual tree shares the exact same controls as local AgentGuiTabView.
        vm.IsTasksExpanded = true;
        var view = new RemoteAgentGuiTabView { DataContext = vm };
        var window = new Avalonia.Controls.Window { Width = 1000, Height = 720, Content = view };
        window.Show();
        try
        {
            Frames.Pump();
            var descendants = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view).ToList();
            Assert.Contains(descendants, d => d is AgentTaskListView);
            Assert.Contains(descendants, d => d is AgentQueuedPromptsTrayView);
            Assert.Contains(descendants, d => d is AgentConversationEmptyView);
            Assert.Contains(descendants, d => d is AgentScriptPreviewView);
            Assert.NotNull(view.FindControl<TKCode.Arc.Popover>("PermissionPickerPopover"));
            Assert.NotNull(Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(view).OfType<EnginePickerView>().Single()
                .FindControl<TKCode.Arc.Popover>("EnginePopover"));
            Assert.NotNull(view.FindControl<Avalonia.Controls.Button>("FastToggleGroup"));
            Assert.NotNull(view.FindControl<Avalonia.Controls.Button>("ThinkingToggleGroup"));
            Assert.NotNull(view.FindControl<TKCode.Arc.Popover>("CustomOptionsPickerPopover"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Remote_composer_promotes_legacy_host_permission_modes_without_breaking_wire_kind()
    {
        var sent = new List<(string Kind, string Value)>();
        var composer = new AgentComposerCapabilities(
            new AgentDefinition { Id = "claude", Name = "Claude Code" },
            Octopus.Acp.Dialects.GenericAcpDialect.Instance,
            PermissionModes.Default,
            null,
            null,
            null,
            onModeChanged: v => { sent.Add((AcpOptionKinds.Mode, v)); return Task.CompletedTask; },
            onPermissionChanged: v => { sent.Add((AcpOptionKinds.Permission, v)); return Task.CompletedTask; });

        // Older host sends permission modes inside Modes with Permissions == null.
        composer.UpdateFromRemote(new AcpComposerMessage
        {
            Mode = PermissionModes.Default,
            Modes =
            [
                new AcpOptionMessage { Id = PermissionModes.Default, Label = "Default" },
                new AcpOptionMessage { Id = PermissionModes.AcceptEdits, Label = "Accept Edits" },
                new AcpOptionMessage { Id = PermissionModes.Full, Label = "Full" },
            ],
        }, promoteLegacyPermissions: true);

        Assert.True(composer.ShowPermissionSelector);
        Assert.False(composer.ShowModeSelector);
        Assert.Equal(PermissionModes.Default, composer.SelectedPermissionId);

        // Selecting a permission must send AcpOptionKinds.Mode so older hosts accept it.
        composer.PermissionChoices.Single(c => c.Id == PermissionModes.Full).SelectCommand.Execute(null);
        Assert.True(composer.IsPermissionDanger);
        Assert.Equal([(AcpOptionKinds.Mode, PermissionModes.Full)], sent);
    }
    [AvaloniaFact]
    public void Remote_composer_offers_and_inserts_inline_skill_tokens()
    {
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var project = new Project { Name = "Cloud", Path = "/repo", RemoteHost = "cloud-1", RemoteId = "p1" };
        var item = new ProjectItem { Id = "item-skill-remote", Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Codex", Surface = AgentSurface.Gui };
        using var vm = new RemoteAgentGuiTabViewModel(project, item, runtime, isCloudHost: true);
        Assert.True(vm.ApplySnapshot(new AcpSnapshotMessage
        {
            ItemId = item.Id,
            Sequence = 1,
            Composer = new AcpComposerMessage
            {
                Commands = [new AcpSlashCommandMessage { Name = "test-skill", Description = "Test", IsSkill = true, Prefix = "$" }],
            },
        }));

        vm.InputText = "please run $tes";
        vm.ComposerCaretIndex = vm.InputText.Length;

        Assert.True(vm.IsCommandPopupOpen);
        var suggestion = Assert.Single(vm.FilteredCommands);
        Assert.Equal("$test-skill", suggestion.InsertToken);
        vm.InsertSlashCommandCommand.Execute(suggestion);
        Assert.Equal("please run $test-skill ", vm.InputText);
        Assert.Contains(vm.MentionTokens, t => t.Kind == Octopus.App.Common.Mentions.MentionText.SkillKind && t.TargetId == "test-skill");
    }

    [AvaloniaFact]
    public async Task SetItemBackendRef_persists_tunnel_binding_even_when_item_is_already_active_and_remote_vm_reflects_project_fallback()
    {
        var store = new InMemoryProjectStore();
        var projects = new ProjectService(store, AppHost.Get<PathComparer>());
        var project = projects.AddRemoteProject("cloud-1", "rp-1", "/home/octo/workspace", "workspace");
        var item = new ProjectItem
        {
            Id = "item-cloud-tunnel-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Claude Code",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { Surface = AgentSurface.Gui },
        };
        projects.AddItem(project, item, activate: true);
        Assert.Equal(item.Id, project.ActiveItemId);

        // Even when the item is already active and remote project items are transient on disk,
        // SetItemBackendRef must persist the item's tunnel binding in project.RemoteItemBackends.
        projects.SetItemBackendRef(item.Id, AgentBackendRefs.Tunnel("custom-gw"));
        await projects.FlushAsync();

        var reloaded = new ProjectService(store, AppHost.Get<PathComparer>());
        await reloaded.LoadAsync();
        var reloadedProject = Assert.Single(reloaded.Projects, p => p.Id == project.Id);
        Assert.Equal("tunnel:custom-gw", reloadedProject.RemoteItemBackends[item.Id]);

        // RemoteAgentGuiTabViewModel also recognizes project-level tunnel fallback when item BackendRef is absent.
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var projectWithFallback = new Project
        {
            Name = "workspace",
            Path = "/home/octo/workspace",
            RemoteHost = "cloud-1",
            RemoteId = "rp-1",
            AgentBackends = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude"] = AgentBackendRefs.Tunnel("custom-gw"),
            },
        };
        var unpinnedItem = new ProjectItem
        {
            Id = "item-cloud-fallback-1",
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Claude Code",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { Surface = AgentSurface.Gui },
        };
        using var vm = new RemoteAgentGuiTabViewModel(projectWithFallback, unpinnedItem, runtime, isCloudHost: true);
        Assert.True(vm.HasTunnelBadge);
        Assert.Equal(
            Octopus.App.Localization.AppLangResources.Get(Octopus.App.Localization.AppLangResourceKind.RemoteModelSourceTunnel),
            vm.ModelSourceDetail);
    }

    [AvaloniaFact]
    public async Task Remote_gui_unified_engine_capsule_and_reload_reconnects_auth_required_host_conversation()
    {
        var fakes = AppHost.Get<FakeAcpSessionFactory>();
        var connectAttempt = 0;
        fakes.ConfigureNext = session =>
        {
            var attempt = ++connectAttempt;
            session.Models = new AcpSessionModelState
            {
                CurrentModelId = "default",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "default", Name = "Default (recommended)" },
                    new AcpModelInfo { ModelId = "opus", Name = "Opus" },
                ],
            };
            if (attempt == 1)
            {
                session.StartHandler = (_, _) => throw new Octopus.Acp.Transport.AcpAuthRequiredException("Authentication required", []);
            }
        };

        await using var other = new RemoteHostFixture();
        var hostId = await PairAsync(other);
        var runtime = AppHost.Get<RemoteClientRuntime>();
        var remoteProjects = AppHost.Get<RemoteProjects>();
        var folder = Path.Combine(Directory.CreateTempSubdirectory("octopus-remote-reconnect-").FullName, "workspace");
        Directory.CreateDirectory(folder);
        var project = await Wait(remoteProjects.AddAsync(hostId, folder, "workspace"));
        await Until(() => runtime.AgentsOf(hostId).Count > 0, "remote agent catalog loaded");

        var remoteItem = await Wait(remoteProjects.CreateItemAsync(project, "claude", new AgentLaunchOptions { Surface = AgentSurface.Gui }));
        Assert.NotNull(remoteItem);

        var tabs = AppHost.Get<ITabContentRegistry>();
        var view = Assert.IsType<RemoteAgentGuiTabView>(tabs.GetOrCreate(project, remoteItem!));
        var vm = Assert.IsType<RemoteAgentGuiTabViewModel>(view.DataContext);

        vm.EnsureStarted();
        await Until(() => vm.State == AgentGuiState.Error && !string.IsNullOrWhiteSpace(vm.ErrorBanner),
            $"initial auth failure propagated to remote view (state={vm.State}, error={vm.ErrorBanner})");

        // The unified engine picker replaces the separate agent and model popovers on remote tabs too.
        var picker = Avalonia.LogicalTree.LogicalExtensions.GetLogicalDescendants(view).OfType<EnginePickerView>().Single();
        Assert.NotNull(picker.FindControl<Avalonia.Controls.Border>("EngineCapsule"));
        Assert.NotNull(picker.FindControl<TKCode.Arc.Popover>("EnginePopover"));
        Assert.True(vm.CanSwitchAgent,
            $"expected >1 switchable agents (count={vm.SwitchableAgents.Count}, agents=[{string.Join(",", vm.SwitchableAgents.Select(a => a.AgentId))}], state={vm.State}, err={vm.ErrorBanner})");
        Assert.True(vm.ShowEngineCapsule);

        // Clicking Reconnect (ReloadCommand) must send reconnect=true so the host restarts its errored ACP session.
        await Wait(vm.ReloadAsync());
        await Until(() => vm.State == AgentGuiState.Ready && connectAttempt >= 2,
            $"reload reconnected host ACP session (state={vm.State}, attempts={connectAttempt}, error={vm.ErrorBanner})");
    }

}
