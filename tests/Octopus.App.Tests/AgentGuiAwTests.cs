using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Terminals;
using Octopus.Core.Common;
using StreamMark.AwAUI.Rendering;
using StreamMark.Core.Pacing;
using StreamMark.Mermaid;
using StreamMark.RaTeX;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentGuiAwTests
{
    [Fact]
    public void MarkdownServicesFactory_registers_highlight_mermaid_and_ratex_and_renders_stream()
    {
        using var session = AwTestApp.Fresh();

        var services = AwMarkdownServicesFactory.Create();
        Assert.NotNull(services.Plugins);
        Assert.Contains(services.Plugins, static p => p is MarkdownHighlightPlugin);
        Assert.Contains(services.Plugins, static p => p is MermaidPlugin);
        Assert.Contains(services.Plugins, static p => p is RaTeXPlugin);
        Assert.True(services.ContextMenu);

        var fadeReveal = AwMarkdownServicesFactory.CreateStreamRevealOptions("fade", "word");
        Assert.Equal(StreamRevealKind.Fade, fadeReveal.Kind);
        Assert.Equal(StreamRevealUnit.Word, fadeReveal.Unit);

        var noneReveal = AwMarkdownServicesFactory.CreateStreamRevealOptions("none", "phrase");
        Assert.Equal(StreamRevealKind.None, noneReveal.Kind);
        Assert.Equal(StreamRevealUnit.Phrase, noneReveal.Unit);

        var stream = AwMarkdownServicesFactory.CreateStream(services, smooth: true);
        stream.Push("# StreamMark Check\n\n```csharp\nvar x = 42;\n```\n\n```mermaid\nflowchart LR\n  A --> B\n```\n\nInline $E=mc^2$\n");
        stream.Complete();

        var markdown = new Markdown
        {
            Stream = stream,
            Services = services,
            StreamReveal = fadeReveal,
        };

        using var mounted = session.MountNode(markdown);
        session.PumpFrames(3);
        Assert.True(mounted.Root.FrameNumber > 0);
        stream.Dispose();
    }

    [Fact]
    public void AgentGuiTabView_renders_empty_state_then_virtualized_streaming_timeline_and_approvals()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
            StatusText = "Ready",
        };
        state.Composer.CapabilityBadges.Add("ACP");
        state.Composer.CapabilityBadges.Add("StreamMark");

        var quickPromptPicked = string.Empty;
        var tabView = new AwAgentGuiTabView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnQuickPromptSelected = prompt => quickPromptPicked = prompt,
        };

        using var mounted = session.MountNode(tabView, new Size(1080, 760));

        // 1. Empty state is shown initially
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "agent-conversation-header"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "agent-conversation-empty"));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "agent-timeline-view"));

        tabView.OnQuickPromptSelected?.Invoke("Explain repository layout");
        Assert.Equal("Explain repository layout", quickPromptPicked);

        // 2. Add user message with @mention, streaming assistant message with thinking + tool diff, approval cards, and >120 items
        var stream = AwMarkdownServicesFactory.CreateStream(smooth: true);
        stream.Push("Streaming **response** with `StreamMark` and $a^2 + b^2 = c^2$.");

        var userMsg = new AwTimelineMessageItem
        {
            Id = "msg-user-1",
            Kind = AwTimelineItemKind.User,
            AuthorName = "Token",
            Text = "Hey @claude please inspect @src/Program.cs",
        };

        var toolStep = new AwToolCallStep
        {
            Id = "tool-1",
            Title = "Edit",
            Target = "src/Program.cs",
            Status = "done",
            IsExpanded = true,
            CommandPreview = "git diff src/Program.cs",
            TerminalOutput = "1 file changed, 2 insertions(+)",
            DiffFilePath = "src/Program.cs",
        };
        toolStep.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Remove, "- old();"));
        toolStep.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, "+ next();"));

        var assistantMsg = new AwTimelineMessageItem
        {
            Id = "msg-assistant-1",
            Kind = AwTimelineItemKind.Assistant,
            AuthorName = "Claude",
            AgentId = "claude",
            MarkdownStream = stream,
            MarkdownText = "Streaming **response**",
            IsStreaming = true,
            ThinkingText = "Checking workspace symbols first.",
            IsThinkingExpanded = true,
        };
        assistantMsg.ToolCalls.Add(toolStep);

        var planApproval = new AwTimelineMessageItem
        {
            Id = "msg-approval-plan",
            Kind = AwTimelineItemKind.Approval,
            Approval = new AwApprovalCardState
            {
                Id = "plan-1",
                Kind = AwApprovalKind.Plan,
                Title = "Migration Plan",
                Description = "Apply changes across 3 files",
            },
        };
        planApproval.Approval.PlanSteps.Add("Update models");
        planApproval.Approval.PlanSteps.Add("Run tests");

        // Push 120 older history checkpoints first so virtualization is exercised while the newest
        // user/assistant/approval turns sit at the bottom where auto-follow lands.
        for (var i = 0; i < 120; i++)
        {
            state.Messages.Add(new AwTimelineMessageItem
            {
                Id = $"msg-bulk-{i}",
                Kind = AwTimelineItemKind.System,
                Text = $"Checkpoint #{i}",
            });
        }

        state.Messages.Add(userMsg);
        state.Messages.Add(assistantMsg);
        state.Messages.Add(planApproval);

        session.PumpFrames(8);

        Assert.Null(FindBySlot(mounted.Root.RootElement, "agent-conversation-empty"));
        var timelineEl = FindBySlot(mounted.Root.RootElement, "agent-timeline-view");
        Assert.NotNull(timelineEl);
        Assert.Equal("123", timelineEl!.GetAttribute("data-count"));

        var mentionHighlights = FindAllBySlot(mounted.Root.RootElement, "timeline-mention-highlight");
        Assert.True(mentionHighlights.Count >= 2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "timeline-thinking-text"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "timeline-tool-diff"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "timeline-markdown-body"));

        stream.Complete();
        stream.Dispose();
    }

    [Fact]
    public void TimelinePathContextHelper_offers_local_file_actions_and_remote_tab_disables_them()
    {
        using var session = AwTestApp.Fresh();

        var srcDir = Path.Combine(session.Paths.Root, "src");
        Directory.CreateDirectory(srcDir);
        var localFile = Path.Combine(srcDir, "demo.cs");
        File.WriteAllText(localFile, "// sample");

        FilePathReference? opened = null;
        FilePathReference? revealed = null;
        FilePathReference? copied = null;

        var localItems = AwTimelinePathContextHelper.BuildContextMenuItems(
            "See src/demo.cs:12 for details",
            session.Paths.Root,
            localPathActionsEnabled: true,
            onCopyPath: r => copied = r,
            onRevealPath: r => revealed = r,
            onOpenPath: r => opened = r);

        Assert.Contains(localItems, static i => i.Id == "copy-path");
        Assert.Contains(localItems, static i => i.Id == "reveal-path");
        Assert.Contains(localItems, static i => i.Id == "open-path");

        localItems.First(static i => i.Id == "copy-path").OnClick?.Invoke();
        localItems.First(static i => i.Id == "reveal-path").OnClick?.Invoke();
        localItems.First(static i => i.Id == "open-path").OnClick?.Invoke();

        Assert.NotNull(copied);
        Assert.NotNull(revealed);
        Assert.NotNull(opened);
        Assert.Equal(12, opened!.Line);
        Assert.Equal(Path.GetFullPath(localFile), opened.Path);

        // Remote tab must disable LocalPathActionsEnabled (PR #379)
        var remoteState = new AwRemoteAgentGuiTabState
        {
            IsCloudHost = true,
            HostName = "hk-free-01",
            LifecycleState = AwRemoteLifecycleState.Hibernated,
        };
        remoteState.Session.WorkingDirectory = session.Paths.Root;
        Assert.False(remoteState.Session.LocalPathActionsEnabled);

        var remoteItems = AwTimelinePathContextHelper.BuildContextMenuItems(
            "See src/demo.cs:12 for details",
            remoteState.Session.WorkingDirectory,
            remoteState.Session.LocalPathActionsEnabled);
        Assert.DoesNotContain(remoteItems, static i => i.Id == "open-path");
        Assert.DoesNotContain(remoteItems, static i => i.Id == "reveal-path");

        var remoteView = new AwRemoteAgentGuiTabView { State = remoteState };
        using var mounted = session.MountNode(remoteView, new Size(960, 680));
        var remoteRoot = FindBySlot(mounted.Root.RootElement, "remote-agent-gui-tab-view");
        Assert.NotNull(remoteRoot);
        Assert.Equal("true", remoteRoot!.GetAttribute("data-cloud"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "remote-lifecycle-strip"));
    }

    [Fact]
    public void ActivityTrayView_supports_running_muted_completed_failed_single_dismiss_and_clear_all()
    {
        using var session = AwTestApp.Fresh();

        var trayState = new AwActivityTrayState { IsExpanded = true };
        var trayView = new AwActivityTrayView { State = trayState };

        using var mounted = session.MountNode(trayView, new Size(800, 480));
        Assert.Null(FindBySlot(mounted.Root.RootElement, "activity-tray"));

        // 1. Running background async task
        trayState.ApplyAsyncTask(new AcpAsyncTaskEvent("bg-1", "Build", "Building workspace", "running", null));
        session.PumpFrames(2);

        var trayEl = FindBySlot(mounted.Root.RootElement, "activity-tray");
        Assert.NotNull(trayEl);
        Assert.Equal("true", trayEl!.GetAttribute("data-running"));
        Assert.Equal("false", trayEl.GetAttribute("data-muted"));
        Assert.Equal("false", trayEl.GetAttribute("data-failed"));

        // 2. Completed task remains visible in muted state (commit 314d7392)
        trayState.ApplyAsyncTask(new AcpAsyncTaskEvent("bg-1", null, null, "completed", "Build succeeded in 4.2s"));
        session.PumpFrames(2);

        trayEl = FindBySlot(mounted.Root.RootElement, "activity-tray");
        Assert.NotNull(trayEl);
        Assert.Equal("false", trayEl!.GetAttribute("data-running"));
        Assert.Equal("true", trayEl.GetAttribute("data-muted"));
        Assert.Equal("false", trayEl.GetAttribute("data-failed"));

        var completedRow = FindBySlot(mounted.Root.RootElement, "activity-bg-row");
        Assert.NotNull(completedRow);
        Assert.Equal("true", completedRow!.GetAttribute("data-muted"));

        // 3. Failed task highlights tray & row
        trayState.UpsertBackgroundActivity(new AwBackgroundActivityItem("bg-2", "Tests", "Unit tests", "failed", "2 tests failed"));
        session.PumpFrames(2);

        trayEl = FindBySlot(mounted.Root.RootElement, "activity-tray");
        Assert.NotNull(trayEl);
        Assert.Equal("true", trayEl!.GetAttribute("data-failed"));
        Assert.Equal("false", trayEl.GetAttribute("data-muted"));

        var rows = FindAllBySlot(mounted.Root.RootElement, "activity-bg-row");
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, static r => r.GetAttribute("data-activity-id") == "bg-2" && r.GetAttribute("data-failed") == "true");

        // 4. Single-item dismiss removes only bg-2, leaving muted bg-1
        Assert.True(trayState.DismissBackgroundActivity("bg-2"));
        session.PumpFrames(2);

        rows = FindAllBySlot(mounted.Root.RootElement, "activity-bg-row");
        Assert.Single(rows);
        Assert.Equal("bg-1", rows[0].GetAttribute("data-activity-id"));
        trayEl = FindBySlot(mounted.Root.RootElement, "activity-tray");
        Assert.Equal("true", trayEl!.GetAttribute("data-muted"));

        // 5. Clear All removes remaining background tasks and hides empty tray
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "activity-tray-clear-all"));
        trayState.ClearBackgroundActivities();
        session.PumpFrames(2);

        Assert.False(trayState.HasAny);
        Assert.Null(FindBySlot(mounted.Root.RootElement, "activity-tray"));
    }

    [Fact]
    public void AgentComposerView_handles_mentions_attachments_custom_agents_sliders_voice_and_send()
    {
        using var session = AwTestApp.Fresh();

        var composerState = new AwComposerState();
        composerState.ModeChoices.Add(new AwChoiceItem("default", "Agent", "Standard mode", IsSelected: true));
        composerState.CustomAgentChoices.Add(new AwChoiceItem("reviewer", "PR Reviewer", "Strict code reviewer", IsCustomAgent: true));
        composerState.MentionPicker.AllItems.Add(new AwMentionRow("sess-1", "Backend Session", "@backend", AwMentionCategory.Sessions, AgentId: "claude", IsRunning: true));
        composerState.MentionPicker.AllItems.Add(new AwMentionRow("file-1", "Program.cs", "@src/Program.cs", AwMentionCategory.Files, FileIconKey: "csharp"));
        composerState.MentionPicker.AllItems.Add(new AwMentionRow("cmd-1", "/review", "/review", AwMentionCategory.Commands, Subtitle: "Run code review"));

        AwComposerSendPayload? sentPayload = null;
        var createCustomAgentInvoked = false;
        var voiceState = false;

        var composerView = new AwAgentComposerView
        {
            State = composerState,
            OnSend = payload => sentPayload = payload,
            OnCreateCustomAgent = () => createCustomAgentInvoked = true,
            OnVoiceRecordingChanged = active => voiceState = active,
        };

        using var mounted = session.MountNode(composerView, new Size(920, 560));

        // 1. Mention picker opens and inserts selection
        composerState.InputText = "Check @pro";
        composerState.MentionPicker.OpenMention("pro");
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "mention-picker-view"));
        var fileRow = composerState.MentionPicker.FilteredRows.Single();
        Assert.Equal("file-1", fileRow.Id);

        composerView.ApplyMentionSelection(fileRow);
        session.PumpFrames(2);
        Assert.Equal("Check @src/Program.cs ", composerState.InputText);
        Assert.False(composerState.MentionPicker.IsOpen);

        // 2. Attachments (thumbnail card + chip) render and can be removed
        Directory.CreateDirectory(session.Paths.DataDirectory);
        var shotPath = Path.Combine(session.Paths.DataDirectory, "shot.png");
        File.WriteAllBytes(shotPath, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        composerState.AddAttachment(new AwAttachmentChip("img-1", "shot.png", shotPath, IsImage: true));
        composerState.AddAttachment(new AwAttachmentChip("doc-1", "spec.md", "/tmp/spec.md", IsImage: false));
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "attachment-thumbnail-card"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "composer-attachment-chip"));
        Assert.True(composerState.RemoveAttachment("doc-1"));
        session.PumpFrames(2);
        Assert.Single(composerState.Attachments);

        // 3. Custom agent selection (#344) + permission + effort + voice
        composerState.SelectCustomAgent("reviewer");
        Assert.Equal("reviewer", composerState.SelectedCustomAgentId);
        Assert.Equal("PR Reviewer", composerState.SelectedModeLabel);

        composerState.SelectPermission("bypassPermissions");
        Assert.True(composerState.IsPermissionDanger);

        composerState.SelectedEffortIndex = 3;
        composerState.FastMode = true;
        composerState.ThinkingEnabled = true;

        composerState.ToggleVoiceRecording();
        composerState.VoiceTranscriptPreview = "Listening...";
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "composer-voice-recording"));
        composerState.ToggleVoiceRecording();
        Assert.False(voiceState);

        composerView.OnCreateCustomAgent?.Invoke();
        Assert.True(createCustomAgentInvoked);

        // 4. Send emits complete payload and clears composer
        Assert.True(composerView.Submit());
        session.PumpFrames(2);

        Assert.NotNull(sentPayload);
        Assert.Equal("Check @src/Program.cs ", sentPayload!.Text);
        Assert.Single(sentPayload.Attachments);
        Assert.Equal("reviewer", sentPayload.CustomAgentId);
        Assert.Equal("bypassPermissions", sentPayload.PermissionId);
        Assert.Equal(3, sentPayload.EffortIndex);
        Assert.True(sentPayload.FastMode);
        Assert.True(sentPayload.ThinkingEnabled);
        Assert.Equal(string.Empty, composerState.InputText);
        Assert.Empty(composerState.Attachments);
    }

    [Fact]
    public void SteppedPillSlider_and_PermissionSegmentedPanel_update_selection_and_afterburner_state()
    {
        using var session = AwTestApp.Fresh();

        var selectedStep = -1;
        var slider = new AwSteppedPillSlider
        {
            Labels = ["Low", "Medium", "High", "Max"],
            SelectedIndex = 1,
            EnableMaxAfterburner = true,
            SelectedIndexChanged = i => selectedStep = i,
        };

        using var mountedSlider = session.MountNode(slider, new Size(320, 120));
        var track = FindBySlot(mountedSlider.Root.RootElement, "stepped-slider-track");
        Assert.NotNull(track);
        Assert.Equal("false", track!.GetAttribute("data-afterburner"));

        slider.SelectStep(3);
        session.PumpFrames(2);
        Assert.Equal(3, selectedStep);
        Assert.True(slider.IsAtMaxStep);
        track = FindBySlot(mountedSlider.Root.RootElement, "stepped-slider-track");
        Assert.Equal("true", track!.GetAttribute("data-afterburner"));

        var selectedPerm = string.Empty;
        var permPanel = new AwPermissionSegmentedPanel
        {
            Stops =
            [
                new("default", "Default", "Ask before edits"),
                new("bypassPermissions", "Full Access", "Skip prompts", IsDanger: true),
            ],
            SelectedId = "default",
            SelectedIdChanged = id => selectedPerm = id,
        };

        using var mountedPerm = session.MountNode(permPanel, new Size(320, 140));
        permPanel.SelectStop("bypassPermissions");
        session.PumpFrames(2);
        Assert.Equal("bypassPermissions", selectedPerm);
        var panelEl = FindBySlot(mountedPerm.Root.RootElement, "permission-segmented-panel");
        Assert.Equal("bypassPermissions", panelEl!.GetAttribute("data-selected"));
    }

    [Fact]
    public void TerminalTabView_and_AccountLoginTerminalView_mount_terminal_search_bar_and_bracketed_paste()
    {
        using var session = AwTestApp.Fresh();

        var termState = new AwTerminalTabState
        {
            Title = "zsh",
            IsRunning = true,
            IsSandboxed = true,
            SandboxBadgeText = "Docker",
            HasWorkspaceContext = true,
            WorkspaceBranch = "collab/agy-6426",
            WorkspaceShortPath = "~/Octopus",
            TaskKey = "#3287",
            TaskTitle = "Wave 2 W6",
        };
        termState.SandboxPorts.Add(new AwSandboxPortPill(":5173", "http://localhost:5173"));

        var pasted = string.Empty;
        var cleared = false;
        var splitCalled = false;

        var tabView = new AwTerminalTabView
        {
            State = termState,
            OnPasteRequested = text => pasted = text,
            OnClearRequested = () => cleared = true,
            OnSplitRightRequested = () => splitCalled = true,
        };

        using var mountedTerm = session.MountNode(tabView, new Size(920, 540));

        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-tab-view"));
        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-sandbox-badge"));
        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-branch-badge"));
        Assert.Null(FindBySlot(mountedTerm.Root.RootElement, "terminal-search-bar"));

        // Open search bar and update query
        tabView.OpenSearch();
        termState.SearchQuery = "octopus";
        termState.SearchTotal = 3;
        termState.SearchPosition = 1;
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-search-bar"));
        Assert.NotNull(FindBySlot(mountedTerm.Root.RootElement, "terminal-search-count"));

        tabView.CloseSearch();
        session.PumpFrames(2);
        Assert.Null(FindBySlot(mountedTerm.Root.RootElement, "terminal-search-bar"));

        tabView.PasteText("echo hi");
        tabView.ClearScreen();
        tabView.OnSplitRightRequested?.Invoke();
        Assert.Equal("echo hi", pasted);
        Assert.True(cleared);
        Assert.True(splitCalled);

        // AccountLoginTerminalView + PickAuthUrl + bracketed paste button
        var pickedUrl = AwAccountLoginTerminalView.PickAuthUrl(
        [
            "http://127.0.0.1:1455/callback",
            "http://localhost:8080/auth",
            "https://auth.example.com/device?code=ABCD",
        ]);
        Assert.Equal("https://auth.example.com/device?code=ABCD", pickedUrl);

        var loginState = new AwAccountLoginTerminalState
        {
            DetectedAuthUrl = pickedUrl,
        };
        var loginPasted = string.Empty;
        var loginView = new AwAccountLoginTerminalView
        {
            State = loginState,
            OnBracketedPaste = text => loginPasted = text,
        };

        using var mountedLogin = session.MountNode(loginView, new Size(760, 480));
        Assert.NotNull(FindBySlot(mountedLogin.Root.RootElement, "account-login-terminal-view"));
        Assert.NotNull(FindBySlot(mountedLogin.Root.RootElement, "account-login-open-link"));
        Assert.NotNull(FindBySlot(mountedLogin.Root.RootElement, "account-login-paste-terminal"));
        Assert.NotNull(FindBySlot(mountedLogin.Root.RootElement, "account-login-copy-link"));

        loginView.PasteToTerminal("ABCD-1234");
        Assert.Equal("ABCD-1234", loginPasted);
    }

    private static Element? FindBySlot(Element root, string slotName)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slotName, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slotName) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllBySlot(Element root, string slotName)
    {
        var results = new List<Element>();
        CollectBySlot(root, slotName, results);
        return results;
    }

    private static void CollectBySlot(Element current, string slotName, List<Element> results)
    {
        if (string.Equals(current.GetAttribute("data-slot"), slotName, StringComparison.Ordinal))
        {
            results.Add(current);
        }

        foreach (var child in current.Children)
        {
            CollectBySlot(child, slotName, results);
        }
    }
}
