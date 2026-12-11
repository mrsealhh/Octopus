using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Composition;
using Octopus.App.Files;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.App.Shell.QuickJump;
using Octopus.App.Sidebar;
using Octopus.App.Windows;
using Octopus.App.Workspace;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests;

public sealed class DetachedSessionWindowTests
{
    [Fact]
    public void DetachedWindowKeys_builds_distinct_stable_keys()
    {
        Assert.Equal("item-1", DetachedWindowKeys.ForItem("item-1"));
        Assert.Equal("bot-group:g1", DetachedWindowKeys.ForBotGroup("g1", null));
        Assert.Equal("bot-group:g1", DetachedWindowKeys.ForBotGroup("g1", " "));
        Assert.Equal("bot-group:g1:t2", DetachedWindowKeys.ForBotGroup("g1", "t2"));
    }

    [Fact]
    public void DetachedSessionWindowViewModel_FindAllowOptionId_prefers_allow_once_and_never_picks_reject()
    {
        var allowOnceFirst = DetachedSessionWindowViewModel.FindAllowOptionId(
        [
            new AcpPermissionOption { OptionId = "rej", Kind = "reject_once", Name = "Deny" },
            new AcpPermissionOption { OptionId = "always", Kind = "allow_always", Name = "Always" },
            new AcpPermissionOption { OptionId = "once", Kind = "allow_once", Name = "Allow once" },
        ]);
        Assert.Equal("once", allowOnceFirst);

        var allowAlwaysFallback = DetachedSessionWindowViewModel.FindAllowOptionId(
        [
            new AcpPermissionOption { OptionId = "rej", Kind = "reject_once", Name = "Deny" },
            new AcpPermissionOption { OptionId = "always", Kind = "allow_always", Name = "Always" },
        ]);
        Assert.Equal("always", allowAlwaysFallback);

        var onlyReject = DetachedSessionWindowViewModel.FindAllowOptionId(
        [
            new AcpPermissionOption { OptionId = "rej", Kind = "reject_once", Name = "Deny" },
            new AcpPermissionOption { OptionId = "rej2", Kind = "reject_always", Name = "Never" },
        ]);
        Assert.Null(onlyReject);
    }

    [AvaloniaFact]
    public void DetachedSessionWindowViewModel_toggles_pin_mini_capsule_right_panel_and_close()
    {
        using var vm = new DetachedSessionWindowViewModel(
            key: "item-1",
            kind: DetachedSessionKind.ProjectAgent,
            title: "Claude Code",
            subtitle: "Octopus",
            leftInset: 72,
            showsCaptionButtons: false,
            hasRightPanel: true,
            agentId: "claude");

        var pinnedEvents = new List<bool>();
        var capsuleEvents = new List<bool>();
        var drawerEvents = new List<bool>();
        var closeCount = 0;

        vm.PinChanged += (_, v) => pinnedEvents.Add(v);
        vm.MiniCapsuleChanged += (_, v) => capsuleEvents.Add(v);
        vm.RightPanelChanged += (_, v) => drawerEvents.Add(v);
        vm.CloseRequested += (_, _) => closeCount++;

        Assert.True(vm.IsNormalMode);
        Assert.False(vm.IsMiniCapsule);

        vm.TogglePinCommand.Execute(null);
        Assert.True(vm.IsPinned);
        Assert.Equal([true], pinnedEvents);

        vm.ToggleMiniCapsuleCommand.Execute(null);
        Assert.True(vm.IsMiniCapsule);
        Assert.False(vm.IsNormalMode);
        Assert.Equal([true], capsuleEvents);

        vm.ExpandFromCapsuleCommand.Execute(null);
        Assert.False(vm.IsMiniCapsule);
        Assert.True(vm.IsNormalMode);
        Assert.Equal([true, false], capsuleEvents);

        vm.ToggleRightPanelCommand.Execute(null);
        Assert.True(vm.IsRightPanelOpen);
        Assert.Equal([true], drawerEvents);

        vm.CloseWindowCommand.Execute(null);
        Assert.Equal(1, closeCount);
    }

