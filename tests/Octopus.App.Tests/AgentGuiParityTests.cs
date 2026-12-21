using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Explorer;
using Octopus.App.Settings;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Git;
using Xunit;

namespace Octopus.App.Tests;

public sealed class AgentGuiParityTests
{
    [Fact]
    public void Sidebar_defaults_to_project_mode_and_renders_polished_rail_and_panel()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwSidebarState();
        Assert.False(state.IsBotMode);

        state.SetDevices(
        [
            new AwDeviceEntry("local", "MacBook Pro", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, "#3B82F6", ProjectCount: 1),
            new AwDeviceEntry("cloud-1", "HK Cloud", "Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, "#0284C7", ProjectCount: 1, WaitingCount: 2),
        ], activeDeviceId: "local");

        state.SetProjects(
        [
            new AwProjectChipItem("proj-1", "Octopus", "/code/Octopus", "local", "#4F46E5", Activity: AwSessionActivity.Working, UnreadCount: 3),
        ]);

        state.SetProjectWorkspaces("proj-1",
        [
            new AwWorkspaceGroupItem("ws-main", "main", IsDefault: true, DirtyCount: 4),
            new AwWorkspaceGroupItem("ws-feat", "collab/agy-dded", IsDefault: false, TaskKey: "#3367", DirtyCount: 2),
        ]);

        state.SetProjectSessions("proj-1",
        [
            new AwSessionRowItem("s-1", "proj-1", "Claude Architect", ProjectItemKind.Agent, AgentId: "claude", WorkspaceId: "ws-feat", Activity: AwSessionActivity.Working),
        ]);

        var host = new Div
        {
            Style = "display:flex;flex-direction:row;width:300px;height:720px;",
            Children =
            [
                new AwProjectRailView { State = state },
                new AwProjectPanelView { State = state },
            ],
        };

        using var mounted = session.MountNode(host, new Size(340, 720));
        var root = mounted.Root.RootElement;

        // Rail parity slots
        Assert.NotNull(FindByAttr(root, "data-slot", "octopus-rail"));
        Assert.NotNull(FindByAttr(root, "data-project-chip", "proj-1"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-active-pill"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-new-project-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-bot-chip"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-marketplace-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-settings-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "rail-device-badge"));

        // Panel parity slots: remote device selector, dirty pill, compact session row with hover close/popout
        Assert.NotNull(FindByAttr(root, "data-slot", "panel-device-echo"));
        Assert.NotNull(FindByAttr(root, "data-slot", "panel-new-session-btn"));
        Assert.NotNull(FindByAttr(root, "data-slot", "workspace-dirty-pill"));
        Assert.NotNull(FindByAttr(root, "data-session-row", "s-1"));
        Assert.NotNull(FindByAttr(root, "data-slot", "session-row-close"));
        Assert.NotNull(FindByAttr(root, "data-slot", "session-row-popout"));

        // Switching to Bot mode highlights Bot chip; selecting project exits Bot mode
        state.EnterBotMode();
        session.PumpFrames(2);
        Assert.True(state.IsBotMode);
        Assert.Equal("true", FindByAttr(root, "data-slot", "rail-bot-chip")?.GetAttribute("data-active"));

        state.SelectProject("proj-1");
        session.PumpFrames(2);
        Assert.False(state.IsBotMode);

        // Clearing workspaces & sessions displays localized empty sessions state
        state.SetProjectWorkspaces("proj-1", []);
        state.SetProjectSessions("proj-1", []);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "panel-empty-sessions"));
    }

    [Fact]
    public void AgentGui_renders_header_empty_state_timeline_approval_docked_tray_and_composer()
    {
        using var session = AwTestApp.Fresh();

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = "/workspace/Octopus",
            StatusText = "Ready",
        };
        tabState.Composer.ContextUsageText = "24k / 200k";
        tabState.QuickPrompts.Add("Summarize current diff");
        tabState.ActivityTray.ApplyAsyncTask(new AcpAsyncTaskEvent("task-1", "Build", "dotnet build", "running", null));

        var view = new AwAgentGuiTabView
        {
            State = tabState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            OnNewSession = static () => { },
            OnContinueInTerminal = static () => { },
        };

        using var mounted = session.MountNode(view, new Size(1024, 760));
        var root = mounted.Root.RootElement;

        // Header + empty state + docked collapsed 1-line ActivityTray + Composer context ring
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-conversation-header"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-workdir"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-context-meter"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-capsule"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-conversation-empty"));
        Assert.NotNull(FindByAttr(root, "data-slot", "activity-tray"));
        Assert.Equal("false", FindByAttr(root, "data-slot", "activity-tray")?.GetAttribute("data-expanded"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-card"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-context-ring"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-send-btn"));

        // Add user message, assistant message with tool call, and ToolPermission approval banner
        tabState.Messages.Add(new AwTimelineMessageItem
        {
            Id = "u1",
            Kind = AwTimelineItemKind.User,
            AuthorName = "User",
            Text = "Check @src/Program.cs",
        });

        var assistant = new AwTimelineMessageItem
        {
            Id = "a1",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "claude",
            AuthorName = "Claude Code",
            ThinkingText = "Inspecting files",
            MarkdownText = "All checks look healthy.",
        };
        assistant.ToolCalls.Add(new AwToolCallStep
        {
            Id = "tc-1",
            Title = "Read",
            Target = "src/Program.cs",
            Status = "done",
        });
        tabState.Messages.Add(assistant);

        tabState.Messages.Add(new AwTimelineMessageItem
        {
            Id = "ap-1",
            Kind = AwTimelineItemKind.Approval,
            Approval = new AwApprovalCardState
            {
                Id = "perm-1",
                Kind = AwApprovalKind.ToolPermission,
                Title = "Run shell command",
                ToolName = "bash",
                ToolArguments = "dotnet test",
            },
        });

        session.PumpFrames(3);

        Assert.Null(FindByAttr(root, "data-slot", "agent-conversation-empty"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-timeline-view"));
        Assert.NotNull(FindByAttr(root, "data-slot", "timeline-approval-card"));
        Assert.NotNull(FindByAttr(root, "data-slot", "approval-allow-always"));
    }

    [Fact]
    public void Explorer_renders_localized_tabs_file_tree_collapse_git_sections_and_search_highlights()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwExplorerPanelState("/workspace/Octopus");
        var src = new AwFileTreeNode("/workspace/Octopus/src", "src", "src", isDirectory: true, depth: 0) { IsExpanded = true };
        src.Children.Add(new AwFileTreeNode("/workspace/Octopus/src/App.cs", "App.cs", "src/App.cs", isDirectory: false, depth: 1, gitStatusLetter: "M"));
        state.RootFiles.Add(src);

        var repo = new AwGitRepositoryGroup("r1", "Octopus", "/workspace/Octopus", "collab/agy-dded") { Ahead = 1, Behind = 0 };
        repo.StagedChanges.Add(new GitChange("README.md", "/workspace/Octopus/README.md", GitChangeKind.Modified, IsStaged: true));
        repo.UnstagedChanges.Add(new GitChange("src/App.cs", "/workspace/Octopus/src/App.cs", GitChangeKind.Modified, IsStaged: false));
        repo.UnstagedChanges.Add(new GitChange("notes.txt", "/workspace/Octopus/notes.txt", GitChangeKind.Untracked, IsStaged: false));
        state.GitRepositories.Add(repo);

        state.SearchQuery = "Explorer";
        state.SearchResults.Add(new AwSearchResultGroup(
            "/workspace/Octopus/src/App.cs",
            "src/App.cs",
            [new AwSearchResultMatch("/workspace/Octopus/src/App.cs", "src/App.cs", 42, 12, "    var panel = new AwExplorerPanelView();", 22, 8)]));

        var view = new AwExplorerPanelView { State = state };
        using var mounted = session.MountNode(view, new Size(300, 720));
        var root = mounted.Root.RootElement;

        // Files tab: filter, collapse-all, refresh, 24px rows
        Assert.NotNull(FindByAttr(root, "data-slot", "explorer-tab-bar"));
        Assert.NotNull(FindByAttr(root, "data-slot", "file-tree-collapse-all"));
        Assert.NotNull(FindByAttr(root, "data-slot", "file-tree-refresh"));
        Assert.Equal(2, FindAllByAttr(root, "data-slot", "file-tree-row").Count);

        state.CollapseAllFolders();
        session.PumpFrames(2);
        Assert.Single(FindAllByAttr(root, "data-slot", "file-tree-row"));

        // Git tab: Staged, Unstaged, Untracked sections + inline actions + discard
        state.SelectBuiltInTab(AwExplorerTabKind.Git);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "git-staged-section"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-unstaged-section"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-untracked-section"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-row-stage"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-row-discard"));
        Assert.NotNull(FindByAttr(root, "data-slot", "git-row-diff"));
        Assert.True(repo.DiscardChange("notes.txt"));

        // Search tab: toggles, line badge, match highlight
        state.SelectBuiltInTab(AwExplorerTabKind.Search);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "search-case-toggle"));
        Assert.NotNull(FindByAttr(root, "data-slot", "search-word-toggle"));
        Assert.NotNull(FindByAttr(root, "data-slot", "search-regex-toggle"));
        Assert.NotNull(FindByAttr(root, "data-slot", "search-line-badge"));
        Assert.NotNull(FindByAttr(root, "data-slot", "search-match-highlight"));
    }

    [Fact]
    public void Settings_renders_left_nav_rail_and_centered_content_cards_without_clipping()
    {
        using var session = AwTestApp.Fresh();

        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ThemeService = session.ThemeService,
        };

        using var mounted = session.MountNode(settingsView, new Size(1160, 760));
        var root = mounted.Root.RootElement;

        Assert.NotNull(FindByAttr(root, "data-slot", "settings-sidebar"));
        Assert.NotNull(FindByAttr(root, "data-slot", "settings-content"));
        Assert.NotNull(FindByAttr(root, "data-action", "settings-back"));
        Assert.NotNull(FindByAttr(root, "data-slot", "settings-group"));
        Assert.NotNull(FindByAttr(root, "data-slot", "settings-row"));

        foreach (var section in new[] { "appearance", "sandboxes", "plugins", "about" })
        {
            settingsView.SelectSection(section);
            session.PumpFrames(2);
            Assert.Equal(section, settingsView.ActiveSectionKey);
        }
    }

    [Fact]
    public void EnginePicker_renders_frameless_search_conditional_toggles_inline_effort_and_keyboard_highlight()
    {
        using var session = AwTestApp.Fresh();

        var pickerState = new AwEnginePickerState
        {
            SelectedEngineId = "antigravity",
            SelectedModelId = "gemini-4-neon-high",
        };
        pickerState.Engines.Add(new AwEngineTabItem("claude", "Claude Code", "claude"));
        pickerState.Engines.Add(new AwEngineTabItem("antigravity", "Antigravity CLI", "antigravity", IsRunning: true));
        pickerState.Models.Add(new AwEngineModelItem("gemini-4-neon-high", "antigravity", "Gemini 4 Neon (High)", IsSelected: true));
        pickerState.Models.Add(new AwEngineModelItem("gemini-4-argon-high", "antigravity", "Gemini 4 Argon (High)"));

        AwEngineModelItem? picked = null;
        var view = new AwEnginePickerView
        {
            State = pickerState,
            PermissionStops =
            [
                new("default", "询问 (默认)", "修改前先询问"),
                new("bypassPermissions", "完全访问", "跳过权限确认", IsDanger: true),
            ],
            SelectedPermissionId = "default",
            OnModelSelected = m => picked = m,
        };

        using var mounted = session.MountNode(view, new Size(440, 560));
        var root = mounted.Root.RootElement;

        // 1. Frameless raw <input> search bar (not a bordered ArcInput)
        var searchInput = FindByAttr(root, "data-slot", "engine-picker-search-input");
        Assert.NotNull(searchInput);
        Assert.IsType<InputElement>(searchInput);

        // 2. Conditional toggles: hidden by default when SupportsFastMode / SupportsThinkingToggle are false
        Assert.False(pickerState.SupportsFastMode);
        Assert.False(pickerState.SupportsThinkingToggle);
        Assert.Null(FindByAttr(root, "data-slot", "engine-picker-fast-toggle"));
        Assert.Null(FindByAttr(root, "data-slot", "engine-picker-thinking-toggle"));

        // Enabling engine support reveals both toggle pills
        pickerState.SupportsFastMode = true;
        pickerState.SupportsThinkingToggle = true;
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "engine-picker-fast-toggle"));
        Assert.NotNull(FindByAttr(root, "data-slot", "engine-picker-thinking-toggle"));

        // 3. Inline 4-bar effort indicator + pin star + checkmark present on rows
        Assert.Equal(2, FindAllByAttr(root, "data-slot", "engine-picker-inline-effort").Count);
        Assert.Equal(2, FindAllByAttr(root, "data-slot", "engine-picker-model-star").Count);
        Assert.Single(FindAllByAttr(root, "data-slot", "engine-picker-model-check"));

        // 4. Keyboard Up/Down navigation highlight & Enter commit
        Assert.True(view.MoveHighlight(1));
        Assert.True(view.MoveHighlight(1));
        session.PumpFrames(2);
        var rows = FindAllByAttr(root, "data-slot", "engine-picker-model-row");
        Assert.Equal("false", rows[0].GetAttribute("data-kb-focused"));
        Assert.Equal("true", rows[1].GetAttribute("data-kb-focused"));

        Assert.True(view.CommitHighlighted());
        Assert.NotNull(picked);
        Assert.Equal("gemini-4-argon-high", picked!.Id);

        // 5. Permission trigger reflects safe/danger tint
        var permTrigger = FindByAttr(root, "data-slot", "engine-picker-permission-trigger");
        Assert.NotNull(permTrigger);
        Assert.Equal("false", permTrigger!.GetAttribute("data-danger"));
    }

    [Fact]
    public void Composer_hides_empty_mode_pill_and_renders_split_capsule_account_badge_and_permission()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "antigravity",
            AgentName = "Antigravity CLI",
            SelectedModelLabel = "Gemini 4 Neon (High)",
            AccountBadgeLabel = "hejiale",
            SelectedPermissionId = "bypassPermissions",
        };

        var view = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(view, new Size(920, 240));
        var root = mounted.Root.RootElement;

        // Mode pill stays hidden when Modes.Count <= 1 and no custom agents exist
        Assert.False(state.ShowAgentPicker);
        Assert.Null(FindByAttr(root, "data-slot", "composer-mode-trigger"));

        // Adding a single mode still hides the pill
        state.ModeChoices.Add(new AwChoiceItem("default", "Default", IsSelected: true));
        session.PumpFrames(2);
        Assert.False(state.ShowAgentPicker);
        Assert.Null(FindByAttr(root, "data-slot", "composer-mode-trigger"));

        // Adding a second mode reveals the mode pill
        state.ModeChoices.Add(new AwChoiceItem("plan", "Plan"));
        session.PumpFrames(2);
        Assert.True(state.ShowAgentPicker);
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-mode-trigger"));

        // Split capsule renders account badge + danger permission icon + effort pill
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-engine-capsule"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-account-badge"));
        var permIcon = FindByAttr(root, "data-slot", "composer-capsule-permission");
        Assert.NotNull(permIcon);
        Assert.Equal("true", permIcon!.GetAttribute("data-danger"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-effort-trigger"));
    }

    [Fact]
    public void SteppedPillSlider_and_PermissionSegmentedPanel_track_spring_fraction_labels_and_cleanup()
    {
        using var session = AwTestApp.Fresh();

        var chosenEffort = -1;
        var slider = new AwSteppedPillSlider
        {
            Labels = ["Low", "Medium", "High", "Extra"],
            SelectedIndex = 0,
            EnableMaxAfterburner = true,
            SelectedIndexChanged = i => chosenEffort = i,
        };

        using (var mountedSlider = session.MountNode(slider, new Size(340, 80)))
        {
            var root = mountedSlider.Root.RootElement;
            Assert.Equal(4, FindAllByAttr(root, "data-slot", "stepped-slider-label").Count);
            Assert.Equal("false", FindByAttr(root, "data-slot", "stepped-slider-track")?.GetAttribute("data-afterburner"));

            slider.SelectStep(3);
            Assert.Equal(3, chosenEffort);
            Assert.True(slider.IsAtMaxStep);
            Assert.True(slider.IsAfterburnerTimerRunning);

            // Allow wall-clock UIClock spring + afterburner ticks to queue onto the headless dispatcher on the UI thread
            var sliderDeadline = Environment.TickCount64 + 2_000;
            while (slider.DisplayFraction <= 0.0 && Environment.TickCount64 < sliderDeadline)
            {
                Thread.Sleep(15);
                session.PumpFrames(2);
            }
            Assert.True(slider.DisplayFraction > 0.0);
            Assert.Equal("true", FindByAttr(root, "data-slot", "stepped-slider-track")?.GetAttribute("data-afterburner"));

            // Switching to Reduced motion immediately stops the afterburner timer while keeping Max state
            ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Reduced));
            session.PumpFrames(2);
            Assert.False(slider.IsAfterburnerTimerRunning);
        }

        // Restore Full motion and verify unmount cleanup
        ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Full));
        Assert.False(slider.IsAfterburnerTimerRunning);

        var chosenPerm = string.Empty;
        var permPanel = new AwPermissionSegmentedPanel
        {
            Stops =
            [
                new("default", "Default", "Ask before edits"),
                new("acceptEdits", "Accept Edits", "Approve file edits automatically"),
                new("bypassPermissions", "Full Access", "Skip all prompts", IsDanger: true),
            ],
            SelectedId = "default",
            SelectedIdChanged = id => chosenPerm = id,
        };

        using var mountedPerm = session.MountNode(permPanel, new Size(300, 120));
        var permRoot = mountedPerm.Root.RootElement;
        Assert.NotNull(FindByAttr(permRoot, "data-slot", "permission-thumb"));
        Assert.Equal(3, FindAllByAttr(permRoot, "data-slot", "permission-stop").Count);

        permPanel.SelectStop("bypassPermissions");
        var permDeadline = Environment.TickCount64 + 2_000;
        while (permPanel.DisplayFraction <= 0.0 && Environment.TickCount64 < permDeadline)
        {
            Thread.Sleep(15);
            session.PumpFrames(2);
        }
        Assert.Equal("bypassPermissions", chosenPerm);
        Assert.Equal("bypassPermissions", FindByAttr(permRoot, "data-slot", "permission-segmented-panel")?.GetAttribute("data-selected"));
        Assert.True(permPanel.DisplayFraction > 0.0);
    }

    [Fact]
    public void ConversationHeader_renders_edited_files_context_meter_mcp_badge_and_utility_actions()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = "/workspace/Octopus",
            StatusText = "就绪",
            EditedFileCount = 3,
            AddedLines = 42,
            RemovedLines = 11,
            ContextUsageLabel = "102.6k / 1M",
            ContextUsagePercent = 10.3,
            McpServerCount = 4,
            HasMcpIssues = false,
        };

        var header = new AwAgentConversationHeaderView
        {
            State = state,
            OnOpenMcp = static () => { },
            OnOpenHistory = static () => { },
            OnExportConversation = static () => { },
            OnCopyConversation = static () => { },
            OnNewSession = static () => { },
            OnContinueInTerminal = static () => { },
        };

        using var mounted = session.MountNode(header, new Size(1024, 48));
        var root = mounted.Root.RootElement;

        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-impacted-files"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-added-lines"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-removed-lines"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-context-meter"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-context-label"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-mcp"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-mcp-count"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-history"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-export"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-copy"));
        Assert.NotNull(FindByAttr(root, "data-slot", "agent-header-terminal"));
    }

    [Fact]
    public void Timeline_uses_variable_height_rows_without_clipping_multiline_markdown()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
        };
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-user-1",
            Kind = AwTimelineItemKind.User,
            Text = "Line 1\nLine 2\nLine 3",
        });
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-assistant-1",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "claude",
            AuthorName = "Claude Code",
            MarkdownText = "Paragraph one with detailed explanation.\n\nParagraph two with more content.\n\n- Bullet A\n- Bullet B\n- Bullet C\n- Bullet D",
        });

        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(880, 620));
        session.PumpFrames(3);

        var rows = FindAllByAttr(mounted.Root.RootElement, "data-slot", "timeline-item");
        Assert.Equal(2, rows.Count);

        // Regression guard: ItemsRepeater must run in variable-height mode (ItemHeight = null),
        // never clipping multi-line assistant messages to the 32px default fixed row height.
        var assistantRow = rows[1];
        var assistantHeight = assistantRow.GetBoundingRect().Height;
        Assert.True(assistantHeight > 80, $"Expected multi-line assistant row height > 80px, got {assistantHeight}px.");
        var slotParent = assistantRow.Parent;
        Assert.NotNull(slotParent);
        var slotHeight = slotParent!.GetBoundingRect().Height;
        Assert.True(slotHeight > 80, $"Expected repeater row container height > 80px (not 32px), got {slotHeight}px.");
    }

    [Fact]
    public void Attachments_render_plain_chip_without_file_and_thumbnail_with_lightbox_for_real_png()
    {
        using var session = AwTestApp.Fresh();

        // Valid minimal 1x1 transparent PNG
        var pngBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var realPngPath = Path.Combine(session.Paths.Root, "preview-test.png");
        File.WriteAllBytes(realPngPath, pngBytes);

        var emptyPathChip = new AwAttachmentChip("img-empty", "图1", FullPath: "", IsImage: true);
        var missingPathChip = new AwAttachmentChip("img-missing", "missing.png", FullPath: Path.Combine(session.Paths.Root, "missing.png"), IsImage: true);
        var docChip = new AwAttachmentChip("doc-1", "notes.md", FullPath: "", IsImage: false);
        var realPngChip = new AwAttachmentChip("img-real", "preview-test.png", FullPath: realPngPath, IsImage: true);

        Assert.False(emptyPathChip.HasThumbnail);
        Assert.False(missingPathChip.HasThumbnail);
        Assert.False(docChip.HasThumbnail);
        Assert.True(realPngChip.HasThumbnail);

        var tabState = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
        };
        var userMsg = new AwTimelineMessageItem
        {
            Id = "u-att",
            Kind = AwTimelineItemKind.User,
            Text = "Check attached screenshots",
        };
        userMsg.Attachments.Add(emptyPathChip);
        userMsg.Attachments.Add(missingPathChip);
        userMsg.Attachments.Add(docChip);
        userMsg.Attachments.Add(realPngChip);
        tabState.Messages.Add(userMsg);

        var tabView = new AwAgentGuiTabView
        {
            State = tabState,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(tabView, new Size(920, 640));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        // Only the real PNG on disk renders a 60x60 thumbnail card with an <Image>; missing/empty paths render compact plain chips.
        var thumbCards = FindAllByAttr(root, "data-slot", "attachment-thumbnail-card");
        Assert.Single(thumbCards);
        Assert.Equal("img-real", thumbCards[0].GetAttribute("data-attachment-id"));
        Assert.NotNull(FindFirstElementOfType<ImageElement>(thumbCards[0]));

        var plainChips = FindAllByAttr(root, "data-slot", "attachment-plain-chip");
        Assert.Equal(3, plainChips.Count);
        Assert.Contains(plainChips, static c => c.GetAttribute("data-attachment-id") == "img-empty");
        Assert.Contains(plainChips, static c => c.GetAttribute("data-attachment-id") == "img-missing");
        Assert.Contains(plainChips, static c => c.GetAttribute("data-attachment-id") == "doc-1");

        // Clicking the decoded thumbnail opens the full-size image lightbox; clicking close dismisses it.
        Assert.Null(FindByAttr(root, "data-slot", "image-lightbox"));
        ClickElement(mounted, thumbCards[0]);
        session.PumpFrames(2);

        var lightbox = FindByAttr(root, "data-slot", "image-lightbox");
        Assert.NotNull(lightbox);
        Assert.NotNull(FindFirstElementOfType<ImageElement>(lightbox!));

        var closeBtn = FindByAttr(root, "data-slot", "image-lightbox-close");
        Assert.NotNull(closeBtn);
        ClickElement(mounted, closeBtn!);
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "image-lightbox"));
    }

    [Fact]
    public void Timeline_work_group_tool_step_approval_and_trays_use_AwSmoothCollapse()
    {
        using var session = AwTestApp.Fresh();
        ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Reduced));
        try
        {
            var tabState = new AwAgentGuiTabState
            {
                AgentId = "claude",
                AgentName = "Claude Code",
            };

            var toolStep = new AwToolCallStep
            {
                Id = "tc-smooth",
                Title = "Bash",
                Target = "dotnet test",
                Status = "done",
                CommandPreview = "dotnet test tests/Octopus.App.Tests",
                TerminalOutput = "Passed: 42\nFailed: 0",
                ExitCode = 0,
                DiffFilePath = "src/Program.cs",
            };
            toolStep.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Remove, "- old();"));
            toolStep.DiffLines.Add(new AwDiffLine(AwDiffLineKind.Add, "+ next();"));

            var assistant = new AwTimelineMessageItem
            {
                Id = "a-smooth",
                Kind = AwTimelineItemKind.Assistant,
                AgentId = "claude",
                AuthorName = "Claude Code",
                ThinkingText = "Analyzing test output before applying patch.",
                MarkdownText = "Finished verifying changes.",
            };
            assistant.ToolCalls.Add(toolStep);
            tabState.Messages.Add(assistant);

            var approvalState = new AwApprovalCardState
            {
                Id = "perm-smooth",
                Kind = AwApprovalKind.ToolPermission,
                Title = "Allow shell execution",
                ToolName = "bash",
                ToolArguments = "git status",
            };
            tabState.Messages.Add(new AwTimelineMessageItem
            {
                Id = "ap-smooth",
                Kind = AwTimelineItemKind.Approval,
                Approval = approvalState,
            });

            tabState.ActivityTray.ApplyAsyncTask(new AcpAsyncTaskEvent("bg-1", "Build", "Building project", "running", null));
            tabState.QueuedPrompts.QueuedPrompts.Add(new AwQueuedPromptItem("q-1", "Follow-up prompt", "Follow-up prompt"));

            var tabView = new AwAgentGuiTabView
            {
                State = tabState,
                MarkdownServices = AwMarkdownServicesFactory.Shared,
            };

            using var mounted = session.MountNode(tabView, new Size(960, 720));
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;

            // 1. Work group starts collapsed via AwSmoothCollapse (lazy-unmounted)
            var workCollapse = FindByAttr(root, "data-slot", "work-group-collapse");
            Assert.NotNull(workCollapse);
            Assert.Equal("false", workCollapse!.GetAttribute("data-expanded"));
            Assert.Equal("0", workCollapse.GetAttribute("data-collapse-progress"));
            Assert.Null(FindByAttr(root, "data-slot", "timeline-tool-calls"));

            // Expand work group -> mounts rail with collapsed thinking & tool step AwSmoothCollapse wrappers
            assistant.IsWorkGroupExpanded = true;
            session.PumpFrames(2);
            workCollapse = FindByAttr(root, "data-slot", "work-group-collapse");
            Assert.Equal("true", workCollapse?.GetAttribute("data-expanded"));
            Assert.Equal("1", workCollapse?.GetAttribute("data-collapse-progress"));
            Assert.NotNull(FindByAttr(root, "data-slot", "timeline-tool-calls"));

            var toolCollapse = FindByAttr(root, "data-slot", "tool-detail-collapse");
            Assert.NotNull(toolCollapse);
            Assert.Equal("false", toolCollapse!.GetAttribute("data-expanded"));
            Assert.Null(FindByAttr(root, "data-slot", "timeline-tool-details"));

            // Expand tool step -> mounts pure-text detail rail
            var toolHeader = FindByAttr(root, "data-slot", "timeline-tool-step-header");
            Assert.NotNull(toolHeader);
            ClickElement(mounted, toolHeader!);
            session.PumpFrames(2);
            toolCollapse = FindByAttr(root, "data-slot", "tool-detail-collapse");
            Assert.Equal("true", toolCollapse?.GetAttribute("data-expanded"));
            Assert.Equal("1", toolCollapse?.GetAttribute("data-collapse-progress"));
            Assert.NotNull(FindByAttr(root, "data-slot", "timeline-tool-details"));
            Assert.NotNull(FindByAttr(root, "data-slot", "timeline-tool-diff"));
            Assert.NotNull(FindByAttr(root, "data-slot", "timeline-tool-stdout"));

            // 2. Approval strip body collapses smoothly when resolved
            var approvalCollapse = FindByAttr(root, "data-slot", "approval-body-collapse");
            Assert.NotNull(approvalCollapse);
            Assert.Equal("true", approvalCollapse!.GetAttribute("data-expanded"));
            approvalState.IsResolved = true;
            session.PumpFrames(2);
            approvalCollapse = FindByAttr(root, "data-slot", "approval-body-collapse");
            Assert.Equal("false", approvalCollapse?.GetAttribute("data-expanded"));

            // 3. ActivityTray & QueuedPromptsTray use AwSmoothCollapse
            var activityCollapse = FindByAttr(root, "data-slot", "activity-tray-collapse");
            Assert.NotNull(activityCollapse);
            Assert.Equal("false", activityCollapse!.GetAttribute("data-expanded"));
            Assert.Null(FindByAttr(root, "data-slot", "activity-tray-body"));

            tabState.ActivityTray.IsExpanded = true;
            session.PumpFrames(2);
            activityCollapse = FindByAttr(root, "data-slot", "activity-tray-collapse");
            Assert.Equal("true", activityCollapse?.GetAttribute("data-expanded"));
            Assert.NotNull(FindByAttr(root, "data-slot", "activity-tray-body"));

            var queueCollapse = FindByAttr(root, "data-slot", "queue-tray-collapse");
            Assert.NotNull(queueCollapse);
            Assert.Equal("true", queueCollapse!.GetAttribute("data-expanded"));
            Assert.NotNull(FindByAttr(root, "data-slot", "queue-items-list"));

            tabState.QueuedPrompts.IsQueueExpanded = false;
            session.PumpFrames(2);
            queueCollapse = FindByAttr(root, "data-slot", "queue-tray-collapse");
            Assert.Equal("false", queueCollapse?.GetAttribute("data-expanded"));
            Assert.Null(FindByAttr(root, "data-slot", "queue-items-list"));

            tabState.QueuedPrompts.IsQueueExpanded = true;
            session.PumpFrames(2);
            queueCollapse = FindByAttr(root, "data-slot", "queue-tray-collapse");
            Assert.Equal("true", queueCollapse?.GetAttribute("data-expanded"));
            Assert.NotNull(FindByAttr(root, "data-slot", "queue-items-list"));
        }
        finally
        {
            ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Full));
        }
    }

    [Fact]
    public void DockLayoutView_switches_between_two_AgentGui_tabs_and_updates_when_messages_hydrate()
    {
        using var session = AwTestApp.Fresh();

        var stateA = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
        };
        var stateB = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
        };
        stateB.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-b-1",
            Kind = AwTimelineItemKind.User,
            Text = "Saved history prompt",
        });

        var paneA = new DockPane("pane-a", "Empty Tab", new AwAgentGuiTabView { State = stateA });
        var paneB = new DockPane("pane-b", "History Tab", new AwAgentGuiTabView { State = stateB });
        var group = new DockGroup(DockGroupKind.Document, paneA, paneB);
        var workspace = new DockWorkspace { Root = new DockDocumentArea(group) };
        workspace.ActivatePane(paneA);

        var dockView = new AwDockLayoutView { Workspace = workspace };
        using var mounted = session.MountNode(dockView, new Size(920, 640));

        // Initially on paneA (empty state)
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-conversation-empty"));
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-timeline-view"));

        // Switch to paneB (same component type AwAgentGuiTabView) — active host renders timeline while paneA stays warm-hidden.
        workspace.ActivatePane(paneB);
        session.PumpFrames(2);
        var activeHostB = FindAllByAttr(mounted.Root.RootElement, "data-slot", "octopus-dock-pane-host")
            .Single(static el => string.Equals(el.GetAttribute("data-active"), "true", StringComparison.Ordinal));
        Assert.Equal("pane-b", activeHostB.GetAttribute("data-pane-id"));
        Assert.Null(FindByAttr(activeHostB, "data-slot", "agent-conversation-empty"));
        Assert.NotNull(FindByAttr(activeHostB, "data-slot", "agent-timeline-view"));

        // Switch back to paneA, then asynchronously hydrate messages into stateA — must flip to timeline view.
        workspace.ActivatePane(paneA);
        session.PumpFrames(2);
        var activeHostA = FindAllByAttr(mounted.Root.RootElement, "data-slot", "octopus-dock-pane-host")
            .Single(static el => string.Equals(el.GetAttribute("data-active"), "true", StringComparison.Ordinal));
        Assert.Equal("pane-a", activeHostA.GetAttribute("data-pane-id"));
        Assert.NotNull(FindByAttr(activeHostA, "data-slot", "agent-conversation-empty"));

        stateA.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-a-hydrated",
            Kind = AwTimelineItemKind.User,
            Text = "Hydrated async turn",
        });
        session.PumpFrames(2);
        Assert.Null(FindByAttr(activeHostA, "data-slot", "agent-conversation-empty"));
        Assert.NotNull(FindByAttr(activeHostA, "data-slot", "agent-timeline-view"));
    }

    [Fact]
    public void User_bubble_right_aligns_strips_edited_context_and_collapses_long_prompts_by_default()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "agy",
            AgentName = "Antigravity CLI",
        };
        var shortUser = new AwTimelineMessageItem
        {
            Id = "u-short",
            Kind = AwTimelineItemKind.User,
            Text = "<octopus-edited-context>\nPrior context\n</octopus-edited-context>\n继续",
        };
        var longUser = new AwTimelineMessageItem
        {
            Id = "u-long",
            Kind = AwTimelineItemKind.User,
            Text = string.Join('\n', Enumerable.Range(1, 14).Select(static i => $"Line {i} of a very long user prompt")),
        };
        var assistant = new AwTimelineMessageItem
        {
            Id = "a-norm",
            Kind = AwTimelineItemKind.Assistant,
            AgentId = "agy",
            AuthorName = "Antigravity CLI",
        };
        assistant.ToolCalls.Add(new AwToolCallStep
        {
            Id = "t-shell",
            Title = "ls -la /Users/token/code/Octopus/Octopus/design/ui-reference 2>&1 || true",
            Status = "done",
        });
        state.Messages.Add(shortUser);
        state.Messages.Add(longUser);
        state.Messages.Add(assistant);

        Assert.Equal("继续", shortUser.VisibleUserText);
        Assert.False(shortUser.CanCollapseUserTurn);
        Assert.True(longUser.CanCollapseUserTurn);
        Assert.True(longUser.IsCollapsedUserTurn);
        Assert.Equal("· Bash 1", assistant.WorkGroupHeaderCounts);

        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(900, 620));
        session.PumpFrames(3);

        var items = FindAllByAttr(mounted.Root.RootElement, "data-slot", "timeline-item");
        Assert.Equal(3, items.Count);

        var shortItemRect = items[0].GetBoundingRect();
        var shortBubble = FindByAttr(items[0], "data-slot", "timeline-user-message");
        Assert.NotNull(shortBubble);
        var shortBubbleRect = shortBubble!.GetBoundingRect();

        // Regression guard: user bubble must hug the right edge of its timeline item inside ContextMenu's PopperAnchor.
        Assert.True(
            Math.Abs((shortItemRect.X + shortItemRect.Width) - (shortBubbleRect.X + shortBubbleRect.Width)) < 4.0f,
            $"Expected user bubble right edge ({shortBubbleRect.X + shortBubbleRect.Width}) to align with timeline item right edge ({shortItemRect.X + shortItemRect.Width}).");
        Assert.True(shortBubbleRect.Width < 160f, $"Expected short '继续' bubble to remain compact, got width {shortBubbleRect.Width}px.");
    }

    [Fact]
    public void EnginePicker_switches_engine_tabs_renders_backends_loading_row_and_updates_effort_header()
    {
        using var session = AwTestApp.Fresh();

        var pickerState = new AwEnginePickerState
        {
            SelectedEngineId = "devin",
            SelectedModelId = "swe-2.1",
            SelectedBackendRef = "official",
        };
        pickerState.Engines.Add(new AwEngineTabItem("devin", "Devin", "devin", IsRunning: true));
        pickerState.Engines.Add(new AwEngineTabItem("claude", "Claude Code", "claude"));
        pickerState.Models.Add(new AwEngineModelItem("swe-2.1", "devin", "SWE-2.1", IsSelected: true));

        string? selectedEngineTab = null;
        string? selectedBackendEngine = null;
        string? selectedBackendRef = null;

        var view = new AwEnginePickerView
        {
            State = pickerState,
            OnEngineTabSelected = id =>
            {
                selectedEngineTab = id;
                pickerState.IsLoadingModels = true;
            },
            OnBackendSelected = (eng, backend) =>
            {
                selectedBackendEngine = eng;
                selectedBackendRef = backend;
            },
        };

        using var mounted = session.MountNode(view, new Size(440, 560));
        var root = mounted.Root.RootElement;

        // Initially < 2 backends -> backend strip hidden, effort header shows Devin's SWE-2.1
        Assert.Null(FindByAttr(root, "data-slot", "engine-picker-backends"));
        Assert.Equal("SWE-2.1", ExtractText(FindByAttr(root, "data-slot", "engine-picker-effort-label")));

        // Click Claude tab -> invokes OnEngineTabSelected, shows loading spinner instead of "no models",
        // and EffortHeaderLabel does NOT leak Devin's SWE-2.1
        var claudeTab = FindByAttr(root, "data-engine-id", "claude");
        Assert.NotNull(claudeTab);
        ClickElement(mounted, claudeTab!);
        session.PumpFrames(2);

        Assert.Equal("claude", selectedEngineTab);
        Assert.NotNull(FindByAttr(root, "data-slot", "engine-picker-loading"));
        Assert.Null(FindByAttr(root, "data-slot", "engine-picker-empty"));
        Assert.DoesNotContain("SWE-2.1", ExtractText(FindByAttr(root, "data-slot", "engine-picker-effort-label")), StringComparison.Ordinal);

        // Runtime finishes loading Claude models + >= 2 backends + preview effort label
        pickerState.IsLoadingModels = false;
        pickerState.Backends.Add(new AwEngineBackendOption("acct-1", "Personal", "Pro", IsAccount: true));
        pickerState.Backends.Add(new AwEngineBackendOption("prov-2", "OpenRouter", "API"));
        pickerState.SelectedBackendRef = "acct-1";
        pickerState.Models.Add(new AwEngineModelItem("claude-opus-4-6", "claude", "Claude Opus 4.6"));
        pickerState.PreviewEffortModelLabel = "Claude Opus 4.6";
        session.PumpFrames(2);

        Assert.Null(FindByAttr(root, "data-slot", "engine-picker-loading"));
        Assert.NotNull(FindByAttr(root, "data-slot", "engine-picker-backends"));
        var backendPills = FindAllByAttr(root, "data-slot", "engine-picker-backend-pill");
        Assert.Equal(2, backendPills.Count);
        Assert.Equal("true", backendPills[0].GetAttribute("data-selected"));
        Assert.Equal("Claude Opus 4.6", ExtractText(FindByAttr(root, "data-slot", "engine-picker-effort-label")));

        // Clicking second backend pill updates SelectedBackendRef and fires OnBackendSelected
        ClickElement(mounted, backendPills[1]);
        session.PumpFrames(2);
        Assert.Equal("claude", selectedBackendEngine);
        Assert.Equal("prov-2", selectedBackendRef);
        Assert.Equal("prov-2", pickerState.SelectedBackendRef);
    }

    [Fact]
    public void AgentGuiTabView_renders_loading_placeholder_error_banner_and_collapsible_diagnostics()
    {
        using var session = AwTestApp.Fresh();
        ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Reduced));
        try
        {
            var tabState = new AwAgentGuiTabState
            {
                AgentId = "claude",
                AgentName = "Claude Code",
                IsLoadingHistory = true,
                LoadingStatusText = "Reading sessions…",
            };

            var view = new AwAgentGuiTabView
            {
                State = tabState,
                OnReconnect = static () => { },
                OnContinueInTerminal = static () => { },
            };

            using var mounted = session.MountNode(view, new Size(960, 680));
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;

            // Empty + IsLoadingHistory renders loading placeholder instead of empty view
            Assert.True(tabState.ShowLoadingPlaceholder);
            Assert.NotNull(FindByAttr(root, "data-slot", "agent-loading-placeholder"));
            Assert.Null(FindByAttr(root, "data-slot", "agent-conversation-empty"));

            // Finish loading -> flips back to empty view
            tabState.IsLoadingHistory = false;
            session.PumpFrames(2);
            Assert.Null(FindByAttr(root, "data-slot", "agent-loading-placeholder"));
            Assert.NotNull(FindByAttr(root, "data-slot", "agent-conversation-empty"));

            // Error banner + diagnostics drawer
            tabState.ErrorBanner = "ACP process exited unexpectedly";
            tabState.AppendDiagnosticLine("[stderr] ECONNREFUSED 127.0.0.1");
            session.PumpFrames(2);

            Assert.NotNull(FindByAttr(root, "data-slot", "agent-error-banner"));
            Assert.Contains("ACP process exited unexpectedly", ExtractText(FindByAttr(root, "data-slot", "agent-error-banner-text")), StringComparison.Ordinal);
            Assert.NotNull(FindByAttr(root, "data-slot", "agent-error-diagnostics-toggle"));
            Assert.Null(FindByAttr(root, "data-slot", "agent-diagnostics-drawer"));

            tabState.ShowDiagnostics = true;
            session.PumpFrames(2);
            Assert.NotNull(FindByAttr(root, "data-slot", "agent-diagnostics-drawer"));
            Assert.Contains("ECONNREFUSED", ExtractText(FindByAttr(root, "data-slot", "agent-diagnostics-text")), StringComparison.Ordinal);

            // Cap diagnostics at 16 KB
            tabState.AppendDiagnosticLine(new string('x', AwAgentGuiTabState.MaxDiagnosticsChars + 512));
            Assert.True(tabState.DiagnosticsText.Length <= AwAgentGuiTabState.MaxDiagnosticsChars);
        }
        finally
        {
            ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Full));
        }
    }

    [Fact]
    public void Composer_renders_loading_ring_and_hover_stop_icon_when_turn_active()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwComposerState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            IsTurnActive = false,
        };

        var view = new AwAgentComposerView { State = state };
        using var mounted = session.MountNode(view, new Size(880, 220));
        var root = mounted.Root.RootElement;

        var sendBtn = FindByAttr(root, "data-slot", "composer-send-btn");
        Assert.NotNull(sendBtn);
        Assert.Equal("false", sendBtn!.GetAttribute("data-loading"));
        Assert.Null(FindByAttr(root, "data-slot", "composer-send-loading-ring"));
        Assert.Null(FindByAttr(root, "data-slot", "composer-send-stop-icon"));

        state.IsTurnActive = true;
        session.PumpFrames(2);

        sendBtn = FindByAttr(root, "data-slot", "composer-send-btn");
        Assert.NotNull(sendBtn);
        Assert.Equal("true", sendBtn!.GetAttribute("data-loading"));
        Assert.Contains("loading", sendBtn.Classes);
        Assert.Contains("can-stop", sendBtn.Classes);
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-send-loading-ring"));
        Assert.NotNull(FindByAttr(root, "data-slot", "composer-send-stop-icon"));
    }

    [Fact]
    public void ActivityTray_renders_header_spinner_ratio_badge_and_hairline_progress_bar_for_workflow_tasks()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwActivityTrayState();
        state.WorkflowTasks.Add(new AwWorkflowTaskItem("t1", "#1", "Inspect models", "completed"));
        state.WorkflowTasks.Add(new AwWorkflowTaskItem("t2", "#2", "Patch views", "in_progress"));
        state.WorkflowTasks.Add(new AwWorkflowTaskItem("t3", "#3", "Run tests", "pending"));
        state.NotifyDerivedChanged();

        var view = new AwActivityTrayView { State = state };
        using var mounted = session.MountNode(view, new Size(760, 120));
        session.PumpFrames(2);
        var root = mounted.Root.RootElement;

        Assert.NotNull(FindByAttr(root, "data-slot", "activity-tray-spinner"));
        Assert.NotNull(FindByAttr(root, "data-slot", "activity-tray-mini-progress"));
        Assert.Null(FindByAttr(root, "data-slot", "activity-tray-summary"));
        var activeTaskEl = FindByAttr(root, "data-slot", "activity-tray-active-task");
        Assert.NotNull(activeTaskEl);
        Assert.Equal("Patch views", ExtractText(activeTaskEl));
        var ratioBadge = FindByAttr(root, "data-slot", "activity-tray-progress-badge");
        Assert.NotNull(ratioBadge);
        Assert.Equal("1/3", ExtractText(ratioBadge));
        Assert.Equal("false", ratioBadge!.GetAttribute("data-done"));

        var progressBar = FindByAttr(root, "data-slot", "activity-tray-progress-bar");
        var progressFill = FindByAttr(root, "data-slot", "activity-tray-progress-fill");
        Assert.NotNull(progressBar);
        Assert.NotNull(progressFill);
        Assert.Equal("false", progressFill!.GetAttribute("data-done"));
        Assert.Contains("33.3%", progressFill.InlineStyle ?? string.Empty, StringComparison.Ordinal);

        // When all workflow tasks finish (3/3): badge and hairline progress bar switch to green done state with no redundant summary.
        state.WorkflowTasks[1] = new AwWorkflowTaskItem("t2", "#2", "Patch views", "completed");
        state.WorkflowTasks[2] = new AwWorkflowTaskItem("t3", "#3", "Run tests", "completed");
        state.NotifyDerivedChanged();
        session.PumpFrames(2);

        var doneBadge = FindByAttr(root, "data-slot", "activity-tray-progress-badge");
        var doneFill = FindByAttr(root, "data-slot", "activity-tray-progress-fill");
        Assert.NotNull(doneBadge);
        Assert.NotNull(doneFill);
        Assert.Equal("3/3", ExtractText(doneBadge));
        Assert.Equal("true", doneBadge!.GetAttribute("data-done"));
        Assert.Equal("true", doneFill!.GetAttribute("data-done"));
        Assert.Null(FindByAttr(root, "data-slot", "activity-tray-summary"));
        Assert.Null(FindByAttr(root, "data-slot", "activity-tray-active-task"));
    }

    [Fact]
    public void FormatErrorBannerSummary_strips_noisy_stderr_logs_caps_headline_and_routes_raw_stderr_to_diagnostics()
    {
        const string devinRawError =
            "Session 'aloud-yarn' is already open in another process (PID 5484). Close the other process or start a new session.\n"
            + "2026-12-19T04:52:54.321847Z  INFO chisel_api::telemetry: Flushing buffered telemetry events\n"
            + "2026-12-19T04:52:54.322014Z  WARN agent_client_protocol::rpc: Stream closed while awaiting response\n"
            + "\u001b[2m2026-12-19T04:52:54.322500Z\u001b[0m \u001b[36mDEBUG\u001b[0m chisel_api::session: releasing lock handle\n"
            + "2026-12-19T04:52:54.322900Z TRACE agent_client_protocol::transport: pipe EOF";

        var summary = AwAcpSessionController.FormatErrorBannerSummary(devinRawError);
        Assert.Equal(AwAgentTurnBridge.FormatErrorBannerSummary(devinRawError), summary);
        Assert.Contains("Session 'aloud-yarn' is already open in another process (PID 5484)", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("chisel_api", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("agent_client_protocol", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", summary, StringComparison.Ordinal);
        Assert.True(summary.Length <= AwAgentTurnBridge.MaxErrorBannerSummaryLength);

        // Noisy timestamped INFO/WARN lines preceding the actual error must be skipped.
        const string leadingNoiseError =
            "[stderr]\n"
            + "2026-12-19T04:52:54.100000Z  INFO chisel_api::telemetry: Starting telemetry pipeline\n"
            + "2026-12-19T04:52:54.200000Z  WARN agent_client_protocol::stdio: Slow peer startup\n"
            + "Session 'aloud-yarn' is already open in another process (PID 5484).\n"
            + "   at Octopus.Acp.Process.AcpSessionHost.StartAsync(CancellationToken ct)";

        var leadingNoiseSummary = AwAgentTurnBridge.FormatErrorBannerSummary(leadingNoiseError);
        Assert.Equal("Session 'aloud-yarn' is already open in another process (PID 5484).", leadingNoiseSummary);

        // Timestamped ERROR lines remain preserved.
        const string timestampedError =
            "2026-12-19T04:52:54.321847Z  INFO chisel_api::telemetry: Starting\n"
            + "2026-12-19T04:52:54.400000Z ERROR agent_client_protocol::session: Authentication handshake rejected";
        var errorLevelSummary = AwAgentTurnBridge.FormatErrorBannerSummary(timestampedError);
        Assert.Contains("Authentication handshake rejected", errorLevelSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("chisel_api", errorLevelSummary, StringComparison.Ordinal);

        // Overlong headlines cap cleanly at <= 220 chars with an ellipsis.
        var overlongError = "Failed to resume session because " + string.Join(' ', Enumerable.Repeat("workspace-lock-held", 20));
        var capped = AwAgentTurnBridge.FormatErrorBannerSummary(overlongError);
        Assert.True(capped.Length <= AwAgentTurnBridge.MaxErrorBannerSummaryLength, $"Expected summary <= 220 chars, got {capped.Length}.");
        Assert.EndsWith("…", capped, StringComparison.Ordinal);

        // Header status text stays concise and single-line.
        using var session = AwTestApp.Fresh();
        var statusText = AwAgentTurnBridge.FormatErrorStatusText(devinRawError);
        Assert.True(statusText.Length <= AwAgentTurnBridge.MaxErrorStatusLength, $"Expected status <= 64 chars, got {statusText.Length}.");
        Assert.DoesNotContain("\n", statusText, StringComparison.Ordinal);
        Assert.DoesNotContain("chisel_api", statusText, StringComparison.Ordinal);

        // End-to-end turn bridge routing: concise ErrorBanner & StatusText, full raw stderr in DiagnosticsText.
        var state = new AwAgentGuiTabState { AgentId = "devin", AgentName = "Devin" };
        using var bridge = new AwAgentTurnBridge(state);
        var epoch = bridge.BeginUserTurn("hello");
        bridge.FailUserTurn(epoch, devinRawError);

        Assert.Equal(summary, state.ErrorBanner);
        Assert.Equal(statusText, state.StatusText);
        Assert.True(state.HasDiagnostics);
        Assert.Contains("chisel_api::telemetry", state.DiagnosticsText, StringComparison.Ordinal);
        Assert.Contains("agent_client_protocol::rpc", state.DiagnosticsText, StringComparison.Ordinal);
        Assert.Contains("Session 'aloud-yarn' is already open", state.DiagnosticsText, StringComparison.Ordinal);
    }

    [Fact]
    public void AgentGuiTabView_renders_vertically_stacked_compact_error_banner_and_toggles_diagnostics_drawer()
    {
        using var session = AwTestApp.Fresh();
        ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Reduced));
        try
        {
            const string rawStderr =
                "Session 'aloud-yarn' is already open in another process (PID 5484). Close the other process or start a new session.\n"
                + "2026-12-19T04:52:54.321847Z  INFO chisel_api::telemetry: Flushing buffered telemetry events\n"
                + "2026-12-19T04:52:54.322014Z  WARN agent_client_protocol::rpc: Stream closed while awaiting response";

            var tabState = new AwAgentGuiTabState
            {
                AgentId = "devin",
                AgentName = "Devin",
                WorkingDirectory = "/workspace/Octopus",
                ErrorBanner = AwAcpSessionController.FormatErrorBannerSummary(rawStderr),
                StatusText = AwAgentTurnBridge.FormatErrorStatusText(rawStderr),
            };
            tabState.AppendDiagnosticLine(rawStderr);

            var view = new AwAgentGuiTabView
            {
                State = tabState,
                OnReconnect = static () => { },
                OnContinueInTerminal = static () => { },
            };

            using var mounted = session.MountNode(view, new Size(920, 680));
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;

            // Header status stays concise and never leaks noisy telemetry lines.
            var headerStatus = FindByAttr(root, "data-slot", "agent-header-status");
            Assert.NotNull(headerStatus);
            var headerStatusText = ExtractText(headerStatus);
            Assert.True(headerStatusText.Length <= AwAgentTurnBridge.MaxErrorStatusLength);
            Assert.DoesNotContain("chisel_api", headerStatusText, StringComparison.Ordinal);

            // Banner renders compactly with top row (message + top-right dismiss) stacked above bottom actions row.
            var banner = FindByAttr(root, "data-slot", "agent-error-banner");
            var topRow = FindByAttr(root, "data-slot", "agent-error-banner-top");
            var actionsRow = FindByAttr(root, "data-slot", "agent-error-banner-actions");
            var bannerText = FindByAttr(root, "data-slot", "agent-error-banner-text");
            var dismissBtn = FindByAttr(root, "data-slot", "agent-error-dismiss");
            var diagToggle = FindByAttr(root, "data-slot", "agent-error-diagnostics-toggle");

            Assert.NotNull(banner);
            Assert.NotNull(topRow);
            Assert.NotNull(actionsRow);
            Assert.NotNull(bannerText);
            Assert.NotNull(dismissBtn);
            Assert.NotNull(diagToggle);
            Assert.NotNull(FindByAttr(root, "data-slot", "agent-error-reconnect"));
            Assert.NotNull(FindByAttr(root, "data-slot", "agent-error-terminal"));

            var bannerRect = banner!.GetBoundingRect();
            var topRect = topRow!.GetBoundingRect();
            var actionsRect = actionsRow!.GetBoundingRect();
            var textRect = bannerText!.GetBoundingRect();
            var dismissRect = dismissBtn!.GetBoundingRect();

            Assert.True(bannerRect.Height > 0 && bannerRect.Height <= 124f, $"Expected compact banner height <= 124px, got {bannerRect.Height}px.");
            Assert.True(textRect.Height > 0, $"Expected visible error banner text height > 0px, got {textRect.Height}px.");
            Assert.True(
                actionsRect.Y >= topRect.Y + topRect.Height - 1f,
                $"Expected actions row (Y={actionsRect.Y}) stacked below top message row (bottom={topRect.Y + topRect.Height}).");
            Assert.True(
                dismissRect.X > textRect.X,
                $"Expected dismiss button (X={dismissRect.X}) to the right of message text (X={textRect.X}).");

            var renderedErrorText = ExtractText(bannerText);
            Assert.Contains("Session 'aloud-yarn' is already open", renderedErrorText, StringComparison.Ordinal);
            Assert.DoesNotContain("chisel_api", renderedErrorText, StringComparison.Ordinal);

            // Diagnostics drawer starts collapsed and opens/closes when toggling the diagnostics button.
            Assert.Equal("false", diagToggle!.GetAttribute("data-expanded"));
            Assert.Null(FindByAttr(root, "data-slot", "agent-diagnostics-drawer"));

            ClickElement(mounted, diagToggle);
            session.PumpFrames(2);

            Assert.True(tabState.ShowDiagnostics);
            diagToggle = FindByAttr(root, "data-slot", "agent-error-diagnostics-toggle");
            Assert.Equal("true", diagToggle?.GetAttribute("data-expanded"));

            var drawer = FindByAttr(root, "data-slot", "agent-diagnostics-drawer");
            var diagBody = FindByAttr(root, "data-slot", "agent-diagnostics-text");
            Assert.NotNull(drawer);
            Assert.NotNull(diagBody);
            Assert.True(diagBody!.GetBoundingRect().Height > 0, "Expected expanded diagnostics drawer body height > 0px.");
            var diagContent = ExtractText(diagBody);
            Assert.Contains("chisel_api::telemetry", diagContent, StringComparison.Ordinal);
            Assert.Contains("agent_client_protocol::rpc", diagContent, StringComparison.Ordinal);

            // Toggle closed again.
            ClickElement(mounted, diagToggle!);
            session.PumpFrames(2);
            Assert.False(tabState.ShowDiagnostics);
            Assert.Null(FindByAttr(root, "data-slot", "agent-diagnostics-drawer"));

            // Dismissing the banner hides it cleanly.
            dismissBtn = FindByAttr(root, "data-slot", "agent-error-dismiss");
            Assert.NotNull(dismissBtn);
            ClickElement(mounted, dismissBtn!);
            session.PumpFrames(2);
            Assert.False(tabState.HasErrorBanner);
            Assert.Null(FindByAttr(root, "data-slot", "agent-error-banner"));
        }
        finally
        {
            ArcThemeManager.Apply(b => b.Motion(ArcMotionLevel.Full));
        }
    }

    private static string ExtractText(Element? element)
    {
        if (element is null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        CollectText(element, parts);
        return string.Concat(parts).Trim();

        static void CollectText(Element node, List<string> list)
        {
            if (node is TextElement text && !string.IsNullOrEmpty(text.Content))
            {
                list.Add(text.Content);
            }
            else if (node.Children.Count == 0 && !string.IsNullOrEmpty(node.TextContent))
            {
                list.Add(node.TextContent);
            }

            foreach (var child in node.Children)
            {
                CollectText(child, list);
            }
        }
    }

    [Fact]
    public void Timeline_enters_long_variable_height_conversation_at_exact_bottom_and_jump_to_bottom_snaps_immediately()
    {
        using var session = AwTestApp.Fresh();
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = "/tmp/scroll-test",
        };

        var longMarkdown = string.Join(
            "\n\n",
            Enumerable.Range(1, 8).Select(static p =>
                $"Paragraph {p}: Detailed analysis of layout, virtualization height estimation, and instant scroll settling across variable-height markdown messages in AwAUI."));

        state.BeginMessageBatch();
        try
        {
            for (var i = 0; i < 36; i++)
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"m-{i}",
                    Kind = i % 2 == 0 ? AwTimelineItemKind.User : AwTimelineItemKind.Assistant,
                    AuthorName = i % 2 == 0 ? "You" : "Claude Code",
                    Text = i % 2 == 0 ? $"User question #{i}" : string.Empty,
                    MarkdownText = i % 2 == 0 ? string.Empty : $"### Response {i}\n\n{longMarkdown}",
                });
            }
        }
        finally
        {
            state.EndMessageBatch();
        }

        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        using var mounted = session.MountNode(timeline, new Size(880, 500));
        session.PumpFrames(16);

        Assert.True(timeline.MaxScrollOffsetY > 1000.0, $"Expected scrollable timeline, got MaxScrollOffsetY={timeline.MaxScrollOffsetY}");
        Assert.True(
            timeline.MaxScrollOffsetY - timeline.ScrollOffsetY <= 2.0,
            $"Expected initial mount at exact bottom: OffsetY={timeline.ScrollOffsetY}, MaxY={timeline.MaxScrollOffsetY}");
        Assert.True(timeline.IsPinnedToBottom);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-timeline-jump-bottom"));

        // Scroll all the way up to the top -> Jump-to-Bottom pill appears and stays unpinned
        timeline.ScrollToOffset(0.0);
        session.PumpFrames(4);
        Assert.True(
            timeline.MaxScrollOffsetY - timeline.ScrollOffsetY > 120.0,
            $"Expected scrolled-up state: OffsetY={timeline.ScrollOffsetY}, MaxY={timeline.MaxScrollOffsetY}");
        Assert.False(timeline.IsPinnedToBottom);
        var jumpBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-timeline-jump-bottom");
        Assert.NotNull(jumpBtn);

        // Verify Jump-to-Bottom pill is horizontally centered at the bottom of the timeline (1:1 Avalonia parity)
        var timelineRect = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-timeline-view")!.GetBoundingRect();
        var jumpRect = jumpBtn!.GetBoundingRect();
        var timelineCenterX = timelineRect.X + (timelineRect.Width * 0.5);
        var jumpCenterX = jumpRect.X + (jumpRect.Width * 0.5);
        Assert.True(
            Math.Abs(jumpCenterX - timelineCenterX) <= 6.0,
            $"Expected Jump-to-Bottom centered horizontally: jumpCenterX={jumpCenterX:0.##}, timelineCenterX={timelineCenterX:0.##}");

        // Clicking Jump-to-Bottom immediately snaps to exact bottom even across variable-height items
        ClickElement(mounted, jumpBtn!);
        session.PumpFrames(12);

        Assert.True(
            timeline.MaxScrollOffsetY - timeline.ScrollOffsetY <= 2.0,
            $"Expected immediate snap to bottom after clicking Jump-to-Bottom: OffsetY={timeline.ScrollOffsetY}, MaxY={timeline.MaxScrollOffsetY}");
        Assert.True(timeline.IsPinnedToBottom);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-timeline-jump-bottom"));
    }

    [Fact]
    public void Timeline_batch_hydration_lands_at_bottom_and_caches_path_existence_checks()
    {
        using var session = AwTestApp.Fresh();
        var pathChecks = 0;
        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude Code",
            WorkingDirectory = "/tmp/cache-test",
        };

        var timeline = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
            PathExistsCheck = _ =>
            {
                pathChecks++;
                return false;
            },
        };

        using var mounted = session.MountNode(timeline, new Size(880, 480));
        session.PumpFrames(2);

        // Simulate async transcript hydration filling an initially empty timeline via batch update
        state.BeginMessageBatch();
        try
        {
            for (var i = 0; i < 24; i++)
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"h-{i}",
                    Kind = i % 2 == 0 ? AwTimelineItemKind.User : AwTimelineItemKind.Assistant,
                    AuthorName = i % 2 == 0 ? "You" : "Claude Code",
                    Text = i % 2 == 0 ? $"Check src/File{i}.cs please" : string.Empty,
                    MarkdownText = i % 2 == 0 ? string.Empty : $"Checked `src/File{i}.cs`.\n\nLine 1\n\nLine 2\n\nLine 3\n\nLine 4",
                });
            }
        }
        finally
        {
            state.EndMessageBatch();
        }

        session.PumpFrames(16);
        Assert.True(timeline.MaxScrollOffsetY > 400.0);
        Assert.True(
            timeline.MaxScrollOffsetY - timeline.ScrollOffsetY <= 2.0,
            $"Expected batch hydration to settle at bottom: OffsetY={timeline.ScrollOffsetY}, MaxY={timeline.MaxScrollOffsetY}");

        // Unrelated header/status property updates must NOT re-trigger PathExistsCheck scans on rendered rows
        var checksAfterHydrate = pathChecks;
        state.StatusText = "Streaming...";
        state.IsBusy = true;
        session.PumpFrames(3);
        Assert.Equal(checksAfterHydrate, pathChecks);
    }

    [Fact]
    public void Conversation_header_capsules_open_impacted_files_usage_history_and_mcp_popovers_with_accurate_diff_counts()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
            StatusText = "Ready",
        };

        using var bridge = new AwAgentTurnBridge(state, dispatcher: null, markdownServices: AwMarkdownServicesFactory.Shared);
        bridge.BeginSession(protocolVersion: 2);
        bridge.ApplySessionStart(
            new AcpSessionStartResult
            {
                SessionId = "sess-header-1",
                McpAttachments =
                [
                    new AcpMcpAttachmentStatus("filesystem", "stdio", "stdio", AcpMcpAttachmentState.Loaded),
                    new AcpMcpAttachmentStatus("broken-mcp", "http", null, AcpMcpAttachmentState.FailedAndDropped, "timeout"),
                ],
            });

        // Construct a 120-line file where only 2 lines changed (full OldText/NewText, no GitPatch):
        // Myers diff must report +2/-2, NOT +120/-120.
        var oldLines = Enumerable.Range(1, 120).Select(i => $"line {i}").ToArray();
        var newLines = oldLines.ToArray();
        newLines[10] = "line 11 updated";
        newLines[80] = "line 81 updated";
        var oldText = string.Join('\n', oldLines);
        var newText = string.Join('\n', newLines);

        var epoch = bridge.BeginUserTurn("Update two lines");
        bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
        {
            ToolCallId = "tc-edit-1",
            Title = "Edit",
            Status = "completed",
            Diffs = [new AcpToolDiff { Path = Path.Combine(session.Paths.Root, "src", "Demo.cs"), OldText = oldText, NewText = newText }],
        }));
        bridge.EnqueueEvent(new AcpUsageEvent(new AcpContextUsage { Used = 66_000, Size = 200_000, CostAmount = 0.042, CostCurrency = "USD" }));
        bridge.EnqueueEvent(new AcpCumulativeUsageEvent(new AcpUsage { InputTokens = 40_000, OutputTokens = 12_000, CachedReadTokens = 14_000, TotalTokens = 52_000 }));
        bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });

        Assert.Equal(1, state.ImpactedFilesCount);
        Assert.Equal(2, state.ImpactedAdded);
        Assert.Equal(2, state.ImpactedRemoved);
        var impacted = Assert.Single(state.ImpactedFiles);
        Assert.Equal("Demo.cs", impacted.FileName);
        Assert.Equal("src", impacted.DirectoryPath);
        Assert.Equal("M", impacted.Status);
        Assert.True(impacted.HasDiffContent);
        Assert.Equal(1, state.McpServerCount);
        Assert.True(state.HasMcpIssues);
        Assert.Equal(2, state.SessionMcpServers.Count);
        Assert.Equal("33%", state.ContextUsageLabel);
        Assert.Equal("66k / 200k", state.ContextUsageDetailText);

        state.SessionHistoryEntries.Add(new AwSessionHistoryEntry("sess-header-1", "Current thread", "claude-sonnet", 4, "12-19 16:00", session.Paths.Root, IsCurrent: true));
        state.SessionHistoryEntries.Add(new AwSessionHistoryEntry("sess-older-2", "Older refactor", "claude-opus", 12, "12-18 10:00", session.Paths.Root, IsCurrent: false));

        AwImpactedFileItem? openedDiff = null;
        string? selectedHistory = null;
        var historyRefreshed = 0;
        var openedMcpSettings = false;
        var forked = false;
        var copied = false;

        var header = new AwAgentConversationHeaderView
        {
            State = state,
            OnOpenImpactedFileDiff = item => openedDiff = item,
            OnRefreshHistorySessions = () => historyRefreshed++,
            OnSelectHistorySession = id => selectedHistory = id,
            OnOpenMcpSettings = () => openedMcpSettings = true,
            OnForkSession = () => forked = true,
            OnCopyConversation = () => copied = true,
            OnExportConversation = () => { },
            OnNewSession = () => { },
            OnContinueInTerminal = () => { },
        };

        using var mounted = session.MountNode(header, new Size(1120, 560));
        session.PumpFrames(2);

        // 1. Click impacted files chip -> popover opens and clicking row fires OnOpenImpactedFileDiff
        var impactedChip = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-header-impacted-files");
        Assert.NotNull(impactedChip);
        ClickElement(mounted, impactedChip!);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-impacted-files-popover"));
        var impactedRow = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-impacted-file-row");
        Assert.NotNull(impactedRow);
        ClickElement(mounted, impactedRow!);
        session.PumpFrames(2);
        Assert.NotNull(openedDiff);
        Assert.Equal("Demo.cs", openedDiff!.FileName);
        Assert.Null(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-impacted-files-popover"));

        // 2. Click context meter -> usage details popover opens with context & session cards
        var usageChip = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-header-context-meter");
        Assert.NotNull(usageChip);
        ClickElement(mounted, usageChip!);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-usage-details-popover"));
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-usage-context-card"));
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-usage-session-card"));

        // 3. Click MCP button -> MCP popover opens and lists loaded + failed servers
        var mcpBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-header-mcp");
        Assert.NotNull(mcpBtn);
        ClickElement(mounted, mcpBtn!);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-session-mcp-popover"));
        Assert.Equal(2, FindAllByAttr(mounted.Root.RootElement, "data-slot", "agent-session-mcp-row").Count);

        // 4. Click History button -> inline history popover opens, refreshes, and selects a session
        var historyBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-header-history");
        Assert.NotNull(historyBtn);
        ClickElement(mounted, historyBtn!);
        session.PumpFrames(2);
        Assert.Equal(1, historyRefreshed);
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "agent-session-history-popover"));
        var historyRows = FindAllByAttr(mounted.Root.RootElement, "data-slot", "agent-session-history-row");
        Assert.Equal(2, historyRows.Count);
        ClickElement(mounted, historyRows[1]);
        session.PumpFrames(2);
        Assert.Equal("sess-older-2", selectedHistory);

        // 5. Click Fork & Copy conversation buttons
        var forkBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-header-fork");
        var copyBtn = FindByAttr(mounted.Root.RootElement, "data-slot", "agent-header-copy");
        Assert.NotNull(forkBtn);
        Assert.NotNull(copyBtn);
        ClickElement(mounted, forkBtn!);
        ClickElement(mounted, copyBtn!);
        session.PumpFrames(2);
        Assert.True(forked);
        Assert.True(copied);
        Assert.False(openedMcpSettings);
    }

    private static T? FindFirstElementOfType<T>(Element root) where T : Element
    {
        if (root is T match)
        {
            return match;
        }

        foreach (var child in root.Children)
        {
            if (FindFirstElementOfType<T>(child) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private static Element? FindByAttr(Element root, string name, string value)
    {
        if (string.Equals(root.GetAttribute(name), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, value) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllByAttr(Element root, string name, string value)
    {
        var results = new List<Element>();
        Collect(root, name, value, results);
        return results;

        static void Collect(Element node, string attrName, string attrVal, List<Element> list)
        {
            if (string.Equals(node.GetAttribute(attrName), attrVal, StringComparison.Ordinal))
            {
                list.Add(node);
            }

            foreach (var child in node.Children)
            {
                Collect(child, attrName, attrVal, list);
            }
        }
    }
}
