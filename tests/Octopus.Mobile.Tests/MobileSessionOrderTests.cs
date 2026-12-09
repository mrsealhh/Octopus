using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Unit &amp; headless UI tests for Issue #197: Mobile newest-first / oldest-first session sorting,
/// pinned-first ordering, legacy-host <see cref="RemoteSession.HostOrderIndex"/> fallback,
/// parent-child nesting preservation, and cross-page toggle synchronization.
/// </summary>
public sealed class MobileSessionOrderTests
{
    private static RemoteProject CreateProject()
    {
        var host = new RemoteHost("h1", "MacBook", HostLink.Lan, isPaired: true);
        var project = new RemoteProject(host, "p1", "Octopus", "~/code/Octopus");
        host.Projects.Add(project);
        return project;
    }

    [Fact]
    public void OrderSessions_keeps_pinned_first_sorts_by_max_timestamp_and_preserves_parent_child_nesting()
    {
        var project = CreateProject();
        var t0 = new DateTimeOffset(2026, 6, 1, 8, 0, 0, TimeSpan.Zero);

        var pinnedOld = new RemoteSession(project, "pinned", SessionKind.Agent, "Pinned Old")
        {
            IsPinned = true,
            CreatedAt = t0,
            HostOrderIndex = 0,
        };
        var older = new RemoteSession(project, "older", SessionKind.Agent, "Older")
        {
            CreatedAt = t0.AddMinutes(5),
            LastActivityAt = t0.AddMinutes(10),
            HostOrderIndex = 1,
        };
        var parentWithRecentChild = new RemoteSession(project, "parent", SessionKind.Agent, "Parent")
        {
            CreatedAt = t0.AddMinutes(1),
            HostOrderIndex = 2,
        };
        var recentChild = new RemoteSession(project, "child", SessionKind.Agent, "Recent Child")
        {
            ParentItemId = parentWithRecentChild.Id,
            CreatedAt = t0.AddMinutes(2),
            LastCompletedAt = t0.AddMinutes(30),
            HostOrderIndex = 3,
        };
        var middle = new RemoteSession(project, "middle", SessionKind.Terminal, "Middle")
        {
            CreatedAt = t0.AddMinutes(20),
            HostOrderIndex = 4,
        };

        RemoteSession[] input = [pinnedOld, older, parentWithRecentChild, recentChild, middle];

        // NewestFirst: pinned -> parent (max ts 30m via child) + child -> middle (20m) -> older (10m).
        var newest = MobileSessionOrder.OrderSessions(input, MobileSessionSortOrder.NewestFirst);
        Assert.Equal(["pinned", "parent", "child", "middle", "older"], newest.Select(s => s.Id).ToArray());

        // OldestFirst: pinned -> older (10m) -> middle (20m) -> parent (30m) + child.
        var oldest = MobileSessionOrder.OrderSessions(input, MobileSessionSortOrder.OldestFirst);
        Assert.Equal(["pinned", "older", "middle", "parent", "child"], oldest.Select(s => s.Id).ToArray());
    }

    [Fact]
    public void OrderSessions_falls_back_to_HostOrderIndex_for_legacy_hosts_without_timestamps()
    {
        var project = CreateProject();
        var a = new RemoteSession(project, "a", SessionKind.Terminal, "A") { HostOrderIndex = 0 };
        var b = new RemoteSession(project, "b", SessionKind.Terminal, "B") { HostOrderIndex = 1 };
        var c = new RemoteSession(project, "c", SessionKind.Terminal, "C") { HostOrderIndex = 2 };

        var newest = MobileSessionOrder.OrderSessions([c, a, b], MobileSessionSortOrder.NewestFirst);
        Assert.Equal(["a", "b", "c"], newest.Select(s => s.Id).ToArray());

        var oldest = MobileSessionOrder.OrderSessions([c, a, b], MobileSessionSortOrder.OldestFirst);
        Assert.Equal(["c", "b", "a"], oldest.Select(s => s.Id).ToArray());
    }

    [Fact]
    public void SessionSortOrder_preference_persists_to_disk_with_aot_json()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-mobile-sort-pref-").FullName;
        try
        {
            MobilePreferences.Current.ResetToDefaults();
            MobilePreferences.Current.Load(dir);
            Assert.Equal(MobileSessionSortOrder.NewestFirst, MobilePreferences.Current.SessionSortOrder);

            MobilePreferences.Current.SessionSortOrder = MobileSessionSortOrder.OldestFirst;
            MobilePreferences.Current.ResetToDefaults();
            MobilePreferences.Current.Load(dir);
            Assert.Equal(MobileSessionSortOrder.OldestFirst, MobilePreferences.Current.SessionSortOrder);
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void Sort_toggle_syncs_between_HostViewModel_and_ProjectHubViewModel_and_renders_chips()
    {
        MobilePreferences.Current.ResetToDefaults();
        try
        {
            using var phone = new Phone();
            var host = phone.Workspace.Hosts[0];
            var project = host.Projects[0];

            // Configure deterministic timestamps on the 3 sessions in Octopus project.
            var t0 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
            project.Sessions[0].CreatedAt = t0;
            project.Sessions[0].LastActivityAt = t0.AddMinutes(1);
            project.Sessions[1].CreatedAt = t0;
            project.Sessions[1].LastActivityAt = t0.AddMinutes(30);
            project.Sessions[2].CreatedAt = t0;
            project.Sessions[2].LastActivityAt = t0.AddMinutes(10);

            phone.Shell.ShowHost(host);
            Phone.Settle();
            var hostPage = phone.Top<HostPage>();
            var hostVm = (HostViewModel)hostPage.DataContext!;
            Assert.NotNull(hostPage.FindControl<Button>("SessionSortToggleChip"));

            var section = hostVm.Sections.Single(s => ReferenceEquals(s.Project, project));
            Assert.Equal(
                [project.Sessions[1].Id, project.Sessions[2].Id, project.Sessions[0].Id],
                section.DisplayedSessions.Select(r => r.Session.Id).ToArray());

            // Open ProjectHubViewModel for the same project and toggle sort order from HostViewModel.
            using var hubVm = new ProjectHubViewModel(project, phone.Workspace, phone.Shell);
            Assert.Equal(
                [project.Sessions[1].Id, project.Sessions[2].Id, project.Sessions[0].Id],
                hubVm.Sessions.Select(r => r.Session.Id).ToArray());

            hostVm.ToggleSessionSortOrderCommand.Execute(null);
            Phone.Pump();

            Assert.Equal(MobileSessionSortOrder.OldestFirst, MobilePreferences.Current.SessionSortOrder);
            Assert.False(hostVm.IsNewestFirst);
            Assert.False(hubVm.IsNewestFirst);
            Assert.Equal(
                [project.Sessions[0].Id, project.Sessions[2].Id, project.Sessions[1].Id],
                section.DisplayedSessions.Select(r => r.Session.Id).ToArray());
            Assert.Equal(
                [project.Sessions[0].Id, project.Sessions[2].Id, project.Sessions[1].Id],
                hubVm.Sessions.Select(r => r.Session.Id).ToArray());

            // Verify ProjectHubPage also renders the sort chip.
            phone.Shell.ShowProjectHub(project, ProjectHubViewModel.TabSessions);
            Phone.Settle();
            var hubPage = phone.Top<ProjectHubPage>();
            Assert.NotNull(hubPage.FindControl<Button>("HubSessionSortToggleChip"));
        }
        finally
        {
            MobilePreferences.Current.ResetToDefaults();
        }
    }
}