    [AvaloniaFact]
    public void PinnedBotGroupService_ignores_main_window_selection_and_keeps_local_thread()
    {
        var group1 = new BotGroupDefinition
        {
            Id = "g1",
            Name = "Architecture",
            Threads = [new BotGroupThread { Id = "t1", Title = "Multi-window" }],
        };
        var group2 = new BotGroupDefinition
        {
            Id = "g2",
            Name = "Ops",
        };
        var fakeInner = new FakeBotGroupService([group1, group2]);
        fakeInner.SelectGroup("g1");

        using var pinned = new PinnedBotGroupService(fakeInner, "g1", null);
        var pinnedChangedCount = 0;
        pinned.Changed += (_, _) => pinnedChangedCount++;

        // Switching the main window to g2 must not disturb the pinned window.
        fakeInner.SelectGroup("g2");
        Assert.Equal("g2", fakeInner.CurrentGroup?.Id);
        Assert.Equal("g1", pinned.CurrentGroup?.Id);
        Assert.Null(pinned.CurrentThreadId);
        Assert.Equal(0, pinnedChangedCount);

        // Switching thread inside the pinned window must not mutate the main window.
        pinned.SelectGroup("g1", "t1");
        Assert.Equal("t1", pinned.CurrentThreadId);
        Assert.Equal("g2", fakeInner.CurrentGroup?.Id);
        Assert.Null(fakeInner.CurrentThreadId);
        Assert.Equal(1, pinnedChangedCount);
    }

    [AvaloniaFact, FreshApp]
    public void PinnedBotService_stays_pinned_when_main_window_switches_bots_or_exits_bot_mode()
    {
        var bots = AppHost.Get<IBotService>();
        var botA = bots.CreateBot(new NewBotRequest("BotA", "claude", "#6366f1", "blank", null));
        var botB = bots.CreateBot(new NewBotRequest("BotB", "claude", "#0ea5e9", "blank", null));

        using var pinned = new PinnedBotService(bots, botA.Id, botA.HomeChatId);

        bots.SelectBot(botB.Id);
        bots.SetBotMode(false);

        Assert.True(pinned.IsBotMode);
        Assert.Equal(botA.Id, pinned.CurrentBot?.Id);
        Assert.Equal(botA.HomeChatId, pinned.CurrentChat?.Id);
    }

    [AvaloniaFact]
    public void DetachedSessionWindowViewModel_quick_approves_bot_group_pending_approval()
    {
        var group = new BotGroupDefinition { Id = "g1", Name = "Review" };
        var fakeGroups = new FakeBotGroupService([group]);
        string? approvedId = null;
        string? approvedOption = null;
        fakeGroups.SetPendingApprovals(
        [
            new BotGroupPendingApproval(
                approvalId: "ap-1",
                groupId: "g1",
                threadId: null,
                botId: "b1",
                botName: "Reviewer",
                botColor: "#6366f1",
                chatId: "c1",
                title: "Run dotnet test",
                detail: null,
                warningMessage: null,
                options: [new AcpPermissionOption { OptionId = "allow-1", Kind = "allow_once", Name = "Allow" }],
                respond: opt =>
                {
                    approvedId = "ap-1";
                    approvedOption = opt;
                    return true;
                }),
        ]);

        using var vm = new DetachedSessionWindowViewModel(
            key: DetachedWindowKeys.ForBotGroup("g1", null),
            kind: DetachedSessionKind.BotGroup,
            title: "Review",
            subtitle: "2 members",
            leftInset: 0,
            showsCaptionButtons: true,
            hasRightPanel: true,
            botGroups: fakeGroups,
            groupId: "g1");

        Assert.True(vm.HasPendingApproval);
        Assert.True(vm.IsWaitingApproval);
        Assert.Contains("Run dotnet test", vm.CapsuleStatusLine);

        vm.QuickApproveCommand.Execute(null);
        Assert.Equal("ap-1", approvedId);
        Assert.Equal("allow-1", approvedOption);
    }

