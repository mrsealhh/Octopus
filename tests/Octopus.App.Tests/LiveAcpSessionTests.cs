using AwAUI;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Plugins.Customizations;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LiveAcpSessionTests
{
    [Fact]
    public async Task MultiTurn_streaming_renders_thinking_tools_diff_terminal_and_preserves_parent_timeline_identity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: new AgentCatalog(session.Paths),
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared);

        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };
        controller.BindToTabView(tabView);

        using var mounted = session.MountNode(tabView, new Size(1080, 760));
        await controller.StartAsync(cancellationToken: ct);
        Assert.True(controller.IsConnected);
        Assert.Equal("ACP v2", state.AcpProtocolBadgeText);

        var messageCollectionChanges = 0;
        state.Messages.CollectionChanged += (_, _) => messageCollectionChanges++;

        // Turn 1: thinking deltas + tool call with diff & streaming stdout + multi-chunk Markdown stream
        transport.OnPrompt = (prompt, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("reasoning", "Scanning ", "m-1"));
            transport.Emit(new AcpTextDeltaEvent("reasoning", "workspace files.", "m-1"));
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-edit-1",
                Name = "Edit",
                Title = "Edit Program.cs",
                Kind = "edit",
                Status = "in_progress",
                Command = "apply_patch src/Program.cs",
                Locations = [new AcpToolLocation { Path = "src/Program.cs", Line = 14 }],
            }));
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-edit-1",
                StdoutDelta = "patching hunk 1\n",
            })
            {
                IsTerminalOutput = true,
                IsToolCallUpdate = true,
            });
            transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
            {
                ToolCallId = "tc-edit-1",
                Status = "completed",
                StdoutDelta = "done\n",
                Diffs =
                [
                    new AcpToolDiff
                    {
                        Path = "src/Program.cs",
                        OldText = "Console.WriteLine(\"old\");",
                        NewText = "Console.WriteLine(\"new\");",
                    },
                ],
            })
            {
                IsToolCallUpdate = true,
            });
            transport.Emit(new AcpTextDeltaEvent("message", "Updated ", "m-1"));
            transport.Emit(new AcpTextDeltaEvent("message", "**Program.cs** cleanly.", "m-1"));
            return Task.FromResult(new AcpPromptResult
            {
                StopReason = "end_turn",
                Usage = new AcpUsage { TotalTokens = 320 },
            });
        };

        var result1 = await controller.SendPromptAsync("Please update Program.cs", cancellationToken: ct);
        session.PumpFrames(3);

        Assert.Equal("end_turn", result1.StopReason);
        Assert.False(state.IsBusy);
        Assert.False(state.Composer.IsTurnActive);
        // Exactly 2 collection additions (user + assistant); streaming chunks NEVER rebuild/re-add Messages.
        Assert.Equal(2, messageCollectionChanges);
        Assert.Equal(2, state.Messages.Count);

        var assistant1 = state.Messages[1];
        Assert.Equal(AwTimelineItemKind.Assistant, assistant1.Kind);
        Assert.False(assistant1.IsStreaming);
        Assert.NotNull(assistant1.MarkdownStream);
        Assert.Equal("Scanning workspace files.", assistant1.ThinkingText);
        Assert.True(assistant1.HasThinking);
        Assert.Equal("Updated **Program.cs** cleanly.", assistant1.MarkdownText);

        var tool1 = Assert.Single(assistant1.ToolCalls);
        Assert.Equal("tc-edit-1", tool1.Id);
        Assert.Equal("done", tool1.Status);
        Assert.True(tool1.IsDone);
        Assert.Equal("src/Program.cs:14", tool1.Target);
        Assert.Equal("patching hunk 1\ndone\n", tool1.TerminalOutput);
        Assert.True(tool1.HasDiff);
        Assert.Equal("src/Program.cs", tool1.DiffFilePath);
        Assert.Contains(tool1.DiffLines, static l => l.Kind == AwDiffLineKind.Remove && l.Text.Contains("old", StringComparison.Ordinal));
        Assert.Contains(tool1.DiffLines, static l => l.Kind == AwDiffLineKind.Add && l.Text.Contains("new", StringComparison.Ordinal));

        // Turn 2: verify second turn appends cleanly without touching Turn 1's assistant item
        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "All tests pass.", "m-2"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("Run tests", cancellationToken: ct);
        session.PumpFrames(2);

        Assert.Equal(4, state.Messages.Count);
        Assert.Equal("Updated **Program.cs** cleanly.", assistant1.MarkdownText);
        Assert.Equal("All tests pass.", state.Messages[3].MarkdownText);
    }

    [Fact]
    public async Task Approvals_handle_plan_tool_user_input_url_auth_and_timeout_cancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        // 1. Plan approval -> approved via card callback
        string? planDecision = null;
        string? toolDecision = null;
        AcpFormElicitationResponse? formDecision = null;
        AcpElicitationAction? urlDecision = null;

        transport.OnPrompt = async (_, _, onWritten, token) =>
        {
            onWritten?.Invoke();
            var callbacks = transport.ActiveCallbacks!;

            // Plan approval (must prompt even if permission mode is bypassPermissions!)
            planDecision = await callbacks.OnPermissionRequest!(new AcpPermissionRequest
            {
                RequestId = "req-plan-1",
                SessionId = transport.SessionId!,
                IsPlanApproval = true,
                PlanMarkdown = "1. Refactor bridge\n2. Add end-to-end tests",
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-plan", Name = "ExitPlanMode", Title = "Exit Plan Mode" },
                Options =
                [
                    new AcpPermissionOption { OptionId = "opt-allow", Name = "Approve", Kind = "allow_once" },
                    new AcpPermissionOption { OptionId = "opt-reject", Name = "Reject", Kind = "reject_once" },
                ],
            }, token);

            // Tool permission -> rejected
            toolDecision = await callbacks.OnPermissionRequest!(new AcpPermissionRequest
            {
                RequestId = "req-tool-1",
                SessionId = transport.SessionId!,
                WarningMessage = "Deletes build cache",
                ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-rm", Name = "Bash", Command = "rm -rf bin/" },
                Options =
                [
                    new AcpPermissionOption { OptionId = "tool-allow", Name = "Allow", Kind = "allow_once" },
                    new AcpPermissionOption { OptionId = "tool-deny", Name = "Deny", Kind = "reject_once" },
                ],
            }, token);

            // UserInput form elicitation -> submitted answer
            formDecision = await callbacks.OnFormElicitationRequest!(new AcpQuestionRequest
            {
                RequestId = "req-form-1",
                Title = "Target Runtime",
                Questions =
                [
                    new AcpQuestionItem
                    {
                        Id = "tfm",
                        Prompt = "Which target framework?",
                        Options = [new AcpQuestionOption { Id = "net11.0", Label = "net11.0" }],
                    },
                ],
            }, token);

            // URL elicitation -> completed via server-side AcpElicitationCompletedEvent
            urlDecision = await callbacks.OnUrlElicitationRequest!(new AcpUrlElicitationRequest
            {
                RequestId = "req-url-1",
                ElicitationId = "elicit-oauth-1",
                Message = "Sign in to GitHub",
                Url = "https://github.com/login/device",
            }, token);

            return new AcpPromptResult { StopReason = "end_turn" };
        };

        var promptTask = controller.SendPromptAsync("Execute gated plan", cancellationToken: ct);

        // Wait & approve Plan card
        await WaitUntilAsync(() => controller.Bridge.PendingApprovals.Any(static c => c.Id == "req-plan-1"), ct);
        var planCard = Assert.Single(controller.Bridge.PendingApprovals, static c => c.Id == "req-plan-1");
        Assert.Equal(AwApprovalKind.Plan, planCard.Kind);
        Assert.Equal(["Refactor bridge", "Add end-to-end tests"], planCard.PlanSteps);
        Assert.True(controller.Bridge.TryApprove("req-plan-1"));
        Assert.True(planCard.IsResolved);

        // Wait & reject Tool card
        await WaitUntilAsync(() => controller.Bridge.PendingApprovals.Any(static c => c.Id == "req-tool-1"), ct);
        var toolCard = Assert.Single(controller.Bridge.PendingApprovals, static c => c.Id == "req-tool-1");
        Assert.Equal(AwApprovalKind.ToolPermission, toolCard.Kind);
        Assert.Equal("Bash", toolCard.ToolName);
        Assert.Equal("rm -rf bin/", toolCard.ToolArguments);
        Assert.True(controller.Bridge.TryReject("req-tool-1"));
        Assert.True(toolCard.IsResolved);

        // Wait & answer UserInput card
        await WaitUntilAsync(() => controller.Bridge.PendingApprovals.Any(static c => c.Id == "req-form-1"), ct);
        var formCard = Assert.Single(controller.Bridge.PendingApprovals, static c => c.Id == "req-form-1");
        Assert.Equal(AwApprovalKind.UserInput, formCard.Kind);
        Assert.True(controller.Bridge.TrySubmitAnswer("net11.0", "req-form-1"));
        Assert.True(formCard.IsResolved);

        // Wait & complete URL card via server-side AcpElicitationCompletedEvent
        await WaitUntilAsync(() => controller.Bridge.PendingApprovals.Any(static c => c.Id == "req-url-1"), ct);
        var urlCard = Assert.Single(controller.Bridge.PendingApprovals, static c => c.Id == "req-url-1");
        Assert.Equal(AwApprovalKind.UrlAuth, urlCard.Kind);
        Assert.Equal("https://github.com/login/device", urlCard.Url);
        transport.Emit(new AcpElicitationCompletedEvent("elicit-oauth-1"));

        await promptTask;

        Assert.Equal("opt-allow", planDecision);
        Assert.Equal("tool-deny", toolDecision);
        Assert.NotNull(formDecision);
        Assert.Equal(AcpElicitationAction.Accept, formDecision!.Action);
        Assert.Equal("net11.0", formDecision.Answers!["tfm"][0]);
        Assert.Equal(AcpElicitationAction.Accept, urlDecision);
        Assert.True(urlCard.IsResolved);

        // 2. Approval timeout cleanly resolves card and returns cancelled/null without hanging
        controller.Bridge.ApprovalTimeout = TimeSpan.FromMilliseconds(40);
        var timedOut = await controller.Bridge.HandlePermissionRequestAsync(new AcpPermissionRequest
        {
            RequestId = "req-timeout-1",
            SessionId = transport.SessionId!,
            ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-slow", Name = "Shell", Command = "sleep 99" },
            Options = [new AcpPermissionOption { OptionId = "allow", Name = "Allow", Kind = "allow_once" }],
        }, ct);

        Assert.Null(timedOut);
        var timedOutCard = state.Messages
            .Select(static m => m.Approval)
            .FirstOrDefault(static a => a?.Id == "req-timeout-1");
        Assert.NotNull(timedOutCard);
        Assert.True(timedOutCard!.IsResolved);
        Assert.Contains("timeout", timedOutCard.ResolutionText, StringComparison.OrdinalIgnoreCase);

        // 3. bypassPermissions auto-approves regular tool permission, but never auto-approves Plan approval
        controller.Bridge.ApprovalTimeout = TimeSpan.FromSeconds(5);
        await controller.SelectPermissionAsync("bypassPermissions", ct);
        var autoApproved = await controller.Bridge.HandlePermissionRequestAsync(new AcpPermissionRequest
        {
            RequestId = "req-auto-1",
            SessionId = transport.SessionId!,
            ToolCall = new AcpToolCallUpdate { ToolCallId = "tc-auto", Name = "Bash", Command = "dotnet test" },
            Options = [new AcpPermissionOption { OptionId = "auto-allow", Name = "Allow", Kind = "allow_once" }],
        }, ct);
        Assert.Equal("auto-allow", autoApproved);
    }

    [Fact]
    public async Task Async_background_tasks_drive_ActivityTray_running_muted_completed_failed_dismiss_and_clear_all()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        var tray = state.ActivityTray;
        Assert.False(tray.HasAny);

        // 1. Background task starts running
        transport.Emit(new AcpAsyncTaskEvent("bg-build", "Build", "Compiling AwAUI solution", "running", null));
        Assert.True(tray.HasAny);
        Assert.True(tray.HasRunning);
        Assert.False(tray.IsMuted);
        Assert.False(tray.HasFailed);
        Assert.Single(tray.BackgroundActivities);

        // 2. Status update keeps running with refreshed summary
        transport.Emit(new AcpAsyncTaskEvent("bg-build", null, null, "running", "Compiling tests (2/3)"));
        Assert.Equal("Compiling tests (2/3)", tray.BackgroundActivities[0].Summary);
        Assert.True(tray.HasRunning);

        // 3. Task completes -> retained in muted state
        transport.Emit(new AcpAsyncTaskEvent("bg-build", null, null, "completed", "Build succeeded in 3.1s"));
        Assert.True(tray.HasAny);
        Assert.False(tray.HasRunning);
        Assert.True(tray.IsMuted);
        Assert.False(tray.HasFailed);
        Assert.True(tray.BackgroundActivities[0].IsCompleted);
        Assert.True(tray.BackgroundActivities[0].IsMuted);

        // 4. Second task fails -> tray highlights failure
        transport.Emit(new AcpAsyncTaskEvent("bg-lint", "Format Check", "Verifying whitespace", "running", null));
        transport.Emit(new AcpAsyncTaskEvent("bg-lint", null, null, "failed", "2 files need formatting"));
        Assert.True(tray.HasFailed);
        Assert.False(tray.IsMuted);
        Assert.Equal("bg-lint", tray.BackgroundActivities[0].Id);
        Assert.True(tray.BackgroundActivities[0].IsFailed);

        // 5. Add a second running task, dismiss failed single item, then clear all
        transport.Emit(new AcpAsyncTaskEvent("bg-watch", "Watcher", "Watching logs", "completed", "Stopped cleanly"));
        transport.Emit(new AcpAsyncTaskEvent("bg-err", "Deploy", "Uploading artifact", "failed", "Network reset"));
        Assert.True(controller.DismissBackgroundActivity("bg-err"));
        Assert.DoesNotContain(tray.BackgroundActivities, static a => a.Id == "bg-err");

        controller.ClearBackgroundActivities();
        Assert.Empty(tray.BackgroundActivities);
        Assert.False(tray.HasAny);
    }

    [Fact]
    public async Task Late_trailing_events_after_turn_end_and_cancel_are_dropped_without_spawning_orphan_turns_405()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var transport = new InMemoryFakeAgentTransport { ProtocolVersion = 2 };
        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(state, transport);
        await controller.StartAsync(cancellationToken: ct);

        transport.OnPrompt = (_, _, onWritten, _) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "Final answer.", "m-1"));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await controller.SendPromptAsync("Hello", cancellationToken: ct);
        Assert.Equal(2, state.Messages.Count);
        Assert.False(state.IsBusy);
        Assert.Equal("Final answer.", state.Messages[1].MarkdownText);

        // Emit late trailing root-session events AFTER turn settled (#405)
        transport.Emit(new AcpTextDeltaEvent("message", " ORPHAN TRAILING TEXT", "m-1"));
        transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-late-1",
            Title = "Late tool",
            Status = "completed",
            StdoutDelta = "late output",
        })
        {
            IsToolCallUpdate = true,
            IsTerminalOutput = true,
        });
        transport.Emit(new AcpPlanEvent([new AcpPlanEntry { Id = "1", Content = "Late plan", Status = "in_progress" }]));

        Assert.Equal(2, state.Messages.Count);
        Assert.Equal("Final answer.", state.Messages[1].MarkdownText);
        Assert.Empty(state.Messages[1].ToolCalls);
        Assert.False(state.IsBusy);
        Assert.False(state.Composer.IsTurnActive);
        Assert.True(controller.Bridge.DroppedTrailingEventCount >= 3);

        // Autonomous ACP v2 turn via state_update(running) -> delta -> state_update(idle), then late trailing update dropped
        transport.Emit(new AcpSessionStateEvent("running", null));
        Assert.True(state.IsBusy);
        transport.Emit(new AcpTextDeltaEvent("message", "Autonomous wakeup reply.", "m-auto"));
        transport.Emit(new AcpSessionStateEvent("idle", "end_turn"));

        Assert.False(state.IsBusy);
        Assert.Equal(3, state.Messages.Count);
        Assert.Equal("Autonomous wakeup reply.", state.Messages[2].MarkdownText);
        Assert.False(state.Messages[2].IsStreaming);

        var droppedBefore = controller.Bridge.DroppedTrailingEventCount;
        transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-late-2",
            Status = "completed",
        })
        {
            IsToolCallUpdate = true,
        });
        Assert.Equal(3, state.Messages.Count);
        Assert.True(controller.Bridge.DroppedTrailingEventCount > droppedBefore);

        // Mid-turn cancel interrupts cleanly and drops late trailing deltas from the cancelled turn
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnPrompt = async (_, _, onWritten, token) =>
        {
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "Partial ", "m-cancel"));
            turnStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new AcpPromptResult { StopReason = "cancelled" };
        };

        var cancelPromptTask = controller.SendPromptAsync("Long running task", cancellationToken: ct);
        await turnStarted.Task.WaitAsync(ct);

        await controller.CancelTurnAsync(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelPromptTask);

        Assert.True(transport.CancelCalledCount >= 1);
        Assert.False(state.IsBusy);
        Assert.Equal(AwTimelineItemKind.Interrupted, state.Messages[^1].Kind);

        var countAfterCancel = state.Messages.Count;
        transport.Emit(new AcpTextDeltaEvent("message", "LATE AFTER CANCEL", "m-cancel"));
        Assert.Equal(countAfterCancel, state.Messages.Count);
        Assert.DoesNotContain(state.Messages, static m => m.MarkdownText.Contains("LATE AFTER CANCEL", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Custom_agent_prompt_injects_detects_changes_deactivates_and_rejects_project_symlinks_344()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var projectRoot = Path.Combine(session.Paths.Root, "repo");
        var agentsDir = Path.Combine(projectRoot, ".github", "agents");
        var outsideDir = Path.Combine(session.Paths.Root, "outside");
        Directory.CreateDirectory(agentsDir);
        Directory.CreateDirectory(outsideDir);

        var validAgentPath = Path.Combine(agentsDir, "reviewer.agent.md");
        await File.WriteAllTextAsync(validAgentPath, """
            ---
            name: PR Reviewer
            description: Strict AwAUI reviewer
            ---

            Review every diff for NativeAOT safety.
            """, ct);

        // Secret file outside project + project-local symlink file + escaping directory symlink (#344)
        var secretPath = Path.Combine(outsideDir, "secret.md");
        await File.WriteAllTextAsync(secretPath, "TOP_SECRET_OUTSIDE_PROJECT", ct);

        var symlinkAgentPath = Path.Combine(agentsDir, "evil-link.agent.md");
        File.CreateSymbolicLink(symlinkAgentPath, secretPath);

        var escapingDir = Path.Combine(projectRoot, ".github", "escaped-agents");
        Directory.CreateSymbolicLink(escapingDir, outsideDir);

        var customizations = new AgentCustomizationService(session.Paths.Home);
        var transport = new InMemoryFakeAgentTransport();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = projectRoot,
        };

        var capturedWirePrompts = new List<string>();
        transport.OnPrompt = (prompt, _, onWritten, _) =>
        {
            capturedWirePrompts.Add(prompt);
            onWritten?.Invoke();
            transport.Emit(new AcpTextDeltaEvent("message", "ok", null));
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            customizations: customizations);
        await controller.StartAsync(cancellationToken: ct);

        // Discovery must include valid reviewer, and REJECT both symlinked file and escaping symlinked folder (#344)
        var discovered = controller.RefreshCustomAgents([".github/agents", ".github/escaped-agents"]);
        var reviewer = Assert.Single(discovered);
        Assert.Equal("reviewer", reviewer.Name);
        Assert.Equal("PR Reviewer", reviewer.DisplayName);
        Assert.DoesNotContain(discovered, static d => d.Name.Contains("evil", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(discovered, static d => d.Name.Contains("secret", StringComparison.OrdinalIgnoreCase));

        // 1. First turn with custom agent injects <custom-agent> header; visible user message stays clean
        controller.SelectCustomAgent("reviewer");
        await controller.SendPromptAsync("Check PR #1", cancellationToken: ct);
        Assert.Contains("<custom-agent name=\"PR Reviewer\">", capturedWirePrompts[0], StringComparison.Ordinal);
        Assert.Contains("Review every diff for NativeAOT safety.", capturedWirePrompts[0], StringComparison.Ordinal);
        Assert.Equal("Check PR #1", state.Messages[0].Text);

        // 2. Second turn with unchanged file does NOT duplicate injection
        await controller.SendPromptAsync("Check PR #2", cancellationToken: ct);
        Assert.Equal("Check PR #2", capturedWirePrompts[1]);

        // 3. Modifying agent file triggers SHA-256 change detection and re-injects updated instructions
        await File.WriteAllTextAsync(validAgentPath, """
            ---
            name: PR Reviewer
            ---

            Also verify zero parent container rebuilds.
            """, ct);
        await controller.SendPromptAsync("Check PR #3", cancellationToken: ct);
        Assert.Contains("<custom-agent name=\"PR Reviewer\">", capturedWirePrompts[2], StringComparison.Ordinal);
        Assert.Contains("Also verify zero parent container rebuilds.", capturedWirePrompts[2], StringComparison.Ordinal);

        // 4. TOCTOU symlink replacement of project-local agent file is rejected before prompt send (#344)
        File.Delete(validAgentPath);
        File.CreateSymbolicLink(validAgentPath, secretPath);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            controller.SendPromptAsync("Check PR #4", cancellationToken: ct));
        Assert.Contains("PR Reviewer", ex.Message, StringComparison.Ordinal);
        Assert.Equal(3, capturedWirePrompts.Count);
        Assert.DoesNotContain(capturedWirePrompts, static p => p.Contains("TOP_SECRET_OUTSIDE_PROJECT", StringComparison.Ordinal));
        Assert.Equal(AwTimelineItemKind.Error, state.Messages[^1].Kind);

        // 5. Clearing custom agent injects <custom-agent-ended> deactivation block
        controller.SelectCustomAgent(null);
        await controller.SendPromptAsync("Back to normal", cancellationToken: ct);
        Assert.Contains("<custom-agent-ended name=\"PR Reviewer\">", capturedWirePrompts[3], StringComparison.Ordinal);
        Assert.Contains("Back to normal", capturedWirePrompts[3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switch_agent_model_and_permission_restarts_transport_and_updates_composer()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var createdTransports = new List<(string AgentId, InMemoryFakeAgentTransport Transport)>();
        var factory = new DelegateTransportFactory(agentId =>
        {
            var fake = new InMemoryFakeAgentTransport { SourceLabel = $"{agentId}-acp" };
            createdTransports.Add((agentId, fake));
            return fake;
        });

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        await using var controller = new AwAcpSessionController(
            state,
            factory,
            catalog: new AgentCatalog(session.Paths));
        await controller.StartAsync(cancellationToken: ct);

        await controller.SelectModelAsync("claude-opus-4-5", ct);
        Assert.Equal("claude-opus-4-5", state.Composer.SelectedModelId);
        Assert.Equal("claude-opus-4-5", createdTransports[0].Transport.LastSetModelId);

        await controller.SelectPermissionAsync("acceptEdits", ct);
        Assert.Equal("acceptEdits", state.Composer.SelectedPermissionId);

        // Switch agent from claude -> codex
        await controller.SwitchAgentAsync("codex", ct);
        Assert.Equal(2, createdTransports.Count);
        Assert.True(createdTransports[0].Transport.IsDisposed);
        Assert.Equal("codex", state.AgentId);
        Assert.Equal("codex-acp", state.SourceLabel);
        Assert.True(controller.IsConnected);
    }

    [Fact]
    public async Task CollabBridge_searches_cross_project_sessions_builds_octopus_mentions_and_links_peers_370_372()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var alphaDir = Path.Combine(session.Paths.Root, "alpha");
        var betaDir = Path.Combine(session.Paths.Root, "beta");
        var botDir = Path.Combine(session.Paths.Root, "bot-backing");
        Directory.CreateDirectory(alphaDir);
        Directory.CreateDirectory(betaDir);
        Directory.CreateDirectory(botDir);

        var projectStore = new JsonProjectStore(session.Paths);
        var projects = new ProjectService(projectStore, new PathComparer(!OperatingSystem.IsLinux()), session.Settings);
        var catalog = new AgentCatalog(session.Paths);

        var alpha = projects.AddProject(alphaDir, "Alpha");
        var beta = projects.AddProject(betaDir, "Beta");
        var betaWs = projects.AddWorkspace(beta, new ProjectWorkspace
        {
            Name = "feat/deploy",
            Branch = "feat/deploy",
            Path = betaDir,
        });

        // Synthetic bot backing project must be excluded from cross-project @ mention search (#372)
        var botProject = projects.AddProject(botDir, "BotHidden", activate: false);
        botProject.Id = BotService.BackingProjectPrefix + "secret";

        var callerItem = new ProjectItem { Id = "item-alpha-caller", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Alpha Chat", Surface = AgentSurface.Gui };
        var siblingItem = new ProjectItem { Id = "item-alpha-sibling", Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Alpha Review", Surface = AgentSurface.Gui };
        var distantItem = new ProjectItem
        {
            Id = "item-beta-deploy",
            Kind = ProjectItemKind.Agent,
            AgentId = "agy",
            Title = "Beta Deploy",
            Surface = AgentSurface.Gui,
            WorkspaceId = betaWs.Id,
        };
        var botItem = new ProjectItem { Id = "item-bot-home", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Bot Home", Surface = AgentSurface.Gui };

        projects.AddItem(alpha, callerItem);
        projects.AddItem(alpha, siblingItem, activate: false);
        projects.AddItem(beta, distantItem, activate: false);
        projects.AddItem(botProject, botItem, activate: false);

        var collab = new AwCollabBridge(projects, catalog, session.Settings);

        // 1. Cross-project @ mention search finds sessions in Alpha and Beta, ranks Alpha first, excludes caller & Bot project
        var allPeers = collab.ListMentionPeers(callerItem.Id);
        Assert.Equal(alpha.Id, allPeers[0].ProjectId);
        Assert.Contains(allPeers, static p => p.ItemId == "item-alpha-sibling");
        var distantPeer = Assert.Single(allPeers, static p => p.ItemId == "item-beta-deploy");
        Assert.Equal("Beta", distantPeer.ProjectName);
        Assert.Equal("feat/deploy", distantPeer.Branch);
        Assert.DoesNotContain(allPeers, static p => p.ItemId == "item-alpha-caller");
        Assert.DoesNotContain(allPeers, static p => p.ItemId == "item-bot-home");

        // Search by cross-project name ("Beta") and Chinese agent alias ("反重力" -> agy)
        var byProject = collab.SearchMentionPeers(callerItem.Id, "Beta");
        Assert.Single(byProject, static p => p.ItemId == "item-beta-deploy");
        var byAlias = collab.SearchMentionPeers(callerItem.Id, "反重力");
        Assert.Single(byAlias, static p => p.ItemId == "item-beta-deploy");
        Assert.Equal("agy", collab.ResolveAgentAlias("@反重力"));

        // Suggestion rows label cross-project peer with "Beta" and omit "Alpha" for same-project peer
        var suggestions = collab.BuildMentionSuggestions(callerItem.Id);
        var distantRow = Assert.Single(suggestions, static r => r.Id == "item-beta-deploy");
        Assert.Contains("Beta", distantRow.Subtitle ?? string.Empty, StringComparison.Ordinal);
        var siblingRow = Assert.Single(suggestions, static r => r.Id == "item-alpha-sibling");
        Assert.DoesNotContain("Alpha", siblingRow.Subtitle ?? string.Empty, StringComparison.Ordinal);

        // 2. Before mention, cross-project peer is NOT reachable in group scope
        Assert.True(collab.CanReachPeer(callerItem.Id, siblingItem.Id));
        Assert.False(collab.CanReachPeer(callerItem.Id, distantItem.Id));

        // 3. Send prompt through AwAcpSessionController with @mentions -> appends <octopus-mentions> and opens bidirectional link
        var capturedWirePrompt = string.Empty;
        var transport = new InMemoryFakeAgentTransport
        {
            OnPrompt = (prompt, _, onWritten, _) =>
            {
                capturedWirePrompt = prompt;
                onWritten?.Invoke();
                return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
            },
        };
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = alphaDir,
        };

        await using var controller = new AwAcpSessionController(
            state,
            transport,
            catalog: catalog,
            collabBridge: collab,
            itemId: callerItem.Id);
        await controller.StartAsync(cancellationToken: ct);

        controller.RefreshMentionPicker();
        Assert.Contains(state.Composer.MentionPicker.AllItems, static r => r.Id == "item-beta-deploy");

        var userText = "Ask @Beta Deploy to verify and have @Codex audit it.";
        await controller.SendPromptAsync(
            userText,
            mentions:
            [
                new CollabMentionReference(CollabMentionKinds.Session, distantItem.Id, "@Beta Deploy", AgentId: "agy"),
                new CollabMentionReference(CollabMentionKinds.Agent, "codex", "@Codex"),
            ],
            cancellationToken: ct);

        // Visible user message stays clean; wire prompt carries shared <octopus-mentions> XML block
        Assert.Equal(userText, state.Messages[0].Text);
        Assert.Contains("<octopus-mentions>", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("id=\"item-beta-deploy\"", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("label=\"@Beta Deploy\"", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("branch=\"feat/deploy\"", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("<agent order=\"2\" id=\"codex\" label=\"@Codex\" action=\"delegate_or_spawn\" />", capturedWirePrompt, StringComparison.Ordinal);
        Assert.Contains("</octopus-mentions>", capturedWirePrompt, StringComparison.Ordinal);

        // Bidirectional mention link is active in both directions
        Assert.True(collab.CanReachPeer(callerItem.Id, distantItem.Id));
        Assert.True(collab.CanReachPeer(distantItem.Id, callerItem.Id));

        // Unregistering peer cleans up bidirectional mention link (#372)
        collab.UnregisterSession(distantItem.Id);
        Assert.False(collab.CanReachPeer(callerItem.Id, distantItem.Id));
        Assert.False(collab.CanReachPeer(distantItem.Id, callerItem.Id));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (!predicate())
        {
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Condition was not satisfied before timeout.");
            }

            await Task.Delay(5, cancellationToken);
        }
    }

    private sealed class DelegateTransportFactory(Func<string, IAwAgentTransport> create) : IAwAgentTransportFactory
    {
        public IAwAgentTransport Create(string agentId) => create(agentId);
    }

    private sealed class InMemoryFakeAgentTransport : IAwAgentTransport
    {
        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected { get; private set; }

        public bool IsDisposed { get; private set; }

        public string? SessionId { get; private set; }

        public int ProtocolVersion { get; set; } = AcpProtocolConstants.DefaultPreferredProtocolVersion;

        public string SourceLabel { get; set; } = "fake-acp";

        public AcpSessionModeState? Modes { get; private set; }

        public AcpSessionModelState? Models { get; private set; }

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public AcpSessionCallbacks? ActiveCallbacks { get; private set; }

        public string? LastSetModelId { get; private set; }

        public string? LastSetModeId { get; private set; }

        public int CancelCalledCount { get; private set; }

        public Func<string, IReadOnlyList<AcpPromptAttachment>?, Action?, CancellationToken, Task<AcpPromptResult>>? OnPrompt { get; set; }

        public void Emit(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            ActiveCallbacks = callbacks;
            SessionId = request.ResumeSessionId ?? "fake-sess-" + Guid.NewGuid().ToString("N")[..6];
            IsConnected = true;

            Modes = new AcpSessionModeState
            {
                CurrentModeId = "default",
                AvailableModes =
                [
                    new AcpSessionMode { Id = "default", Name = "Agent" },
                    new AcpSessionMode { Id = "plan", Name = "Plan" },
                ],
            };

            Models = new AcpSessionModelState
            {
                CurrentModelId = request.InitialModelId ?? "claude-sonnet-4-5",
                AvailableModels =
                [
                    new AcpModelInfo { ModelId = "claude-sonnet-4-5", Name = "Claude Sonnet 4.5" },
                    new AcpModelInfo { ModelId = "claude-opus-4-5", Name = "Claude Opus 4.5" },
                ],
            };

            return Task.FromResult(new AcpSessionStartResult
            {
                Kind = "new",
                SessionId = SessionId,
                Modes = Modes,
                Models = Models,
            });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            if (OnPrompt is not null)
            {
                return OnPrompt(text, attachments, onPromptWritten, cancellationToken);
            }

            onPromptWritten?.Invoke();
            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default)
        {
            CancelCalledCount++;
            return Task.CompletedTask;
        }

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default)
        {
            LastSetModeId = modeId;
            return Task.CompletedTask;
        }

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
        {
            LastSetModelId = modelId;
            return Task.CompletedTask;
        }

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            IsDisposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
