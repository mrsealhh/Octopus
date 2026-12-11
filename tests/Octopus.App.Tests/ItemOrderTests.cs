using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Sidebar session ordering tests: manual drag/reorder (with nested child agents moving as one group),
/// pin / move-to-top / move-to-bottom / reset-to-auto context actions, auto-sort coexistence,
/// DropMark visual feedback, per-project persistence, and remote sync compatibility.
/// </summary>
public class ItemOrderTests
{
    [AvaloniaFact, FreshApp]
    public void Terminals_and_agents_share_one_list_that_keeps_the_dragged_order()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-order-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            ProjectItem Add(ProjectItemKind kind, string title)
            {
                var item = new ProjectItem
                {
                    Kind = kind,
                    Title = title,
                    AgentId = kind == ProjectItemKind.Agent ? "claude" : null,
                    FilePath = kind == ProjectItemKind.File ? Path.Combine(dir, title) : null,
                };
                projects.AddItem(project, item);
                return item;
            }
            var zsh = Add(ProjectItemKind.Terminal, "zsh");
            var claude = Add(ProjectItemKind.Agent, "Claude");
            var file = Add(ProjectItemKind.File, "a.txt");
            var bash = Add(ProjectItemKind.Terminal, "bash");
            Frames.Pump();

            var panel = AppHost.Get<ShellViewModel>().Panel;
            Assert.Equal(["zsh", "Claude", "bash"], panel.Items.Select(r => r.Title).ToArray());

            // Drag "bash" to the top: the list moves the row itself and reports it.
            var list = window.GetVisualDescendants().OfType<ReorderableList>().Single();
            list.MoveItem(2, 0);
            Frames.Pump();
            Assert.Equal(["bash", "zsh", "Claude"], panel.Items.Select(r => r.Title).ToArray());
            Assert.Equal([bash.Id, zsh.Id, claude.Id, file.Id], project.Items.Select(i => i.Id).ToArray());

            // And down again, one place.
            list.MoveItem(0, 1);
            Frames.Pump();
            Assert.Equal([zsh.Id, bash.Id, claude.Id, file.Id], project.Items.Select(i => i.Id).ToArray());

            // The saved order is what a rebuild shows.
            projects.RenameItem(claude.Id, "Reviewer");
            Frames.Pump();
            Assert.Equal(["zsh", "bash", "Reviewer"], panel.Items.Select(r => r.Title).ToArray());
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Moving_main_session_moves_child_agents_together_and_preserves_expand_state_and_selection()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-order-group-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var t0 = new DateTimeOffset(2026, 5, 1, 8, 0, 0, TimeSpan.Zero);

            ProjectItem AddAgent(string title, int secondsOffset, string? parentId = null)
            {
                var item = new ProjectItem
                {
                    Kind = ProjectItemKind.Agent,
                    AgentId = "claude",
                    Title = title,
                    ParentItemId = parentId,
                    CreatedAt = t0.AddSeconds(secondsOffset),
                };
                projects.AddItem(project, item);
                return item;
            }

            var leadA = AddAgent("Lead A", 1);
            var childA1 = AddAgent("Child A1", 2, leadA.Id);
            var childA2 = AddAgent("Child A2", 3, leadA.Id);
            var termB = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Terminal B", CreatedAt = t0.AddSeconds(4) };
            projects.AddItem(project, termB);
            var leadC = AddAgent("Lead C", 5);
            var childC1 = AddAgent("Child C1", 6, leadC.Id);
            projects.ActivateItem(childA1.Id);
            Frames.Pump();

            var panel = AppHost.Get<ShellViewModel>().Panel;
            Assert.Equal(["Lead A", "Terminal B", "Lead C"], panel.Items.Select(r => r.Title).ToArray());

            // Collapse Lead A's children while keeping Lead C expanded.
            var leadARow = panel.Items.Single(r => r.Id == leadA.Id);
            Assert.True(leadARow.IsTopLevel);
            Assert.True(leadARow.CanReorder);
            Assert.True(leadARow.IsChildrenExpanded);
            Assert.All(leadARow.SpawnedChildren, c =>
            {
                Assert.False(c.IsTopLevel);
                Assert.False(c.CanReorder);
            });
            leadARow.ToggleChildrenExpandedCommand.Execute(null);
            Frames.Pump();
            Assert.False(leadARow.IsChildrenExpanded);

