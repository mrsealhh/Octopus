using Octopus.Core.Projects;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class ProjectScheduleStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("octopus-schedule-store-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private FixedAppPaths Paths() => new(_dir);

    [Fact]
    public void Calculator_computes_once_daily_weekly_and_cron_in_explicit_timezone()
    {
        var shanghai = ProjectScheduleCalculator.ResolveTimeZoneOrLocal("Asia/Shanghai");
        Assert.Equal(TimeSpan.FromHours(8), shanghai.BaseUtcOffset);

        // 2026-12-09 08:30+08:00 (Wednesday) == 2026-12-09 00:30Z
        var now = new DateTimeOffset(2026, 12, 9, 0, 30, 0, TimeSpan.Zero);

        var daily = new ProjectSchedule
        {
            Kind = ProjectScheduleKind.Daily,
            TimeOfDay = "09:00",
            TimeZoneId = "Asia/Shanghai",
            Enabled = true,
        };
        var dailyNext = ProjectScheduleCalculator.ComputeNextRun(daily, now);
        Assert.NotNull(dailyNext);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.FromHours(8)), dailyNext!.Value.ToOffset(TimeSpan.FromHours(8)));

        // After 09:00+08:00, daily advances to next day 09:00+08:00.
        var afterDaily = new DateTimeOffset(2026, 12, 9, 1, 0, 0, TimeSpan.Zero);
        var dailyNextDay = ProjectScheduleCalculator.ComputeNextRun(daily, afterDaily);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.FromHours(8)), dailyNextDay!.Value.ToOffset(TimeSpan.FromHours(8)));

        // Weekly on Monday(1) and Friday(5) at 18:30+08:00 -> from Wed 2026-12-09, next is Fri 2026-12-11.
        var weekly = new ProjectSchedule
        {
            Kind = ProjectScheduleKind.Weekly,
            TimeOfDay = "18:30",
            DaysOfWeek = [5, 1],
            TimeZoneId = "Asia/Shanghai",
            Enabled = true,
        };
        var weeklyNext = ProjectScheduleCalculator.ComputeNextRun(weekly, now);
        Assert.NotNull(weeklyNext);
        Assert.Equal(new DateTimeOffset(2026, 12, 11, 18, 30, 0, TimeSpan.FromHours(8)), weeklyNext!.Value.ToOffset(TimeSpan.FromHours(8)));

        // Cron: 0 9 * * 1-5 in UTC -> from 2026-12-09 00:30Z -> 2026-12-09 09:00Z.
        var cron = new ProjectSchedule
        {
            Kind = ProjectScheduleKind.Cron,
            Cron = "0 9 * * 1-5",
            TimeZoneId = "UTC",
            Enabled = true,
        };
        var cronNext = ProjectScheduleCalculator.ComputeNextRun(cron, now);
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero), cronNext);

        // Once: returns RunAt if not yet triggered.
        var runAt = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.FromHours(8));
        var once = new ProjectSchedule
        {
            Kind = ProjectScheduleKind.Once,
            RunAt = runAt,
            TimeZoneId = "Asia/Shanghai",
            Enabled = true,
        };
        Assert.Equal(runAt, ProjectScheduleCalculator.ComputeNextRun(once, now));
        once.LastTriggeredScheduledAt = runAt;
        Assert.Null(ProjectScheduleCalculator.ComputeNextRun(once, now));
    }

    [Fact]
    public void Calculator_evaluates_due_dedup_skip_and_run_once_misfire_policies()
    {
        var planned = new DateTimeOffset(2026, 12, 9, 9, 0, 0, TimeSpan.Zero);
        var schedule = new ProjectSchedule
        {
            Kind = ProjectScheduleKind.Daily,
            TimeOfDay = "09:00",
            TimeZoneId = "UTC",
            Enabled = true,
            NextRunAt = planned,
            MisfirePolicy = ProjectScheduleMisfirePolicy.Skip,
        };

        // Before planned time -> NotDue.
        Assert.Equal(ProjectScheduleDueAction.NotDue, ProjectScheduleCalculator.EvaluateDue(schedule, planned.AddSeconds(-1)));

        // Within 2-minute grace window -> RunOnTime.
        Assert.Equal(ProjectScheduleDueAction.RunOnTime, ProjectScheduleCalculator.EvaluateDue(schedule, planned.AddSeconds(30)));

        // Already triggered for the same planned occurrence -> NotDue (never double-fires).
        schedule.LastTriggeredScheduledAt = planned;
        Assert.Equal(ProjectScheduleDueAction.NotDue, ProjectScheduleCalculator.EvaluateDue(schedule, planned.AddSeconds(45)));
        schedule.LastTriggeredScheduledAt = null;

        // Offline for 2 days with Skip policy -> SkipMissed.
        var twoDaysLater = planned.AddDays(2).AddHours(3);
        Assert.Equal(ProjectScheduleDueAction.SkipMissed, ProjectScheduleCalculator.EvaluateDue(schedule, twoDaysLater));

        // Offline for 2 days with RunOnce policy -> RunMissedCatchUp.
        schedule.MisfirePolicy = ProjectScheduleMisfirePolicy.RunOnce;
        Assert.Equal(ProjectScheduleDueAction.RunMissedCatchUp, ProjectScheduleCalculator.EvaluateDue(schedule, twoDaysLater));
    }

    [Fact]
    public void Store_persists_across_restarts_and_reloads_external_process_writes()
    {
        using var desktopStore = new JsonProjectScheduleStore(Paths(), enableWatcher: false);
        desktopStore.Load();

        var created = new ProjectSchedule
        {
            Id = "sched_01",
            ProjectId = "proj_01",
            Title = "Morning digest",
            AgentId = "claude",
            Model = "claude-sonnet-4-5",
            Effort = "high",
            Prompt = "Check CI status",
            Kind = ProjectScheduleKind.Daily,
            TimeOfDay = "09:00",
            TimeZoneId = "Asia/Shanghai",
            MisfirePolicy = ProjectScheduleMisfirePolicy.RunOnce,
            Enabled = true,
            NextRunAt = new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero),
        };
        desktopStore.Update(doc => doc.Schedules.Add(created));

        // Simulate a separate CLI process loading and modifying the same file.
        using var cliStore = new JsonProjectScheduleStore(Paths(), enableWatcher: false);
        cliStore.Load();
        Assert.Single(cliStore.Current.Schedules);
        Assert.Equal("Morning digest", cliStore.Current.Schedules[0].Title);
        Assert.Equal("claude-sonnet-4-5", cliStore.Current.Schedules[0].Model);
        Assert.Equal("high", cliStore.Current.Schedules[0].Effort);

        cliStore.Update(doc =>
        {
            doc.Schedules.Add(new ProjectSchedule
            {
                Id = "sched_02",
                ProjectId = "proj_01",
                Title = "Weekly audit",
                AgentId = "codex",
                Prompt = "Audit dependencies",
                Kind = ProjectScheduleKind.Weekly,
                TimeOfDay = "10:00",
                DaysOfWeek = [1, 5],
                TimeZoneId = "UTC",
            });
        });

        // Desktop store merges external writes automatically before applying its own update.
        desktopStore.Update(doc =>
        {
            var first = doc.Schedules.First(s => s.Id == "sched_01");
            first.Enabled = false;
        });

        using var afterRestart = new JsonProjectScheduleStore(Paths(), enableWatcher: false);
        afterRestart.Load();
        Assert.Equal(2, afterRestart.Current.Schedules.Count);
        Assert.False(afterRestart.Current.Schedules.First(s => s.Id == "sched_01").Enabled);
        Assert.Equal("Weekly audit", afterRestart.Current.Schedules.First(s => s.Id == "sched_02").Title);
    }
}
