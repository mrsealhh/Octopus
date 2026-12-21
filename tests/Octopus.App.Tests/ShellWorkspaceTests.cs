using AwA.Arc;
using AwA.Arc.Dock;
using AwA.Arc.Fonts;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Appearance;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Dialogs;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Windows;
using Octopus.App.Workspace;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ShellWorkspaceTests
{
    [Fact]
    public void Full_shell_mounts_titlebar_rail_sidebar_workspace_and_toggles_layout_slots()
    {
        using var session = AwTestApp.Fresh();
        OctopusAwShell? shellRef = null;

        var exitCode = session.RunDesktop(
            ctx =>
            {
                var root = ctx.MainHost.Root.RootElement;
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-shell"));
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-topbar"));
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-rail"));
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-primary-sidebar"));
                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-workspace"));
                Assert.Null(FindByAttr(root, "data-slot", "octopus-statusbar"));

                // Toggle status bar and Codex tree sidebar via LayoutCustomizerState
                Assert.NotNull(shellRef);
                shellRef!.LayoutState.ToggleStatusBar();
                shellRef.LayoutState.ApplyPreset(WorkbenchLayoutPresets.Codex);
                session.PumpFrames(2);

                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-codex-sidebar"));
                Assert.Null(FindByAttr(root, "data-slot", "octopus-rail"));

                // Switch back to Classic and open layout customizer modal
                shellRef.LayoutState.ResetToDefault();
                shellRef.LayoutState.ToggleStatusBar();
                shellRef.LayoutState.Open();
                session.PumpFrames(2);

                Assert.NotNull(FindByAttr(root, "data-slot", "octopus-statusbar"));
                Assert.NotNull(FindByAttr(root, "data-slot", "layout-customizer"));
            },
            shellFactory: theme =>
            {
                shellRef = new OctopusAwShell { ThemeService = theme };
                return shellRef;
            });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Sidebar_collapse_project_switch_device_switch_worktrees_and_subagents_render()
    {
        using var session = AwTestApp.Fresh();
        var sidebar = new AwSidebarState();
        sidebar.SetDevices(
        [
            new AwDeviceEntry("local", "MacBook Pro", "Local machine", AwDeviceKind.Local, AwDeviceConnectionStatus.Online, "#3B82F6", ProjectCount: 2),
            new AwDeviceEntry("cloud-1", "HK Cloud", "Octopus Cloud", AwDeviceKind.Cloud, AwDeviceConnectionStatus.Online, "#0284C7", ProjectCount: 1),
            new AwDeviceEntry("ssh-1", "prod-web", "10.0.0.5", AwDeviceKind.Ssh, AwDeviceConnectionStatus.SshReady, "#6366F1", ProjectCount: 0),
        ], activeDeviceId: "local");

        sidebar.SetProjects(
            [
                new AwProjectChipItem("proj-a", "Octopus", "/code/Octopus", "local", "#4F46E5", GroupId: "grp-1", Activity: AwSessionActivity.Working),
                new AwProjectChipItem("proj-b", "OpenSandbox", "/code/OpenSandbox", "local", "#10B981", GroupId: "grp-1"),
                new AwProjectChipItem("proj-cloud", "CloudRepo", "/srv/app", "cloud-1", "#0284C7"),
            ],
            [
                new AwProjectGroupItem("grp-1", "Core", "#6366F1", IsExpanded: false),
            ]);

        var subagents = new[]
        {
            new AwSubagentItem("sub-1", "research", "Scan APIs", "Reading files...", AwSubagentStatus.Running, 4, "12s"),
            new AwSubagentItem("sub-2", "build", "Verify build", "0 errors", AwSubagentStatus.Done, 2, "5s"),
        };
        sidebar.SetProjectWorkspaces("proj-a",
        [
            new AwWorkspaceGroupItem("ws-default", "main", IsDefault: true),
            new AwWorkspaceGroupItem("ws-feat", "collab/agy-3aa6", IsDefault: false, TaskKey: "#3283", DeviceName: "HK Cloud", IsDeviceCloud: true),
        ]);
        sidebar.SetProjectSessions("proj-a",
        [
            new AwSessionRowItem("sess-1", "proj-a", "Claude Architect", ProjectItemKind.Agent, AgentId: "claude", WorkspaceId: "ws-feat", Activity: AwSessionActivity.Working, HostBadge: "HK Cloud", IsCloudHost: true, BranchLabel: "agy-3aa6", Subagents: subagents),
            new AwSessionRowItem("sess-2", "proj-a", "Terminal", ProjectItemKind.Terminal, WorkspaceId: "ws-default", Activity: AwSessionActivity.Done),
        ]);
        sidebar.SetTeamSpaces(
            [
                new AwTeamSpaceOption(null, "Personal"),
                new AwTeamSpaceOption("team-1", "Core Team", "Admin", "Pro"),
            ],
            [
                new AwTeamCloudMachine("vm-1", "hk-free-01", "Ready", AwDeviceConnectionStatus.Online),
            ],
            selectedTeamId: "team-1");

        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
            SidebarState = sidebar,
        };
        using var mounted = session.MountNode(shell, new Size(1280, 760));
        var root = mounted.Root.RootElement;

        // Verify TeamSpaceBar, ProjectGroup, WorkspaceGroup, and SessionRow mounted
        Assert.NotNull(FindByAttr(root, "data-slot", "team-space-bar"));
        Assert.NotNull(FindByAttr(root, "data-project-group", "grp-1"));
        Assert.NotNull(FindByAttr(root, "data-workspace-group", "ws-feat"));
        Assert.NotNull(FindByAttr(root, "data-session-row", "sess-1"));

        // Expand project group and subagent list
        sidebar.ToggleGroupExpanded("grp-1");
        sidebar.ToggleSubagentsExpanded("sess-1");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-project-chip", "proj-a"));
        Assert.NotNull(FindByAttr(root, "data-slot", "subagent-list"));
        Assert.NotNull(FindByAttr(root, "data-subagent", "sub-1"));

        // Status filter switches between Working and Completed
        sidebar.SetStatusFilter(SessionStatusFilter.Working);
        Assert.Single(sidebar.GetFilteredSessions("proj-a"));
        sidebar.SetStatusFilter(SessionStatusFilter.Completed);
        Assert.Single(sidebar.GetFilteredSessions("proj-a"));
        sidebar.SetStatusFilter(SessionStatusFilter.All);

        // Open device switcher popover and switch to cloud device
        sidebar.ToggleDeviceSwitcher();
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "device-switcher"));
        Assert.NotNull(FindByAttr(root, "data-device-row", "cloud-1"));

        sidebar.SelectDevice("cloud-1");
        session.PumpFrames(2);
        Assert.Equal("cloud-1", sidebar.ActiveDeviceId);
        Assert.Equal("proj-cloud", sidebar.CurrentProject?.Id);
        Assert.False(sidebar.IsDeviceSwitcherOpen);

        // Collapse sidebar -> ArcSpring.Smooth slides out rail and reveals collapsed lead capsule
        sidebar.ToggleSidebarCollapsed();
        Assert.True(session.PumpUntil(() => FindByAttr(root, "data-slot", "octopus-rail") is null, maxFrames: 60));
        Assert.Null(FindByAttr(root, "data-slot", "octopus-rail"));
        Assert.NotNull(FindByAttr(root, "data-slot", "octopus-collapsed-lead"));
    }

    [Fact]
    public async Task Workspace_dock_supports_open_activate_split_close_and_warm_agent_preservation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var createdCount = 0;
        var registry = new AwTabContentRegistry((project, item) =>
        {
            createdCount++;
            var node = new Div
            {
                Children = [new Text($"{project.Name}:{item.Title}#{createdCount}")],
            };
            node.Attributes["data-live-instance"] = createdCount.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new AwTabContentHandle(item.Id, item.Kind, node);
        });

        var dialogs = new AwDialogCoordinator();
        var confirmation = new AwCloseConfirmation(registry, dialogs);
        var warmDocking = new AwWarmAgentDocking(maxWarmHiddenViews: 2);
        var project = new Project { Id = "p1", Name = "Octopus", Path = "/workspace/Octopus" };
        using var dock = new AwProjectDockController(
            project,
            registry,
            confirmation,
            newTerminalFactory: () => new ProjectItem { Id = "term-auto", Kind = ProjectItemKind.Terminal, Title = "Auto Terminal" },
            warmDocking: warmDocking);

        var agent1 = new ProjectItem { Id = "agent-1", Kind = ProjectItemKind.Agent, Title = "Claude 1", AgentId = "claude" };
        var agent2 = new ProjectItem { Id = "agent-2", Kind = ProjectItemKind.Agent, Title = "Codex 2", AgentId = "codex" };
        var term1 = new ProjectItem { Id = "term-1", Kind = ProjectItemKind.Terminal, Title = "Zsh" };

        var pane1 = dock.OpenItem(agent1, activate: true);
        var originalAgent1Node = pane1.Content;
        Assert.NotNull(originalAgent1Node);

        var pane2 = dock.OpenItem(agent2, activate: true);
        var pane3 = dock.OpenItem(term1, activate: true);

        // Mount AwWorkspaceView on HeadlessWindow
        var workspaceView = new AwWorkspaceView
        {
            ProjectDock = dock,
            HasProject = true,
        };
        using var mounted = session.MountNode(workspaceView, new Size(1000, 640));
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "octopus-workspace"));
        Assert.NotNull(FindByAttr(mounted.Root.RootElement, "data-slot", "strip-add-button"));

        // Switch back to agent-1 -> AwWarmAgentDocking returns the EXACT same Node instance (zero view reconstruction)
        Assert.True(dock.ActivateTab(agent1.Id));
        session.PumpFrames(2);
        Assert.Same(originalAgent1Node, pane1.Content);
        Assert.Equal(3, createdCount);

        // Split right creates a second DockGroup
        Assert.Equal(1, dock.GroupCount);
        Assert.True(dock.SplitRight(pane3.Id));
        session.PumpFrames(2);
        Assert.Equal(2, dock.GroupCount);

        // Close confirmation protects tabs with unsaved changes
        var handle2 = Assert.IsType<AwTabContentHandle>(registry.Find(agent2.Id));
        handle2.HasUnsavedChangesCallback = () => Task.FromResult(true);

        var closeTask = dock.CloseTabAsync(agent2.Id);
        Assert.True(dialogs.IsOpen);
        Assert.Equal(AwDialogKind.Confirm, dialogs.ActiveKind);
        dialogs.Cancel();
        Assert.False(await closeTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(3, dock.PaneCount);

        // Confirm close removes the pane cleanly
        var confirmTask = dock.CloseTabAsync(agent2.Id);
        dialogs.Complete(true);
        Assert.True(await confirmTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(2, dock.PaneCount);
        Assert.False(warmDocking.Contains(agent2.Id));

        // Verify LRU eviction when warm hidden views exceed MaxWarmHiddenViews (2)
        var warmTest = new AwWarmAgentDocking(maxWarmHiddenViews: 2);
        var evicted = new List<string>();
        warmTest.ViewEvicted += (_, id) => evicted.Add(id);
        warmTest.Register("a1", new Div());
        warmTest.Register("a2", new Div());
        warmTest.Register("a3", new Div());
        warmTest.MarkHidden("a1");
        warmTest.MarkHidden("a2");
        Assert.Empty(evicted);
        warmTest.MarkHidden("a3");
        Assert.Equal(["a1"], evicted);
        Assert.False(warmTest.Contains("a1"));
        Assert.True(warmTest.Contains("a2"));
        Assert.True(warmTest.Contains("a3"));
    }

    [Fact]
    public void QuickJumpPalette_searches_filters_command_mode_navigates_and_executes()
    {
        using var session = AwTestApp.Fresh();
        var state = new QuickJumpPaletteState();
        string? executedId = null;

        state.SetItems(
        [
            new QuickJumpItem("sess-1", "Refactor Shell Chrome", "Octopus", "Session", QuickJumpItemKind.Session, IsAttention: true, Execute: () => executedId = "sess-1"),
            new QuickJumpItem("proj-1", "OpenSandbox", "/code/OpenSandbox", "Project", QuickJumpItemKind.Project, Execute: () => executedId = "proj-1"),
            new QuickJumpItem("cmd-1", "Toggle Sidebar", "View", "Command", QuickJumpItemKind.Command, Keywords: "collapse panel", Execute: () => executedId = "cmd-1"),
            new QuickJumpItem("cmd-2", "Customize Layout", "View", "Command", QuickJumpItemKind.Command, Keywords: "preset codex", Execute: () => executedId = "cmd-2"),
        ]);

        state.Open();
        using var mounted = session.MountNode(new QuickJumpPalette { State = state }, new Size(900, 600));
        var root = mounted.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-slot", "quick-jump-palette"));
        Assert.NotNull(FindByAttr(root, "data-slot", "quick-jump-input"));

        // Default non-command mode excludes raw commands when query is empty and ranks attention session first
        Assert.Equal("sess-1", state.SelectedItem?.Id);

        // Fuzzy query matches OpenSandbox
        state.SetQuery("osbx");
        session.PumpFrames(2);
        Assert.Single(state.Results);
        Assert.Equal("proj-1", state.SelectedItem?.Id);
        Assert.NotNull(FindByAttr(root, "data-qj-item", "proj-1"));

        // Switch to '>' command mode and navigate with MoveSelection
        state.SetQuery(">");
        session.PumpFrames(2);
        Assert.True(state.IsCommandMode);
        Assert.Equal(2, state.Results.Count);

        var firstId = state.SelectedItem?.Id;
        state.MoveSelection(1);
        var secondId = state.SelectedItem?.Id;
        Assert.NotEqual(firstId, secondId);

        Assert.True(state.ExecuteSelected());
        Assert.Equal(secondId, executedId);
        Assert.False(state.IsOpen);
    }

    [Theory]
    [InlineData(WindowsMinimizeRestorePolicy.WmInitMenu, 0, true, WindowsMinimizeRestorePolicy.Action.RepairSystemMenuAndHandle, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmInitMenu, 0, false, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmInitMenuPopup, 0, true, WindowsMinimizeRestorePolicy.Action.RepairSystemMenuPassThrough, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeMinimized, true, WindowsMinimizeRestorePolicy.Action.RepairSystemMenuPassThrough, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeRestored, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeMaximized, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSize, WindowsMinimizeRestorePolicy.SizeRestored, true, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmShowWindow, 1, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmShowWindow, 0, false, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmActivate, WindowsMinimizeRestorePolicy.WaActive, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmActivate, WindowsMinimizeRestorePolicy.WaClickActive, false, WindowsMinimizeRestorePolicy.Action.SyncMinimizedStatePassThrough, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmActivate, (1 << 16) | WindowsMinimizeRestorePolicy.WaActive, false, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSysCommand, WindowsMinimizeRestorePolicy.ScRestore, true, WindowsMinimizeRestorePolicy.Action.RestoreIconicWindowAndHandle, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSysCommand, WindowsMinimizeRestorePolicy.ScRestore | 0x0002, true, WindowsMinimizeRestorePolicy.Action.RestoreIconicWindowAndHandle, true)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSysCommand, WindowsMinimizeRestorePolicy.ScRestore, false, WindowsMinimizeRestorePolicy.Action.None, false)]
    [InlineData(WindowsMinimizeRestorePolicy.WmSysCommand, WindowsMinimizeRestorePolicy.ScMinimize, true, WindowsMinimizeRestorePolicy.Action.None, false)]
    public void WindowsMinimizeRestorePolicy_decision_matrix_matches_win32_rules(
        uint msg,
        long wParam,
        bool isIconic,
        WindowsMinimizeRestorePolicy.Action expectedAction,
        bool expectedRepairsMenu)
    {
        var action = WindowsMinimizeRestorePolicy.Decide(msg, (nint)wParam, isIconic);
        Assert.Equal(expectedAction, action);
        Assert.Equal(expectedRepairsMenu, WindowsMinimizeRestorePolicy.RepairsSystemMenu(action));
    }

    [Theory]
    [InlineData(true, false, false, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, false, true, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, true, false, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(true, true, true, WindowsMinimizeRestorePolicy.SwRestore)]
    [InlineData(false, true, false, WindowsMinimizeRestorePolicy.SwShow)]
    [InlineData(false, true, true, WindowsMinimizeRestorePolicy.SwShowMaximized)]
    [InlineData(false, false, false, null)]
    [InlineData(false, false, true, null)]
    public void WindowsMinimizeRestorePolicy_resolve_native_show_command_matrix(
        bool isIconic,
        bool isCloaked,
        bool isZoomed,
        int? expectedCommand)
    {
        Assert.Equal(expectedCommand, WindowsMinimizeRestorePolicy.ResolveNativeShowCommand(isIconic, isCloaked, isZoomed));
        Assert.Equal(isZoomed ? WindowState.Maximized : WindowState.Normal, WindowsMinimizeRestorePolicy.ResolveRestoredWindowState(isZoomed));
    }

    [Fact]
    public void All_six_theme_overlays_and_plugin_overlay_layer_mount_and_render_without_exception()
    {
        using var session = AwTestApp.Fresh();
        var effectsState = new AwThemeEffectsState();

        var fullEffects = new ThemeEffects(
            InputGlow: new InputGlowEffect(InputGlowStyle.Orbit, ["#22D3EE", "#38BDF8", "#818CF8"], 0.85, AccelerateOnAgentWorking: true),
            AmbientGrid: new AmbientGridEffect("grid", 0.14),
            HudCorners: true,
            Glass: new GlassEffect(
                Backdrop: GlassBackdropKind.Vibrancy,
                SpecularRim: new GlassSpecularRimEffect(Enabled: true, Intensity: 0.78, PointerFollow: true),
                FrostNoiseOpacity: 0.03,
                FallbackMesh: true,
                AgentIridescentShimmer: true),
            Mascot: new MascotEffect("mascot.json", Size: 42, Tint: "#FF7A38", IdleSpeed: 0.6, WorkingSpeed: 1.6, Opacity: 0.95),
            ComposerSnow: new ComposerSnowEffect(Enabled: true, Density: 0.7, FallSpeed: 1.0, DriftHeight: 7.0, SkyHeight: 80.0, FrostIntensity: 0.8, Wind: 0.25, Opacity: 0.95));

        effectsState.SetEffects(fullEffects, "#38BDF8");
        effectsState.SetPluginOverlays(
        [
            new PluginOverlaySpec(
                "plugin.winter",
                "composer-fx",
                OverlayAnchor.ComposerAbove,
                [
                    new ParticleLayerSpec(OverlayParticleShape.Snowflake, Count: 16, Speed: 1.0f),
                    new GradientBorderLayerSpec(["#38BDF8", "#818CF8"], Thickness: 1.5f, Glow: 0.6f, Animated: true),
                    new CanvasLayerSpec(OverlayCoordinateSpace.Relative,
                    [
                        new CanvasCircleOp(0.5f, 0.5f, 12f, Fill: "#38BDF888", Stroke: "#FFFFFFAA"),
                        new CanvasRectOp(0.1f, 0.1f, 0.2f, 0.2f, Radius: 4f, Fill: "#818CF866"),
                        new CanvasLineOp(0f, 0f, 1f, 1f, Color: "#38BDF8AA", StrokeWidth: 1.2f),
                        new CanvasPathOp("M 0.1 0.2 L 0.5 0.8 L 0.9 0.2 Z", Fill: "#22D3EE44", Stroke: "#FFFFFF88"),
                        new CanvasLinearGradientRectOp(0f, 0f, 1f, 0.3f, 6f, 0f, 0f, 1f, 0f, [new OverlayGradientStop("#38BDF888", 0f), new OverlayGradientStop("#818CF800", 1f)]),
                        new CanvasRadialGlowOp(0.5f, 0.5f, 40f, "#FF7A3888"),
                    ]),
                ]),
        ]);

        var stage = new Div
        {
            Style = "position:relative;width:640px;height:360px;",
            Children =
            [
                new AwThemeAmbientGridOverlay { EffectsState = effectsState },
                new AwThemeGlassBackdrop { CornerRadius = 16, BlurSigma = 12, SheenOpacity = 0.9, EffectsState = effectsState },
                new AwThemeGlassRimOverlay { CornerRadius = 16, IntensityScale = 0.9, EffectsState = effectsState },
                new AwThemeInputGlowOverlay { IsAgentWorking = true, IsTargetFocused = true, CornerRadius = 12, EffectsState = effectsState },
                new AwThemeMascotOverlay { IsAgentWorking = true, EffectsState = effectsState },
                new AwThemeSnowOverlay { IsAgentWorking = true, CornerRadius = 12, EffectsState = effectsState },
                new AwPluginOverlayLayer { IsComposerHost = true, IsAgentWorking = true, CornerRadius = 12, EffectsState = effectsState },
            ],
        };

        using var mounted = session.MountNode(stage, new Size(720, 420));
        session.PumpFrames(5);

        var root = mounted.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-overlay", "ambient-grid"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "glass-backdrop"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "glass-rim"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "input-glow"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "mascot"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "composer-snow"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "plugin-composer"));

        // Verify dots ambient grid + reduced motion + empty reset all render cleanly
        effectsState.SetEffects(fullEffects with { AmbientGrid = new AmbientGridEffect("dots", 0.2) }, "#FF7A38");
        effectsState.SetGlassRuntime(new AwWindowGlassRuntime(false, true, true, true));
        session.PumpFrames(2);

        effectsState.Reset();
        session.PumpFrames(2);
        Assert.True(mounted.Root.FrameNumber > 0);
    }

    [Fact]
    public async Task Detached_session_host_switches_capsule_mode_and_dialogs_resolve_async()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        // 1. Detached session window host toggles normal <-> mini capsule mode and Quick Approve
        var model = new DetachedSessionWindowModel("item-1", DetachedSessionKind.ProjectAgent, "Claude", "Octopus", agentId: "claude", hasRightPanel: true);
        var approved = false;
        model.QuickApproveRequested += (_, _) => approved = true;
        model.UpdateLiveStatus(isWorking: true, isWaitingApproval: true, hasPendingApproval: true, pendingApprovalSummary: "Run dotnet test");

        var host = new DetachedSessionWindowHost
        {
            Model = model,
            SessionContent = new Div { Children = [new Text("Live Agent View")] },
            RightDrawerContent = new Div { Children = [new Text("Inspector")] },
        };
        using var mountedDetached = session.MountNode(host, new Size(960, 680));
        Assert.NotNull(FindByAttr(mountedDetached.Root.RootElement, "data-slot", "detached-normal"));

        model.ToggleMiniCapsule();
        session.PumpFrames(2);
        Assert.True(model.IsMiniCapsule);
        Assert.NotNull(FindByAttr(mountedDetached.Root.RootElement, "data-slot", "detached-capsule"));

        model.RequestQuickApprove();
        Assert.True(approved);

        model.ExpandFromCapsule();
        session.PumpFrames(2);
        Assert.True(model.IsNormalMode);
        Assert.NotNull(FindByAttr(mountedDetached.Root.RootElement, "data-slot", "detached-normal"));

        // 2. Modal dialog host mounts and resolves each core dialog kind
        var dialogs = new AwDialogCoordinator();
        using var mountedDialog = session.MountNode(new AwModalDialogHost { Coordinator = dialogs }, new Size(800, 600));

        var nameTask = dialogs.PromptNameAsync(new AwNameInputDialogRequest("Rename", "Name", "Old"), ct);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mountedDialog.Root.RootElement, "data-dialog-kind", nameof(AwDialogKind.NameInput)));
        dialogs.Complete("Renamed");
        Assert.Equal("Renamed", await nameTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        var projTask = dialogs.ShowNewProjectAsync("/code/demo", ct);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mountedDialog.Root.RootElement, "data-dialog-kind", nameof(AwDialogKind.NewProject)));
        dialogs.Complete(new AwNewProjectDialogResult("/code/demo", "demo", "local", EnableSandbox: true));
        var projResult = await projTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.NotNull(projResult);
        Assert.Equal("demo", projResult!.Name);

        var wsTask = dialogs.ShowCreateWorkspaceAsync("/code/demo", ["main", "develop"], ct);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mountedDialog.Root.RootElement, "data-dialog-kind", nameof(AwDialogKind.CreateWorkspace)));
        dialogs.Complete(new AwCreateWorkspaceDialogResult("feat/awaui", "main"));
        var wsResult = await wsTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("feat/awaui", wsResult?.BranchName);

        var sshTask = dialogs.ShowSshHostFormAsync(ct: ct);
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mountedDialog.Root.RootElement, "data-dialog-kind", nameof(AwDialogKind.SshHost)));
        dialogs.Complete(new AwSshHostDialogResult("prod", "10.0.0.5", "ubuntu", 22));
        var sshResult = await sshTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("prod", sshResult?.Alias);
    }

    [Fact]
    public void Window_placement_tracker_captures_normal_and_maximized_placement()
    {
        using var session = AwTestApp.Fresh();
        // Pre-show frameless borderless window configuration
        var framelessWindow = new Window(new WindowOptions
        {
            Title = "Frameless Test",
            Size = new Size(900, 600),
            Decorations = WindowDecorations.System,
        });
        var preShowChrome = new AwWindowChromeController();
        preShowChrome.Attach(framelessWindow, borderless: true);
        Assert.Equal(AwWindowChromeController.PreferredFramelessDecorations, framelessWindow.Decorations);
        Assert.True(preShowChrome.IsFrameless);
        Assert.NotNull(framelessWindow.NonClientHitTest);

        var exitCode = session.RunDesktop(ctx =>
        {
            var window = ctx.Lifetime.MainWindow!;
            Assert.Equal(AwWindowChromeController.PreferredFramelessDecorations, window.Decorations);
            Assert.NotNull(window.NonClientHitTest);
            Assert.NotNull(ctx.Application.ChromeController);
            Assert.True(ctx.Application.ChromeController!.IsFrameless);

            var chrome = new AwWindowChromeController(window);
            chrome.Attach(window, window.Decorations);

            window.Resize(new Size(1100, 700));
            var normal = AwWindowPlacementTracker.Capture(window, session.Settings);
            Assert.False(normal.IsMaximized);
            Assert.Equal(1100, normal.Width, precision: 0);
            Assert.Equal(700, normal.Height, precision: 0);

            window.WindowState = WindowState.Maximized;
            var maximized = AwWindowPlacementTracker.Capture(window, session.Settings);
            Assert.True(maximized.IsMaximized);
            Assert.Equal(1100, maximized.Width, precision: 0);
            Assert.Equal(700, maximized.Height, precision: 0);

            // Restoring from minimized keeps managed WindowState consistent
            window.WindowState = WindowState.Minimized;
            chrome.RestoreForeground();
            Assert.NotEqual(WindowState.Minimized, window.WindowState);
        });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Chrome_controller_configures_frameless_decorations_traffic_inset_and_caption_visibility_per_platform()
    {
        // 1. macOS ExtendClientArea: frameless, native traffic lights (>= 72px inset), no duplicate custom buttons, 0 inset in FullScreen
        var macWindow = new Window(new WindowOptions
        {
            Title = "Mac Test",
            Size = new Size(1280, 800),
            Decorations = WindowDecorations.System,
        });
        using var macChrome = new AwWindowChromeController(captionStyleOverride: WindowCaptionStyle.MacOS);
        macChrome.Attach(macWindow, borderless: true);

        Assert.Equal(WindowDecorations.ExtendClientArea, macWindow.Decorations);
        Assert.True(macChrome.IsFrameless);
        Assert.True(macChrome.LeftTrafficLightInset >= 72.0);
        Assert.False(macChrome.ShowCustomCaptionButtons);
        Assert.False(macChrome.ShowResizeGrips);
        Assert.NotNull(macWindow.NonClientHitTest);

        // macOS FullScreen clears left traffic-light inset
        macWindow.WindowState = WindowState.FullScreen;
        Assert.Equal(0.0, macChrome.LeftTrafficLightInset);

        // 2. macOS WindowDecorations.None: frameless, custom traffic lights required, 0 native inset, 8-edge grips enabled
        var macNoneWindow = new Window(new WindowOptions
        {
            Title = "Mac None Test",
            Size = new Size(960, 640),
            Decorations = WindowDecorations.None,
        });
        using var macNoneChrome = new AwWindowChromeController(captionStyleOverride: WindowCaptionStyle.MacOS);
        macNoneChrome.Attach(macNoneWindow, WindowDecorations.None);

        Assert.True(macNoneChrome.IsFrameless);
        Assert.Equal(0.0, macNoneChrome.LeftTrafficLightInset);
        Assert.True(macNoneChrome.ShowCustomCaptionButtons);
        Assert.True(macNoneChrome.ShowResizeGrips);

        // 3. Windows / Linux WindowDecorations.None: frameless, 0 left inset, custom top-right Min/Max/Close, 8-edge resize grips
        var winWindow = new Window(new WindowOptions
        {
            Title = "Win Test",
            Size = new Size(1280, 800),
            Decorations = WindowDecorations.System,
        });
        using var winChrome = new AwWindowChromeController(captionStyleOverride: WindowCaptionStyle.Windows);
        winChrome.Attach(winWindow, borderless: true);

        Assert.Equal(WindowDecorations.None, winWindow.Decorations);
        Assert.True(winChrome.IsFrameless);
        Assert.Equal(0.0, winChrome.LeftTrafficLightInset);
        Assert.True(winChrome.ShowCustomCaptionButtons);
        Assert.True(winChrome.ShowResizeGrips);

        winWindow.WindowState = WindowState.Maximized;
        Assert.False(winChrome.ShowResizeGrips);

        // 4. Detached session window uses frameless decorations + NonClientHitTest
        var detachedModel = new DetachedSessionWindowModel("det-1", DetachedSessionKind.ProjectAgent, "Claude", "Octopus", agentId: "claude");
        var detachedWindow = DetachedSessionWindowHost.CreateDetachedWindow(detachedModel, new Div());
        Assert.Equal(AwWindowChromeController.PreferredFramelessDecorations, detachedWindow.Decorations);
        Assert.NotNull(detachedWindow.NonClientHitTest);
    }

    [Fact]
    public void NonClientHitTest_handles_drag_strip_interactive_controls_and_windows_resize_borders()
    {
        // Windows / Linux borderless window: 6px 8-edge resize borders + 40px caption strip + Client body
        var winWindow = new Window(new WindowOptions
        {
            Title = "HitTest Win",
            Size = new Size(1200, 800),
            Decorations = WindowDecorations.None,
            Resizable = true,
        });
        using var winChrome = new AwWindowChromeController(captionStyleOverride: WindowCaptionStyle.Windows);
        winChrome.Attach(winWindow, WindowDecorations.None);

        Assert.Equal(WindowHitTestKind.ResizeNorthWest, winChrome.HitTest(new Point(2f, 2f)));
        Assert.Equal(WindowHitTestKind.ResizeNorthEast, winChrome.HitTest(new Point(1198f, 2f)));
        Assert.Equal(WindowHitTestKind.ResizeSouthWest, winChrome.HitTest(new Point(2f, 798f)));
        Assert.Equal(WindowHitTestKind.ResizeSouthEast, winChrome.HitTest(new Point(1198f, 798f)));
        Assert.Equal(WindowHitTestKind.ResizeNorth, winChrome.HitTest(new Point(600f, 2f)));
        Assert.Equal(WindowHitTestKind.ResizeSouth, winChrome.HitTest(new Point(600f, 798f)));
        Assert.Equal(WindowHitTestKind.ResizeWest, winChrome.HitTest(new Point(2f, 400f)));
        Assert.Equal(WindowHitTestKind.ResizeEast, winChrome.HitTest(new Point(1198f, 400f)));
        Assert.Equal(WindowHitTestKind.Caption, winChrome.HitTest(new Point(600f, 20f)));
        Assert.Equal(WindowHitTestKind.Client, winChrome.HitTest(new Point(600f, 120f)));

        // Maximized window disables edge resize borders
        winWindow.WindowState = WindowState.Maximized;
        Assert.Equal(WindowHitTestKind.Caption, winChrome.HitTest(new Point(600f, 2f)));
        Assert.Equal(WindowHitTestKind.Client, winChrome.HitTest(new Point(2f, 400f)));

        // macOS ExtendClientArea keeps native traffic-light safe zone as Client and drag strip as Caption
        var macWindow = new Window(new WindowOptions
        {
            Title = "HitTest Mac",
            Size = new Size(1200, 800),
            Decorations = WindowDecorations.ExtendClientArea,
            Resizable = true,
        });
        using var macChrome = new AwWindowChromeController(captionStyleOverride: WindowCaptionStyle.MacOS);
        macChrome.Attach(macWindow, WindowDecorations.ExtendClientArea);

        Assert.Equal(WindowHitTestKind.Client, macChrome.HitTest(new Point(20f, 20f)));
        Assert.Equal(WindowHitTestKind.Caption, macChrome.HitTest(new Point(600f, 20f)));
        Assert.Equal(WindowHitTestKind.Client, macChrome.HitTest(new Point(600f, 120f)));

        // Live mounted shell on DesktopApplicationLifetime wires NonClientHitTest for interactive vs caption regions
        using var session = AwTestApp.Fresh();
        var exitCode = session.RunDesktop(ctx =>
        {
            var window = ctx.Lifetime.MainWindow!;
            var chrome = Assert.IsType<AwWindowChromeController>(ctx.Application.ChromeController);
            Assert.NotNull(window.NonClientHitTest);

            // Empty drag space in the center workspace top 40px bar hits Caption
            Assert.Equal(WindowHitTestKind.Caption, window.NonClientHitTest!(new Point(640f, 20f)));

            // Body content below the 40px top row hits Client
            Assert.Equal(WindowHitTestKind.Client, window.NonClientHitTest!(new Point(640f, 200f)));

            // On borderless Windows/Linux, 8-edge resize grips are mounted in the shell tree
            if (window.Decorations == WindowDecorations.None)
            {
                Assert.NotNull(FindByAttr(ctx.MainHost.Root.RootElement, "data-resize-edge", nameof(WindowResizeEdge.SouthEast)));
            }
            else
            {
                Assert.True(chrome.LeftTrafficLightInset >= 72.0);
                Assert.NotNull(FindByAttr(ctx.MainHost.Root.RootElement, "data-slot", "octopus-traffic-inset"));
            }
        });
        Assert.Equal(0, exitCode);
    }

    [Fact]
    public void Shell_defaults_to_project_mode_and_renders_three_column_bot_mode_without_double_sidebar()
    {
        using var session = AwTestApp.Fresh();

        // 1. Default startup with zero projects stays in Project mode (IsBotMode == false) and shows AwNoProjectView
        var emptySidebar = new AwSidebarState();
        emptySidebar.SetDevices(
        [
            new AwDeviceEntry("local", "Local", "This machine", AwDeviceKind.Local, AwDeviceConnectionStatus.Online),
        ], activeDeviceId: "local");
        emptySidebar.SetProjects([]);

        var emptyShell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
            SidebarState = emptySidebar,
        };
        Assert.False(emptySidebar.IsBotMode);

        using (var mountedEmpty = session.MountNode(emptyShell, new Size(1280, 800)))
        {
            var root = mountedEmpty.Root.RootElement;
            Assert.NotNull(FindByAttr(root, "data-slot", "octopus-sidebar-island"));
            Assert.NotNull(FindByAttr(root, "data-slot", "octopus-sidebar-lead"));
            Assert.NotNull(FindByAttr(root, "data-slot", "octopus-account-capsule"));
            Assert.NotNull(FindByAttr(root, "data-slot", "octopus-workspace-island"));
            Assert.NotNull(FindByAttr(root, "data-slot", "no-project-view"));
            Assert.Null(FindByAttr(root, "data-slot", "bot-panel-view"));
        }

        // 2. Three-column Bot mode: AwBotPanelView ONLY in left sidebar, center has AwWorkspaceView (NO second sidebar), right has AwBotRightPanelView
        var botShell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
        };
        botShell.LayoutState.ToggleSecondarySidebar();
        botShell.SidebarState.EnterBotMode();

        using var mountedBot = session.MountNode(botShell, new Size(1280, 800));
        var botRoot = mountedBot.Root.RootElement;

        var leftSidebar = FindByAttr(botRoot, "data-slot", "octopus-primary-sidebar");
        var centerIsland = FindByAttr(botRoot, "data-slot", "octopus-workspace-island");
        var rightPanel = FindByAttr(botRoot, "data-slot", "octopus-right-panel");

        Assert.NotNull(leftSidebar);
        Assert.NotNull(centerIsland);
        Assert.NotNull(rightPanel);

        // Left sidebar owns AwBotPanelView
        Assert.NotNull(FindByAttr(leftSidebar!, "data-slot", "bot-panel-view"));

        // Center workspace owns AwWorkspaceView (BotDock) and MUST NOT contain a second AwBotPanelView (zero double-sidebar bug)
        Assert.NotNull(FindByAttr(centerIsland!, "data-slot", "octopus-workspace"));
        Assert.Null(FindByAttr(centerIsland!, "data-slot", "bot-panel-view"));

        // Right panel switches to AwBotRightPanelView in Bot mode
        Assert.NotNull(FindByAttr(rightPanel!, "data-slot", "bot-right-panel"));

        // Switching Bot sub-mode to group switches right panel to AwBotGroupRightPanelView
        botShell.SetBotSubMode("group");
        session.PumpFrames(2);
        rightPanel = FindByAttr(botRoot, "data-slot", "octopus-right-panel");
        Assert.NotNull(FindByAttr(rightPanel!, "data-slot", "bot-group-right-panel"));

        // Switching Bot sub-mode to calendar renders the live AwBotCalendarInspectorView inside calendar view
        botShell.SetBotSubMode("calendar");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(botRoot, "data-slot", "bot-calendar-inspector"));

        // Opening Settings overlay renders full-window overlay with top-40px draggable inset bar + back button
        botShell.OpenSettings("appearance");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(botRoot, "data-slot", "octopus-settings-overlay"));
        Assert.NotNull(FindByAttr(botRoot, "data-action", "titlebar-back-from-settings"));
        botShell.CloseSettings();
        session.PumpFrames(2);
        Assert.Null(FindByAttr(botRoot, "data-slot", "octopus-settings-overlay"));
    }

    [Fact]
    public void Keyboard_dispatcher_resolves_primary_shortcuts_per_os_and_escape_priority_stack()
    {
        // macOS uses Meta as primary modifier; Control is ignored
        Assert.Equal(AwShellShortcutCommand.OpenQuickJump, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyP, "p", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.OpenQuickJumpCommands, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyP, "P", KeyModifiers.Meta | KeyModifiers.Shift, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.ToggleSettings, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Comma, ",", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.ToggleLeftSidebar, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyB, "b", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.ToggleRightPanel, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyB, "B", KeyModifiers.Meta | KeyModifiers.Shift, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.ToggleRightPanel, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyB, "b", KeyModifiers.Meta | KeyModifiers.Alt, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.NewTab, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyT, "t", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.CloseActiveTab, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyW, "w", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.SplitWorkspaceRight, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Backslash, "\\", KeyModifiers.Meta, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.None, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyP, "p", KeyModifiers.Control, useMacConventions: true));

        // Windows/Linux uses Control as primary modifier; Meta is ignored
        Assert.Equal(AwShellShortcutCommand.OpenQuickJump, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyP, "p", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.OpenQuickJumpCommands, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyP, "P", KeyModifiers.Control | KeyModifiers.Shift, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.ToggleSettings, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Comma, ",", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.ToggleLeftSidebar, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyB, "b", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.ToggleRightPanel, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyB, "B", KeyModifiers.Control | KeyModifiers.Shift, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.ToggleRightPanel, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyB, "b", KeyModifiers.Control | KeyModifiers.Alt, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.NewTab, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyT, "t", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.CloseActiveTab, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyW, "w", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.SplitWorkspaceRight, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Backslash, "\\", KeyModifiers.Control, useMacConventions: false));
        Assert.Equal(AwShellShortcutCommand.None, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.KeyP, "p", KeyModifiers.Meta, useMacConventions: false));

        // Escape matches with no modifiers
        Assert.Equal(AwShellShortcutCommand.Escape, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Escape, "Escape", KeyModifiers.None, useMacConventions: true));
        Assert.Equal(AwShellShortcutCommand.Escape, AwShellKeyboardDispatcher.ResolveCommand(PhysicalKey.Escape, "Escape", KeyModifiers.None, useMacConventions: false));

        // Strict Escape overlay dismissal priority stack
        Assert.Equal(AwShellOverlayKind.BotModal, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(true, true, true, true, true, true, true, true, true)));
        Assert.Equal(AwShellOverlayKind.SignInOverlay, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(false, true, true, true, true, true, true, true, true)));
        Assert.Equal(AwShellOverlayKind.QuickJumpPalette, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(false, false, true, true, true, true, true, true, true)));
        Assert.Equal(AwShellOverlayKind.LayoutCustomizer, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(false, false, false, true, true, true, true, true, true)));
        Assert.Equal(AwShellOverlayKind.AccountMenu, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(false, false, false, false, true, true, true, true, true)));
        Assert.Equal(AwShellOverlayKind.DeviceSwitcher, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(false, false, false, false, false, true, true, true, true)));
        Assert.Equal(AwShellOverlayKind.Launcher, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(false, false, false, false, false, false, true, true, true)));
        Assert.Equal(AwShellOverlayKind.QrPairing, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(false, false, false, false, false, false, false, true, true)));
        Assert.Equal(AwShellOverlayKind.Settings, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot(false, false, false, false, false, false, false, false, true)));
        Assert.Equal(AwShellOverlayKind.None, AwShellKeyboardDispatcher.ResolveTopmostOverlay(new AwShellOverlaySnapshot()));
    }

    [Fact]
    public void Shell_global_shortcuts_and_escape_priority_work_end_to_end()
    {
        using var session = AwTestApp.Fresh();
        var shell = new OctopusAwShell { ThemeService = session.ThemeService };
        using var mounted = session.MountNode(shell, new Size(1280, 800));
        var root = mounted.Root.RootElement;

        // Primary+P opens QuickJump; Primary+Shift+P opens QuickJump in '>' command mode
        Assert.True(shell.HandleShortcut(PhysicalKey.KeyP, "p", KeyModifiers.Meta, useMacConventions: true));
        session.PumpFrames(2);
        Assert.True(shell.QuickJumpState.IsOpen);
        Assert.False(shell.QuickJumpState.IsCommandMode);
        Assert.NotNull(FindByAttr(root, "data-slot", "quick-jump-palette"));

        Assert.True(shell.HandleShortcut(PhysicalKey.KeyP, "P", KeyModifiers.Meta | KeyModifiers.Shift, useMacConventions: true));
        session.PumpFrames(2);
        Assert.True(shell.QuickJumpState.IsOpen);
        Assert.True(shell.QuickJumpState.IsCommandMode);

        // Escape closes QuickJump
        Assert.True(shell.HandleShortcut(PhysicalKey.Escape, "Escape", KeyModifiers.None, useMacConventions: true));
        session.PumpFrames(2);
        Assert.False(shell.QuickJumpState.IsOpen);

        // Primary+B toggles left sidebar; Primary+Shift+B toggles right panel
        Assert.False(shell.SidebarState.IsSidebarCollapsed);
        Assert.True(shell.HandleShortcut(PhysicalKey.KeyB, "b", KeyModifiers.Meta, useMacConventions: true));
        session.PumpFrames(2);
        Assert.True(shell.SidebarState.IsSidebarCollapsed);
        Assert.True(shell.HandleShortcut(PhysicalKey.KeyB, "b", KeyModifiers.Meta, useMacConventions: true));
        session.PumpFrames(2);
        Assert.False(shell.SidebarState.IsSidebarCollapsed);

        Assert.False(shell.LayoutState.ShowSecondarySidebar);
        Assert.True(shell.HandleShortcut(PhysicalKey.KeyB, "B", KeyModifiers.Meta | KeyModifiers.Shift, useMacConventions: true));
        session.PumpFrames(2);
        Assert.True(shell.LayoutState.ShowSecondarySidebar);
        Assert.NotNull(FindByAttr(root, "data-slot", "octopus-right-panel"));

        // Primary+T opens new tab, Primary+\ splits right, Primary+W closes active tab
        Assert.Equal(0, shell.ProjectDock!.PaneCount);
        Assert.True(shell.HandleShortcut(PhysicalKey.KeyT, "t", KeyModifiers.Meta, useMacConventions: true));
        session.PumpFrames(2);
        Assert.Equal(1, shell.ProjectDock.PaneCount);

        Assert.True(shell.HandleShortcut(PhysicalKey.Backslash, "\\", KeyModifiers.Meta, useMacConventions: true));
        session.PumpFrames(2);
        Assert.Equal(2, shell.ProjectDock.GroupCount);
        Assert.Equal(2, shell.ProjectDock.PaneCount);

        Assert.True(shell.HandleShortcut(PhysicalKey.KeyW, "w", KeyModifiers.Meta, useMacConventions: true));
        session.PumpFrames(2);
        Assert.Equal(1, shell.ProjectDock.PaneCount);

        // Primary+, toggles Settings
        Assert.True(shell.HandleShortcut(PhysicalKey.Comma, ",", KeyModifiers.Meta, useMacConventions: true));
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "octopus-settings-overlay"));

        // Verify live Esc dismissal priority order across stacked overlays
        shell.SidebarState.ToggleDeviceSwitcher();
        shell.OpenAccountMenu();
        shell.LayoutState.Open();
        shell.QuickJumpState.Open();
        shell.OpenAccountSignIn();
        shell.OpenBotModal("share-bot");
        session.PumpFrames(2);

        // 1. BotModal
        Assert.True(shell.TryDismissTopmostOverlay());
        // 2. SignInOverlay
        Assert.True(shell.TryDismissTopmostOverlay());
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "account-signin-overlay"));
        // 3. QuickJumpPalette
        Assert.True(shell.TryDismissTopmostOverlay());
        Assert.False(shell.QuickJumpState.IsOpen);
        // 4. LayoutCustomizer
        Assert.True(shell.TryDismissTopmostOverlay());
        Assert.False(shell.LayoutState.IsOpen);
        // 5. DeviceSwitcher (AccountMenu was already closed by OpenAccountSignIn)
        Assert.True(shell.TryDismissTopmostOverlay());
        Assert.False(shell.SidebarState.IsDeviceSwitcherOpen);
        // 6. Settings
        Assert.True(shell.TryDismissTopmostOverlay());
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "octopus-settings-overlay"));
        // 7. Nothing left to dismiss
        Assert.False(shell.TryDismissTopmostOverlay());
    }

    [Fact]
    public void Shell_wires_account_signin_bot_modals_marketplace_detached_windows_overlays_and_prompts()
    {
        using var session = AwTestApp.Fresh();
        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
            IsAccountSignedIn = false,
        };
        using var mounted = session.MountNode(shell, new Size(1280, 800));
        var root = mounted.Root.RootElement;

        // 1. Seasonal / Theme overlays mounted in shell root
        Assert.NotNull(FindByAttr(root, "data-overlay", "ambient-grid"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "composer-snow"));
        Assert.NotNull(FindByAttr(root, "data-overlay", "mascot"));

        // 2. AwThemeInputGlowOverlay mounted inside AwAgentComposerView
        var composer = new AwAgentComposerView { State = new AwComposerState(), EffectsState = shell.EffectsState };
        using (var mountedComposer = session.MountNode(composer, new Size(640, 240)))
        {
            Assert.NotNull(FindByAttr(mountedComposer.Root.RootElement, "data-overlay", "input-glow"));
        }

        // 3. AccountMenu -> SignIn opens AwAccountSignInOverlay
        shell.OpenAccountMenu();
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "account-menu-view"));

        shell.OpenAccountSignIn();
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "account-menu-view"));
        Assert.NotNull(FindByAttr(root, "data-slot", "account-signin-overlay"));

        shell.CloseAccountSignIn();
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "account-signin-overlay"));

        // 4. Bot modals: share-bot, import-bot, category
        shell.SidebarState.EnterBotMode();
        session.PumpFrames(2);

        shell.OpenBotModal("share-bot");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "bot-share-dialog"));

        shell.OpenBotModal("import-bot");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "bot-import-dialog"));

        shell.OpenBotModal("category");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "bot-category-dialog"));

        shell.CloseBotModal();
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "bots-modal-overlay"));

        // 5. Detached session window popout + re-dock via SidebarState.RequestPopout
        shell.SidebarState.ExitBotMode();
        var projId = shell.SidebarState.CurrentProject!.Id;
        var row = new AwSessionRowItem("pop-sess-1", projId, "Claude Detached", ProjectItemKind.Agent, AgentId: "claude");
        shell.SidebarState.AddSession(row);
        shell.SidebarState.ActivateSession(row);
        session.PumpFrames(2);

        shell.SidebarState.RequestPopout(row);
        session.PumpFrames(2);
        Assert.True(shell.DetachedWindows.IsDetached(row.Id));
        Assert.Equal(1, shell.DetachedWindows.ActiveCount);
        Assert.NotNull(FindByAttr(root, "data-slot", "detached-placeholder"));

        Assert.True(shell.ReattachSession(row.Id));
        session.PumpFrames(2);
        Assert.False(shell.DetachedWindows.IsDetached(row.Id));
        Assert.Equal(0, shell.DetachedWindows.ActiveCount);
        Assert.Null(FindByAttr(root, "data-slot", "detached-placeholder"));

        // 6. Prompts: AwCoWorkPromptView and AwStarPromptView
        shell.PresentCoWorkPrompt();
        shell.PresentStarPrompt();
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-slot", "cowork-prompt-view"));
        Assert.NotNull(FindByAttr(root, "data-slot", "star-prompt-view"));

        shell.DismissCoWorkPrompt();
        shell.DismissStarPrompt();
        session.PumpFrames(2);
        Assert.Null(FindByAttr(root, "data-slot", "cowork-prompt-view"));
        Assert.Null(FindByAttr(root, "data-slot", "star-prompt-view"));

        // 7. Sidebar Plugin Marketplace icon toggles standalone Plugin Marketplace mode (sidebar + workspace)
        shell.SidebarState.RequestPluginMarketplace();
        session.PumpFrames(2);
        Assert.True(shell.IsPluginMarketplaceMode);
        Assert.Null(FindByAttr(root, "data-slot", "octopus-settings-overlay"));
        Assert.NotNull(FindByAttr(root, "data-slot", "plugin-marketplace-sidebar"));
        Assert.NotNull(FindByAttr(root, "data-slot", "plugin-marketplace-workspace"));
        shell.SidebarState.RequestPluginMarketplace();
        session.PumpFrames(2);
        Assert.False(shell.IsPluginMarketplaceMode);
        Assert.Null(FindByAttr(root, "data-slot", "plugin-marketplace-workspace"));
    }

    [Fact]
    public void Application_lifecycle_tracks_window_placement_guards_tray_on_headless_and_disposes_cleanly()
    {
        using var session = AwTestApp.Fresh();
        session.Settings.Update(s => s.Window = new WindowSettings
        {
            X = 64,
            Y = 48,
            Width = 1140,
            Height = 740,
            IsMaximized = false,
        });

        OctopusAwApplication? capturedApp = null;
        var exitCode = session.RunDesktop(ctx =>
        {
            capturedApp = ctx.Application;
            var mainWindow = ctx.Lifetime.MainWindow!;

            // Placement tracker attached and restored saved window size
            Assert.True(ctx.Application.IsWindowPlacementTracked);
            Assert.Equal(1140, mainWindow.ClientSize.Width, precision: 0);
            Assert.Equal(740, mainWindow.ClientSize.Height, precision: 0);

            // Tray auto-attach is skipped on HeadlessPlatform, but AttachTray wires menu + foreground restore cleanly
            Assert.False(ctx.Application.IsTrayAttached);
            Assert.True(ctx.Application.AttachTray(ctx.Lifetime));
            Assert.True(ctx.Application.IsTrayAttached);
            Assert.True(ctx.Application.PlatformServices!.Tray.IsVisible);

            mainWindow.WindowState = WindowState.Minimized;
            ctx.Application.ChromeController!.RestoreForeground();
            Assert.NotEqual(WindowState.Minimized, mainWindow.WindowState);

            // Resize and verify placement capture updates settings
            mainWindow.Resize(new Size(1220, 790));
            var saved = AwWindowPlacementTracker.Capture(mainWindow, session.Settings);
            Assert.Equal(1220, saved.Width, precision: 0);
            Assert.Equal(790, saved.Height, precision: 0);
        });

        Assert.Equal(0, exitCode);
        Assert.NotNull(capturedApp);
        Assert.False(capturedApp!.IsWindowPlacementTracked);
        Assert.False(capturedApp.IsTrayAttached);
        Assert.Null(capturedApp.DetachedWindows);
        Assert.NotNull(session.Settings.Current.Window);
        Assert.Equal(1220, session.Settings.Current.Window!.Width, precision: 0);
        Assert.Equal(790, session.Settings.Current.Window!.Height, precision: 0);
    }

    [Fact]
    public void Detaching_mounted_agent_tab_creates_fresh_view_reflects_live_state_and_reattaches_cleanly()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
            StatusText = "Ready",
        };

        AwAgentGuiTabView CreateAgentView() => new()
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        var registry = new AwTabContentRegistry((_, item) =>
            new AwTabContentHandle(
                item.Id,
                item.Kind,
                CreateAgentView(),
                viewFactory: CreateAgentView));

        var project = new Project { Id = "proj-detach", Name = "Octopus", Path = session.Paths.Root };
        using var dock = new AwProjectDockController(project, registry);
        var agentItem = new ProjectItem
        {
            Id = "agent-detach-1",
            Kind = ProjectItemKind.Agent,
            Title = "Claude Session",
            AgentId = "claude",
        };
        var pane = dock.OpenItem(agentItem, activate: true);
        var initialView = Assert.IsType<AwAgentGuiTabView>(pane.Content);

        var workspaceView = new AwWorkspaceView
        {
            ProjectDock = dock,
            HasProject = true,
        };
        using var mainMounted = session.MountNode(workspaceView, new Size(1000, 680));
        Assert.True(initialView.IsMounted);
        Assert.NotNull(FindByAttr(mainMounted.Root.RootElement, "data-slot", "agent-gui-tab-view"));
        Assert.NotNull(FindByAttr(mainMounted.Root.RootElement, "data-slot", "agent-conversation-empty"));

        // Detach while the main host has NOT yet reconciled the placeholder frame:
        // DetachToWindow must return a fresh AwAgentGuiTabView so mounting into a second UIRoot never throws.
        var placeholder = new DetachedSessionPlaceholderView { SessionTitle = "Claude Session" };
        var detachedNode = dock.DetachToWindow(agentItem.Id, placeholder);
        var detachedView = Assert.IsType<AwAgentGuiTabView>(detachedNode);
        Assert.NotSame(initialView, detachedView);
        Assert.False(detachedView.IsMounted);

        var detachedModel = new DetachedSessionWindowModel(
            agentItem.Id,
            DetachedSessionKind.ProjectAgent,
            "Claude Session",
            "Octopus",
            agentId: "claude");
        var detachedHost = new DetachedSessionWindowHost
        {
            Model = detachedModel,
            SessionContent = detachedView,
        };

        using var detachedMounted = session.MountNode(detachedHost, new Size(960, 680));
        Assert.NotNull(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "detached-normal"));
        Assert.NotNull(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "agent-gui-tab-view"));
        Assert.NotNull(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "agent-conversation-empty"));

        // Pumping frames reconciles placeholder into main host and unmounts the original view instance.
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(mainMounted.Root.RootElement, "data-slot", "detached-placeholder"));
        Assert.False(initialView.IsMounted);
        Assert.True(detachedView.IsMounted);

        // Live state mutations reflect inside the detached AwAgentGuiTabView.
        state.Messages.Add(new AwTimelineMessageItem
        {
            Id = "msg-live-1",
            Kind = AwTimelineItemKind.User,
            AuthorName = "Token",
            Text = "Live detached prompt",
        });
        session.PumpFrames(2);
        Assert.Null(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "agent-conversation-empty"));
        Assert.NotNull(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "agent-timeline-view"));

        // Re-rendering DetachedSessionWindowHost (pin + capsule collapse/expand) must not throw on SessionContent.
        detachedModel.TogglePin();
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "agent-timeline-view"));

        detachedModel.ToggleMiniCapsule();
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "detached-capsule"));
        Assert.False(detachedView.IsMounted);

        detachedModel.ExpandFromCapsule();
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "detached-normal"));
        Assert.NotNull(FindByAttr(detachedMounted.Root.RootElement, "data-slot", "agent-timeline-view"));
        Assert.True(detachedView.IsMounted);

        // Reattach back into the main dock even while detachedView is still mounted in detachedMounted:
        // ReattachFromWindow prefers CreateView(), updates WarmDocking, and main host mounts cleanly.
        dock.ReattachFromWindow(agentItem.Id, detachedView);
        var restoredView = Assert.IsType<AwAgentGuiTabView>(pane.Content);
        Assert.NotSame(detachedView, restoredView);
        Assert.True(dock.WarmDocking.TryGetWarm(agentItem.Id, out var warmNode));
        Assert.Same(restoredView, warmNode);

        session.PumpFrames(2);
        Assert.Null(FindByAttr(mainMounted.Root.RootElement, "data-slot", "detached-placeholder"));
        Assert.NotNull(FindByAttr(mainMounted.Root.RootElement, "data-slot", "agent-gui-tab-view"));
        Assert.NotNull(FindByAttr(mainMounted.Root.RootElement, "data-slot", "agent-timeline-view"));
        Assert.True(restoredView.IsMounted);
    }

    [Fact]
    public void DetachedSessionWindowManager_shows_reattaches_and_closes_real_window_with_viewFactory()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        AwAgentGuiTabView CreateFactoryView() => new()
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        var registry = new AwTabContentRegistry((_, item) =>
            new AwTabContentHandle(item.Id, item.Kind, CreateFactoryView(), viewFactory: CreateFactoryView));

        var project = new Project { Id = "proj-win-factory", Name = "Octopus", Path = session.Paths.Root };
        using var dock = new AwProjectDockController(project, registry);
        var agentItem = new ProjectItem { Id = "agent-with-factory", Kind = ProjectItemKind.Agent, Title = "Claude", AgentId = "claude" };
        dock.OpenItem(agentItem, activate: true);

        var application = new OctopusAwApplication(
            settings: session.Settings,
            platform: session.Platform,
            shellFactory: _ => new AwWorkspaceView
            {
                ProjectDock = dock,
                HasProject = true,
            },
            shutdownMode: ShutdownMode.OnExplicitShutdown);

        Exception? captured = null;
        var verified = false;
        var started = false;

        using var builder = AwAppBuilder.Create()
            .UsePlatform(session.Platform)
            .UseRenderer(session.Renderer)
            .UseTextEngine(session.TextEngine)
            .UseShutdownMode(ShutdownMode.OnExplicitShutdown)
            .ConfigureHost(host =>
            {
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                if (started)
                {
                    return;
                }

                started = true;
                session.Platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        session.PumpFrames(2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var mainWindow = desktop.MainWindow!;
                        var manager = application.DetachedWindows!;

                        var initialView = Assert.IsType<AwAgentGuiTabView>(dock.Panes[agentItem.Id].Content);
                        Assert.True(initialView.IsMounted);

                        // 1. Detach tab WITH viewFactory -> real Window.Show() succeeds immediately with zero InvalidOperationException.
                        var model1 = new DetachedSessionWindowModel(agentItem.Id, DetachedSessionKind.ProjectAgent, "Claude", "Octopus", "claude");
                        Assert.True(manager.Detach(
                            model1,
                            placeholder => dock.DetachToWindow(agentItem.Id, placeholder),
                            content => dock.ReattachFromWindow(agentItem.Id, content),
                            owner: mainWindow));

                        var detachedWin1 = manager.FindWindow(agentItem.Id);
                        Assert.NotNull(detachedWin1);
                        Assert.True(detachedWin1!.IsShown);
                        session.PumpFrames(2);
                        Assert.NotNull(FindByAttr(detachedWin1.Host!.Root.RootElement, "data-slot", "agent-gui-tab-view"));
                        Assert.NotNull(FindByAttr(mainWindow.Host!.Root.RootElement, "data-slot", "detached-placeholder"));

                        // Programmatic Reattach() while shown must close cleanly without throwing on Window.Content.
                        Assert.True(manager.Reattach(agentItem.Id));
                        session.PumpFrames(2);
                        Assert.True(detachedWin1.IsClosed);
                        Assert.False(manager.IsDetached(agentItem.Id));
                        Assert.Null(FindByAttr(mainWindow.Host.Root.RootElement, "data-slot", "detached-placeholder"));
                        Assert.NotNull(FindByAttr(mainWindow.Host.Root.RootElement, "data-slot", "agent-gui-tab-view"));

                        // 2. Detach a second time and close the standalone window directly (Window.Closed -> CompleteReattach).
                        var model2 = new DetachedSessionWindowModel(agentItem.Id, DetachedSessionKind.ProjectAgent, "Claude", "Octopus", "claude");
                        Assert.True(manager.Detach(
                            model2,
                            placeholder => dock.DetachToWindow(agentItem.Id, placeholder),
                            content => dock.ReattachFromWindow(agentItem.Id, content),
                            owner: mainWindow));

                        var detachedWin2 = manager.FindWindow(agentItem.Id);
                        Assert.NotNull(detachedWin2);
                        Assert.True(detachedWin2!.IsShown);
                        session.PumpFrames(2);

                        detachedWin2.Close();
                        session.PumpFrames(2);
                        Assert.False(manager.IsDetached(agentItem.Id));
                        Assert.Null(FindByAttr(mainWindow.Host.Root.RootElement, "data-slot", "detached-placeholder"));
                        Assert.NotNull(FindByAttr(mainWindow.Host.Root.RootElement, "data-slot", "agent-gui-tab-view"));

                        verified = true;
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        application.Lifetime?.Shutdown(0);
                    }
                });
            });

        var exitCode = builder.RunApplication(application);
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.Equal(0, exitCode);
        Assert.True(verified);
    }

    [Fact]
    public void DetachedSessionWindowManager_guards_mounted_component_fallback_without_viewFactory()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "codex",
            AgentName = "Codex",
            WorkingDirectory = session.Paths.Root,
        };

        var registry = new AwTabContentRegistry((_, item) =>
            new AwTabContentHandle(
                item.Id,
                item.Kind,
                new AwAgentGuiTabView
                {
                    State = state,
                    MarkdownServices = AwMarkdownServicesFactory.Shared,
                }));

        var project = new Project { Id = "proj-win-fallback", Name = "Octopus", Path = session.Paths.Root };
        using var dock = new AwProjectDockController(project, registry);
        var agentItem = new ProjectItem { Id = "agent-no-factory", Kind = ProjectItemKind.Agent, Title = "Codex", AgentId = "codex" };
        dock.OpenItem(agentItem, activate: true);

        var application = new OctopusAwApplication(
            settings: session.Settings,
            platform: session.Platform,
            shellFactory: _ => new AwWorkspaceView
            {
                ProjectDock = dock,
                HasProject = true,
            },
            shutdownMode: ShutdownMode.OnExplicitShutdown);

        Exception? captured = null;
        var verified = false;
        var started = false;

        using var builder = AwAppBuilder.Create()
            .UsePlatform(session.Platform)
            .UseRenderer(session.Renderer)
            .UseTextEngine(session.TextEngine)
            .UseShutdownMode(ShutdownMode.OnExplicitShutdown)
            .ConfigureHost(host =>
            {
                host.Root.UseArcFonts();
                application.ThemeService?.Attach(host.Root);

                if (started)
                {
                    return;
                }

                started = true;
                session.Platform.Dispatcher.Post(() =>
                {
                    try
                    {
                        session.PumpFrames(2);
                        var desktop = Assert.IsType<DesktopApplicationLifetime>(application.Lifetime);
                        var mainWindow = desktop.MainWindow!;
                        var manager = application.DetachedWindows!;

                        // Without viewFactory, DetachToWindow returns the exact AwAgentGuiTabView instance
                        // that is STILL mounted in mainWindow's UIRoot.
                        var fallbackView = Assert.IsType<AwAgentGuiTabView>(dock.Panes[agentItem.Id].Content);
                        Assert.True(fallbackView.IsMounted);

                        var model = new DetachedSessionWindowModel(agentItem.Id, DetachedSessionKind.ProjectAgent, "Codex", "Octopus", "codex");
                        Assert.True(manager.Detach(
                            model,
                            placeholder => dock.DetachToWindow(agentItem.Id, placeholder),
                            content => dock.ReattachFromWindow(agentItem.Id, content),
                            owner: mainWindow));

                        session.PumpFrames(3);
                        var detachedWin = manager.FindWindow(agentItem.Id);
                        Assert.NotNull(detachedWin);
                        Assert.True(detachedWin!.IsShown);
                        Assert.True(fallbackView.IsMounted);
                        Assert.Same(detachedWin.Host!.Root, fallbackView.Root);
                        Assert.NotNull(FindByAttr(detachedWin.Host.Root.RootElement, "data-slot", "agent-gui-tab-view"));
                        Assert.NotNull(FindByAttr(mainWindow.Host!.Root.RootElement, "data-slot", "detached-placeholder"));

                        // Closing the standalone window directly must unmount fallbackView before re-docking into mainWindow.
                        detachedWin.Close();
                        session.PumpFrames(3);
                        Assert.False(manager.IsDetached(agentItem.Id));
                        Assert.Null(FindByAttr(mainWindow.Host.Root.RootElement, "data-slot", "detached-placeholder"));
                        Assert.NotNull(FindByAttr(mainWindow.Host.Root.RootElement, "data-slot", "agent-gui-tab-view"));
                        Assert.True(fallbackView.IsMounted);
                        Assert.Same(mainWindow.Host.Root, fallbackView.Root);

                        verified = true;
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        application.Lifetime?.Shutdown(0);
                    }
                });
            });

        var exitCode = builder.RunApplication(application);
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }

        Assert.Equal(0, exitCode);
        Assert.True(verified);
    }

    [Fact]
    public void BotDockController_open_chat_and_home_file_tabs_preserve_workdir_session_id_and_file_path()
    {
        var captured = new List<ProjectItem>();
        var registry = new AwTabContentRegistry((_, item) =>
        {
            captured.Add(item);
            return new AwTabContentHandle(item.Id, item.Kind, new Div { Children = [new Text(item.Title)] });
        });

        using var botDock = new AwBotDockController("bot-ops", "Ops Bot", "/bots/ops", registry);

        var chatPane = botDock.OpenChatTab(
            "chat-1",
            "Home Chat",
            agentId: "codex",
            activate: true,
            workingDirectory: "/work/repo",
            acpSessionId: "acp-sess-42");
        Assert.Equal("chat-1", chatPane.Id);
        var chatItem = Assert.Single(captured);
        Assert.Equal(ProjectItemKind.Agent, chatItem.Kind);
        Assert.Equal("codex", chatItem.AgentId);
        Assert.Equal("/work/repo", chatItem.WorkingDirectory);
        Assert.Equal("acp-sess-42", chatItem.AcpSessionId);

        // Backwards-compatible defaults fall back to the bot home path and null ACP session id
        botDock.OpenChatTab("chat-default", "Default Chat");
        var defaultChatItem = captured[^1];
        Assert.Equal("/bots/ops", defaultChatItem.WorkingDirectory);
        Assert.Null(defaultChatItem.AcpSessionId);

        // OpenHomeFileTab preserves an explicit FilePath and deduplicates on reopen
        var filePane = botDock.OpenHomeFileTab(
            "bot-file-soul",
            "SOUL.md",
            activate: true,
            filePath: "/bots/ops/custom/SOUL.md");
        var fileItem = captured[^1];
        Assert.Equal(ProjectItemKind.File, fileItem.Kind);
        Assert.Equal("SOUL.md", fileItem.Title);
        Assert.Equal("/bots/ops/custom/SOUL.md", fileItem.FilePath);

        var reopenedFilePane = botDock.OpenHomeFileTab(
            "bot-file-soul",
            "SOUL.md",
            activate: true,
            filePath: "/bots/ops/custom/SOUL.md");
        Assert.Same(filePane, reopenedFilePane);
        Assert.Equal(3, botDock.PaneCount);

        // Backwards-compatible default combines backing bot home path with fileName
        botDock.OpenHomeFileTab("bot-file-memory", "MEMORY.md");
        var memoryItem = captured[^1];
        Assert.Equal(Path.Combine("/bots/ops", "MEMORY.md"), memoryItem.FilePath);
        Assert.Equal(4, botDock.PaneCount);
    }

    [Theory]
    [InlineData(20.0, 200.0, 400.0, 400.0, false, DockDropZone.Left)]
    [InlineData(380.0, 200.0, 400.0, 400.0, false, DockDropZone.Right)]
    [InlineData(200.0, 40.0, 400.0, 400.0, false, DockDropZone.Top)]
    [InlineData(200.0, 360.0, 400.0, 400.0, false, DockDropZone.Bottom)]
    [InlineData(200.0, 200.0, 400.0, 400.0, false, DockDropZone.Center)]
    [InlineData(20.0, 200.0, 400.0, 400.0, true, null)]
    [InlineData(200.0, 200.0, 400.0, 400.0, true, null)]
    [InlineData(-5.0, 200.0, 400.0, 400.0, false, null)]
    [InlineData(200.0, 200.0, 0.0, 400.0, false, null)]
    public void DockLayoutView_ComputeBodyDropZone_classifies_edges_center_and_suppresses_self_single_pane(
        double localX,
        double localY,
        double width,
        double height,
        bool isSelfSinglePane,
        DockDropZone? expected)
    {
        var actual = AwDockLayoutView.ComputeBodyDropZone(localX, localY, width, height, isSelfSinglePane);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void DockLayoutView_TryReorderOrDockTab_reorders_within_group_and_moves_across_split_groups()
    {
        var paneA = new DockPane("a", "Tab A", new Div()) { CanMove = true };
        var paneB = new DockPane("b", "Tab B", new Div()) { CanMove = true };
        var paneC = new DockPane("c", "Tab C", new Div()) { CanMove = true };
        var pinned = new DockPane("pinned", "Pinned", new Div()) { CanMove = false };

        var group1 = new DockGroup(DockGroupKind.Document, paneA, paneB, paneC);
        var workspace = new DockWorkspace
        {
            Root = new DockDocumentArea(group1),
        };
        var view = new AwDockLayoutView { Workspace = workspace };

        // Same-group forward move: dropping A at gap index 2 (after B) places A directly after B -> [B, A, C]
        Assert.True(view.TryReorderOrDockTab(paneA, group1, insertIndex: 2));
        Assert.Equal(["b", "a", "c"], group1.Panes.Select(static p => p.Id).ToArray());
        Assert.Same(paneA, workspace.ActivePane);

        // Same-group backward move: dropping C at gap index 0 places C first -> [C, B, A]
        Assert.True(view.TryReorderOrDockTab(paneC, group1, insertIndex: 0));
        Assert.Equal(["c", "b", "a"], group1.Panes.Select(static p => p.Id).ToArray());
        Assert.Same(paneC, workspace.ActivePane);

        // Dropping a tab onto its own adjacent slot is a clean no-op
        Assert.False(view.TryReorderOrDockTab(paneC, group1, insertIndex: 0));
        Assert.False(view.TryReorderOrDockTab(paneC, group1, insertIndex: 1));

        // Non-movable panes are rejected
        group1.AddPane(pinned, activate: false);
        Assert.False(view.TryReorderOrDockTab(pinned, group1, insertIndex: 0));
        group1.RemovePane(pinned);

        // Split paneA out to a second group, then move paneB into group2 at index 0
        Assert.True(view.TrySplitDockTab(paneA, group1, DockDropZone.Right));
        var groups = workspace.AllGroups().ToList();
        Assert.Equal(2, groups.Count);
        var leftGroup = groups.Single(g => g.FindPane("c") is not null);
        var rightGroup = groups.Single(g => g.FindPane("a") is not null);

        Assert.True(view.TryReorderOrDockTab(paneB, rightGroup, insertIndex: 0));
        Assert.Equal(["c"], leftGroup.Panes.Select(static p => p.Id).ToArray());
        Assert.Equal(["b", "a"], rightGroup.Panes.Select(static p => p.Id).ToArray());
        Assert.Same(paneB, workspace.ActivePane);

        // Moving the last remaining pane out of leftGroup into rightGroup collapses leftGroup cleanly
        Assert.True(view.TryReorderOrDockTab(paneC, rightGroup, insertIndex: null));
        Assert.Single(workspace.AllGroups());
        Assert.Equal(["b", "a", "c"], rightGroup.Panes.Select(static p => p.Id).ToArray());
        Assert.Same(paneC, workspace.ActivePane);
    }

    [Fact]
    public void DockLayoutView_TrySplitDockTab_splits_horizontally_vertically_and_rejects_self_single_pane_split()
    {
        var paneA = new DockPane("a", "Tab A", new Div()) { CanMove = true };
        var paneB = new DockPane("b", "Tab B", new Div()) { CanMove = true };
        var paneC = new DockPane("c", "Tab C", new Div()) { CanMove = true };

        var singleGroup = new DockGroup(DockGroupKind.Document, paneA);
        var workspace = new DockWorkspace
        {
            Root = new DockDocumentArea(singleGroup),
        };
        var view = new AwDockLayoutView { Workspace = workspace };

        // Single-pane group cannot be split onto itself
        Assert.False(view.TrySplitDockTab(paneA, singleGroup, DockDropZone.Right));
        Assert.False(view.TrySplitDockTab(paneA, singleGroup, DockDropZone.Bottom));
        Assert.Single(workspace.AllGroups());

        // Add panes B and C, then split horizontally (Right) and verify orientation + order
        singleGroup.AddPane(paneB, activate: false);
        singleGroup.AddPane(paneC, activate: false);

        Assert.True(view.TrySplitDockTab(paneB, singleGroup, DockDropZone.Right));
        var hSplit = Assert.IsType<DockSplit>(workspace.DocumentArea?.Root);
        Assert.Equal(DockOrientation.Horizontal, hSplit.Orientation);
        Assert.Equal(2, workspace.AllGroups().Count());
        Assert.Same(paneB, workspace.ActivePane);

        // Split paneC to the Left of paneB's group -> horizontal split with 3 groups
        var rightGroup = workspace.FindGroupContaining(paneB)!;
        Assert.True(view.TrySplitDockTab(paneC, rightGroup, DockDropZone.Left));
        Assert.Equal(3, workspace.AllGroups().Count());
        Assert.Same(paneC, workspace.ActivePane);

        // Split paneC to the Bottom of paneA's group -> creates a nested vertical DockSplit
        var leftGroup = workspace.FindGroupContaining(paneA)!;
        Assert.True(view.TrySplitDockTab(paneC, leftGroup, DockDropZone.Bottom));
        Assert.Same(paneC, workspace.ActivePane);
        var verticalSplit = Assert.IsType<DockSplit>(leftGroup.Parent);
        Assert.Equal(DockOrientation.Vertical, verticalSplit.Orientation);
        Assert.Same(leftGroup, verticalSplit.Children[0]);
        Assert.Same(workspace.FindGroupContaining(paneC), verticalSplit.Children[1]);

        // Split paneC to the Top of paneB's group -> vertical split placing paneC above paneB
        Assert.True(view.TrySplitDockTab(paneC, rightGroup, DockDropZone.Top));
        var topSplit = Assert.IsType<DockSplit>(rightGroup.Parent);
        Assert.Equal(DockOrientation.Vertical, topSplit.Orientation);
        Assert.Same(workspace.FindGroupContaining(paneC), topSplit.Children[0]);
        Assert.Same(rightGroup, topSplit.Children[1]);

        // Center is not a split zone
        Assert.False(view.TrySplitDockTab(paneC, rightGroup, DockDropZone.Center));
    }

    [Fact]
    public void DockLayoutView_pointer_drag_shows_ghost_and_drop_overlays_and_commits_split_or_cancels_on_escape()
    {
        using var session = AwTestApp.Fresh();

        var paneA = new DockPane("a", "Alpha", new Div { Children = [new Text("Alpha Body")] }) { CanMove = true };
        var paneB = new DockPane("b", "Beta", new Div { Children = [new Text("Beta Body")] }) { CanMove = true };
        var group = new DockGroup(DockGroupKind.Document, paneA, paneB);
        var workspace = new DockWorkspace
        {
            Root = new DockDocumentArea(group),
        };
        workspace.ActivatePane(paneA);

        var dockView = new AwDockLayoutView { Workspace = workspace };
        using var mounted = session.MountNode(dockView, new Size(800, 500));
        session.PumpFrames(2);

        var root = mounted.Root.RootElement;
        var tabA = FindByAttr(root, "data-pane-id", "a");
        var tabB = FindByAttr(root, "data-pane-id", "b");
        var bodyEl = FindByAttr(root, "data-slot", "octopus-dock-body");
        Assert.NotNull(tabA);
        Assert.NotNull(tabB);
        Assert.NotNull(bodyEl);

        var tabARect = tabA!.GetBoundingRect();
        var tabBRect = tabB!.GetBoundingRect();
        var bodyRect = bodyEl!.GetBoundingRect();

        var startPt = new Point((float)(tabARect.X + (tabARect.Width * 0.5)), (float)(tabARect.Y + (tabARect.Height * 0.5)));

        // Press and move <= 6px does not activate drag
        var down1 = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            startPt,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var smallMove = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            new Point(startPt.X + 4f, startPt.Y),
            PointerButtons.None,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        mounted.Window.SendPointer(in down1);
        mounted.Window.SendPointer(in smallMove);
        session.PumpFrames(1);
        Assert.False(dockView.IsDraggingTab);
        Assert.Null(FindByAttr(root, "data-slot", "dock-drag-ghost"));

        // Move > 6px over tab B's right half -> enters drag, shows ghost pill and strip insertion line
        var overTabBRight = new Point((float)(tabBRect.Right - 4.0), (float)(tabBRect.Y + (tabBRect.Height * 0.5)));
        var moveStrip = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            overTabBRight,
            PointerButtons.None,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(30));
        mounted.Window.SendPointer(in moveStrip);
        session.PumpFrames(2);
        Assert.True(dockView.IsDraggingTab);
        Assert.NotNull(FindByAttr(root, "data-slot", "dock-drag-ghost"));
        Assert.NotNull(FindByAttr(root, "data-slot", "dock-tab-drop-line"));

        // Move over right edge of body -> shows translucent right drop preview overlay
        var overBodyRight = new Point((float)(bodyRect.Right - 20.0), (float)(bodyRect.Y + (bodyRect.Height * 0.5)));
        var moveBodyRight = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 1,
            overBodyRight,
            PointerButtons.None,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(40));
        mounted.Window.SendPointer(in moveBodyRight);
        session.PumpFrames(2);
        var preview = FindByAttr(root, "data-slot", "dock-drop-preview");
        Assert.NotNull(preview);
        Assert.Equal("right", preview!.GetAttribute("data-drop-zone"));

        // Escape cancels drag cleanly without mutating layout
        mounted.Window.TypeKey(PhysicalKey.Escape, KeyModifiers.None);
        session.PumpFrames(2);
        Assert.False(dockView.IsDraggingTab);
        Assert.Null(FindByAttr(root, "data-slot", "dock-drag-ghost"));
        Assert.Null(FindByAttr(root, "data-slot", "dock-drop-preview"));
        Assert.Single(workspace.AllGroups());
        Assert.Equal(["a", "b"], group.Panes.Select(static p => p.Id).ToArray());

        // Drag tab A over tab B's right half and release -> reorders tabs to [b, a]
        var downReorder = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 2,
            startPt,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(45));
        var moveReorder = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 2,
            overTabBRight,
            PointerButtons.None,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(47));
        var upReorder = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 2,
            overTabBRight,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(49));
        mounted.Window.SendPointer(in downReorder);
        mounted.Window.SendPointer(in moveReorder);
        session.PumpFrames(2);
        Assert.True(dockView.IsDraggingTab);
        Assert.NotNull(FindByAttr(root, "data-slot", "dock-tab-drop-line"));
        mounted.Window.SendPointer(in upReorder);
        session.PumpFrames(2);
        Assert.False(dockView.IsDraggingTab);
        Assert.Equal(["b", "a"], group.Panes.Select(static p => p.Id).ToArray());
        Assert.Same(paneA, workspace.ActivePane);

        // Normal click on tab B (<= 6px travel) still activates paneB without initiating drag
        var updatedTabB = FindByAttr(root, "data-pane-id", "b")!;
        var updatedTabBRect = updatedTabB.GetBoundingRect();
        var clickTabB = new Point((float)(updatedTabBRect.X + 8.0), (float)(updatedTabBRect.Y + (updatedTabBRect.Height * 0.5)));
        var clickDown = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 3,
            clickTabB,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(50));
        var clickUp = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 3,
            clickTabB,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(52));
        mounted.Window.SendPointer(in clickDown);
        mounted.Window.SendPointer(in clickUp);
        session.PumpFrames(2);
        Assert.False(dockView.IsDraggingTab);
        Assert.Same(paneB, workspace.ActivePane);

        // Drag tab A and release on right edge -> splits into 2 groups
        var updatedTabA = FindByAttr(root, "data-pane-id", "a")!;
        var updatedTabARect = updatedTabA.GetBoundingRect();
        var startPtA = new Point((float)(updatedTabARect.X + 8.0), (float)(updatedTabARect.Y + (updatedTabARect.Height * 0.5)));
        var down2 = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 4,
            startPtA,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(55));
        var moveBodyRight2 = new RawPointerEvent(
            RawPointerEventType.Move,
            PointerType.Mouse,
            pointerId: 4,
            overBodyRight,
            PointerButtons.None,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(60));
        var up2 = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 4,
            overBodyRight,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(70));
        mounted.Window.SendPointer(in down2);
        mounted.Window.SendPointer(in moveBodyRight2);
        session.PumpFrames(2);
        Assert.True(dockView.IsDraggingTab);
        mounted.Window.SendPointer(in up2);
        session.PumpFrames(2);

        Assert.False(dockView.IsDraggingTab);
        Assert.Equal(2, workspace.AllGroups().Count());
        Assert.Same(paneA, workspace.ActivePane);
    }

    [Fact]
    public void Shell_isolates_bot_docks_per_bot_id_when_switching_bots()
    {
        using var session = AwTestApp.Fresh();
        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
        };
        shell.SidebarState.EnterBotMode();

        using var mounted = session.MountNode(shell, new Size(1280, 800));
        session.PumpFrames(2);

        var dockAlpha = shell.GetBotDock("bot-alpha");
        var dockBeta = shell.GetBotDock("bot-beta");
        Assert.NotNull(dockAlpha);
        Assert.NotNull(dockBeta);
        Assert.NotSame(dockAlpha, dockBeta);
        Assert.NotSame(dockAlpha!.Workspace, dockBeta!.Workspace);
        Assert.Same(dockAlpha, shell.GetBotDock("bot-alpha"));

        dockAlpha.OpenChatTab("alpha-chat-1", "Alpha Chat", activate: true);
        dockAlpha.OpenHomeFileTab("alpha-soul", "SOUL.md", activate: false);
        dockBeta.OpenChatTab("beta-chat-1", "Beta Chat", activate: true);

        Assert.Equal(2, dockAlpha.PaneCount);
        Assert.Equal(1, dockBeta.PaneCount);
        Assert.False(dockAlpha.Panes.ContainsKey("beta-chat-1"));
        Assert.False(dockBeta.Panes.ContainsKey("alpha-chat-1"));

        var root = mounted.Root.RootElement;
        shell.SelectBot("bot-alpha");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-pane-id", "alpha-chat-1"));
        Assert.Null(FindByAttr(root, "data-pane-id", "beta-chat-1"));

        shell.SelectBot("bot-beta");
        session.PumpFrames(2);
        Assert.NotNull(FindByAttr(root, "data-pane-id", "beta-chat-1"));
        Assert.Null(FindByAttr(root, "data-pane-id", "alpha-chat-1"));
    }

    [Fact]
    public void WorkspaceView_empty_bot_mode_distinguishes_existing_bot_chat_from_first_bot_onboarding()
    {
        using var session = AwTestApp.Fresh();
        var registry = new AwTabContentRegistry();
        var botDock = new AwBotDockController("bot-1", "小李", "/tmp/bot-1", registry);

        var withBots = new AwWorkspaceView
        {
            BotDock = botDock,
            IsBotMode = true,
            HasBots = true,
            SelectedBotName = "小李",
        };
        using (var mounted = session.MountNode(withBots, new Size(900, 600)))
        {
            session.PumpFrames(2);
            var root = mounted.Root.RootElement;
            Assert.NotNull(FindByAttr(root, "data-slot", "bot-workspace-empty-chat"));
            Assert.Null(FindByAttr(root, "data-slot", "bot-workspace-empty-first"));
        }

        var withoutBots = new AwWorkspaceView
        {
            BotDock = botDock,
            IsBotMode = true,
            HasBots = false,
            SelectedBotName = null,
        };
        using (var mountedEmpty = session.MountNode(withoutBots, new Size(900, 600)))
        {
            session.PumpFrames(2);
            var root = mountedEmpty.Root.RootElement;
            Assert.NotNull(FindByAttr(root, "data-slot", "bot-workspace-empty-first"));
            Assert.Null(FindByAttr(root, "data-slot", "bot-workspace-empty-chat"));
        }
    }

    [Fact]
    public void Shell_entering_bot_mode_with_zero_bots_renders_first_bot_onboarding()
    {
        using var session = AwTestApp.Fresh();
        var shell = new OctopusAwShell
        {
            ThemeService = session.ThemeService,
        };

        using var mounted = session.MountNode(shell, new Size(1280, 800));
        session.PumpFrames(2);

        shell.SidebarState.EnterBotMode();
        session.PumpFrames(3);

        var root = mounted.Root.RootElement;
        Assert.NotNull(FindByAttr(root, "data-slot", "bot-workspace-empty-first"));
    }

    [Fact]
    public void DockLayoutView_keeps_recently_active_tabs_warm_mounted_without_unmounting_on_switch()
    {
        using var session = AwTestApp.Fresh();

        var viewA = new MountCountingProbeComponent("probe-a");
        var viewB = new MountCountingProbeComponent("probe-b");
        var paneA = new DockPane("a", "Session A", viewA) { CanMove = true };
        var paneB = new DockPane("b", "Session B", viewB) { CanMove = true };
        var group = new DockGroup(DockGroupKind.Document, paneA, paneB);
        var workspace = new DockWorkspace
        {
            Root = new DockDocumentArea(group),
        };
        workspace.ActivatePane(paneA);

        var dockView = new AwDockLayoutView { Workspace = workspace };
        using var mounted = session.MountNode(dockView, new Size(800, 500));
        session.PumpFrames(2);

        Assert.Equal(1, viewA.MountCount);
        Assert.Equal(0, viewA.UnmountCount);
        Assert.Equal(0, viewB.MountCount);

        // Switch A -> B -> A -> B -> A: each visited tab mounts ONCE and stays warm (0 unmounts)
        workspace.ActivatePane(paneB);
        session.PumpFrames(2);
        Assert.Equal(1, viewA.MountCount);
        Assert.Equal(0, viewA.UnmountCount);
        Assert.Equal(1, viewB.MountCount);
        Assert.Equal(0, viewB.UnmountCount);

        var root = mounted.Root.RootElement;
        var hostA = FindPaneHost(root, "a");
        var hostB = FindPaneHost(root, "b");
        Assert.NotNull(hostA);
        Assert.NotNull(hostB);
        Assert.Equal("false", hostA!.GetAttribute("data-active"));
        Assert.Equal("true", hostB!.GetAttribute("data-active"));

        workspace.ActivatePane(paneA);
        session.PumpFrames(2);
        workspace.ActivatePane(paneB);
        session.PumpFrames(2);
        workspace.ActivatePane(paneA);
        session.PumpFrames(2);

        Assert.Equal(1, viewA.MountCount);
        Assert.Equal(0, viewA.UnmountCount);
        Assert.Equal(1, viewB.MountCount);
        Assert.Equal(0, viewB.UnmountCount);

        // Moving paneB to a right split cleanly prunes it from group 1 so there is no duplicate mount error
        Assert.True(dockView.TrySplitDockTab(paneB, group, DockDropZone.Right));
        session.PumpFrames(2);
        Assert.Equal(2, workspace.AllGroups().Count());
    }

    private static Element? FindPaneHost(Element root, string paneId)
    {
        if (string.Equals(root.GetAttribute("data-slot"), "octopus-dock-pane-host", StringComparison.Ordinal)
            && string.Equals(root.GetAttribute("data-pane-id"), paneId, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindPaneHost(child, paneId) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class MountCountingProbeComponent(string id) : Component
    {
        public int MountCount { get; private set; }

        public int UnmountCount { get; private set; }

        protected override void OnMount() => MountCount++;

        protected override void OnUnmount() => UnmountCount++;

        protected override Node Build() => new Div
        {
            Attributes = { ["data-probe-id"] = id },
            Children = [new Text(id)],
        };
    }

    private static Element? FindByAttr(Element root, string name, string expected)
    {
        if (string.Equals(root.GetAttribute(name), expected, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, name, expected) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}
