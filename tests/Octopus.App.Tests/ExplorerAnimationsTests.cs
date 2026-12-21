using AwA.Arc;
using AwAUI;
using AwAUI.UI;
using Octopus.App.Common;
using Octopus.App.Explorer;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Git;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ExplorerAnimationsTests
{
    [Fact]
    public void AwExplorerTabStrip_renders_all_tabs_expands_only_active_label_and_preserves_data_slots()
    {
        using var session = AwTestApp.Fresh();

        var state = CreatePopulatedExplorerState();
        var trailingRendered = false;
        var dragStarted = false;
        var doubleClicked = false;

        var trailingBtn = new Div
        {
            Attributes = { ["data-slot"] = "explorer-panel-toggle-trailing" },
            OnClick = _ => trailingRendered = true,
            Children = { new Text("Toggle") },
        };

        var view = new AwExplorerPanelView
        {
            State = state,
            TopBarTrailing = trailingBtn,
            OnTopBarDragStart = () => dragStarted = true,
            OnTopBarDoubleClick = () => doubleClicked = true,
        };

        using var handle = session.MountNode(view, new Size(420, 720));
        var root = handle.Root.RootElement;

        // Verify all required data-slot hooks are preserved.
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-panel-view"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-bar"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-strip"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-indicator"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-files"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-git"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-git-count"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-sessions"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-collab"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-schedules"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-tab-tunnels"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-content-stage"));
        Assert.NotNull(FindByAttribute(root, "data-slot", "explorer-panel-toggle-trailing"));
        Assert.False(trailingRendered);
        Assert.False(dragStarted);
        Assert.False(doubleClicked);

        // Only the active tab label is expanded while inactive tabs stay icon-only.
        AssertOnlyTabLabelExpanded(root, "explorer-tab-files");

        var sequence = new[]
        {
            (AwExplorerTabKind.Git, "explorer-tab-git"),
            (AwExplorerTabKind.Sessions, "explorer-tab-sessions"),
            (AwExplorerTabKind.Collab, "explorer-tab-collab"),
            (AwExplorerTabKind.Schedules, "explorer-tab-schedules"),
            (AwExplorerTabKind.Tunnels, "explorer-tab-tunnels"),
            (AwExplorerTabKind.Files, "explorer-tab-files"),
        };

        foreach (var (tab, slot) in sequence)
        {
            state.SelectBuiltInTab(tab);
            session.PumpFrames(2);
            AssertOnlyTabLabelExpanded(root, slot);
            Assert.False(view.IsStageAnimating);
        }
    }

    [Fact]
    public void AwExplorerTabStrip_glides_indicator_and_reveals_labels_on_ArcSpring_Settle()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var items = BuildStandardTabItems();
        var settledEvents = 0;

        AwExplorerTabStrip? strip = null;
        var host = new StripHarnessComponent
        {
            Items = items,
            ActiveKey = "files",
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
            OnStripCreated = s =>
            {
                strip = s;
                s.LabelsSettled += () => settledEvents++;
            },
        };

        using var handle = session.MountNode(host, new Size(440, 80));
        Assert.NotNull(strip);

        // Initial mount places pill immediately without animating.
        Assert.False(strip!.IsPillGliding);
        Assert.False(strip.IsLabelAnimating);
        Assert.Equal(1.0, strip.GetLabelOpenness("files"), precision: 3);
        Assert.Equal(0.0, strip.GetLabelOpenness("git"), precision: 3);
        Assert.True(strip.IndicatorWidth > 20.0);
        Assert.Equal(0, clock.PendingCount);

        // Verify exact TabLabelReveal math matching Avalonia.
        Assert.Equal(0.0, AwExplorerTabStrip.ComputeLabelOpacity(0.0));
        Assert.Equal(0.0, AwExplorerTabStrip.ComputeLabelOpacity(0.10));
        Assert.InRange(AwExplorerTabStrip.ComputeLabelOpacity(0.475), 0.49, 0.51);
        Assert.Equal(1.0, AwExplorerTabStrip.ComputeLabelOpacity(0.85));
        Assert.Equal(-4.0, AwExplorerTabStrip.ComputeLabelSlideX(0.0), precision: 3);
        Assert.Equal(-2.0, AwExplorerTabStrip.ComputeLabelSlideX(0.5), precision: 3);
        Assert.Equal(0.0, AwExplorerTabStrip.ComputeLabelSlideX(1.0), precision: 3);

        // Glide through Files -> Git -> Sessions -> Collab -> Schedules.
        var targets = new[] { "git", "sessions", "collab", "schedules" };
        var previousKey = "files";
        foreach (var nextKey in targets)
        {
            var prevX = strip.IndicatorX;
            host.SetActiveKey(nextKey);
            session.PumpFrames(2);

            Assert.True(strip.IsPillGliding, $"Expected pill glide when switching {previousKey} -> {nextKey}.");
            Assert.True(strip.IsLabelAnimating, $"Expected label reveal animation when switching {previousKey} -> {nextKey}.");
            Assert.True(strip.TargetIndicatorX > prevX, $"Expected target X to advance right from {previousKey} to {nextKey}.");

            // Mid-flight step: both indicator and labels have moved partway without snapping.
            AdvanceClock(clock, steps: 6, stepMs: 16);
            session.PumpFrames(1);
            Assert.True(strip.IndicatorX > prevX && strip.IndicatorX < strip.TargetIndicatorX);
            Assert.InRange(strip.GetLabelOpenness(nextKey), 0.05, 0.99);
            Assert.InRange(strip.GetLabelOpenness(previousKey), 0.01, 0.95);

            // Advance until settled.
            AdvanceClock(clock, steps: 70, stepMs: 16);
            session.PumpFrames(2);
            Assert.False(strip.IsPillGliding);
            Assert.False(strip.IsLabelAnimating);
            Assert.Equal(1.0, strip.GetLabelOpenness(nextKey), precision: 2);
            Assert.Equal(0.0, strip.GetLabelOpenness(previousKey), precision: 2);
            Assert.InRange(Math.Abs(strip.IndicatorX - strip.TargetIndicatorX), 0.0, 1.0);
            Assert.InRange(Math.Abs(strip.IndicatorWidth - strip.TargetIndicatorWidth), 0.0, 1.0);
            Assert.Equal(0, clock.PendingCount);

            previousKey = nextKey;
        }

        Assert.True(settledEvents >= targets.Length);

        // Start a glide and immediately unmount: verify zero leaked timers.
        host.SetActiveKey("files");
        session.PumpFrames(1);
        Assert.True(clock.PendingCount > 0);
        handle.Dispose();
        Assert.Equal(0, clock.PendingCount);
    }

    [Fact]
    public void AwExplorerTabStrip_active_tab_label_never_collapses_after_full_motion_tab_switches()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var items = BuildStandardTabItems();

        AwExplorerTabStrip? strip = null;
        var host = new StripHarnessComponent
        {
            Items = items,
            ActiveKey = "files",
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
            OnStripCreated = s => strip = s,
        };

        using var handle = session.MountNode(host, new Size(440, 80));
        var root = handle.Root.RootElement;
        Assert.NotNull(strip);

        var sequence = new[]
        {
            ("git", "explorer-tab-git"),
            ("sessions", "explorer-tab-sessions"),
            ("collab", "explorer-tab-collab"),
            ("files", "explorer-tab-files"),
        };

        foreach (var (nextKey, activeSlot) in sequence)
        {
            host.SetActiveKey(nextKey);
            session.PumpFrames(2);

            // Advance through the full ArcSpring.Settle curve until both label reveal and pill glide settle.
            AdvanceClock(clock, steps: 80, stepMs: 16);
            session.PumpFrames(3);

            Assert.False(strip!.IsLabelAnimating);
            Assert.False(strip.IsPillGliding);
            Assert.Equal(0, clock.PendingCount);

            var activeClip = FindByAttribute(root, "data-slot", $"{activeSlot}-label");
            Assert.NotNull(activeClip);
            Assert.Equal("true", activeClip!.GetAttribute("data-expanded"));
            Assert.Equal("auto", activeClip.GetStyleOverride("width"));
            var activeWidth = activeClip.GetBoundingRect().Width;
            Assert.True(
                activeWidth > 10.0,
                $"Expected settled active tab '{activeSlot}' label clip to stay expanded (width > 10px), got {activeWidth}.");

            var activeInner = Assert.Single(activeClip.Children);
            Assert.Equal("1", activeInner.GetStyleOverride("opacity"));
            Assert.Equal("none", activeInner.GetStyleOverride("transform"));

            // All other tabs remain collapsed to 0px while the active tab stays expanded.
            foreach (var item in items)
            {
                if (string.Equals(item.Key, nextKey, StringComparison.Ordinal))
                {
                    continue;
                }

                var inactiveClip = FindByAttribute(root, "data-slot", $"{item.Slot}-label");
                Assert.NotNull(inactiveClip);
                Assert.Equal("0px", inactiveClip!.GetStyleOverride("width"));
                Assert.True(
                    inactiveClip.GetBoundingRect().Width <= 0.5,
                    $"Expected inactive tab '{item.Slot}' label clip to collapse to 0px, got {inactiveClip.GetBoundingRect().Width}.");
            }

            // A subsequent parent re-render must also preserve the active label width and opacity.
            host.SetActiveKey(nextKey);
            session.PumpFrames(2);
            Assert.True(
                activeClip.GetBoundingRect().Width > 10.0,
                $"Expected active tab '{activeSlot}' label clip to stay expanded after re-render.");
            Assert.Equal("1", activeInner.GetStyleOverride("opacity"));
        }
    }

    [Theory]
    [InlineData(ArcMotionLevel.Reduced)]
    [InlineData(ArcMotionLevel.Off)]
    public void AwExplorerTabStrip_snaps_cleanly_under_reduced_and_off_motion(ArcMotionLevel level)
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        AwExplorerTabStrip? strip = null;

        var host = new StripHarnessComponent
        {
            Items = BuildStandardTabItems(),
            ActiveKey = "files",
            ClockOverride = clock,
            MotionLevelOverride = () => level,
            OnStripCreated = s => strip = s,
        };

        using var handle = session.MountNode(host, new Size(440, 80));
        Assert.NotNull(strip);
        var initialX = strip!.IndicatorX;

        host.SetActiveKey("sessions");
        session.PumpFrames(2);

        Assert.False(strip.IsPillGliding);
        Assert.False(strip.IsLabelAnimating);
        Assert.Equal(0, clock.PendingCount);
        Assert.Equal(0.0, strip.GetLabelOpenness("files"), precision: 3);
        Assert.Equal(1.0, strip.GetLabelOpenness("sessions"), precision: 3);
        Assert.True(strip.IndicatorX > initialX);
    }

    [Fact]
    public void AwExplorerPanelView_animates_content_stage_on_tab_switch_and_project_switch()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();
        var state = CreatePopulatedExplorerState();

        var view = new AwExplorerPanelView
        {
            State = state,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        };

        using var handle = session.MountNode(view, new Size(420, 720));
        Assert.False(view.IsStageAnimating);

        // Tab switch triggers horizontal stage entrance on ArcSpring.Settle.
        state.SelectBuiltInTab(AwExplorerTabKind.Git);
        session.PumpFrames(1);
        Assert.True(view.IsStageAnimating);
        AdvanceClock(clock, steps: 75, stepMs: 16);
        session.PumpFrames(2);
        Assert.False(view.IsStageAnimating);
        Assert.Equal(0, clock.PendingCount);

        // Project path switch triggers vertical project-switch entrance motion.
        state.ProjectPath = "/workspace/second-project";
        session.PumpFrames(1);
        Assert.True(view.IsStageAnimating);
        AdvanceClock(clock, steps: 75, stepMs: 16);
        session.PumpFrames(2);
        Assert.False(view.IsStageAnimating);
        Assert.Equal(0, clock.PendingCount);

        // Unmounting mid-transition cancels all timers.
        state.ProjectPath = "/workspace/third-project";
        session.PumpFrames(1);
        Assert.True(clock.PendingCount > 0);
        handle.Dispose();
        Assert.Equal(0, clock.PendingCount);
    }

    [Fact]
    public void AwProjectSwitchMotion_resolves_direction_animates_panels_and_workspace_and_cleans_up()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();

        // 1. Visual rail order direction resolution (ungrouped -> grouped -> hidden).
        var sidebar = new AwSidebarState();
        sidebar.SetDevices([new AwDeviceEntry("local", "Mac", "Local", AwDeviceKind.Local, AwDeviceConnectionStatus.Online)], "local");
        sidebar.SetProjects(
            [
                new AwProjectChipItem("p-top", "Top", "/top", "local"),
                new AwProjectChipItem("p-grp-1", "Grp1", "/g1", "local", GroupId: "g1"),
                new AwProjectChipItem("p-grp-2", "Grp2", "/g2", "local", GroupId: "g1"),
                new AwProjectChipItem("p-hidden", "Hidden", "/h", "local", IsHidden: true),
            ],
            [
                new AwProjectGroupItem("g1", "Group 1"),
            ]);

        Assert.Equal(1, AwProjectSwitchMotion.ResolveDirection(sidebar, "p-top", "p-grp-1"));
        Assert.Equal(1, AwProjectSwitchMotion.ResolveDirection(sidebar, "p-grp-1", "p-hidden"));
        Assert.Equal(-1, AwProjectSwitchMotion.ResolveDirection(sidebar, "p-grp-2", "p-top"));
        Assert.Equal(0, AwProjectSwitchMotion.ResolveDirection(sidebar, "p-top", "p-top"));

        // 2. Direct ContentEntranceTransition: Full, Reduced, Off, and Dispose mid-flight.
        var targetEl = new Element("div");
        var level = ArcMotionLevel.Full;
        var settledCount = 0;
        using (var transition = new AwProjectSwitchMotion.ContentEntranceTransition(
            () => targetEl,
            () => null,
            () => clock,
            () => level))
        {
            transition.Settled += () => settledCount++;

            // Full motion: directional offset + opacity.
            transition.Play(direction: -1, offset: AwProjectSwitchMotion.WorkspaceEnterOffset);
            Assert.True(transition.IsAnimating);
            Assert.Equal(-16.0, transition.CurrentOffset, precision: 2);
            Assert.Equal("0", targetEl.GetStyleOverride("opacity"));
            Assert.Equal("translateY(-16px)", targetEl.GetStyleOverride("transform"));

            AdvanceClock(clock, steps: 6, stepMs: 16);
            Assert.InRange(transition.Progress, 0.1, 0.98);
            Assert.InRange(transition.CurrentOffset, -15.0, -0.5);

            AdvanceClock(clock, steps: 70, stepMs: 16);
            Assert.False(transition.IsAnimating);
            Assert.Equal(1, settledCount);
            Assert.Null(targetEl.GetStyleOverride("opacity"));
            Assert.Null(targetEl.GetStyleOverride("transform"));
            Assert.Equal(0, clock.PendingCount);

            // Reduced motion: 150ms opacity-only (zero translate offset).
            level = ArcMotionLevel.Reduced;
            transition.Play(direction: 1, offset: AwProjectSwitchMotion.SidePanelEnterOffset);
            Assert.True(transition.IsAnimating);
            Assert.Equal(0.0, transition.CurrentOffset);
            Assert.Null(targetEl.GetStyleOverride("transform"));

            AdvanceClock(clock, steps: 12, stepMs: 16);
            Assert.False(transition.IsAnimating);
            Assert.Equal(2, settledCount);
            Assert.Equal(0, clock.PendingCount);

            // Off motion: immediate snap with zero scheduled timers.
            level = ArcMotionLevel.Off;
            transition.Play(direction: 1, offset: AwProjectSwitchMotion.SidePanelEnterOffset);
            Assert.False(transition.IsAnimating);
            Assert.Equal(3, settledCount);
            Assert.Equal(0, clock.PendingCount);

            // Dispose mid-flight cleans up timer and clears overrides.
            level = ArcMotionLevel.Full;
            transition.Play(direction: 1, offset: AwProjectSwitchMotion.SidePanelEnterOffset);
            Assert.True(clock.PendingCount > 0);
        }

        Assert.Equal(0, clock.PendingCount);
        Assert.Null(targetEl.GetStyleOverride("opacity"));
        Assert.Null(targetEl.GetStyleOverride("transform"));

        // 3. AwProjectPanelView triggers project-switch motion on SelectProject and cleans up on unmount.
        var projectPanel = new AwProjectPanelView
        {
            State = sidebar,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
        };
        using (var panelHandle = session.MountNode(projectPanel, new Size(260, 600)))
        {
            Assert.False(projectPanel.IsSwitchAnimating);
            sidebar.SelectProject("p-grp-2");
            session.PumpFrames(1);
            Assert.True(projectPanel.IsSwitchAnimating);
            Assert.True(clock.PendingCount > 0);

            AdvanceClock(clock, steps: 75, stepMs: 16);
            session.PumpFrames(1);
            Assert.False(projectPanel.IsSwitchAnimating);
            Assert.Equal(0, clock.PendingCount);
        }

        Assert.Equal(0, clock.PendingCount);

        // 4. AwWorkspaceView triggers project/bot switch motion and cleans up on unmount.
        var registry = new AwTabContentRegistry((_, item) =>
            new AwTabContentHandle(item.Id, item.Kind, new Div { Children = { new Text(item.Title) } }));
        using var dockA = new AwProjectDockController(new Project { Id = "p-a", Name = "A", Path = "/a" }, registry);
        using var dockB = new AwProjectDockController(new Project { Id = "p-b", Name = "B", Path = "/b" }, registry);
        using var botDock = new AwBotDockController("bot-1", "Bot", "/bot", registry);

        AwWorkspaceView? workspaceView = null;
        var wsHarness = new WorkspaceHarnessComponent
        {
            ProjectDock = dockA,
            BotDock = botDock,
            IsBotMode = false,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
            OnViewCreated = v => workspaceView = v,
        };

        using (var wsHandle = session.MountNode(wsHarness, new Size(720, 480)))
        {
            Assert.NotNull(workspaceView);
            Assert.False(workspaceView!.IsSwitchAnimating);

            wsHarness.SwitchTo(dockB, isBotMode: false);
            session.PumpFrames(1);
            Assert.True(workspaceView.IsSwitchAnimating);

            AdvanceClock(clock, steps: 75, stepMs: 16);
            session.PumpFrames(1);
            Assert.False(workspaceView.IsSwitchAnimating);
            Assert.Equal(0, clock.PendingCount);

            // Switch to Bot mode and immediately unmount mid-flight: zero leaked timers.
            wsHarness.SwitchTo(dockB, isBotMode: true);
            session.PumpFrames(1);
            Assert.True(workspaceView.IsSwitchAnimating);
            Assert.True(clock.PendingCount > 0);
        }

        Assert.Equal(0, clock.PendingCount);
    }

    [Fact]
    public void AwSmoothCollapse_snaps_on_mount_animates_200ms_cubic_ease_out_supports_lazy_mount_and_cleans_up()
    {
        using var session = AwTestApp.Fresh();
        var clock = new ManualUIClock();

        // Pure opacity & easing formulas match Avalonia SmoothCollapse.
        Assert.Equal(0.0, AwSmoothCollapse.ComputeOpacity(0.0));
        Assert.Equal(0.0, AwSmoothCollapse.ComputeOpacity(0.001));
        Assert.Equal(0.0, AwSmoothCollapse.ComputeOpacity(0.10));
        Assert.InRange(AwSmoothCollapse.ComputeOpacity(0.55), 0.49, 0.51);
        Assert.Equal(1.0, AwSmoothCollapse.ComputeOpacity(1.0));
        Assert.Equal(0.0, AwSmoothCollapse.EvaluateCubicEaseOut(0.0), precision: 4);
        Assert.Equal(0.875, AwSmoothCollapse.EvaluateCubicEaseOut(0.5), precision: 4);
        Assert.Equal(1.0, AwSmoothCollapse.EvaluateCubicEaseOut(1.0), precision: 4);

        AwSmoothCollapse? collapse = null;
        var harness = new CollapseHarnessComponent
        {
            IsExpanded = false,
            LazyMount = true,
            ClockOverride = clock,
            MotionLevelOverride = static () => ArcMotionLevel.Full,
            OnCollapseCreated = c => collapse = c,
        };

        using var handle = session.MountNode(harness, new Size(320, 240));
        Assert.NotNull(collapse);

        // Initial mount snaps cleanly: never animates, lazy content not mounted.
        Assert.False(collapse!.IsAnimating);
        Assert.Equal(0.0, collapse.Progress);
        Assert.False(collapse.IsContentMounted);
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "lazy-collapse-body"));
        Assert.Equal(0, clock.PendingCount);

        // Expand: lazy content mounts, animates smoothly over 200ms CubicEaseOut.
        harness.SetExpanded(true);
        session.PumpFrames(2);
        Assert.True(collapse.IsContentMounted);
        Assert.NotNull(FindByAttribute(handle.Root.RootElement, "data-slot", "lazy-collapse-body"));
        Assert.True(collapse.IsAnimating);

        AdvanceClock(clock, steps: 5, stepMs: 16); // ~80ms
        Assert.InRange(collapse.Progress, 0.25, 0.95);

        AdvanceClock(clock, steps: 12, stepMs: 16); // >200ms total
        session.PumpFrames(1);
        Assert.False(collapse.IsAnimating);
        Assert.Equal(1.0, collapse.Progress, precision: 3);
        Assert.Equal(0, clock.PendingCount);

        // Collapse: animates back to 0 and unmounts lazy child once settled.
        harness.SetExpanded(false);
        session.PumpFrames(1);
        Assert.True(collapse.IsAnimating);
        Assert.True(collapse.IsContentMounted);

        AdvanceClock(clock, steps: 16, stepMs: 16);
        session.PumpFrames(2);
        Assert.False(collapse.IsAnimating);
        Assert.Equal(0.0, collapse.Progress, precision: 3);
        Assert.False(collapse.IsContentMounted);
        Assert.Null(FindByAttribute(handle.Root.RootElement, "data-slot", "lazy-collapse-body"));
        Assert.Equal(0, clock.PendingCount);

        // Unmount mid-animation cancels timer cleanly.
        harness.SetExpanded(true);
        session.PumpFrames(2);
        Assert.True(clock.PendingCount > 0);
        handle.Dispose();
        Assert.Equal(0, clock.PendingCount);
    }

    private static void AdvanceClock(ManualUIClock clock, int steps, double stepMs)
    {
        var delta = TimeSpan.FromMilliseconds(stepMs);
        for (var i = 0; i < steps; i++)
        {
            clock.Advance(delta);
        }
    }

    private static AwExplorerPanelState CreatePopulatedExplorerState()
    {
        var state = new AwExplorerPanelState("/workspace/demo")
        {
            ShowTunnelsTab = true,
            AvailableTabBarWidth = 520.0,
        };
        var repo = new AwGitRepositoryGroup("r1", "demo", "/workspace/demo", "main");
        repo.UnstagedChanges.Add(new GitChange("README.md", "/workspace/demo/README.md", GitChangeKind.Modified, IsStaged: false));
        repo.UnstagedChanges.Add(new GitChange("Program.cs", "/workspace/demo/Program.cs", GitChangeKind.Added, IsStaged: false));
        state.GitRepositories.Add(repo);
        state.PluginPanels.Add(new AwPluginPanelTabDescriptor("p-usage", "Usage", "bar-chart"));
        return state;
    }

    private static List<AwExplorerTabItem> BuildStandardTabItems() =>
    [
        new("files", "文件", "文件", ArcIcons.FolderOpen, "explorer-tab-files"),
        new("git", "更改", "Git", ArcIcons.GitBranch, "explorer-tab-git", BadgeCount: 3),
        new("sessions", "会话", "会话", AwExplorerIcons.History, "explorer-tab-sessions"),
        new("collab", "协作", "协作", ArcIcons.Activity, "explorer-tab-collab"),
        new("schedules", "日程", "日程", AwExplorerIcons.CalendarClock, "explorer-tab-schedules"),
    ];

    private static void AssertOnlyTabLabelExpanded(Element root, string activeSlot)
    {
        var allSlots = new[]
        {
            "explorer-tab-files",
            "explorer-tab-git",
            "explorer-tab-sessions",
            "explorer-tab-collab",
            "explorer-tab-schedules",
            "explorer-tab-tunnels",
        };

        foreach (var slot in allSlots)
        {
            var labelEl = FindByAttribute(root, "data-slot", $"{slot}-label");
            Assert.NotNull(labelEl);
            var expectedExpanded = string.Equals(slot, activeSlot, StringComparison.Ordinal);
            Assert.Equal(expectedExpanded ? "true" : "false", labelEl!.GetAttribute("data-expanded"));

            var width = labelEl.GetBoundingRect().Width;
            if (expectedExpanded)
            {
                Assert.True(width > 10.0, $"Expected active tab '{slot}' label clip to have positive width, got {width}.");
            }
            else
            {
                Assert.True(width <= 0.5, $"Expected inactive tab '{slot}' label clip to collapse to 0px, got {width}.");
            }
        }
    }

    private static Element? FindByAttribute(Element root, string name, string expectedValue)
    {
        if (string.Equals(root.GetAttribute(name), expectedValue, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttribute(child, name, expectedValue) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private sealed class StripHarnessComponent : Component
    {
        public IReadOnlyList<AwExplorerTabItem> Items { get; set; } = [];
        public string ActiveKey { get; set; } = string.Empty;
        public UIClock? ClockOverride { get; set; }
        public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }
        public Action<AwExplorerTabStrip>? OnStripCreated { get; set; }
        private AwExplorerTabStrip? _strip;

        public void SetActiveKey(string key)
        {
            ActiveKey = key;
            Invalidate();
        }

        protected override Node Build()
        {
            var next = new AwExplorerTabStrip
            {
                Items = Items,
                ActiveKey = ActiveKey,
                ClockOverride = ClockOverride,
                MotionLevelOverride = MotionLevelOverride,
            };
            if (_strip is null)
            {
                _strip = next;
                OnStripCreated?.Invoke(next);
            }

            return new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;padding:8px;",
                Children = { next },
            };
        }
    }

    private sealed class WorkspaceHarnessComponent : Component
    {
        public AwProjectDockController? ProjectDock { get; set; }
        public AwBotDockController? BotDock { get; set; }
        public bool IsBotMode { get; set; }
        public UIClock? ClockOverride { get; set; }
        public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }
        public Action<AwWorkspaceView>? OnViewCreated { get; set; }
        private AwWorkspaceView? _view;

        public void SwitchTo(AwProjectDockController? projectDock, bool isBotMode)
        {
            ProjectDock = projectDock;
            IsBotMode = isBotMode;
            Invalidate();
        }

        protected override Node Build()
        {
            var next = new AwWorkspaceView
            {
                ProjectDock = ProjectDock,
                BotDock = BotDock,
                IsBotMode = IsBotMode,
                HasProject = ProjectDock is not null,
                ClockOverride = ClockOverride,
                MotionLevelOverride = MotionLevelOverride,
            };
            if (_view is null)
            {
                _view = next;
                OnViewCreated?.Invoke(next);
            }

            return next;
        }
    }

    private sealed class CollapseHarnessComponent : Component
    {
        public bool IsExpanded { get; set; }
        public bool LazyMount { get; set; }
        public UIClock? ClockOverride { get; set; }
        public Func<ArcMotionLevel>? MotionLevelOverride { get; set; }
        public Action<AwSmoothCollapse>? OnCollapseCreated { get; set; }
        private AwSmoothCollapse? _collapse;

        public void SetExpanded(bool expanded)
        {
            IsExpanded = expanded;
            Invalidate();
        }

        protected override Node Build()
        {
            var next = new AwSmoothCollapse
            {
                IsExpanded = IsExpanded,
                LazyMount = LazyMount,
                ClockOverride = ClockOverride,
                MotionLevelOverride = MotionLevelOverride,
                LazyContent = static () => new Div
                {
                    Style = "height:60px;width:100%;",
                    Attributes = { ["data-slot"] = "lazy-collapse-body" },
                    Children = { new Text("Collapsible body") },
                },
            };
            if (_collapse is null)
            {
                _collapse = next;
                OnCollapseCreated?.Invoke(next);
            }

            return new Div
            {
                Style = "display:flex;flex-direction:column;width:300px;",
                Children = { next },
            };
        }
    }
}
