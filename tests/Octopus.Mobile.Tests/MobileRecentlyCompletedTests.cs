using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.Core.Projects;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Unit &amp; headless UI tests for Issue #197: <see cref="MobileSessionReadStore"/> and the Mobile Home
/// collapsible "In Progress / Recently Completed" cross-host module (<c>DevicesRecentActivityCard</c>).
/// </summary>
public sealed class MobileRecentlyCompletedTests
{
    [Fact]
    public void ReadStore_initializes_baseline_on_first_launch_tracks_mark_read_and_persists()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-mobile-reads-").FullName;
        try
        {
            var launchTime = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            MobileSessionReadStore.Current.Load(dir, now: launchTime);
            Assert.Equal(launchTime, MobileSessionReadStore.Current.BaselineUtc);

            // Historical completions predating first launch are NOT unread.
            Assert.False(MobileSessionReadStore.Current.IsUnread("h1", "old-1", launchTime.AddMinutes(-5)));
            Assert.False(MobileSessionReadStore.Current.IsUnread("h1", "at-baseline", launchTime));

            // New completions after baseline ARE unread.
            var after1 = launchTime.AddMinutes(2);
            var after2 = launchTime.AddMinutes(4);
            Assert.True(MobileSessionReadStore.Current.IsUnread("h1", "s1", after1));
            Assert.True(MobileSessionReadStore.Current.IsUnread("h1", "s2", after2));

            // MarkRead clears single session without affecting sibling.
            MobileSessionReadStore.Current.MarkRead("h1", "s1", after1.AddSeconds(10));
            Assert.False(MobileSessionReadStore.Current.IsUnread("h1", "s1", after1));
            Assert.True(MobileSessionReadStore.Current.IsUnread("h1", "s2", after2));

            // A newer completion on s1 becomes unread again!
            var after1Again = after1.AddMinutes(5);
            Assert.True(MobileSessionReadStore.Current.IsUnread("h1", "s1", after1Again));

            // Reload from disk preserves baseline and per-session read timestamps.
            MobileSessionReadStore.Current.ResetForTests(launchTime.AddDays(-10));
            MobileSessionReadStore.Current.Load(dir, now: launchTime.AddHours(1));
            Assert.Equal(launchTime, MobileSessionReadStore.Current.BaselineUtc);
            Assert.False(MobileSessionReadStore.Current.IsUnread("h1", "s1", after1));
            Assert.True(MobileSessionReadStore.Current.IsUnread("h1", "s1", after1Again));
            Assert.True(MobileSessionReadStore.Current.IsUnread("h1", "s2", after2));

            // MarkAllRead clears everything up to the given timestamp.
            MobileSessionReadStore.Current.MarkAllRead(after1Again.AddSeconds(1));
            Assert.False(MobileSessionReadStore.Current.IsUnread("h1", "s1", after1Again));
            Assert.False(MobileSessionReadStore.Current.IsUnread("h1", "s2", after2));
        }
        finally
        {
            MobileSessionReadStore.Current.ResetForTests();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public void HostsViewModel_dedups_cross_host_enforces_7day_window_top5_to_20_smart_tab_and_mark_read()
    {
        var now = DateTimeOffset.UtcNow;
        MobileSessionReadStore.Current.ResetForTests(now.AddHours(-2));
        try
        {
            using var phone = new Phone();
            var workspace = phone.Workspace;
            // Clear default demo sessions so this test has a deterministic controlled dataset.
            foreach (var h in workspace.Hosts)
            {
                foreach (var p in h.Projects) p.Sessions.Clear();
            }

            var mac = workspace.Hosts[0];
            var station = workspace.Hosts[1];
            var macProject = mac.Projects[0];
            var stationProject = station.Projects[0];

            // 1. Cross-host duplicate session ("shared-1"): mirror on mac (IsExecutedRemotely=true) vs real on station (IsExecutedRemotely=false).
            var mirrorCompleted = new RemoteSession(macProject, "shared-1", SessionKind.Agent, "Shared Task (Mirror)")
            {
                Activity = SessionActivity.Idle,
                ExecutionHostId = station.Id,
                ExecutionHostName = station.Name,
                LastCompletedAt = now.AddMinutes(-3),
                LastOutcome = SessionOutcome.Completed,
            };
            var canonicalCompleted = new RemoteSession(stationProject, "shared-1", SessionKind.Agent, "Shared Task (Real)")
            {
                Activity = SessionActivity.Idle,
                LastCompletedAt = now.AddMinutes(-3),
                LastOutcome = SessionOutcome.Completed,
            };
            macProject.Sessions.Add(mirrorCompleted);
            stationProject.Sessions.Add(canonicalCompleted);

            // 2. Session older than 7 days -> must be excluded.
            macProject.Sessions.Add(new RemoteSession(macProject, "expired-1", SessionKind.Agent, "Expired")
            {
                Activity = SessionActivity.Idle,
                LastCompletedAt = now.AddDays(-8),
                LastOutcome = SessionOutcome.Completed,
            });

            // 3. Cancelled session -> must be excluded even if LastCompletedAt were somehow set.
            macProject.Sessions.Add(new RemoteSession(macProject, "cancelled-1", SessionKind.Agent, "Cancelled")
            {
                Activity = SessionActivity.Idle,
                LastOutcome = SessionOutcome.Cancelled,
            });

            // 4. Add 6 more completed sessions (total 7 valid completed -> top 5 collapsed, 7 expanded).
            for (var i = 1; i <= 6; i++)
            {
                macProject.Sessions.Add(new RemoteSession(macProject, $"done-{i}", SessionKind.Agent, $"Done #{i}")
                {
                    Activity = i == 1 ? SessionActivity.Error : SessionActivity.Idle,
                    LastCompletedAt = now.AddMinutes(-10 - i),
                    LastOutcome = i == 1 ? SessionOutcome.Error : SessionOutcome.Completed,
                });
            }

            Phone.Pump();
            var hostsPage = phone.Top<HostsPage>();
            var hostsVm = (HostsViewModel)hostsPage.DataContext!;

            // Verify DevicesRecentActivityCard exists in the visual tree below DevicesAttentionCard.
            var activityView = hostsPage.GetVisualDescendants().OfType<ActivityTabView>().Single();
            var attentionCard = activityView.FindControl<Border>("DevicesAttentionCard");
            var recentCard = activityView.FindControl<Border>("DevicesRecentActivityCard");
            Assert.NotNull(attentionCard);
            Assert.NotNull(recentCard);
            Assert.True(hostsVm.HasRecentActivityModule);

            // Smart default tab: 0 working sessions -> defaults to Recently Completed tab!
            Assert.Equal(HostsViewModel.RecentTabCompleted, hostsVm.SelectedRecentTab);
            Assert.True(hostsVm.IsRecentCompletedTab);

            // Deduplicated count is 7 (shared-1 deduplicated preferring canonical !IsExecutedRemotely, expired + cancelled excluded).
            Assert.Equal(7, hostsVm.TotalRecentlyCompletedCount);
            Assert.Equal(5, hostsVm.RecentlyCompletedSessions.Count);
            Assert.True(hostsVm.CanExpandRecentlyCompleted);
            Assert.Same(canonicalCompleted, hostsVm.RecentlyCompletedSessions[0].Session);
            Assert.Equal(7, hostsVm.UnreadCompletedCount);
            Assert.True(hostsVm.HasUnreadCompleted);
            Assert.True(hostsVm.ShowMarkAllReadAction);

            // Expand to show all (up to 20).
            hostsVm.ToggleRecentCompletedShowAllCommand.Execute(null);
            Phone.Pump();
            Assert.Equal(7, hostsVm.RecentlyCompletedSessions.Count);

            // Tapping the first card marks it read and navigates to the session.
            hostsVm.RecentlyCompletedSessions[0].OpenCommand.Execute(null);
            Phone.Settle();
            Assert.False(MobileSessionReadStore.Current.IsUnread(station.Id, canonicalCompleted.Id, canonicalCompleted.LastCompletedAt));
            Assert.Equal(6, hostsVm.UnreadCompletedCount);

            // Navigate back (OnRevealed refreshes relative times).
            phone.Shell.Back();
            Phone.Settle();
            hostsVm.RefreshRelativeTimes(now.AddHours(2));
            Assert.Contains("2", hostsVm.RecentlyCompletedSessions[0].RelativeTimeText, StringComparison.Ordinal);

            // Mark all read clears all unread badges.
            hostsVm.MarkAllCompletedReadCommand.Execute(null);
            Phone.Pump();
            Assert.Equal(0, hostsVm.UnreadCompletedCount);
            Assert.False(hostsVm.HasUnreadCompleted);
            Assert.All(hostsVm.RecentlyCompletedSessions, r => Assert.False(r.IsUnread));
        }
        finally
        {
            MobileSessionReadStore.Current.ResetForTests();
        }
    }

    [AvaloniaFact]
    public void HostsViewModel_caps_expanded_completed_list_at_20_and_defaults_to_Working_when_active()
    {
        var now = DateTimeOffset.UtcNow;
        MobileSessionReadStore.Current.ResetForTests(now.AddDays(-1));
        try
        {
            using var phone = new Phone();
            var workspace = phone.Workspace;
            foreach (var h in workspace.Hosts)
            {
                foreach (var p in h.Projects) p.Sessions.Clear();
            }

            var mac = workspace.Hosts[0];
            var project = mac.Projects[0];

            project.Sessions.Add(new RemoteSession(project, "active-1", SessionKind.Agent, "Working Now")
            {
                Activity = SessionActivity.Working,
                LastActivityAt = now,
            });
            for (var i = 1; i <= 25; i++)
            {
                project.Sessions.Add(new RemoteSession(project, $"c-{i}", SessionKind.Agent, $"Completed {i}")
                {
                    Activity = SessionActivity.Idle,
                    LastCompletedAt = now.AddMinutes(-i),
                    LastOutcome = SessionOutcome.Completed,
                });
            }

            Phone.Pump();
            var hostsVm = (HostsViewModel)phone.Top<HostsPage>().DataContext!;

            // Smart default tab: Working session exists -> defaults to Working tab.
            Assert.Equal(HostsViewModel.RecentTabWorking, hostsVm.SelectedRecentTab);
            Assert.Single(hostsVm.WorkingSessions);

            // Capped at 20 total, showing 5 collapsed and 20 expanded.
            Assert.Equal(20, hostsVm.TotalRecentlyCompletedCount);
            Assert.Equal(5, hostsVm.RecentlyCompletedSessions.Count);

            hostsVm.ToggleRecentCompletedShowAllCommand.Execute(null);
            Phone.Pump();
            Assert.Equal(20, hostsVm.RecentlyCompletedSessions.Count);
        }
        finally
        {
            MobileSessionReadStore.Current.ResetForTests();
        }
    }
}
