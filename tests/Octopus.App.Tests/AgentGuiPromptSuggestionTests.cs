using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Storage;
using TKCode.Arc.Localization;
using Xunit;

namespace Octopus.App.Tests;

public class AgentGuiPromptSuggestionTests
{
    [AvaloniaFact]
    public async Task Codex_prompt_suggestions_fill_composer_without_sending_and_respect_picker_and_send_lifecycle()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-codex-suggestions-").FullName;
        var fakeFactory = AppHost.Get<FakeAcpSessionFactory>();
        Window? window = null;
        AgentGuiTabViewModel? vm = null;
        try
        {
            fakeFactory.ConfigureNext = session =>
            {
                session.Initialized = new AcpInitializeResult
                {
                    ProtocolVersion = 2,
                    AgentCapabilities = new() { PromptCapabilities = new() { Image = true } },
                };
                session.MutableCommands =
                [
                    new AcpAvailableCommand { Name = "compact", Description = "Compact context" },
                ];
            };

            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s => s.Agents.DefaultSurface = AgentSurface.Gui);
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(tempDir, "codex-suggestions");
            var item = AppHost.Get<IItemOpener>().OpenAgent("codex")!;
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);

            window = new Window { Width = 920, Height = 640, Content = view };
            window.Show();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var session = Assert.Single(fakeFactory.Created);
            var composer = view.FindControl<TextBox>("ComposerInput")!;
            var badge = view.FindControl<Button>("PromptSuggestionTabBadge");

            Assert.NotNull(badge);
            Assert.False(badge!.IsVisible);
            Assert.Equal(vm.ComposerPlaceholder, vm.EffectiveComposerPlaceholder);

            session.Emit(new AcpPromptSuggestionsUpdatedEvent(["Refactor the flaky tests"]));
            await WaitUntilAsync(() => vm.ShowPromptSuggestion);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            Assert.Equal("Refactor the flaky tests", vm.PromptSuggestion);
            Assert.Equal("Refactor the flaky tests", vm.EffectiveComposerPlaceholder);
            Assert.True(badge.IsVisible);
            Assert.Equal("Tab", badge.Content);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.AgentGuiAcceptPromptSuggestion), AutomationProperties.GetName(badge));

            vm.InputText = "/";
            await WaitUntilAsync(() => vm.IsCommandPopupOpen);
            Assert.False(vm.ShowPromptSuggestion);
            composer.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Tab,
                KeyModifiers = KeyModifiers.None,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("/compact ", vm.InputText);
            Assert.False(vm.IsCommandPopupOpen);
            Assert.Empty(session.SentPrompts);

            vm.InputText = "";
            session.Emit(new AcpPromptSuggestionsUpdatedEvent(["Inspect the failing test"]));
            await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "Inspect the failing test");
            composer.RaiseEvent(new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = Key.Tab,
                KeyModifiers = KeyModifiers.None,
            });
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Inspect the failing test", vm.InputText);
            Assert.Equal("Inspect the failing test".Length, vm.ComposerCaretIndex);
            Assert.Empty(session.SentPrompts);

            vm.InputText = "";
            session.Emit(new AcpPromptSuggestionsUpdatedEvent(["Draft the migration plan"]));
            await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "Draft the migration plan");
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.True(badge.IsVisible);
            var badgeCenter = badge.TranslatePoint(new Point(badge.Bounds.Width / 2, badge.Bounds.Height / 2), window)!.Value;
            window.MouseDown(badgeCenter, MouseButton.Left);
            window.MouseUp(badgeCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("Draft the migration plan", vm.InputText);
            Assert.Equal("Draft the migration plan".Length, vm.ComposerCaretIndex);
            Assert.Empty(session.SentPrompts);

            await vm.SendPromptAsync();
            Assert.Equal(["Draft the migration plan"], session.SentPrompts.Select(p => p.Text).ToArray());
            Assert.Null(vm.PromptSuggestion);
            Assert.False(vm.ShowPromptSuggestion);
            Assert.Equal(vm.ComposerPlaceholder, vm.EffectiveComposerPlaceholder);
        }
        finally
        {
            fakeFactory.ConfigureNext = null;
            if (vm is not null)
            {
                await vm.CloseAsync();
                vm.Dispose();
            }
            window?.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(tempDir, true); } catch (IOException) { }
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Suggestion_arriving_before_the_composer_is_ready_uses_v2_idle_evidence(bool afterV2Idle)
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = async (_, _, _, token) =>
            {
                firstStarted.TrySetResult();
                return await firstGate.Task.WaitAsync(token);
            };
        });
        var vm = harness.Vm;
        var session = harness.Session;

        vm.InputText = "first turn";
        var pump = vm.SendPromptAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.IsTurnActive);

        session.Emit(new AcpPromptSuggestionsUpdatedEvent(["suggestion before the composer is ready"]) { AfterV2Idle = afterV2Idle });
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.ShowPromptSuggestion);

        firstGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await pump.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.HasQueuedPrompts);

        Assert.Equal(afterV2Idle ? "suggestion before the composer is ready" : null, vm.PromptSuggestion);
        Assert.Equal(afterV2Idle, vm.ShowPromptSuggestion);

        EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["fresh idle suggestion"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "fresh idle suggestion");
    }

    [AvaloniaFact]
    public async Task Stale_after_idle_suggestion_arriving_during_next_turn_pre_send_preparation_is_dropped()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullModeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFullMode = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptCount = 0;
        var fullModeWriteArmed = 0;

        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = (_, _, _, _) =>
            {
                if (Interlocked.Increment(ref promptCount) == 1)
                {
                    firstStarted.TrySetResult();
                    return firstGate.Task;
                }
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
            session.SetModeHandler = async (_, modeId, _) =>
            {
                if (modeId == "agent-full-access" && Interlocked.CompareExchange(ref fullModeWriteArmed, 1, 0) == 0)
                {
                    fullModeEntered.TrySetResult();
                    session.Emit(new AcpPromptSuggestionsUpdatedEvent(["stale turn-one suggestion"]) { AfterV2Idle = true });
                    await releaseFullMode.Task;
                }
            };
        });
        var vm = harness.Vm;
        var session = harness.Session;

        vm.InputText = "first turn";
        var firstPump = vm.SendPromptAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        firstGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await firstPump.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive);

        var delivery = vm.DeliverPromptAsync("second turn", permissionOverride: "full");
        await fullModeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseFullMode.TrySetResult();
        Assert.True(await delivery.WaitAsync(TimeSpan.FromSeconds(5)));
        await WaitUntilAsync(() => session.SentPrompts.Count == 2 && vm.State == AgentGuiState.Ready && !vm.IsTurnActive);

        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);

        EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["fresh idle suggestion"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "fresh idle suggestion");
    }

    [AvaloniaFact]
    public async Task Editing_a_turn_hides_prompt_suggestion_and_blocks_acceptance_until_edit_is_cleared()
    {
        await using var harness = await CodexGuiHarness.StartAsync();
        var vm = harness.Vm;
        var session = harness.Session;

        vm.InputText = "original prompt";
        await vm.SendPromptAsync();
        var userTurn = Assert.Single(vm.Timeline.OfType<UserTurnItem>());

        session.Emit(new AcpPromptSuggestionsUpdatedEvent(["suggestion while editing"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion);

        vm.BeginEditUserTurn(userTurn);
        vm.InputText = "";
        Dispatcher.UIThread.RunJobs();

        Assert.True(vm.IsEditingTurn);
        Assert.False(vm.ShowPromptSuggestion);
        Assert.False(vm.TryAcceptPromptSuggestion());
        Assert.Equal("", vm.InputText);

        var presentationNotifications = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(AgentGuiTabViewModel.ShowPromptSuggestion) or nameof(AgentGuiTabViewModel.EffectiveComposerPlaceholder))
            {
                presentationNotifications++;
            }
        };
        vm.CancelEditTurn();
        Dispatcher.UIThread.RunJobs();

        Assert.False(vm.IsEditingTurn);
        Assert.True(presentationNotifications > 0);
        Assert.True(vm.ShowPromptSuggestion);
    }

    [AvaloniaFact]
    public async Task V2_multi_file_git_patch_FileImpact_counts_text_file_without_binary_swallowing_hunks()
    {
        const string textSection = """
            diff --git a/src/text.txt b/src/text.txt
            --- a/src/text.txt
            +++ b/src/text.txt
            @@ -1 +1 @@
            -old
            +new

            """;
        const string binarySection = """
            diff --git a/assets/logo.png b/assets/logo.png
            index 1111111..2222222 100644
            Binary files a/assets/logo.png and b/assets/logo.png differ

            """;
        var update = ParseV2DiffToolUpdate(
            textSection + binarySection,
            """
            [
              { "operation": "modify", "path": "src/text.txt" },
              { "operation": "modify", "path": "assets/logo.png" }
            ]
            """);

        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpToolCallEvent(update));
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        });
        var vm = harness.Vm;

        vm.InputText = "edit files";
        await vm.SendPromptAsync();
        await WaitUntilAsync(() => vm.ImpactedFiles.Count == 2);

        var textImpact = Assert.Single(vm.ImpactedFiles, file => file.RelativePath == "src/text.txt");
        Assert.Equal(1, textImpact.AddedLines);
        Assert.Equal(1, textImpact.RemovedLines);
        var binaryImpact = Assert.Single(vm.ImpactedFiles, file => file.RelativePath == "assets/logo.png");
        Assert.Equal(0, binaryImpact.AddedLines);
        Assert.Equal(0, binaryImpact.RemovedLines);
    }

    [AvaloniaFact]
    public async Task Terminal_output_updates_the_existing_tool_without_repeating_its_activity()
    {
        var turnGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = (_, _, _, token) => turnGate.Task.WaitAsync(token);
        });
        var vm = harness.Vm;
        List<string> activities = [];
        vm.TurnActivity += (_, _, _, title) => activities.Add(title);

        vm.InputText = "run a test";
        var pump = vm.SendPromptAsync();
        await WaitUntilAsync(() => vm.IsTurnActive);
        var session = harness.Session;
        try
        {
            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "shell",
                Kind = "execute",
                Title = "Run test",
                Status = "in_progress",
            }));
            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "shell", Stdout = "start " })
            {
                IsTerminalOutput = true,
            });
            session.Emit(new AcpToolCallEvent(new AcpToolCallUpdate { ToolCallId = "shell", StdoutDelta = "finished" })
            {
                IsTerminalOutput = true,
            });

            await WaitUntilAsync(() => vm.Timeline.OfType<AssistantTurnItem>()
                .Any(turn => turn.ToolCalls.Any(tool => tool.Stdout == "start finished")));
            Assert.Equal(["Run test"], activities);
        }
        finally
        {
            turnGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await pump.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [AvaloniaFact]
    public async Task Late_prompt_suggestion_arriving_while_prompts_are_queued_is_dropped_until_idle()
    {
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = (_, _, _, _) =>
            {
                turnStarted.TrySetResult();
                return turnGate.Task;
            };
            session.CancelHandler = _ =>
            {
                turnGate.TrySetResult(new AcpPromptResult { StopReason = "cancelled" });
                return Task.CompletedTask;
            };
        });
        var vm = harness.Vm;
        var session = harness.Session;

        vm.InputText = "first turn";
        var pump = vm.SendPromptAsync();
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.IsTurnActive);

        vm.InputText = "queued follow-up";
        await vm.SendPromptAsync();
        Assert.True(vm.HasQueuedPrompts);

        await vm.CancelTurnAsync();
        await pump.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive && vm.HasQueuedPrompts && vm.IsQueuePaused);

        session.Emit(new AcpPromptSuggestionsUpdatedEvent(["late suggestion while queued"]));
        Dispatcher.UIThread.RunJobs();

        vm.ClearQueuedPromptsCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.HasQueuedPrompts);
        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);

        EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["fresh idle suggestion"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "fresh idle suggestion");
    }

    [AvaloniaFact]
    public async Task Off_thread_prompt_suggestion_arriving_before_ready_is_not_replayed_after_turn_completes()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = async (_, _, _, token) =>
            {
                firstStarted.TrySetResult();
                return await firstGate.Task.WaitAsync(token);
            };
        });
        var vm = harness.Vm;
        var session = harness.Session;

        vm.InputText = "first turn";
        var pump = vm.SendPromptAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.IsTurnActive);
        var assistantTurn = vm.Timeline.OfType<AssistantTurnItem>().Single();
        var completionWindowEmitted = false;
        assistantTurn.PropertyChanged += (_, args) =>
        {
            if (completionWindowEmitted
                || args.PropertyName != nameof(AssistantTurnItem.IsStreaming)
                || assistantTurn.IsStreaming)
            {
                return;
            }

            EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["stale completion-window suggestion"]));
            completionWindowEmitted = true;
        };

        firstGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
        await pump.WaitAsync(TimeSpan.FromSeconds(5));
        Dispatcher.UIThread.RunJobs();

        Assert.True(completionWindowEmitted);
        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);

        EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["fresh idle suggestion"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "fresh idle suggestion");
    }

    [AvaloniaFact]
    public async Task Off_thread_prompt_suggestion_arriving_while_queue_is_paused_is_not_replayed_after_queue_clear()
    {
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = (_, _, _, _) =>
            {
                turnStarted.TrySetResult();
                return turnGate.Task;
            };
            session.CancelHandler = _ =>
            {
                turnGate.TrySetResult(new AcpPromptResult { StopReason = "cancelled" });
                return Task.CompletedTask;
            };
        });
        var vm = harness.Vm;
        var session = harness.Session;

        vm.InputText = "first turn";
        var pump = vm.SendPromptAsync();
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.IsTurnActive);

        vm.InputText = "queued follow-up";
        await vm.SendPromptAsync();
        Assert.True(vm.HasQueuedPrompts);

        await vm.CancelTurnAsync();
        await pump.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive && vm.HasQueuedPrompts && vm.IsQueuePaused);

        EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["stale queued-clear-window suggestion"]));
        vm.ClearQueuedPromptsCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();

        Assert.False(vm.HasQueuedPrompts);
        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);

        EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["fresh idle suggestion"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "fresh idle suggestion");
    }

    [AvaloniaFact]
    public async Task Prompt_suggestion_paused_mid_arrival_until_turn_ready_is_dropped()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = async (_, _, _, token) =>
            {
                firstStarted.TrySetResult();
                return await firstGate.Task.WaitAsync(token);
            };
        });
        var vm = harness.Vm;
        var session = harness.Session;

        vm.InputText = "first turn";
        var pump = vm.SendPromptAsync();
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.IsTurnActive);

        using var enumerationEntered = new ManualResetEventSlim();
        using var releaseEnumeration = new ManualResetEventSlim();
        var staleSuggestions = new GatedPromptSuggestions(
            "stale suggestion paused through turn completion",
            enumerationEntered,
            releaseEnumeration);
        var emissionCompleted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var emitThread = StartEmitFromBackgroundThread(
            session,
            new AcpPromptSuggestionsUpdatedEvent(staleSuggestions),
            emissionCompleted);
        Assert.True(enumerationEntered.Wait(TimeSpan.FromSeconds(5)), "The gated suggestion enumeration did not start.");

        firstGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive);
        await pump.WaitAsync(TimeSpan.FromSeconds(5));

        releaseEnumeration.Set();
        FinishBackgroundEmission(emitThread, emissionCompleted);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);

        EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["fresh idle suggestion"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "fresh idle suggestion");
    }

    [AvaloniaFact]
    public async Task Prompt_suggestion_paused_mid_arrival_until_queue_clear_is_dropped()
    {
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var turnGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = (_, _, _, _) =>
            {
                turnStarted.TrySetResult();
                return turnGate.Task;
            };
            session.CancelHandler = _ =>
            {
                turnGate.TrySetResult(new AcpPromptResult { StopReason = "cancelled" });
                return Task.CompletedTask;
            };
        });
        var vm = harness.Vm;
        var session = harness.Session;

        vm.InputText = "first turn";
        var pump = vm.SendPromptAsync();
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.IsTurnActive);

        vm.InputText = "queued follow-up";
        await vm.SendPromptAsync();
        Assert.True(vm.HasQueuedPrompts);

        await vm.CancelTurnAsync();
        await pump.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.IsTurnActive && vm.HasQueuedPrompts && vm.IsQueuePaused);

        using var enumerationEntered = new ManualResetEventSlim();
        using var releaseEnumeration = new ManualResetEventSlim();
        var staleSuggestions = new GatedPromptSuggestions(
            "stale suggestion paused through queue clear",
            enumerationEntered,
            releaseEnumeration);
        var emissionCompleted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var emitThread = StartEmitFromBackgroundThread(
            session,
            new AcpPromptSuggestionsUpdatedEvent(staleSuggestions),
            emissionCompleted);
        Assert.True(enumerationEntered.Wait(TimeSpan.FromSeconds(5)), "The gated suggestion enumeration did not start.");

        vm.ClearQueuedPromptsCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(vm.HasQueuedPrompts);

        releaseEnumeration.Set();
        FinishBackgroundEmission(emitThread, emissionCompleted);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);

        EmitFromBackgroundThread(session, new AcpPromptSuggestionsUpdatedEvent(["fresh idle suggestion"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "fresh idle suggestion");
    }

    [AvaloniaFact]
    public async Task Prompt_suggestion_in_flight_from_previous_session_generation_is_dropped_after_reconnect()
    {
        await using var harness = await CodexGuiHarness.StartAsync();
        var vm = harness.Vm;
        var oldSession = harness.Session;
        var factory = AppHost.Get<FakeAcpSessionFactory>();

        using var enumerationEntered = new ManualResetEventSlim();
        using var releaseEnumeration = new ManualResetEventSlim();
        var staleSuggestions = new GatedPromptSuggestions(
            "stale previous-session suggestion",
            enumerationEntered,
            releaseEnumeration);
        var emissionCompleted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var emitThread = StartEmitFromBackgroundThread(
            oldSession,
            new AcpPromptSuggestionsUpdatedEvent(staleSuggestions),
            emissionCompleted);
        Assert.True(enumerationEntered.Wait(TimeSpan.FromSeconds(5)), "The gated suggestion enumeration did not start.");

        var reconnect = vm.ConnectAsync();
        await WaitUntilAsync(() => factory.Created.Count == 2 && vm.State == AgentGuiState.Ready);
        await reconnect.WaitAsync(TimeSpan.FromSeconds(5));
        var newSession = factory.Created.Last();
        Assert.NotSame(oldSession, newSession);

        releaseEnumeration.Set();
        FinishBackgroundEmission(emitThread, emissionCompleted);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(vm.PromptSuggestion);
        Assert.False(vm.ShowPromptSuggestion);

        newSession.Emit(new AcpPromptSuggestionsUpdatedEvent(["fresh new-session suggestion"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion && vm.PromptSuggestion == "fresh new-session suggestion");
    }

    [AvaloniaFact]
    public async Task Ime_preedit_hides_prompt_suggestion_and_blocks_tab_badge_acceptance_until_composition_ends()
    {
        await using var harness = await CodexGuiHarness.StartAsync();
        var vm = harness.Vm;
        var session = harness.Session;
        var composer = harness.View.FindControl<TextBox>("ComposerInput")!;
        var badge = harness.View.FindControl<Button>("PromptSuggestionTabBadge")!;

        session.Emit(new AcpPromptSuggestionsUpdatedEvent(["accept after composition"]));
        await WaitUntilAsync(() => vm.ShowPromptSuggestion);
        harness.Window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        Assert.True(badge.IsVisible);

        var presenter = composer.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault(p => p.Name == "PART_TextPresenter");
        Assert.NotNull(presenter);
        presenter!.SetValue(TextPresenter.PreeditTextProperty, "拼");
        Dispatcher.UIThread.RunJobs();
        harness.Window.UpdateLayout();

        Assert.False(vm.ShowPromptSuggestion);
        Assert.False(badge.IsVisible);

        composer.RaiseEvent(new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Tab,
            KeyModifiers = KeyModifiers.None,
        });
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("", vm.InputText);

        vm.AcceptPromptSuggestionCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("", vm.InputText);
        Assert.Empty(session.SentPrompts);

        presenter.SetValue(TextPresenter.PreeditTextProperty, "");
        Dispatcher.UIThread.RunJobs();
        harness.Window.UpdateLayout();
        Assert.True(vm.ShowPromptSuggestion);
        Assert.True(badge.IsVisible);
    }

    [AvaloniaFact]
    public void Codex_air_none_of_the_above_and_note_submit_without_forcing_stable()
    {
        using var doc = JsonDocument.Parse("""
            {
              "mode": "form",
              "message": "Codex needs your input to continue.",
              "requestedSchema": {
                "type": "object",
                "required": [ "environment" ],
                "properties": {
                  "environment": {
                    "type": "string",
                    "title": "Which environment?",
                    "_meta": {
                      "codex": {
                        "isOther": true,
                        "isSecret": false
                      }
                    },
                    "oneOf": [
                      { "const": "Stable", "title": "Stable" },
                      { "const": "Nightly", "title": "Nightly" }
                    ]
                  },
                  "environment_note": {
                    "type": "string",
                    "title": "Additional answer or note",
                    "_meta": {
                      "codex": {
                        "questionId": "environment",
                        "role": "user_note",
                        "isSecret": false
                      }
                    }
                  }
                }
              }
            }
            """);
        var request = AcpProtocolParser.ParseFormElicitation(doc.RootElement, "codex-air-gui");
        Assert.NotNull(request);

        AcpFormElicitationResponse? response = null;
        var card = new QuestionCardItem(request!, r => response = r);
        var field = Assert.Single(card.Fields, f => f.Id == "environment");
        var none = field.Choices.SingleOrDefault(c => c.Id == "None of the above");
        Assert.NotNull(none);

        none!.ToggleCommand.Execute(null);
        var note = Assert.Single(card.Fields, f => f.Id == "environment_note");
        note.FreeText = "Nightly";
        card.SubmitCommand.Execute(null);

        Assert.NotNull(response);
        var answers = Assert.IsType<Dictionary<string, IReadOnlyList<string>>>(response!.Answers);
        Assert.Equal(["None of the above"], answers["environment"]);
        Assert.Equal(["Nightly"], answers["environment_note"]);
        Assert.DoesNotContain("Stable", answers["environment"]);
        Assert.False(field.Choices.Single(c => c.Id == "Stable").IsSelected);

        var reply = AcpProtocolParser.BuildFormElicitationReply(request, response);
        var content = Assert.IsType<System.Text.Json.Nodes.JsonObject>(reply["content"]);
        Assert.Equal("None of the above", content["environment"]?.GetValue<string>());
        Assert.Equal("Nightly", content["environment_note"]?.GetValue<string>());
    }

    [AvaloniaFact]
    public async Task Composer_placeholder_binding_refreshes_live_when_language_changes()
    {
        var previous = ArcLanguage.Current;
        ArcLanguage.Set(LanguageTags.EnUS);
        Dispatcher.UIThread.RunJobs();
        try
        {
            await using var harness = await CodexGuiHarness.StartAsync();
            var composer = harness.View.FindControl<TextBox>("ComposerInput")!;
            var english = composer.PlaceholderText;
            Assert.False(string.IsNullOrWhiteSpace(english));
            Assert.StartsWith("Message ", english);
            var composerNotifications = 0;
            harness.Vm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(AgentGuiTabViewModel.ComposerPlaceholder) or nameof(AgentGuiTabViewModel.EffectiveComposerPlaceholder))
                {
                    composerNotifications++;
                }
            };

            ArcLanguage.Set(LanguageTags.ZhCN);
            Dispatcher.UIThread.RunJobs();

            Assert.True(composerNotifications > 0);
            Assert.NotEqual(english, composer.PlaceholderText);
            Assert.False(string.IsNullOrWhiteSpace(composer.PlaceholderText));
        }
        finally
        {
            ArcLanguage.Set(previous);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static AcpToolCallUpdate ParseV2DiffToolUpdate(string patch, string changesJson)
    {
        var update = new JsonObject
        {
            ["toolCallId"] = "edit",
            ["kind"] = "edit",
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "diff",
                    ["changes"] = JsonNode.Parse(changesJson),
                    ["patch"] = new JsonObject
                    {
                        ["format"] = "git_patch",
                        ["text"] = patch,
                    },
                },
            },
        };
        using var doc = JsonDocument.Parse(update.ToJsonString());
        return AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, new CodexAdapterDialect());
    }

    [AvaloniaFact]
    public async Task Current_turn_after_v2_idle_suggestion_emitted_synchronously_during_prompt_submission_is_kept()
    {
        await using var harness = await CodexGuiHarness.StartAsync(session =>
        {
            session.PromptHandler = (s, _, _, _) =>
            {
                s.Emit(new AcpPromptSuggestionsUpdatedEvent(["synchronous v2 idle suggestion"]) { AfterV2Idle = true });
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            };
        });
        var vm = harness.Vm;

        vm.InputText = "run sync prompt";
        await vm.SendPromptAsync();
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.HasQueuedPrompts);

        Assert.Equal("synchronous v2 idle suggestion", vm.PromptSuggestion);
        Assert.True(vm.ShowPromptSuggestion);
    }

    [AvaloniaFact]
    public async Task Claude_v1_prompt_suggestion_displays_in_composer_and_tab_accepts()
    {
        await using var harness = await CodexGuiHarness.StartAsync(
            configure: session =>
            {
                session.Initialized = new AcpInitializeResult
                {
                    ProtocolVersion = 1,
                    AgentCapabilities = new() { PromptCapabilities = new() { Image = true } },
                };
                session.PromptHandler = (s, _, _, _) =>
                {
                    s.Emit(new AcpPromptSuggestionsUpdatedEvent(["Add unit tests for the new toggle"]) { AfterV1PromptResponse = true });
                    return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
                };
            },
            agentId: "claude");
        var vm = harness.Vm;

        Assert.True(vm.SupportsNativePromptSuggestions);
        Assert.True(vm.IsPromptSuggestionsEnabled);
        Assert.True(harness.Session.Callbacks.EnablePromptSuggestions);

        vm.InputText = "implement toggle";
        await vm.SendPromptAsync();
        await WaitUntilAsync(() => vm.State == AgentGuiState.Ready && !vm.HasQueuedPrompts);

        Assert.Equal("Add unit tests for the new toggle", vm.PromptSuggestion);
        Assert.True(vm.ShowPromptSuggestion);
        Assert.Equal("Add unit tests for the new toggle", vm.EffectiveComposerPlaceholder);

        var badge = harness.View.FindControl<Button>("PromptSuggestionTabBadge");
        Assert.NotNull(badge);
        Assert.True(badge.IsVisible);

        Assert.True(vm.TryAcceptPromptSuggestion());
        Assert.Equal("Add unit tests for the new toggle", vm.InputText);
        Assert.False(vm.ShowPromptSuggestion);
    }

    [AvaloniaFact]
    public async Task Composer_settings_global_and_per_agent_toggles_control_suggestions_live()
    {
        await using var harness = await CodexGuiHarness.StartAsync(agentId: "claude");
        var vm = harness.Vm;
        var settings = AppHost.Get<ISettingsStore>();

        try
        {
            var settingsButton = harness.View.FindControl<Control>("ComposerSettingsButton");
            Assert.NotNull(settingsButton);

            harness.Session.Emit(new AcpPromptSuggestionsUpdatedEvent(["Run dotnet test"]));
            await WaitUntilAsync(() => vm.ShowPromptSuggestion);
            Assert.Equal("Run dotnet test", vm.PromptSuggestion);

            // Global off immediately clears & hides suggestion, and blocks new arrivals.
            vm.GlobalPromptSuggestionsEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsPromptSuggestionsEnabled);
            Assert.False(vm.ShowPromptSuggestion);
            Assert.Null(vm.PromptSuggestion);
            Assert.False(vm.TryAcceptPromptSuggestion());

            harness.Session.Emit(new AcpPromptSuggestionsUpdatedEvent(["Ignored while disabled"]));
            Dispatcher.UIThread.RunJobs();
            Assert.Null(vm.PromptSuggestion);

            // Per-agent override "on" overrides global off immediately.
            vm.AgentPromptSuggestionsModeKey = "on";
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsPromptSuggestionsEnabled);
            Assert.False(vm.ShowPromptSuggestionsReconnectHint); // session originally started with suggestions on

            harness.Session.Emit(new AcpPromptSuggestionsUpdatedEvent(["Override enabled suggestion"]));
            await WaitUntilAsync(() => vm.ShowPromptSuggestion);
            Assert.Equal("Override enabled suggestion", vm.PromptSuggestion);

            // Per-agent override "off" overrides global on immediately.
            vm.GlobalPromptSuggestionsEnabled = true;
            vm.AgentPromptSuggestionsModeKey = "off";
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsPromptSuggestionsEnabled);
            Assert.False(vm.ShowPromptSuggestion);
            Assert.Null(vm.PromptSuggestion);

            // Back to "follow" inherits global on.
            vm.AgentPromptSuggestionsModeKey = "follow";
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsPromptSuggestionsEnabled);
        }
        finally
        {
            settings.Update(s =>
            {
                s.Agents.AcpEnablePromptSuggestions = true;
                if (s.Agents.Profiles.TryGetValue("claude", out var profile))
                {
                    profile.PromptSuggestions = null;
                }
            });
        }
    }

    [AvaloniaFact]
    public async Task Starting_session_with_suggestions_disabled_sets_callback_false_and_shows_reconnect_hint_when_enabled()
    {
        var settings = AppHost.Get<ISettingsStore>();
        try
        {
            await using var harness = await CodexGuiHarness.StartAsync(
                agentId: "codex",
                configureSettings: s =>
                {
                    s.Agents.AcpEnablePromptSuggestions = false;
                    if (s.Agents.Profiles.TryGetValue("codex", out var profile))
                    {
                        profile.PromptSuggestions = null;
                    }
                });
            var vm = harness.Vm;

            Assert.False(harness.Session.Callbacks.EnablePromptSuggestions);
            Assert.False(vm.IsPromptSuggestionsEnabled);
            Assert.False(vm.ShowPromptSuggestionsReconnectHint);

            vm.AgentPromptSuggestionsModeKey = "on";
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsPromptSuggestionsEnabled);
            Assert.True(vm.ShowPromptSuggestionsReconnectHint);
        }
        finally
        {
            settings.Update(s =>
            {
                s.Agents.AcpEnablePromptSuggestions = true;
                if (s.Agents.Profiles.TryGetValue("codex", out var profile))
                {
                    profile.PromptSuggestions = null;
                }
            });
        }
    }

    [AvaloniaTheory]
    [InlineData("claude", true)]
    [InlineData("codex", true)]
    [InlineData("qwen", true)]
    [InlineData("grok", true)]
    [InlineData("gemini", false)]
    public async Task SupportsNativePromptSuggestions_matches_dialect_support_for_supported_and_unsupported_agents(
        string agentId,
        bool expectedSupported)
    {
        await using var harness = await CodexGuiHarness.StartAsync(agentId: agentId);
        Assert.Equal(expectedSupported, harness.Vm.SupportsNativePromptSuggestions);
    }

    private sealed class CodexGuiHarness : IAsyncDisposable
    {
        private readonly FakeAcpSessionFactory _factory;

        private CodexGuiHarness(
            FakeAcpSessionFactory factory,
            string tempDir,
            AgentGuiTabView view,
            AgentGuiTabViewModel vm,
            Window window,
            FakeAcpSession session)
        {
            _factory = factory;
            TempDir = tempDir;
            View = view;
            Vm = vm;
            Window = window;
            Session = session;
        }

        public string TempDir { get; }
        public AgentGuiTabView View { get; }
        public AgentGuiTabViewModel Vm { get; }
        public Window Window { get; }
        public FakeAcpSession Session { get; }

        public static async Task<CodexGuiHarness> StartAsync(
            Action<FakeAcpSession>? configure = null,
            string agentId = "codex",
            Action<Octopus.Core.Settings.AppSettingsModel>? configureSettings = null)
        {
            var tempDir = Directory.CreateTempSubdirectory("octopus-codex-suggestions-").FullName;
            var factory = AppHost.Get<FakeAcpSessionFactory>();
            factory.Created.Clear();
            factory.ConfigureNext = session =>
            {
                session.Initialized = new AcpInitializeResult
                {
                    ProtocolVersion = 2,
                    AgentCapabilities = new() { PromptCapabilities = new() { Image = true } },
                };
                configure?.Invoke(session);
            };
            var settings = AppHost.Get<ISettingsStore>();
            settings.Update(s =>
            {
                s.Agents.DefaultSurface = AgentSurface.Gui;
                configureSettings?.Invoke(s);
            });
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(tempDir, $"{agentId}-suggestions");
            var item = AppHost.Get<IItemOpener>().OpenAgent(agentId)!;
            var view = Assert.IsType<AgentGuiTabView>(AppHost.Get<ITabContentRegistry>().GetOrCreate(project, item));
            var vm = Assert.IsType<AgentGuiTabViewModel>(view.DataContext);
            var window = new Window { Width = 920, Height = 640, Content = view };
            window.Show();
            await WaitUntilAsync(() => vm.State == AgentGuiState.Ready);
            var session = Assert.Single(factory.Created);
            return new CodexGuiHarness(factory, tempDir, view, vm, window, session);
        }

        public async ValueTask DisposeAsync()
        {
            _factory.ConfigureNext = null;
            await Vm.CloseAsync();
            Vm.Dispose();
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(TempDir, true); } catch (IOException) { }
        }
    }

    private sealed class GatedPromptSuggestions(
        string value,
        ManualResetEventSlim enumerationEntered,
        ManualResetEventSlim releaseEnumeration) : IReadOnlyList<string>
    {
        public int Count => 1;

        public string this[int index] => index == 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<string> GetEnumerator()
        {
            enumerationEntered.Set();
            if (!releaseEnumeration.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("The test did not release the gated prompt suggestion enumeration.");
            }
            yield return value;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static Thread StartEmitFromBackgroundThread(
        FakeAcpSession session,
        AcpRuntimeEvent evt,
        TaskCompletionSource<Exception?> completion)
    {
        var thread = new Thread(() =>
        {
            try
            {
                session.Emit(evt);
                completion.TrySetResult(null);
            }
            catch (Exception ex)
            {
                completion.TrySetResult(ex);
            }
        })
        {
            IsBackground = true,
            Name = "prompt-suggestion-gated-test-transport",
        };
        thread.Start();
        return thread;
    }

    private static void FinishBackgroundEmission(Thread thread, TaskCompletionSource<Exception?> completion)
    {
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)), "Timed out waiting for the gated background event emission.");
        Assert.True(completion.Task.Wait(TimeSpan.FromSeconds(5)), "The gated background event emission did not report completion.");
        Assert.Null(completion.Task.Result);
    }

    private static void EmitFromBackgroundThread(FakeAcpSession session, AcpRuntimeEvent evt)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                session.Emit(evt);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        })
        {
            IsBackground = true,
            Name = "prompt-suggestion-test-transport",
        };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)), "Timed out waiting for the background event emission.");
        Assert.Null(error);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.True(condition(), "Timed out waiting for condition.");
                return;
            }
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }
}
