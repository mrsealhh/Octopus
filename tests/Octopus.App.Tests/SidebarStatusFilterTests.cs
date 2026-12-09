using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Activity;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Headless UI &amp; ViewModel tests for Issue #266: Desktop sidebar quick status filter ("All / Working / Completed").
/// Covers tree-before-filter preservation, waiting-first ordering, completed recency ordering, empty worktree hiding,
/// drag-reorder protection, per-project persistence, live activity transitions, and contextual empty state reset.
/// </summary>
public sealed class SidebarStatusFilterTests
{
    [AvaloniaFact, FreshApp]
    public void Status_filter_classifies_trees_orders_buckets_and_keeps_fresh_idle_terminals_only_in_All()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-sidebar-filter-").FullName;
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var activity = AppHost.Get<IItemActivityService>();
            var panel = AppHost.Get<ShellViewModel>().Panel;

            var project = projects.AddProject(dir);
            Frames.Pump();
            Assert.False(panel.ShowStatusFilter);

            var t0 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);

            // 1. Fresh never-run idle terminal -> only in All.
            var freshTerminal = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Fresh Shell", CreatedAt = t0 };
            // 2. Working root.
            var workingRoot = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Working Root", Surface = AgentSurface.Gui, CreatedAt = t0.AddMinutes(1) };
            // 3. Waiting root (must appear before Working in Working tab).
            var waitingRoot = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Waiting Root", Surface = AgentSurface.Gui, CreatedAt = t0.AddMinutes(2) };
            // 4. Idle parent (previously completed) with a Working child -> stays intact in Working, NOT in Completed.
            var parentWithWorkingChild = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Lead With Active Child",
                Surface = AgentSurface.Gui,
                CreatedAt = t0.AddMinutes(3),
                LastCompletedAt = t0.AddMinutes(4),
                LastOutcome = SessionOutcome.Completed,
            };
            var workingChild = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "codex",
                Title = "Active Worker",
                ParentItemId = parentWithWorkingChild.Id,
                Surface = AgentSurface.Gui,
                CreatedAt = t0.AddMinutes(4),
            };
            // 5. Completed earlier.
            var completedOlder = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Completed Older",
                Surface = AgentSurface.Gui,
                CreatedAt = t0.AddMinutes(5),
                LastCompletedAt = t0.AddMinutes(10),
                LastOutcome = SessionOutcome.Completed,
            };
            // 6. Completed newer (error outcome).
            var completedNewer = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "codex",
                Title = "Completed Newer Error",
                Surface = AgentSurface.Gui,
                CreatedAt = t0.AddMinutes(6),
                LastCompletedAt = t0.AddMinutes(20),
                LastOutcome = SessionOutcome.Error,
            };
            // 7. Idle parent (never ran) with a completed child -> stays intact in Completed.
            var parentWithCompletedChild = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "claude",
                Title = "Lead With Completed Child",
                Surface = AgentSurface.Gui,
                CreatedAt = t0.AddMinutes(7),
            };
            var completedChild = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = "codex",
                Title = "Completed Child",
                ParentItemId = parentWithCompletedChild.Id,
                Surface = AgentSurface.Gui,
                CreatedAt = t0.AddMinutes(8),
                LastCompletedAt = t0.AddMinutes(15),
                LastOutcome = SessionOutcome.Completed,
            };

            projects.AddItem(project, freshTerminal);
            projects.AddItem(project, workingRoot);
            projects.AddItem(project, waitingRoot);
            projects.AddItem(project, parentWithWorkingChild);
            projects.AddItem(project, workingChild);
            projects.AddItem(project, completedOlder);
            projects.AddItem(project, completedNewer);
            projects.AddItem(project, parentWithCompletedChild);
            projects.AddItem(project, completedChild);

            activity.ReportStatus(workingRoot.Id, ItemActivity.Working);
            activity.ReportStatus(waitingRoot.Id, ItemActivity.Waiting);
            activity.ReportStatus(workingChild.Id, ItemActivity.Working);
            Frames.Pump();

            // 7 top-level trees total: 3 Working (waitingRoot, workingRoot, parentWithWorkingChild),
            // 3 Completed (completedNewer, parentWithCompletedChild, completedOlder), 1 fresh idle only in All.
            Assert.True(panel.ShowStatusFilter);
            Assert.Equal(7, panel.AllCount);
            Assert.Equal(3, panel.WorkingCount);
            Assert.Equal(3, panel.CompletedCount);
            Assert.True(panel.HasWaiting);

            // Switch to Working: waiting first, parent+child hierarchy preserved (not orphaned).
            panel.SelectWorkingFilterCommand.Execute(null);
            Frames.Pump();
            Assert.Equal(SessionStatusFilter.Working, panel.StatusFilter);
            Assert.Equal(3, panel.Items.Count);
            Assert.Equal(waitingRoot.Id, panel.Items[0].Id);
            var nestedParent = panel.Items.Single(r => r.Id == parentWithWorkingChild.Id);
            Assert.Single(nestedParent.SpawnedChildren);
            Assert.Equal(workingChild.Id, nestedParent.SpawnedChildren[0].Id);
            Assert.DoesNotContain(panel.Items, r => r.Id == freshTerminal.Id);

            // Switch to Completed: sorted by LastCompletedAt desc (20m, 15m via child, 10m); fresh terminal excluded.
            panel.SelectCompletedFilterCommand.Execute(null);
            Frames.Pump();
            Assert.Equal(
                [completedNewer.Id, parentWithCompletedChild.Id, completedOlder.Id],
                panel.Items.Select(r => r.Id).ToArray());
            var completedParentRow = panel.Items.Single(r => r.Id == parentWithCompletedChild.Id);
            Assert.Single(completedParentRow.SpawnedChildren);
            Assert.Equal(completedChild.Id, completedParentRow.SpawnedChildren[0].Id);
            Assert.DoesNotContain(panel.Items, r => r.Id == freshTerminal.Id);
            Assert.DoesNotContain(panel.Items, r => r.Id == parentWithWorkingChild.Id);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Status_filter_hides_empty_worktree_groups_blocks_reorder_persists_per_project_and_updates_live()
    {
        var dirA = Directory.CreateTempSubdirectory("octopus-sidebar-filter-a-").FullName;
        var dirB = Directory.CreateTempSubdirectory("octopus-sidebar-filter-b-").FullName;
        var window = new MainWindow();
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var projects = AppHost.Get<IProjectService>();
            var activity = AppHost.Get<IItemActivityService>();
            var settings = AppHost.Get<ISettingsStore>();
            var panel = AppHost.Get<ShellViewModel>().Panel;

            var projectA = projects.AddProject(dirA, "Project A");
            var wsFeature = projects.AddWorkspace(projectA, new ProjectWorkspace
            {
                Id = "ws-feat",
                Name = "feat",
                Branch = "feat/filter",
                Path = Path.Combine(dirA, "wt-feat"),
            });
            var wsEmpty = projects.AddWorkspace(projectA, new ProjectWorkspace
            {
                Id = "ws-empty",
                Name = "empty",
                Branch = "feat/empty",
                Path = Path.Combine(dirA, "wt-empty"),
            });

            var defaultIdle = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Default Shell" };
            var featWorking = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Feature Agent", WorkspaceId = wsFeature.Id, Surface = AgentSurface.Gui };
            var emptyWsIdle = new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "Empty Branch Shell", WorkspaceId = wsEmpty.Id };

            projects.AddItem(projectA, defaultIdle);
            projects.AddItem(projectA, featWorking);
            projects.AddItem(projectA, emptyWsIdle);
            activity.ReportStatus(featWorking.Id, ItemActivity.Working);
            Frames.Pump();

            // Verify 3-segment pill bar is rendered in the visual tree.
            Assert.NotNull(window.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Name == "StatusFilterBar"));

            // In All mode, all 3 workspace groups are visible and reorder is enabled.
            Assert.Equal(3, panel.WorkspaceGroups.Count);
            Assert.All(panel.Items, row => Assert.True(row.CanReorder));

            // Switch to Working: empty workspace groups (default + wsEmpty) are hidden; reorder is disabled.
            panel.SelectWorkingFilterCommand.Execute(null);
            Frames.Pump();
            var visibleGroup = Assert.Single(panel.WorkspaceGroups);
            Assert.Equal(wsFeature.Id, visibleGroup.Workspace?.Id);
            Assert.All(panel.Items, row => Assert.False(row.CanReorder));

            // Attempt MoveItemRelative while filtered: must not switch to Manual or corrupt ManualItemOrder.
            panel.MoveItemRelative(featWorking.Id, defaultIdle.Id, after: false);
            Assert.Equal(ProjectItemSortMode.Auto, projectA.ItemSortMode);
            Assert.Empty(projectA.ManualItemOrder);

            // Persisted in settings per project.Id.
            Assert.Equal(SessionStatusFilter.Working, settings.Current.Sidebar.ProjectStatusFilters[projectA.Id]);

            // Live transition: when featWorking finishes, Working bucket becomes empty -> contextual empty state shows!
            activity.ReportStatus(featWorking.Id, ItemActivity.Idle);
            Frames.Pump();
            Assert.Equal(0, panel.WorkingCount);
            Assert.Equal(1, panel.CompletedCount);
            Assert.Empty(panel.Items);
            Assert.Empty(panel.WorkspaceGroups);
            Assert.True(panel.ShowFilteredEmptyState);
            Assert.False(panel.NoItems);

            // Switching to Project B defaults to All; switching back to Project A restores Working.
            var projectB = projects.AddProject(dirB, "Project B");
            projects.AddItem(projectB, new ProjectItem { Kind = ProjectItemKind.Terminal, Title = "B Shell" });
            Frames.Pump();
            Assert.Equal(SessionStatusFilter.All, panel.StatusFilter);
            Assert.False(settings.Current.Sidebar.ProjectStatusFilters.ContainsKey(projectB.Id));

            projects.SetCurrent(projectA.Id);
            Frames.Pump();
            Assert.Equal(SessionStatusFilter.Working, panel.StatusFilter);

            // One-click reset returns to All and removes entry from persisted settings.
            panel.ResetStatusFilterCommand.Execute(null);
            Frames.Pump();
            Assert.Equal(SessionStatusFilter.All, panel.StatusFilter);
            Assert.False(settings.Current.Sidebar.ProjectStatusFilters.ContainsKey(projectA.Id));
            Assert.Equal(3, panel.Items.Count);
            Assert.False(panel.ShowFilteredEmptyState);
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
            try { Directory.Delete(dirA, true); } catch (IOException) { }
            try { Directory.Delete(dirB, true); } catch (IOException) { }
        }
    }
}
