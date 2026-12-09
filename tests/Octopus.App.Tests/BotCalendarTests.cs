using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.App.Bots;
using Octopus.App.Bots.Calendar;
using Octopus.App.Composition;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Bots;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotCalendarTests
{
    [Fact]
    public void CronExpression_Occurrences_EnumeratesBoundedWindow()
    {
        Assert.True(CronExpression.TryParse("0 10 * * *", out var expr));
        var tz = TimeZoneInfo.Utc;
        var from = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.Zero);

        var hits = expr!.Occurrences(from, to, maxCount: 10, timeZone: tz).ToList();
        Assert.Equal(4, hits.Count);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero), hits[0]);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero), hits[^1]);

        var capped = expr.Occurrences(from, to, maxCount: 2, timeZone: tz).ToList();
        Assert.Equal(2, capped.Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Scheduler_BoundedRecurring_StopsAtEndsAtAndMaxRuns()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("BoundBot", "claude", "#5b5bd6", "blank", null));
        var clock = new TestClock(LocalAt(2026, 12, 10, 8, 0));
        var sent = new List<string>();
        using var scheduler = new BotScheduler(bots, () => null, clock)
        {
            DeliverOverride = (_, _, text) =>
            {
                sent.Add(text);
                return Task.FromResult(true);
            },
        };

        var s = scheduler.Create(
            bot.Id,
            "Daily check",
            "0 10 * * *",
            runAt: null,
            title: "Daily CI",
            startsAt: LocalAt(2026, 12, 11, 0, 0),
            endsAt: LocalAt(2026, 12, 12, 18, 0),
            maxRuns: 2);

        // Next run respects startsAt (Dec 11, not Dec 10).
        Assert.Equal(LocalAt(2026, 12, 11, 10, 0), s.NextRunAt);

        // Dec 10 10:05 should not fire.
        clock.Set(LocalAt(2026, 12, 10, 10, 5));
        await scheduler.TickAsync();
        Assert.Empty(sent);

        // Dec 11 10:01 fires run #1.
        clock.Set(LocalAt(2026, 12, 11, 10, 1));
        await scheduler.TickAsync();
        Assert.Single(sent);
        var afterFirst = bots.Bots.Single(b => b.Id == bot.Id).Schedules.Single(x => x.Id == s.Id);
        Assert.True(afterFirst.Enabled);
        Assert.False(afterFirst.IsCompleted);
        Assert.Single(afterFirst.RecentRuns);

        // Dec 12 10:01 fires run #2 and auto-completes (reached maxRuns & endsAt).
        clock.Set(LocalAt(2026, 12, 12, 10, 1));
        await scheduler.TickAsync();
        Assert.Equal(2, sent.Count);
        var afterSecond = bots.Bots.Single(b => b.Id == bot.Id).Schedules.Single(x => x.Id == s.Id);
        Assert.False(afterSecond.Enabled);
        Assert.True(afterSecond.IsCompleted);
        Assert.Null(afterSecond.NextRunAt);
        Assert.Equal(2, afterSecond.RecentRuns.Count);
    }

    [AvaloniaFact, FreshApp]
    public void WorkItem_CloseAutoStopsLinkedSchedule_AndDeleteCleansUp()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("ReleaseBot", "claude", "#5b5bd6", "blank", null));
        var clock = new TestClock(LocalAt(2026, 12, 10, 8, 0));
        using var scheduler = new BotScheduler(bots, () => null, clock);

        var wi = bots.AddWorkItem(
            bot.Id,
            "v1.3 release follow-up",
            BotWorkItemStatus.Working,
            startAt: LocalAt(2026, 12, 10, 9, 0),
            dueAt: LocalAt(2026, 12, 15, 18, 0),
            progress: 40)!;
        var sch = scheduler.Create(
            bot.Id,
            "Check PRs",
            "0 10 * * *",
            runAt: null,
            title: "Daily PR check",
            workItemId: wi.Id,
            endsAt: wi.DueAt,
            stopWhenWorkItemClosed: true);

        // Envelope includes linked work item metadata.
        var envelope = BotScheduler.BuildEnvelope(sch, bots.Bots.Single(b => b.Id == bot.Id), clock.GetUtcNow(), clock.LocalTimeZone);
        Assert.Contains($"Linked WorkItem #{wi.Number}", envelope);
        Assert.Contains("progress=40%", envelope);

        // Marking work item Done stops linked schedule automatically.
        var done = bots.SetWorkItemStatus(bot.Id, wi.Id, BotWorkItemStatus.Done)!;
        Assert.NotNull(done.CompletedAt);
        Assert.Equal(100, done.Progress);
        var savedSch = bots.Bots.Single(b => b.Id == bot.Id).Schedules.Single(x => x.Id == sch.Id);
        Assert.False(savedSch.Enabled);
        Assert.True(savedSch.IsCompleted);
        Assert.Null(savedSch.NextRunAt);

        // Deleting work item removes its linked custom schedule.
        Assert.True(bots.DeleteWorkItem(bot.Id, wi.Id));
        Assert.DoesNotContain(bots.Bots.Single(b => b.Id == bot.Id).Schedules, x => x.Id == sch.Id);
    }

    [AvaloniaFact, FreshApp]
    public async Task Mcp_WorkItemInlineFollowUp_ScheduleUpdate_AndCalendarList_WorkEndToEnd()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("OpsBot", "claude", "#0ea5e9", "blank", null));
        var clock = new TestClock(LocalAt(2026, 12, 10, 8, 0));
        using var scheduler = new BotScheduler(bots, () => null, clock);
        using var mcp = new BotScheduleMcpServer(bots, scheduler, clock);

        var chatId = bot.HomeChatId!;
        var createRes = await mcp.CallOnUiAsync(chatId, "work_item_create", new JsonObject
        {
            ["title"] = "Renew TLS wildcard cert",
            ["status"] = "working",
            ["start_at"] = "2026-12-10T09:00",
            ["due_at"] = "2026-12-14T18:00",
            ["progress"] = 25,
            ["follow_up"] = new JsonObject
            {
                ["cron"] = "0 10 * * *",
                ["title"] = "Check ACME issuance",
            },
        });
        Assert.Null(createRes["isError"]);

        var savedBot = bots.Bots.Single(b => b.Id == bot.Id);
        var item = Assert.Single(savedBot.Items);
        Assert.Equal(25, item.Progress);
        Assert.NotNull(item.StartAt);
        Assert.NotNull(item.DueAt);

        var sch = Assert.Single(savedBot.Schedules, s => !s.IsBuiltIn);
        Assert.Equal(item.Id, sch.WorkItemId);
        Assert.Equal(item.DueAt, sch.EndsAt);

        // Update schedule in place via schedule_update.
        var updateSchRes = await mcp.CallOnUiAsync(chatId, "schedule_update", new JsonObject
        {
            ["id"] = sch.Id,
            ["ends_at"] = "2026-12-16T18:00",
            ["title"] = "Check ACME & gateway reload",
        });
        Assert.Null(updateSchRes["isError"]);
        var updatedSch = bots.Bots.Single(b => b.Id == bot.Id).Schedules.Single(s => s.Id == sch.Id);
        Assert.Equal("Check ACME & gateway reload", updatedSch.Title);
        Assert.Equal(LocalAt(2026, 12, 16, 18, 0), updatedSch.EndsAt);

        // Query via calendar_list.
        var calRes = await mcp.CallOnUiAsync(chatId, "calendar_list", new JsonObject
        {
            ["from"] = "2026-12-10",
            ["to"] = "2026-12-18",
        });
        Assert.Null(calRes["isError"]);
        var calText = calRes["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("Renew TLS wildcard cert", calText);
        Assert.Contains(sch.Id, calText);

        // Persistence round-trip through IBotStore.
        var store = AppHost.Get<IBotStore>();
        store.Load();
        var reloaded = store.Current.Bots.Single(b => b.Id == bot.Id);
        Assert.Equal(25, Assert.Single(reloaded.Items).Progress);
        Assert.Equal(item.Id, Assert.Single(reloaded.Schedules, s => !s.IsBuiltIn).WorkItemId);
    }

    [AvaloniaFact, FreshApp]
    public void CalendarProjection_IcsExport_AndViewModelNavigation_WorkTogether()
    {
        var bots = AppHost.Get<IBotService>();
        var workspace = AppHost.Get<WorkspaceViewModel>();
        var shell = AppHost.Get<ShellViewModel>();
        var calendar = AppHost.Get<BotCalendarViewModel>();

        var bot = bots.CreateBot(new NewBotRequest("CalBot", "claude", "#ec4899", "blank", null));
        var now = DateTimeOffset.Now;
        var overdueItem = bots.AddWorkItem(
            bot.Id,
            "Overdue task",
            BotWorkItemStatus.Working,
            startAt: now.AddDays(-4),
            dueAt: now.AddDays(-1),
            progress: 70)!;
        var activeItem = bots.AddWorkItem(
            bot.Id,
            "Current sprint task",
            BotWorkItemStatus.Working,
            startAt: now.AddDays(-1),
            dueAt: now.AddDays(3),
            progress: 30)!;
        var unscheduled = bots.AddWorkItem(bot.Id, "Backlog item", BotWorkItemStatus.Planned)!;

        // Open Calendar switches Workspace and Shell right panel to Calendar mode.
        bots.OpenCalendar(null);
        Frames.Pump();
        Assert.True(bots.IsCalendarActive);
        Assert.True(workspace.IsCalendarActive);
        Assert.False(workspace.ShowDockLayout);
        Assert.True(shell.ShowCalendarRightPanel);
        Assert.False(shell.ShowSingleBotRightPanel);

        // Calendar VM projects scheduled & unscheduled tasks and urgent counts.
        calendar.Refresh();
        Assert.True(calendar.HasScheduledTasks);
        Assert.True(calendar.HasUnscheduledTasks);
        Assert.Equal(1, calendar.SummaryOverdueCount);

        // Select task, extend +2 days, mark done.
        calendar.SelectTask(bot.Id, activeItem.Id);
        Assert.True(calendar.HasSelectedTask);
        Assert.Equal(activeItem.Title, calendar.SelectedTitle);
        var beforeDue = bots.Bots.Single(b => b.Id == bot.Id).Items.Single(i => i.Id == activeItem.Id).DueAt!.Value;
        calendar.ExtendSelectedTwoDaysCommand.Execute(null);
        var afterDue = bots.Bots.Single(b => b.Id == bot.Id).Items.Single(i => i.Id == activeItem.Id).DueAt!.Value;
        Assert.Equal(beforeDue.AddDays(2), afterDue);

        // Export RFC 5545 .ics string.
        var ics = BotCalendarIcsExporter.Export(bots.Bots, bot.Id, TimeZoneInfo.Local, now);
        Assert.Contains("BEGIN:VCALENDAR", ics);
        Assert.Contains("Current sprint task", ics);
        Assert.Contains("Overdue task", ics);
        Assert.DoesNotContain(unscheduled.Title, ics);

        // Switching to a Bot closes Calendar mode cleanly.
        bots.SelectBot(bot.Id);
        Frames.Pump();
        Assert.False(bots.IsCalendarActive);
        Assert.False(workspace.IsCalendarActive);
        Assert.True(shell.ShowSingleBotRightPanel);
    }

    [AvaloniaFact, FreshApp]
    public async Task ReviewRegressions_DateOnlyBoundaries_SubMinuteStartsAt_AndSixWeekMonth()
    {
        var bots = AppHost.Get<IBotService>();
        var bot = bots.CreateBot(new NewBotRequest("EdgeBot", "claude", "#5b5bd6", "blank", null));
        var clock = new TestClock(LocalAt(2026, 12, 10, 8, 0));
        using var scheduler = new BotScheduler(bots, () => null, clock);
        using var mcp = new BotScheduleMcpServer(bots, scheduler, clock);

        // 1. Sub-minute startsAt (10:00:30) must NOT fire early at 10:00:00.
        var startsAtSubMin = new DateTimeOffset(new DateTime(2026, 12, 11, 10, 0, 30, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 11, 10, 0, 30)));
        var subMinSch = scheduler.Create(bot.Id, "Sub-minute test", "0 10 * * *", null, startsAt: startsAtSubMin);
        Assert.True(subMinSch.NextRunAt >= startsAtSubMin, $"Expected NextRunAt >= {startsAtSubMin}, got {subMinSch.NextRunAt}");
        Assert.Equal(LocalAt(2026, 12, 12, 10, 0), subMinSch.NextRunAt);

        // 2. Date-only due_at / ends_at / calendar_list to="2026-12-15" includes 10:00 runs on Dec 15.
        var createRes = await mcp.CallOnUiAsync(bot.HomeChatId!, "work_item_create", new JsonObject
        {
            ["title"] = "Date-only task",
            ["status"] = "working",
            ["start_at"] = "2026-12-10",
            ["due_at"] = "2026-12-15",
            ["follow_up"] = new JsonObject { ["cron"] = "0 10 * * *" },
        });
        Assert.Null(createRes["isError"]);
        var linkedSch = bots.Bots.Single(b => b.Id == bot.Id).Schedules.Single(s => s.WorkItemId is not null);
        Assert.Equal(23, linkedSch.EndsAt!.Value.ToLocalTime().Hour);
        Assert.Equal(59, linkedSch.EndsAt!.Value.ToLocalTime().Minute);

        var calRes = await mcp.CallOnUiAsync(bot.HomeChatId!, "calendar_list", new JsonObject
        {
            ["from"] = "2026-12-15",
            ["to"] = "2026-12-15",
        });
        Assert.Null(calRes["isError"]);
        Assert.Contains("Date-only task", calRes["content"]![0]!["text"]!.GetValue<string>());

        // 3. Six-week month (August 2027 starts on Sunday, 31 days -> 6 Monday-start rows = 42 cells).
        var calendar = AppHost.Get<BotCalendarViewModel>();
        calendar.AnchorDate = new DateOnly(2027, 8, 1);
        calendar.ViewMode = BotCalendarViewMode.Month;
        Assert.Equal(42, calendar.MonthCells.Count);
        Assert.Contains(calendar.MonthCells, c => c.Date == new DateOnly(2027, 8, 31));
    }

    [AvaloniaFact, FreshApp]
    public void CalendarView_AndInspector_RenderTimelineMonthAndWeekCleanly()
    {
        var bots = AppHost.Get<IBotService>();
        var calendar = AppHost.Get<BotCalendarViewModel>();
        var bot = bots.CreateBot(new NewBotRequest("RenderBot", "claude", "#5b5bd6", "blank", null));
        var now = DateTimeOffset.Now;
        var wi = bots.AddWorkItem(
            bot.Id,
            "Release checklist",
            BotWorkItemStatus.Working,
            startAt: now.AddDays(-1),
            dueAt: now.AddDays(3),
            progress: 50)!;
        calendar.SelectTask(bot.Id, wi.Id);

        var grid = new Avalonia.Controls.Grid
        {
            ColumnDefinitions = new Avalonia.Controls.ColumnDefinitions("*,320"),
            Children =
            {
                new BotCalendarView { DataContext = calendar },
            },
        };
        var inspector = new BotCalendarInspectorView { DataContext = calendar };
        Avalonia.Controls.Grid.SetColumn(inspector, 1);
        grid.Children.Add(inspector);

        var window = new Avalonia.Controls.Window { Width = 1100, Height = 700, Content = grid };
        window.Show();
        try
        {
            Frames.Pump();
            calendar.SetViewMonthCommand.Execute(null);
            Frames.Pump();
            Assert.NotEmpty(calendar.MonthCells);

            calendar.SetViewWeekCommand.Execute(null);
            Frames.Pump();
            Assert.Equal(7, calendar.WeekDays.Count);

            calendar.SetViewTimelineCommand.Execute(null);
            Frames.Pump();
            Assert.Equal(14, calendar.TimelineDays.Count);
        }
        finally
        {
            window.Content = null;
            window.Close();
            Frames.Pump();
        }
    }

    private static DateTimeOffset LocalAt(int year, int month, int day, int hour, int minute)
    {
        var dt = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, TimeZoneInfo.Local.GetUtcOffset(dt));
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Set(DateTimeOffset value) => _now = value;
        public override DateTimeOffset GetUtcNow() => _now.ToUniversalTime();
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
    }
}
