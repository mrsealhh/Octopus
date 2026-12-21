using AwA.Arc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Services;
using Octopus.App.Sidebar;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

public sealed class SidebarDragAndParityTests
{
    [Fact]
    public void SidebarState_drag_operations_reorder_group_move_ungroup_and_reorder_sessions()
    {
        var state = new AwSidebarState();
        state.SetProjects(
            [
                new AwProjectChipItem("p1", "Alpha", "/tmp/a"),
                new AwProjectChipItem("p2", "Beta", "/tmp/b"),
                new AwProjectChipItem("p3", "Gamma", "/tmp/c"),
            ],
            []);

        var reorderedEvents = 0;
        var groupedEvents = 0;
        var movedEvents = 0;
        var ungroupedEvents = 0;
        var sessionReorderedEvents = 0;

        state.ProjectReordered += (_, _) => reorderedEvents++;
        state.ProjectGrouped += (_, _) => groupedEvents++;
        state.ProjectMovedToGroup += (_, _) => movedEvents++;
        state.ProjectUngrouped += (_, _) => ungroupedEvents++;
        state.SessionReordered += (_, _) => sessionReorderedEvents++;

        // Reorder p3 before p1
        Assert.True(state.ReorderProject("p3", "p1", insertAfter: false));
        Assert.Equal(["p3", "p1", "p2"], state.Projects.Select(static p => p.Id).ToArray());
        Assert.Equal(1, reorderedEvents);

        // Drop p1 onto p2 to form a group
        Assert.True(state.GroupProjects("p1", "p2", "My Group"));
        Assert.Single(state.Groups);
        var groupId = state.Groups[0].Id;
        Assert.Equal(groupId, state.Projects.Single(p => p.Id == "p1").GroupId);
        Assert.Equal(groupId, state.Projects.Single(p => p.Id == "p2").GroupId);
        Assert.Equal(1, groupedEvents);

        // Move p3 into the new group
        Assert.True(state.MoveProjectToGroup("p3", groupId));
        Assert.Equal(groupId, state.Projects.Single(p => p.Id == "p3").GroupId);
        Assert.Equal(1, movedEvents);

        // Ungroup p3 back out
        Assert.True(state.UngroupProject("p3"));
        Assert.Null(state.Projects.Single(p => p.Id == "p3").GroupId);
        Assert.Equal(1, ungroupedEvents);

        // Session reorder within same project + workspace
        state.SetProjectSessions(
            "p1",
            [
                new AwSessionRowItem("s1", "p1", "First", ProjectItemKind.Agent, AgentId: "claude"),
                new AwSessionRowItem("s2", "p1", "Second", ProjectItemKind.Agent, AgentId: "codex"),
            ]);
        Assert.True(state.ReorderSession("p1", "s2", "s1", insertAfter: false));
        Assert.Equal(["s2", "s1"], state.GetFilteredSessions("p1").Select(static s => s.Id).ToArray());
        Assert.Equal(1, sessionReorderedEvents);
    }

    [Fact]
    public void SidebarState_ActiveSessionId_change_notifies_Changed_for_panel_sync()
    {
        var state = new AwSidebarState();
        var changedCount = 0;
        state.Changed += (_, _) => changedCount++;

        state.ActiveSessionId = "item-1";
        state.ActiveSessionId = "item-2";

        Assert.Equal(2, changedCount);
        Assert.Equal("item-2", state.ActiveSessionId);
    }

    [Fact]
    public async Task WorkbenchRuntime_persists_sidebar_drag_reorder_and_grouping_to_project_service()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(session.Paths.CacheDirectory);
        Directory.CreateDirectory(session.Paths.Home);

        var realOctopus = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus");
        Assert.False(session.Paths.DataDirectory.StartsWith(realOctopus, StringComparison.OrdinalIgnoreCase));

        try
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = session.Platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(session.Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(session.Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(session.Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(session.Paths.Home)));
            };

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            var projectService = AwAppHost.Get<IProjectService>();
            await runtime.InitializeAsync(ct);

            var dirA = Path.Combine(session.Paths.Root, "proj-a");
            var dirB = Path.Combine(session.Paths.Root, "proj-b");
            var dirC = Path.Combine(session.Paths.Root, "proj-c");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            Directory.CreateDirectory(dirC);

            var pA = await runtime.AddProjectAsync(dirA, "Alpha", activate: true, ct);
            var pB = await runtime.AddProjectAsync(dirB, "Beta", activate: false, ct);
            var pC = await runtime.AddProjectAsync(dirC, "Gamma", activate: false, ct);

            // Reorder Gamma before Alpha via SidebarState drag event
            Assert.True(runtime.SidebarState.ReorderProject(pC.Id, pA.Id, insertAfter: false));
            Assert.Equal(pC.Id, projectService.Projects[0].Id);

            // Group Alpha onto Beta via SidebarState drag event
            Assert.True(runtime.SidebarState.GroupProjects(pA.Id, pB.Id));
            Assert.Single(projectService.Groups);
            var groupId = projectService.Groups[0].Id;
            Assert.Equal(groupId, projectService.Projects.Single(p => p.Id == pA.Id).GroupId);
            Assert.Equal(groupId, projectService.Projects.Single(p => p.Id == pB.Id).GroupId);

            // Ungroup Alpha via SidebarState drag event
            Assert.True(runtime.SidebarState.UngroupProject(pA.Id));
            Assert.Null(projectService.Projects.Single(p => p.Id == pA.Id).GroupId);
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
            AppLangResources.SetLanguage("zh-CN");
            ArcThemeManager.Apply(ArcThemeState.Default);
        }
    }
}