            // Drag Lead A (with its children) after Lead C.
            panel.MoveItemRelative(leadA.Id, leadC.Id, after: true);
            Frames.Pump();

            Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
            Assert.Equal(["Terminal B", "Lead C", "Lead A"], panel.Items.Select(r => r.Title).ToArray());

            // Underlying project.Items keeps each parent contiguous with its children.
            Assert.Equal(
                [termB.Id, leadC.Id, childC1.Id, leadA.Id, childA1.Id, childA2.Id],
                project.Items.Select(i => i.Id).ToArray());

            // Expand/collapse states and active child selection are preserved.
            var movedLeadA = panel.Items.Single(r => r.Id == leadA.Id);
            var keptLeadC = panel.Items.Single(r => r.Id == leadC.Id);
            Assert.False(movedLeadA.IsChildrenExpanded);
            Assert.True(keptLeadC.IsChildrenExpanded);
            Assert.Equal([childA1.Id, childA2.Id], movedLeadA.SpawnedChildren.Select(c => c.Id).ToArray());
            Assert.True(movedLeadA.SpawnedChildren.Single(c => c.Id == childA1.Id).IsActive);
            Assert.Equal(childA1.Id, project.ActiveItemId);

            // Verify visual drag handles & DropMark lines: top-level rows show DropMark and drag handle, child rows do not.
            var rowViews = window.GetVisualDescendants().OfType<ItemRowView>().ToList();
            var topView = rowViews.First(v => v.DataContext is ItemRowViewModel vm && vm.Id == leadC.Id);
            var childView = rowViews.First(v => v.DataContext is ItemRowViewModel vm && vm.Id == childC1.Id);
            Assert.True(topView.FindControl<Border>("DragHandle")!.IsVisible);
            Assert.False(childView.FindControl<Border>("DragHandle")!.IsVisible);