    [AvaloniaFact, FreshApp]
    public void ProjectDockController_DetachToWindow_and_ReattachFromWindow_preserves_live_control_and_blocks_background_hide()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-detach-proj-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir, "DetachTest");
            var item = new ProjectItem { Id = "i1", Kind = ProjectItemKind.Agent, Title = "Claude" };
            projects.AddItem(project, item, activate: true);

            var liveControl = new FakeTabControl();
            var registry = new SingleControlRegistry(item.Id, liveControl);
            var confirmation = new CloseConfirmation(registry, new FakeDialogService { Answer = true });

            using var controller = new ProjectDockController(
                project,
                projects,
                registry,
                confirmation,
                () => null,
                new Border());

            var placeholder = new DetachedSessionPlaceholderView("Claude", () => { });
            var detached = controller.DetachToWindow(item.Id, placeholder);

            Assert.Same(liveControl, detached);
            Assert.Same(placeholder, controller.ActivePane?.Content);
            Assert.True(liveControl.HostVisible);

            // Main window minimizing or switching projects must NOT hide the live control running in a detached window.
            controller.SetWindowVisible(false);
            controller.SetActive(false);
            Assert.True(liveControl.HostVisible);

            // Closing the detached window restores the exact live control back into the main dock pane.
            controller.SetWindowVisible(true);
            controller.SetActive(true);
            controller.ReattachFromWindow(item.Id, detached);
            Assert.Same(liveControl, controller.ActivePane?.Content);
            Assert.True(liveControl.HostVisible);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void BotDockController_DetachToWindow_and_ReattachFromWindow_preserves_live_control()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("DetachBot", "claude", "#6366f1", "blank", null));
        var homeChatId = bot.HomeChatId!;

        var liveControl = new FakeTabControl();
        var registry = new SingleControlRegistry(homeChatId, liveControl);
        var confirmation = new CloseConfirmation(registry, new FakeDialogService { Answer = true });

        using var dock = new BotDockController(bot, bots, registry, confirmation, new Border());
        Dispatcher.UIThread.RunJobs();

        var placeholder = new DetachedSessionPlaceholderView("Home", () => { });
        var detached = dock.DetachToWindow(homeChatId, placeholder);

        Assert.Same(liveControl, detached);
        Assert.Same(placeholder, dock.Layout.ActivePane?.Content);

        dock.SetWindowVisible(false);
        dock.SetActive(false);
        Assert.True(liveControl.HostVisible);

        dock.SetWindowVisible(true);
        dock.SetActive(true);
        dock.ReattachFromWindow(homeChatId, detached);
        Assert.Same(liveControl, dock.Layout.ActivePane?.Content);
        Assert.True(liveControl.HostVisible);
    }

    [AvaloniaFact, FreshApp]
    public void ProjectPanelViewModel_focuses_detached_window_for_normal_ghost_and_subagent_clicks()
    {
        var dirA = Directory.CreateTempSubdirectory("octopus-detach-a-").FullName;
        var dirB = Directory.CreateTempSubdirectory("octopus-detach-b-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var projectA = projects.AddProject(dirA, "ProjA");
            var projectB = projects.AddProject(dirB, "ProjB");

            var activeItem = new ProjectItem { Id = "item-active", Kind = ProjectItemKind.Agent, Title = "Active" };
            var detachedItem = new ProjectItem { Id = "item-detached", Kind = ProjectItemKind.Agent, Title = "Detached" };
            var ghostChild = new ProjectItem { Id = "item-ghost", Kind = ProjectItemKind.Agent, Title = "GhostChild", ParentItemId = detachedItem.Id };

            projects.AddItem(projectA, activeItem, activate: true);
            projects.AddItem(projectA, detachedItem, activate: false);
            projects.AddItem(projectB, ghostChild, activate: false);
            projects.SetCurrent(projectA.Id);

            var subagents = AppHost.Get<ISubagentService>();

            var fakeDetached = new FakeDetachedWindowService();
            fakeDetached.MarkDetached(DetachedWindowKeys.ForItem(detachedItem.Id));
            fakeDetached.MarkDetached(DetachedWindowKeys.ForItem(ghostChild.Id));

            using var panel = new ProjectPanelViewModel(
                projects,
                AppHost.Get<IItemOpener>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IWorkspaceCommands>(),
                AppHost.Get<IItemActivityService>(),
                subagents: subagents,
                detachedWindows: fakeDetached);

            subagents.ReportExternal(
                detachedItem.Id,
                [SubagentRun.CreateExternal("sub-1", "Explore", "Inspect repo", SubagentState.Running, DateTimeOffset.UtcNow)]);
            Dispatcher.UIThread.RunJobs();

            var detachedRow = panel.Items.First(r => r.Id == detachedItem.Id);
            Assert.True(detachedRow.IsDetachedWindow);
            detachedRow.ActivateCommand.Execute(null);
            Assert.Equal([detachedItem.Id], fakeDetached.FocusedKeys);
            Assert.Equal(activeItem.Id, projectA.ActiveItemId);

            var ghostRow = detachedRow.SpawnedChildren.First(c => c.Id == ghostChild.Id);
            Assert.True(ghostRow.IsDetachedWindow);
            Assert.True(ghostRow.CanOpenInNewWindow);
            ghostRow.ActivateCommand.Execute(null);
            Assert.Equal([detachedItem.Id, ghostChild.Id], fakeDetached.FocusedKeys);
            Assert.Equal(activeItem.Id, projectA.ActiveItemId);

            Assert.NotNull(detachedRow.Subagents);
            var subRow = detachedRow.Subagents!.Active.First();
            subRow.ActivateCommand.Execute(null);
            Assert.Equal([detachedItem.Id, ghostChild.Id, detachedItem.Id], fakeDetached.FocusedKeys);
            Assert.Equal(activeItem.Id, projectA.ActiveItemId);
        }
        finally
        {
            try { Directory.Delete(dirA, recursive: true); } catch (IOException) { }
            try { Directory.Delete(dirB, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void CodexSidebarViewModel_focuses_detached_window_on_session_click()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-detach-codex-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir, "CodexProj");
            var activeItem = new ProjectItem { Id = "c-active", Kind = ProjectItemKind.Agent, Title = "Active" };
            var detachedItem = new ProjectItem { Id = "c-detached", Kind = ProjectItemKind.Agent, Title = "Detached" };
            projects.AddItem(project, activeItem, activate: true);
            projects.AddItem(project, detachedItem, activate: false);

            var fakeDetached = new FakeDetachedWindowService();
            fakeDetached.MarkDetached(DetachedWindowKeys.ForItem(detachedItem.Id));

            using var sidebar = new CodexSidebarViewModel(
                projects,
                AppHost.Get<WorkbenchLayoutService>(),
                AppHost.Get<IItemOpener>(),
                AppHost.Get<IDialogService>(),
                AppHost.Get<IFileOpener>(),
                AppHost.Get<ISettingsNavigator>(),
                detachedWindows: fakeDetached);

            var projectNode = sidebar.VisibleProjects.First(p => p.Id == project.Id);
            var sessionRow = projectNode.Sessions.First(s => s.ItemId == detachedItem.Id);
            sessionRow.ActivateCommand.Execute(null);

            Assert.Equal([detachedItem.Id], fakeDetached.FocusedKeys);
            Assert.Equal(activeItem.Id, project.ActiveItemId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void QuickJumpViewModel_focuses_detached_window_instead_of_activating_main_tab()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-detach-qj-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir, "QuickJumpProj");
            var activeItem = new ProjectItem { Id = "qj-active", Kind = ProjectItemKind.Agent, Title = "MainTab" };
            var detachedItem = new ProjectItem { Id = "qj-detached", Kind = ProjectItemKind.Agent, Title = "ReviewAllPrsUnique" };
            projects.AddItem(project, activeItem, activate: true);
            projects.AddItem(project, detachedItem, activate: false);

            var fakeDetached = new FakeDetachedWindowService();
            fakeDetached.MarkDetached(DetachedWindowKeys.ForItem(detachedItem.Id));

            var quickJump = new QuickJumpViewModel(
                projects,
                AppHost.Get<IAppKeymap>(),
                AppHost.Get<IItemOpener>(),
                AppHost.Get<IWorkspaceCommands>(),
                AppHost.Get<ISettingsNavigator>(),
                detachedWindows: fakeDetached);

            quickJump.Open();
            quickJump.Query = "ReviewAllPrsUnique";
            var hit = quickJump.Results.First(h => h.Title == "ReviewAllPrsUnique");
            hit.ExecuteCommand.Execute(null);

            Assert.Equal([detachedItem.Id], fakeDetached.FocusedKeys);
            Assert.Equal(activeItem.Id, project.ActiveItemId);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void WorkspaceViewModel_TryFocusDetachedPane_delegates_to_detached_window_service()
    {
        var fakeDetached = new FakeDetachedWindowService();
        fakeDetached.MarkDetached(DetachedWindowKeys.ForItem("pane-1"));

        var vm = new WorkspaceViewModel(
            AppHost.Get<IProjectService>(),
            AppHost.Get<ITabContentRegistry>(),
            AppHost.Get<IItemOpener>(),
            AppHost.Get<CloseConfirmation>(),
            AppHost.Get<EmptyStateViewModel>(),
            detachedWindows: fakeDetached);

        Assert.True(vm.IsPaneDetached("pane-1"));
        Assert.False(vm.IsPaneDetached("pane-2"));
        Assert.True(vm.TryFocusDetachedPane("pane-1"));
        Assert.False(vm.TryFocusDetachedPane("pane-2"));
        Assert.Equal(["pane-1"], fakeDetached.FocusedKeys);
    }

    [AvaloniaFact, FreshApp]
    public void DetachedSessionWindow_right_drawer_column_is_resizable_when_open_and_collapsed_when_closed()
    {
        var vm = new DetachedSessionWindowViewModel(
            key: "item-drawer",
            kind: DetachedSessionKind.ProjectAgent,
            title: "Drawer",
            subtitle: "Octopus",
            leftInset: 0,
            showsCaptionButtons: false,
            hasRightPanel: true);

        var window = new DetachedSessionWindow(vm, new FakeTabControl(), rightDrawerFactory: () => new Border(), onClosed: null);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var column = window.FindControl<Grid>("BodyGrid")!.ColumnDefinitions[2];

            // Closed: the hidden drawer must not keep reserving space.
            Assert.False(vm.IsRightPanelOpen);
            Assert.Equal(0, column.Width.Value);

            // Open: the splitter drives the column, so the limits must be on the column (not only on the Border).
            vm.ToggleRightPanelCommand.Execute(null);
            Assert.Equal(DetachedSessionWindow.RightDrawerDefaultWidth, column.Width.Value);
            Assert.Equal(DetachedSessionWindow.RightDrawerMinWidth, column.MinWidth);
            Assert.Equal(DetachedSessionWindow.RightDrawerMaxWidth, column.MaxWidth);

            // A width the user dragged to survives closing and reopening the drawer.
            column.Width = new GridLength(400);
            vm.ToggleRightPanelCommand.Execute(null);
            Assert.Equal(0, column.Width.Value);
            vm.ToggleRightPanelCommand.Execute(null);
            Assert.Equal(400, column.Width.Value);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact, FreshApp]
    public void DetachedSessionWindow_ActivateAndExpand_restores_expands_and_focuses_hosted_content()
    {
        var hosted = new FakeTabControl();
        var vm = new DetachedSessionWindowViewModel(
            key: "item-focus",
            kind: DetachedSessionKind.ProjectAgent,
            title: "Review All PRs",
            subtitle: "Octopus",
            leftInset: 0,
            showsCaptionButtons: false,
            hasRightPanel: false);

        var window = new DetachedSessionWindow(vm, hosted, rightDrawerFactory: null, onClosed: null);
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            hosted.FocusCount = 0;

            vm.ToggleMiniCapsuleCommand.Execute(null);
            Assert.True(vm.IsMiniCapsule);

            window.WindowState = WindowState.Minimized;
            window.ActivateAndExpand();

            Assert.False(vm.IsMiniCapsule);
            Assert.Equal(WindowState.Normal, window.WindowState);
            Assert.True(hosted.FocusCount >= 1);

            var countBeforePosted = hosted.FocusCount;
            Dispatcher.UIThread.RunJobs();
            Assert.True(hosted.FocusCount > countBeforePosted);

            // Subsequent unrelated WindowState changes after activation settles must not spuriously re-focus content.
            var settledCount = hosted.FocusCount;
            window.WindowState = WindowState.Maximized;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(settledCount, hosted.FocusCount);
        }
        finally
        {
            window.Close();
        }

        // Calling ActivateAndExpand after close must safely no-op.
        var countAfterClose = hosted.FocusCount;
        window.ActivateAndExpand();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(countAfterClose, hosted.FocusCount);
    }

    private sealed class FakeTabControl : Border, ITabContent
    {
        public bool HostVisible { get; private set; } = true;
        public int FocusCount { get; set; }
        public Task<bool> HasRunningChildAsync() => Task.FromResult(false);
        public Task CloseAsync() => Task.CompletedTask;
        public Task RestartAsync() => Task.CompletedTask;
        public void FocusContent() => FocusCount++;
        public void SetHostVisible(bool visible) => HostVisible = visible;
    }

    private sealed class FakeDetachedWindowService : IDetachedWindowService
    {
        private readonly HashSet<string> _detached = new(StringComparer.Ordinal);
        public List<string> FocusedKeys { get; } = [];
        public event EventHandler<string>? Changed;

        public void MarkDetached(string key)
        {
            _detached.Add(key);
            Changed?.Invoke(this, key);
        }

        public bool IsDetached(string key) => _detached.Contains(key);
        public bool OpenProjectItem(string itemId) => FocusIfOpen(DetachedWindowKeys.ForItem(itemId));
        public bool OpenBotItem(string botId, string itemId) => FocusIfOpen(DetachedWindowKeys.ForItem(itemId));
        public bool OpenBotGroup(string groupId, string? threadId = null) => FocusIfOpen(DetachedWindowKeys.ForBotGroup(groupId, threadId));

        public bool FocusIfOpen(string key)
        {
            if (!_detached.Contains(key)) return false;
            FocusedKeys.Add(key);
            return true;
        }

        public void CloseDetached(string key, bool reattachToMain = true)
        {
            if (_detached.Remove(key)) Changed?.Invoke(this, key);
        }

        public void CloseAllForShutdown() => _detached.Clear();
    }

    private sealed class SingleControlRegistry(string itemId, Control control) : ITabContentRegistry
    {
        public Control GetOrCreate(Project project, ProjectItem item) => item.Id == itemId ? control : new Border();
        public Control GetOrCreateDiff(DiffTabRequest request) => new Border();
        public ITabContent? Find(string id) => id == itemId ? control as ITabContent : null;
        public void Detach(string id) { }
        public Func<Task>? CaptureForRelease(string id) => null;
        public Task WaitForReleaseAsync(string id) => Task.CompletedTask;
        public Task ReleaseAsync(string id) => Task.CompletedTask;
        public Task ReleaseAllAsync() => Task.CompletedTask;
        public Task<bool> AnyRunningChildAsync() => Task.FromResult(false);
        public Task<bool> AnyUnsavedChangesAsync() => Task.FromResult(false);
    }

    private sealed class FakeBotGroupService(IReadOnlyList<BotGroupDefinition> groups) : IBotGroupService
    {
        private List<BotGroupPendingApproval> _approvals = [];
        public IReadOnlyList<BotGroupDefinition> Groups => groups;
        public BotGroupDefinition? CurrentGroup { get; private set; }
        public string? CurrentThreadId { get; private set; }
        public event EventHandler<BotGroupChangedEventArgs>? Changed;
        public event EventHandler<BotGroupStreamingEventArgs>? StreamingUpdated { add { } remove { } }
        public void SetPendingApprovals(List<BotGroupPendingApproval> approvals) => _approvals = approvals;
        public void Load() { }
        public Task ResumePendingDeliveriesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public BotGroupDefinition? FindGroup(string groupId) => groups.FirstOrDefault(g => g.Id == groupId);
        public BotGroupDefinition CreateGroup(CreateBotGroupRequest request) => groups[0];
        public Task<BotGroupDefinition> UpdateGroupAsync(UpdateBotGroupRequest request, CancellationToken cancellationToken = default) => Task.FromResult(groups[0]);
        public Task<BotGroupDefinition> SetPermissionModeAsync(string groupId, string? permissionMode, CancellationToken cancellationToken = default) => Task.FromResult(groups[0]);
        public Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<BotGroupThread> CreateThreadAsync(string groupId, CancellationToken cancellationToken = default) => Task.FromResult(new BotGroupThread());
        public Task DeleteThreadAsync(string groupId, string threadId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void SelectGroup(string groupId, string? threadId = null)
        {
            CurrentGroup = FindGroup(groupId);
            CurrentThreadId = threadId;
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Selection, groupId, threadId));
        }
        public void SetGroupExpanded(string groupId, bool expanded) { }
        public void MarkGroupRead(string groupId) { }
        public BotGroupRoomPage ReadRoom(string groupId, string? threadId = null, long? beforeSequence = null, int limit = 60) => new(groups[0], threadId, [], _approvals, false);
        public BotGroupRoomPage ReadRoomWindow(string groupId, string? threadId, long? oldestSequence, int limit) => ReadRoom(groupId, threadId);
        public Task<BotGroupMessage> SendMessageAsync(string groupId, int revision, string text, string? threadId = null, string? messageId = null, CancellationToken cancellationToken = default) => Task.FromResult(new BotGroupMessage());
        public Task StopAsync(string groupId, string? threadId = null, string? botId = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAllRoomsAsync(string groupId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> ContinueHandoffAsync(string groupId, string pausedMessageId, int extraHops = 3, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public IReadOnlyList<BotGroupPendingApproval> GetPendingApprovals(string? groupId = null, string? threadId = null) => _approvals;
        public bool RespondApproval(string approvalId, string? optionId)
        {
            var match = _approvals.FirstOrDefault(a => a.ApprovalId == approvalId);
            return match is not null && match.Respond(optionId);
        }
        public string? GetStreamingPreview(string operationId) => null;
        public IReadOnlyList<BotGroupImpactedFile> GetImpactedFiles(string groupId, string? threadId = null) => [];
        public int TotalPendingApprovalCount() => _approvals.Count;
        public bool HasWorkingGroups() => false;
        public bool IsGroupWorking(string groupId) => false;
        public void OpenMemberSessionInspector(string botId, string chatId) { }
        public BotGroupMemberLiveActivity? GetMemberLiveActivity(string groupId, string? threadId, string botId) => null;
        public IReadOnlyList<BotGroupTraceStep> GetMemberTraceSteps(string groupId, string? threadId, string botId) => [];
        public string? ResolveHandoffContent(string groupId, BotGroupMessage message) => null;
    }
}