            topView.ShowDropMark(DropMark.Before);
            Assert.True(topView.FindControl<Border>("BeforeLine")!.IsVisible);
            Assert.False(topView.FindControl<Border>("AfterLine")!.IsVisible);
            topView.ShowDropMark(DropMark.After);
            Assert.False(topView.FindControl<Border>("BeforeLine")!.IsVisible);
            Assert.True(topView.FindControl<Border>("AfterLine")!.IsVisible);
            topView.ShowDropMark(DropMark.None);
            Assert.False(topView.FindControl<Border>("BeforeLine")!.IsVisible);
            Assert.False(topView.FindControl<Border>("AfterLine")!.IsVisible);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaFact, FreshApp]
    public void Context_menu_pin_move_edges_and_reset_auto_order_work_and_omit_child_rows()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-order-menu-").FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var t0 = new DateTimeOffset(2026, 5, 1, 9, 0, 0, TimeSpan.Zero);

        var a = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Alpha", CreatedAt = t0.AddSeconds(1) };
        var aChild = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Alpha Child", ParentItemId = a.Id, CreatedAt = t0.AddSeconds(2) };
        var b = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Beta", CreatedAt = t0.AddSeconds(3) };
        var c = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Gamma", CreatedAt = t0.AddSeconds(4) };
        projects.AddItem(project, a);
        projects.AddItem(project, aChild);
        projects.AddItem(project, b);
        projects.AddItem(project, c);

        var panel = AppHost.Get<ProjectPanelViewModel>();
        Dispatcher.UIThread.RunJobs();
        ItemRowViewModel Top(string id) => panel.Items.Single(r => r.Id == id);

        // Child row context menu has no reorder actions, not even folded into the Sort submenu.
        var childMenuHeaders = ItemRowView.MenuOf(Top(a.Id).SpawnedChildren.Single()).Select(e => e.Header).ToList();
        Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.PinItem), childMenuHeaders);
        Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.MoveItemToTop), childMenuHeaders);
        Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.ResetAutoOrder), childMenuHeaders);
        Assert.DoesNotContain(AppLangResources.Get(AppLangResourceKind.SortSubmenu), childMenuHeaders);

        // Top-level row context menu folds Pin, Move to top, Move to bottom, and Reset to auto sort into the Sort submenu.
        var gammaSortChildren = ItemRowView.MenuOf(Top(c.Id))
            .Single(e => e.Header == AppLangResources.Get(AppLangResourceKind.SortSubmenu)).Children?.Select(e => e.Header).ToList();
        Assert.NotNull(gammaSortChildren);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.PinItem), gammaSortChildren);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.MoveItemToTop), gammaSortChildren);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.MoveItemToBottom), gammaSortChildren);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.ResetAutoOrder), gammaSortChildren);
        Assert.False(Top(c.Id).ResetAutoOrderCommand.CanExecute(null));

        // Move Gamma to top via context menu command -> switches to Manual mode.
        Assert.True(Top(c.Id).MoveToTopCommand.CanExecute(null));
        Top(c.Id).MoveToTopCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([c.Id, a.Id, b.Id], panel.Items.Select(r => r.Id).ToArray());
        Assert.True(panel.IsManualOrder);
        Assert.True(Top(c.Id).ResetAutoOrderCommand.CanExecute(null));

        // Move Gamma to bottom -> [Alpha, Beta, Gamma].
        Top(c.Id).MoveToBottomCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([a.Id, b.Id, c.Id], panel.Items.Select(r => r.Id).ToArray());

        // Pin Beta -> Beta moves to very top and menu switches to Unpin.
        Top(b.Id).TogglePinCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([b.Id, a.Id, c.Id], panel.Items.Select(r => r.Id).ToArray());
        Assert.True(Top(b.Id).IsPinned);
        Assert.Contains(AppLangResources.Get(AppLangResourceKind.UnpinItem),
            ItemRowView.MenuOf(Top(b.Id)).Single(e => e.Header == AppLangResources.Get(AppLangResourceKind.SortSubmenu)).Children?.Select(e => e.Header) ?? []);

        // Move Gamma to top -> goes to top of unpinned section (right below pinned Beta).
        Top(c.Id).MoveToTopCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([b.Id, c.Id, a.Id], panel.Items.Select(r => r.Id).ToArray());

        // Reset to auto sort -> switches back to Auto, keeps Beta pinned, restores Alpha before Gamma.
        Top(c.Id).ResetAutoOrderCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(panel.IsManualOrder);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);
        Assert.Equal([b.Id, a.Id, c.Id], panel.Items.Select(r => r.Id).ToArray());

        // Unpin Beta -> returns to its natural Auto spot between Alpha and Gamma.
        Top(b.Id).TogglePinCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([a.Id, b.Id, c.Id], panel.Items.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task Auto_sort_follows_recent_activity_until_manual_reorder_and_resets_cleanly()
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase: false));
        await service.LoadAsync();

        var project = service.AddProject("/tmp/octopus-auto-manual");
        var t0 = new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero);

        var a = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "A", CreatedAt = t0.AddMinutes(1) };
        var aChild = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "A-child", ParentItemId = a.Id, CreatedAt = t0.AddMinutes(2) };
        var b = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "B", CreatedAt = t0.AddMinutes(3) };
        var c = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "C", CreatedAt = t0.AddMinutes(4) };
        service.AddItem(project, a);
        service.AddItem(project, aChild);
        service.AddItem(project, b);
        service.AddItem(project, c);

        // Auto mode with no activity yet keeps creation order.
        Assert.Equal([a.Id, b.Id, c.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // Live activity on C bubbles C to the top in Auto mode.
        service.TouchItemActivity(c.Id, t0.AddMinutes(10));
        Assert.Equal([c.Id, a.Id, b.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // Live activity on A's child bubbles parent A (with its child) above C in Auto mode.
        service.TouchItemActivity(aChild.Id, t0.AddMinutes(12));
        Assert.Equal([a.Id, c.Id, b.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());
        Assert.Equal([a.Id, aChild.Id, c.Id, b.Id], project.Items.Select(i => i.Id).ToArray());

        // User manually moves B to top -> switches to Manual mode.
        service.MoveItemToEdge(b.Id, toTop: true);
        Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
        Assert.Equal([b.Id, a.Id, c.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // Activity on C in Manual mode does NOT jump C above B.
        service.TouchItemActivity(c.Id, t0.AddMinutes(20));
        Assert.Equal([b.Id, a.Id, c.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // New top-level session added in Manual mode goes to the top of unpinned items while preserving manual order.
        var d = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "D", CreatedAt = t0.AddMinutes(21) };
        service.AddItem(project, d);
        Assert.Equal(d.Id, project.Items[^1].Id);
        Assert.Equal([d.Id, b.Id, a.Id, c.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());

        // Reset back to Auto -> C (most recent activity at t0+20) comes first, then A (t0+12), then B and D by creation order.
        service.ResetItemOrder(project.Id);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);
        Assert.Empty(project.ManualItemOrder);
        Assert.Equal([c.Id, a.Id, b.Id, d.Id], ProjectItemOrder.OrderTopLevelSessions(project).Select(i => i.Id).ToArray());
    }

    [Fact]
    public async Task Manual_order_and_pins_persist_per_project_across_restart()
    {
        var store = new InMemoryProjectStore();
        var settings = new InMemorySettingsStore();
        var service1 = new ProjectService(store, new PathComparer(ignoreCase: false), settings);
        await service1.LoadAsync();

        var p1 = service1.AddProject("/tmp/octopus-persist-1");
        var p2 = service1.AddProject("/tmp/octopus-persist-2");

        var lead = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead" };
        var child = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Sub", ParentItemId = lead.Id };
        var second = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Second" };
        var third = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Third" };
        var transientTerm = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "zsh" };
        service1.AddItem(p1, lead);
        service1.AddItem(p1, child);
        service1.AddItem(p1, second);
        service1.AddItem(p1, third);
        service1.AddItem(p1, transientTerm);

        var p2Agent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "P2 Agent" };
        service1.AddItem(p2, p2Agent);

        // Pin Third and manually reorder Lead after Second in p1; leave p2 in Auto mode.
        service1.SetItemPinned(third.Id, true);
        service1.MoveItem(lead.Id, second.Id, after: true);
        await service1.FlushAsync();

        // Reload in a brand-new ProjectService instance (simulating app restart).
        var service2 = new ProjectService(store, new PathComparer(ignoreCase: false), settings);
        await service2.LoadAsync();

        var restored1 = service2.Projects.Single(p => p.Id == p1.Id);
        var restored2 = service2.Projects.Single(p => p.Id == p2.Id);

        Assert.Equal(ProjectItemSortMode.Manual, restored1.ItemSortMode);
        Assert.Equal([third.Id], restored1.PinnedItemIds);
        Assert.Equal([third.Id, second.Id, lead.Id], ProjectItemOrder.OrderTopLevelSessions(restored1).Select(i => i.Id).ToArray());
        Assert.Equal([third.Id, second.Id, lead.Id, child.Id], restored1.Items.Select(i => i.Id).ToArray());

        Assert.Equal(ProjectItemSortMode.Auto, restored2.ItemSortMode);
        Assert.Empty(restored2.PinnedItemIds);
        Assert.Empty(restored2.ManualItemOrder);
    }

    [Fact]
    public async Task Workspace_groups_reorder_within_scope_and_block_cross_workspace_moves()
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase: false));
        await service.LoadAsync();

        var project = service.AddProject("/tmp/octopus-ws-order");
        var ws = service.AddWorkspace(project, new ProjectWorkspace
        {
            Id = "ws-feat",
            Name = "feat/sort",
            Branch = "feat/sort",
            Path = "/tmp/octopus-ws-order-wt",
        });

        var def1 = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Def 1" };
        var def2 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Def 2" };
        var wt1 = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "WT 1", WorkspaceId = ws.Id };
        var wt2 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "WT 2", WorkspaceId = ws.Id };
        service.AddItem(project, def1);
        service.AddItem(project, def2);
        service.AddItem(project, wt1);
        service.AddItem(project, wt2);

        // Cross-workspace move is ignored.
        service.MoveItem(wt2.Id, def1.Id, after: false);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);

        // Reordering within the worktree group succeeds without disturbing default group order.
        service.MoveItem(wt2.Id, wt1.Id, after: false);
        Assert.Equal(ProjectItemSortMode.Manual, project.ItemSortMode);
        var ordered = ProjectItemOrder.OrderTopLevelSessions(project);
        Assert.Equal([def1.Id, def2.Id], ordered.Where(i => i.WorkspaceId is null).Select(i => i.Id).ToArray());
        Assert.Equal([wt2.Id, wt1.Id], ordered.Where(i => i.WorkspaceId == ws.Id).Select(i => i.Id).ToArray());
    }

    [Fact]
    public async Task Remote_host_sync_preserves_sort_mode_pins_and_host_item_order()
    {
        var store = new InMemoryProjectStore();
        var service = new ProjectService(store, new PathComparer(ignoreCase: false));
        await service.LoadAsync();

        var result = service.SyncRemoteHost(
            "host-1",
            [
                new RemoteProjectSnapshot(
                    RemoteId: "rp-1",
                    Path: "/srv/demo",
                    Name: "Demo",
                    Color: null,
                    Icon: null,
                    RemoteImage: null,
                    CachedImage: null,
                    RemoteGroupId: null,
                    Workspaces: null,
                    ItemSortMode: ProjectItemSortMode.Manual,
                    PinnedItemIds: ["item-b"],
                    ManualItemOrder: ["item-b", "item-a"]),
            ]);

        var mirrored = result.ProjectsByRemoteId["rp-1"];
        Assert.Equal(ProjectItemSortMode.Manual, mirrored.ItemSortMode);
        Assert.Equal(["item-b"], mirrored.PinnedItemIds);
        Assert.Equal(["item-b", "item-a"], mirrored.ManualItemOrder);

        var itemA = new ProjectItem { Id = "item-a", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "A" };
        var itemB = new ProjectItem { Id = "item-b", Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "B" };
        service.AddItem(mirrored, itemA, activate: false);
        service.AddItem(mirrored, itemB, activate: false);
        service.ReconcileRemoteItemOrder(mirrored, ["item-b", "item-a"]);

        Assert.Equal(["item-b", "item-a"], mirrored.Items.Select(i => i.Id).ToArray());
        // Adding mirrored items one-by-one must not wipe host-provided pin or manual order metadata.
        Assert.Equal(["item-b"], mirrored.PinnedItemIds);
        Assert.Equal(["item-b", "item-a"], mirrored.ManualItemOrder);

        // Unpinning the last item and resetting Manual -> Auto on host clears client metadata even when snapshot lists are null/empty.
        service.SyncRemoteHost(
            "host-1",
            [
                new RemoteProjectSnapshot(
                    RemoteId: "rp-1",
                    Path: "/srv/demo",
                    Name: "Demo",
                    Color: null,
                    Icon: null,
                    RemoteImage: null,
                    CachedImage: null,
                    RemoteGroupId: null,
                    Workspaces: null,
                    ItemSortMode: ProjectItemSortMode.Auto,
                    PinnedItemIds: null,
                    ManualItemOrder: null),
            ]);
        Assert.Equal(ProjectItemSortMode.Auto, mirrored.ItemSortMode);
        Assert.Empty(mirrored.PinnedItemIds);
        Assert.Empty(mirrored.ManualItemOrder);

        // TouchItemActivity / local reorder calls on a remote mirrored project are ignored so host order stays authoritative.
        var hostTime = new DateTimeOffset(2026, 4, 1, 10, 0, 0, TimeSpan.Zero);
        itemA.LastActivityAt = hostTime;
        service.TouchItemActivity(itemA.Id, hostTime.AddHours(1));
        Assert.Equal(hostTime, itemA.LastActivityAt);
        service.SetItemPinned(itemA.Id, true);
        Assert.Empty(mirrored.PinnedItemIds);
    }

    [Fact]
    public void Noop_move_in_auto_mode_does_not_switch_to_manual()
    {
        var project = new Project { Name = "Demo", Path = "/tmp/demo" };
        var a = new ProjectItem { Id = "a", Kind = ProjectItemKind.Agent, Title = "A", LastActivityAt = new DateTimeOffset(2026, 4, 1, 12, 0, 0, TimeSpan.Zero) };
        var b = new ProjectItem { Id = "b", Kind = ProjectItemKind.Agent, Title = "B", LastActivityAt = new DateTimeOffset(2026, 4, 1, 11, 0, 0, TimeSpan.Zero) };
        project.Items.AddRange([a, b]);

        var changed = ProjectItemOrder.MoveTopLevelItem(project, b.Id, a.Id, after: true);
        Assert.False(changed);
        Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);
    }

    [Fact]
    public void Cyclic_parent_references_never_drop_sessions()
    {
        var project = new Project { Name = "Cycle", Path = "/tmp/cycle" };
        var a = new ProjectItem { Id = "a", Kind = ProjectItemKind.Agent, Title = "A", ParentItemId = "b" };
        var b = new ProjectItem { Id = "b", Kind = ProjectItemKind.Agent, Title = "B", ParentItemId = "a" };
        project.Items.AddRange([a, b]);

        var ordered = ProjectItemOrder.OrderSessionItems(project);
        Assert.Equal(2, ordered.Count);
        Assert.Equal(["a", "b"], ordered.Select(i => i.Id).ToArray());
    }

    [AvaloniaFact, FreshApp]
    public void Filter_matching_only_child_keeps_child_non_top_level_and_non_reorderable()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-filter-child-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var parent = new ProjectItem { Id = "p1", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent Lead" };
            var child = new ProjectItem { Id = "c1", Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "UniqueChildWorker", ParentItemId = "p1" };
            projects.AddItem(project, parent, activate: false);
            projects.AddItem(project, child, activate: false);

            var panel = AppHost.Get<ShellViewModel>().Panel;
            panel.Filter = "UniqueChildWorker";
            Frames.Pump();

            var row = Assert.Single(panel.Items);
            Assert.Equal("c1", row.Id);
            Assert.False(row.IsTopLevel);
            Assert.False(row.CanReorder);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact, FreshApp]
    public void Pointer_drag_lifts_row_displaces_neighbors_and_commits_on_release()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-drag-anim-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var a = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "A" };
            var b = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "B" };
            var c = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "C" };
            projects.AddItem(project, a, activate: true);
            projects.AddItem(project, b, activate: false);
            projects.AddItem(project, c, activate: false);
            Frames.Pump();

            var panel = AppHost.Get<ShellViewModel>().Panel;
            Assert.Equal(["A", "B", "C"], panel.Items.Select(r => r.Title).ToArray());

            ItemRowView FindRow(string id) => window.GetVisualDescendants().OfType<ItemRowView>()
                .First(v => v.DataContext is ItemRowViewModel { IsTopLevel: true } vm && vm.Id == id);

            var aView = FindRow(a.Id);
            var bView = FindRow(b.Id);
            var cView = FindRow(c.Id);

            var cCenter = CenterInWindow(cView.FindControl<Avalonia.Controls.Button>("RowButton")!, window);
            var aCenter = CenterInWindow(aView.FindControl<Avalonia.Controls.Button>("RowButton")!, window);

            window.MouseDown(cCenter, MouseButton.Left);
            Frames.Pump();
            window.MouseMove(new Point(cCenter.X, cCenter.Y - 12), RawInputModifiers.LeftMouseButton);
            Frames.Pump();
            window.MouseMove(aCenter, RawInputModifiers.LeftMouseButton);

            Assert.True(cView.IsDragging);
            Assert.True(cView.CurrentDragOffsetY < -10, $"Expected dragged row offset < -10, got {cView.CurrentDragOffsetY}");
            Assert.True(
                Frames.Until(() => aView.CurrentDragOffsetY > 10 && bView.CurrentDragOffsetY > 10),
                $"Expected neighbors to shift down (A={aView.CurrentDragOffsetY}, B={bView.CurrentDragOffsetY})");

            window.MouseUp(aCenter, MouseButton.Left);

            Assert.True(
                Frames.Until(() => panel.Items.Select(r => r.Title).SequenceEqual(["C", "A", "B"])),
                $"Expected order [C, A, B], got [{string.Join(", ", panel.Items.Select(r => r.Title))}]");
            Assert.Equal(a.Id, project.ActiveItemId);
            Assert.All(window.GetVisualDescendants().OfType<ItemRowView>(), v =>
            {
                Assert.False(v.IsDragging);
                Assert.True(Math.Abs(v.CurrentDragOffsetY) < 0.5);
            });
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact, FreshApp]
    public void Pointer_drag_escape_cancels_and_springs_rows_back_without_reordering()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-drag-cancel-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var a = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "A" };
            var b = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "B" };
            var c = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "C" };
            projects.AddItem(project, a, activate: true);
            projects.AddItem(project, b, activate: false);
            projects.AddItem(project, c, activate: false);
            Frames.Pump();

            var panel = AppHost.Get<ShellViewModel>().Panel;
            ItemRowView FindRow(string id) => window.GetVisualDescendants().OfType<ItemRowView>()
                .First(v => v.DataContext is ItemRowViewModel { IsTopLevel: true } vm && vm.Id == id);

            var aView = FindRow(a.Id);
            var bView = FindRow(b.Id);
            var cView = FindRow(c.Id);

            var aCenter = CenterInWindow(aView.FindControl<Avalonia.Controls.Button>("RowButton")!, window);
            var cCenter = CenterInWindow(cView.FindControl<Avalonia.Controls.Button>("RowButton")!, window);

            window.MouseDown(aCenter, MouseButton.Left);
            Frames.Pump();
            window.MouseMove(new Point(aCenter.X, aCenter.Y + 12), RawInputModifiers.LeftMouseButton);
            Frames.Pump();
            window.MouseMove(cCenter, RawInputModifiers.LeftMouseButton);

            Assert.True(aView.IsDragging);
            Assert.True(Frames.Until(() => bView.CurrentDragOffsetY < -10 && cView.CurrentDragOffsetY < -10));

            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);

            Assert.True(
                Frames.Until(() => !aView.IsDragging
                    && Math.Abs(aView.CurrentDragOffsetY) < 0.5
                    && Math.Abs(bView.CurrentDragOffsetY) < 0.5
                    && Math.Abs(cView.CurrentDragOffsetY) < 0.5));
            Assert.Equal(["A", "B", "C"], panel.Items.Select(r => r.Title).ToArray());
            Assert.Equal(ProjectItemSortMode.Auto, project.ItemSortMode);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact, FreshApp]
    public void Pointer_drag_in_workspace_groups_and_pinned_tier_respects_boundaries()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-drag-ws-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var ws = projects.AddWorkspace(project, new ProjectWorkspace
            {
                Id = "ws-feat",
                Name = "feat/drag",
                Branch = "feat/drag",
                Path = Path.Combine(dir, "wt"),
            });

            var p1 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "P1" };
            var u1 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "U1" };
            var u2 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "U2" };
            var w1 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "W1", WorkspaceId = ws.Id };
            var w2 = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "W2", WorkspaceId = ws.Id };
            projects.AddItem(project, p1, activate: true);
            projects.AddItem(project, u1, activate: false);
            projects.AddItem(project, u2, activate: false);
            projects.AddItem(project, w1, activate: false);
            projects.AddItem(project, w2, activate: false);
            projects.SetItemPinned(p1.Id, true);
            Frames.Pump();

            var panel = AppHost.Get<ShellViewModel>().Panel;
            Assert.True(panel.HasWorkspaces);

            ItemRowView FindRow(string id) => window.GetVisualDescendants().OfType<ItemRowView>()
                .First(v => v.DataContext is ItemRowViewModel { IsTopLevel: true } vm && vm.Id == id);

            // Drag U2 far upward past pinned P1: P1 must stay still, U1 shifts down, U2 lands right under P1.
            var p1View = FindRow(p1.Id);
            var u1View = FindRow(u1.Id);
            var u2View = FindRow(u2.Id);
            var p1Center = CenterInWindow(p1View.FindControl<Avalonia.Controls.Button>("RowButton")!, window);
            var u2Center = CenterInWindow(u2View.FindControl<Avalonia.Controls.Button>("RowButton")!, window);

            window.MouseDown(u2Center, MouseButton.Left);
            Frames.Pump();
            window.MouseMove(new Point(u2Center.X, u2Center.Y - 12), RawInputModifiers.LeftMouseButton);
            Frames.Pump();
            window.MouseMove(new Point(p1Center.X, p1Center.Y - 20), RawInputModifiers.LeftMouseButton);

            Assert.True(u2View.IsDragging);
            Assert.True(Frames.Until(() => u1View.CurrentDragOffsetY > 10));
            Assert.True(Math.Abs(p1View.CurrentDragOffsetY) < 0.5, $"Pinned row should not shift, got {p1View.CurrentDragOffsetY}");

            window.MouseUp(p1Center, MouseButton.Left);
            Assert.True(Frames.Until(() =>
                panel.WorkspaceGroups[0].Items.Select(r => r.Title).SequenceEqual(["P1", "U2", "U1"])));

            // Drag W2 above W1 inside the worktree workspace group.
            var w1View = FindRow(w1.Id);
            var w2View = FindRow(w2.Id);
            var w1Center = CenterInWindow(w1View.FindControl<Avalonia.Controls.Button>("RowButton")!, window);
            var w2Center = CenterInWindow(w2View.FindControl<Avalonia.Controls.Button>("RowButton")!, window);

            window.MouseDown(w2Center, MouseButton.Left);
            Frames.Pump();
            window.MouseMove(new Point(w2Center.X, w2Center.Y - 12), RawInputModifiers.LeftMouseButton);
            Frames.Pump();
            window.MouseMove(w1Center, RawInputModifiers.LeftMouseButton);

            Assert.True(w2View.IsDragging);
            Assert.True(Frames.Until(() => w1View.CurrentDragOffsetY > 10));

            window.MouseUp(w1Center, MouseButton.Left);
            Assert.True(Frames.Until(() =>
                panel.WorkspaceGroups[1].Items.Select(r => r.Title).SequenceEqual(["W2", "W1"])));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static Point CenterInWindow(Control control, Window window)
    {
        var topLeft = control.TranslatePoint(new Point(control.Bounds.Width * 0.5, control.Bounds.Height * 0.5), window);
        Assert.NotNull(topLeft);
        return topLeft.Value;
    }

    [AvaloniaFact, FreshApp]
    public void ItemRowContextMenu_CloseIsDestructiveAndFitsWithoutScrolling()
    {
        AppHost.Get<Appearance.ThemeService>().SetDensity(Octopus.Core.Settings.UiDensityValues.Comfortable);

        var dir = Directory.CreateTempSubdirectory("octopus-ctx-menu-").FullName;
        var window = new MainWindow { Width = 1100, Height = 900 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var project = projects.AddProject(dir);
            var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Alpha" };
            projects.AddItem(project, item);
            Frames.Pump();

            var rowView = window.GetVisualDescendants().OfType<ItemRowView>()
                .First(v => v.DataContext is ItemRowViewModel { IsTopLevel: true } vm && vm.Id == item.Id);
            var rowModel = Assert.IsType<ItemRowViewModel>(rowView.DataContext);

            var menuEntries = ItemRowView.MenuOf(rowModel);
            var closeSpec = menuEntries[1];
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.Rename), menuEntries[0].Header);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.CloseItem), closeSpec.Header);
            Assert.True(closeSpec.IsDestructive);

            var rowButton = rowView.FindControl<Avalonia.Controls.Button>("RowButton")!;
            var menu = Assert.IsType<MenuSurface>(TKCode.Arc.ContextMenu.GetMenu(rowButton));
            Assert.True(double.IsPositiveInfinity(menu.MaxHeight), $"Expected ContextMaxHeight to be Infinity, got {menu.MaxHeight}");

            menu.OpenAt(rowButton, new Point(12, 12), MenuOpenFocus.Surface);
            Frames.Pump();

            var closeEntry = menu.Items.OfType<MenuEntry>().Single(e => e.IsDestructive);
            Assert.Contains(":destructive", closeEntry.Classes);

            var scrollViewer = menu.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            Assert.NotNull(scrollViewer);
            Assert.True(
                scrollViewer.Extent.Height <= scrollViewer.Viewport.Height + 0.5,
                $"Context menu required scrolling: Extent={scrollViewer.Extent.Height}, Viewport={scrollViewer.Viewport.Height}");
            Assert.True(closeEntry.Bounds.Height > 0);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            Directory.Delete(dir, recursive: true);
        }
    }
}
