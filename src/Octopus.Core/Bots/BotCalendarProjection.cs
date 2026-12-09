using System.Globalization;
using System.Text;

namespace Octopus.Core.Bots;

public sealed record BotCalendarQuery(
    DateTimeOffset RangeStart,
    DateTimeOffset RangeEnd,
    TimeZoneInfo TimeZone,
    string? ScopeBotId = null,
    bool IncludeCompleted = true,
    bool IncludeBuiltIn = false,
    BotWorkItemStatus? StatusFilter = null,
    bool OverdueOnly = false,
    int MaxOccurrencesPerSchedule = 200);

public sealed record BotCalendarCheckpoint(
    string BotId,
    string BotName,
    string BotColor,
    string ScheduleId,
    string? WorkItemId,
    string Title,
    DateTimeOffset At,
    bool IsPast,
    bool IsBuiltIn,
    string? RunStatus,
    string? Summary,
    string? Error,
    string? TargetChatId);

public sealed record BotCalendarTaskBar(
    string BotId,
    string BotName,
    string BotColor,
    BotWorkItem Item,
    DateTimeOffset EffectiveStart,
    DateTimeOffset EffectiveEnd,
    bool HasExplicitStart,
    bool HasExplicitDue,
    bool IsOverdue,
    IReadOnlyList<BotCalendarCheckpoint> Checkpoints,
    IReadOnlyList<BotSchedule> LinkedSchedules);

public sealed record BotCalendarUnscheduledTask(
    string BotId,
    string BotName,
    string BotColor,
    BotWorkItem Item);

public sealed record BotCalendarDaySummary(
    DateOnly Date,
    int ActiveTaskCount,
    int CheckpointCount,
    int NeedsYouCount,
    int OverdueCount);

public sealed record BotCalendarSnapshot(
    IReadOnlyList<BotCalendarTaskBar> ScheduledTasks,
    IReadOnlyList<BotCalendarUnscheduledTask> UnscheduledTasks,
    IReadOnlyList<BotCalendarCheckpoint> StandaloneCheckpoints,
    IReadOnlyDictionary<DateOnly, BotCalendarDaySummary> Days,
    int TotalActiveToday,
    int TotalOverdue,
    int TotalNeedsYou);

/// <summary>
/// Projects <see cref="BotWorkItem"/> spans and <see cref="BotSchedule"/> past/future checkpoints into a calendar window.
/// Pure and side-effect-free for reuse across Desktop, Mobile, MCP <c>calendar_list</c>, and unit tests.
/// </summary>
public static class BotCalendarProjector
{
    public static bool IsOverdue(BotWorkItem item, DateTimeOffset now) =>
        item.DueAt is { } due && due < now && !item.IsClosed;

    public static BotCalendarSnapshot Project(
        IEnumerable<BotDefinition> bots,
        BotCalendarQuery query,
        DateTimeOffset now)
    {
        var tz = query.TimeZone ?? TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, tz).DateTime);
        var scheduledTasks = new List<BotCalendarTaskBar>();
        var unscheduledTasks = new List<BotCalendarUnscheduledTask>();
        var standaloneCheckpoints = new List<BotCalendarCheckpoint>();
        var totalActiveToday = 0;
        var totalOverdue = 0;
        var totalNeedsYou = 0;

        foreach (var bot in bots)
        {
            if (!string.IsNullOrWhiteSpace(query.ScopeBotId)
                && !string.Equals(bot.Id, query.ScopeBotId, StringComparison.Ordinal))
            {
                continue;
            }

            var schedulesByWorkItem = new Dictionary<string, List<BotSchedule>>(StringComparer.Ordinal);
            foreach (var schedule in bot.Schedules)
            {
                if (!string.IsNullOrWhiteSpace(schedule.WorkItemId))
                {
                    if (!schedulesByWorkItem.TryGetValue(schedule.WorkItemId, out var list))
                    {
                        list = [];
                        schedulesByWorkItem[schedule.WorkItemId] = list;
                    }
                    list.Add(schedule);
                }
            }

            var liveWorkItemIds = new HashSet<string>(bot.Items.Select(i => i.Id), StringComparer.Ordinal);

            foreach (var item in bot.Items)
            {
                var overdue = IsOverdue(item, now);
                if (overdue) totalOverdue++;
                if (item.Status == BotWorkItemStatus.NeedsYou) totalNeedsYou++;

                if (item.HasScheduleDates && !item.IsClosed)
                {
                    var (s, e) = ResolveEffectiveRange(item, now);
                    var sDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s, tz).DateTime);
                    var eDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e, tz).DateTime);
                    if ((today >= sDay && today <= eDay) || overdue)
                    {
                        totalActiveToday++;
                    }
                }

                if (!MatchesFilters(item, overdue, query))
                {
                    continue;
                }

                if (!item.HasScheduleDates)
                {
                    unscheduledTasks.Add(new BotCalendarUnscheduledTask(bot.Id, bot.Name, bot.Color, item));
                    continue;
                }

                var (effStart, effEnd) = ResolveEffectiveRange(item, now);
                var linked = schedulesByWorkItem.TryGetValue(item.Id, out var found) ? found : [];
                var cps = new List<BotCalendarCheckpoint>();
                foreach (var sch in linked)
                {
                    if (!query.IncludeBuiltIn && sch.IsBuiltIn) continue;
                    CollectScheduleCheckpoints(bot, sch, query, now, tz, cps);
                }
                cps.Sort((a, b) => a.At.CompareTo(b.At));

                var intersectsRange = effEnd >= query.RangeStart && effStart <= query.RangeEnd;
                var overdueVisible = overdue && now >= query.RangeStart && effStart <= query.RangeEnd;
                if (intersectsRange || overdueVisible || cps.Count > 0)
                {
                    scheduledTasks.Add(new BotCalendarTaskBar(
                        bot.Id,
                        bot.Name,
                        bot.Color,
                        item,
                        effStart,
                        effEnd,
                        item.StartAt.HasValue,
                        item.DueAt.HasValue,
                        overdue,
                        cps,
                        linked));
                }
            }

            // Standalone schedules (not bound to an existing work item).
            foreach (var schedule in bot.Schedules)
            {
                if (!string.IsNullOrWhiteSpace(schedule.WorkItemId) && liveWorkItemIds.Contains(schedule.WorkItemId))
                {
                    continue;
                }
                if (!query.IncludeBuiltIn && schedule.IsBuiltIn) continue;
                if (!query.IncludeCompleted && schedule.IsCompleted) continue;
                if (query.OverdueOnly || query.StatusFilter.HasValue) continue;
                CollectScheduleCheckpoints(bot, schedule, query, now, tz, standaloneCheckpoints);
            }
        }

        scheduledTasks.Sort((a, b) =>
        {
            var closedCmp = a.Item.IsClosed.CompareTo(b.Item.IsClosed);
            if (closedCmp != 0) return closedCmp;
            var overdueCmp = b.IsOverdue.CompareTo(a.IsOverdue);
            if (overdueCmp != 0) return overdueCmp;
            var startCmp = a.EffectiveStart.CompareTo(b.EffectiveStart);
            if (startCmp != 0) return startCmp;
            return a.Item.Number.CompareTo(b.Item.Number);
        });
        standaloneCheckpoints.Sort((a, b) => a.At.CompareTo(b.At));

        var days = BuildDaySummaries(scheduledTasks, standaloneCheckpoints, query, tz);
        return new BotCalendarSnapshot(
            scheduledTasks,
            unscheduledTasks,
            standaloneCheckpoints,
            days,
            totalActiveToday,
            totalOverdue,
            totalNeedsYou);
    }

    public static (DateTimeOffset Start, DateTimeOffset End) ResolveEffectiveRange(BotWorkItem item, DateTimeOffset now)
    {
        if (item.StartAt is { } s && item.DueAt is { } d)
        {
            return s <= d ? (s, d) : (d, s);
        }
        if (item.DueAt is { } dueOnly)
        {
            var start = item.CreatedAt <= dueOnly ? item.CreatedAt : dueOnly;
            return (start, dueOnly);
        }
        if (item.StartAt is { } startOnly)
        {
            var end = item.CompletedAt is { } done && done >= startOnly
                ? done
                : (now > startOnly ? now : startOnly.AddDays(1));
            return (startOnly, end);
        }
        return (item.CreatedAt, item.UpdatedAt >= item.CreatedAt ? item.UpdatedAt : item.CreatedAt);
    }

    private static bool MatchesFilters(BotWorkItem item, bool overdue, BotCalendarQuery query)
    {
        if (!query.IncludeCompleted && item.IsClosed && query.StatusFilter is not (BotWorkItemStatus.Done or BotWorkItemStatus.Canceled))
        {
            return false;
        }
        if (query.OverdueOnly && !overdue)
        {
            return false;
        }
        if (query.StatusFilter is { } filter && item.Status != filter)
        {
            return false;
        }
        return true;
    }

    private static void CollectScheduleCheckpoints(
        BotDefinition bot,
        BotSchedule schedule,
        BotCalendarQuery query,
        DateTimeOffset now,
        TimeZoneInfo tz,
        List<BotCalendarCheckpoint> target)
    {
        var title = !string.IsNullOrWhiteSpace(schedule.Title)
            ? schedule.Title!
            : FirstLine(schedule.Prompt);
        var chatId = !string.IsNullOrWhiteSpace(schedule.ChatId) ? schedule.ChatId : bot.HomeChatId;

        var seenPastMinutes = new HashSet<long>();
        foreach (var run in schedule.RecentRuns)
        {
            var ts = run.ExecutedAt != default ? run.ExecutedAt : run.ScheduledAt;
            if (ts < query.RangeStart || ts > query.RangeEnd) continue;
            seenPastMinutes.Add(ts.ToUnixTimeSeconds() / 60);
            target.Add(new BotCalendarCheckpoint(
                bot.Id,
                bot.Name,
                bot.Color,
                schedule.Id,
                schedule.WorkItemId,
                title,
                ts,
                IsPast: true,
                schedule.IsBuiltIn,
                run.Status,
                run.Summary,
                run.Error,
                chatId));
        }

        // Backward compatibility for schedules created before RecentRuns existed.
        if (schedule.RecentRuns.Count == 0
            && schedule.LastRunAt is { } lastRun
            && lastRun >= query.RangeStart
            && lastRun <= query.RangeEnd)
        {
            seenPastMinutes.Add(lastRun.ToUnixTimeSeconds() / 60);
            target.Add(new BotCalendarCheckpoint(
                bot.Id,
                bot.Name,
                bot.Color,
                schedule.Id,
                schedule.WorkItemId,
                title,
                lastRun,
                IsPast: true,
                schedule.IsBuiltIn,
                schedule.LastRunStatus ?? BotScheduleRunStatus.Sent,
                Summary: null,
                schedule.LastRunError,
                chatId));
        }

        if (!schedule.Enabled || schedule.IsCompleted)
        {
            return;
        }

        if (!schedule.IsRecurring)
        {
            var runAt = schedule.NextRunAt ?? schedule.RunAt;
            if (runAt is { } at && at >= query.RangeStart && at <= query.RangeEnd && !seenPastMinutes.Contains(at.ToUnixTimeSeconds() / 60))
            {
                target.Add(new BotCalendarCheckpoint(
                    bot.Id,
                    bot.Name,
                    bot.Color,
                    schedule.Id,
                    schedule.WorkItemId,
                    title,
                    at,
                    IsPast: at < now,
                    schedule.IsBuiltIn,
                    RunStatus: null,
                    Summary: null,
                    Error: null,
                    chatId));
            }
            return;
        }

        if (!CronExpression.TryParse(schedule.Cron, out var expr) || expr is null)
        {
            return;
        }

        var futureStart = now > query.RangeStart ? now : query.RangeStart;
        if (schedule.StartsAt is { } starts && starts > futureStart)
        {
            futureStart = starts;
        }
        var futureEnd = query.RangeEnd;
        if (schedule.EndsAt is { } ends && ends < futureEnd)
        {
            futureEnd = ends;
        }
        if (futureEnd < futureStart)
        {
            return;
        }

        var remainingQuota = schedule.MaxRuns is { } max
            ? Math.Max(0, max - schedule.RunCount)
            : query.MaxOccurrencesPerSchedule;
        var limit = Math.Min(query.MaxOccurrencesPerSchedule, remainingQuota);
        if (limit <= 0)
        {
            return;
        }

        foreach (var occ in expr.Occurrences(futureStart, futureEnd, limit, tz))
        {
            if (seenPastMinutes.Contains(occ.ToUnixTimeSeconds() / 60)) continue;
            target.Add(new BotCalendarCheckpoint(
                bot.Id,
                bot.Name,
                bot.Color,
                schedule.Id,
                schedule.WorkItemId,
                title,
                occ,
                IsPast: false,
                schedule.IsBuiltIn,
                RunStatus: null,
                Summary: null,
                Error: null,
                chatId));
        }
    }

    private static Dictionary<DateOnly, BotCalendarDaySummary> BuildDaySummaries(
        IReadOnlyList<BotCalendarTaskBar> tasks,
        IReadOnlyList<BotCalendarCheckpoint> standalone,
        BotCalendarQuery query,
        TimeZoneInfo tz)
    {
        var activeCounts = new Dictionary<DateOnly, int>();
        var cpCounts = new Dictionary<DateOnly, int>();
        var needsCounts = new Dictionary<DateOnly, int>();
        var overdueCounts = new Dictionary<DateOnly, int>();

        var startDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(query.RangeStart, tz).DateTime);
        var endDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(query.RangeEnd, tz).DateTime);

        foreach (var bar in tasks)
        {
            var s = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveStart, tz).DateTime);
            var e = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz).DateTime);
            if (s < startDay) s = startDay;
            if (e > endDay) e = endDay;

            for (var d = s; d <= e; d = d.AddDays(1))
            {
                if (!bar.Item.IsClosed)
                {
                    activeCounts[d] = activeCounts.GetValueOrDefault(d) + 1;
                }
                if (bar.Item.Status == BotWorkItemStatus.NeedsYou)
                {
                    needsCounts[d] = needsCounts.GetValueOrDefault(d) + 1;
                }
            }
            if (bar.IsOverdue)
            {
                var dueDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz).DateTime);
                if (dueDay >= startDay && dueDay <= endDay)
                {
                    overdueCounts[dueDay] = overdueCounts.GetValueOrDefault(dueDay) + 1;
                }
            }
            foreach (var cp in bar.Checkpoints)
            {
                var cd = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cp.At, tz).DateTime);
                cpCounts[cd] = cpCounts.GetValueOrDefault(cd) + 1;
            }
        }

        foreach (var cp in standalone)
        {
            var cd = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cp.At, tz).DateTime);
            cpCounts[cd] = cpCounts.GetValueOrDefault(cd) + 1;
        }

        var result = new Dictionary<DateOnly, BotCalendarDaySummary>();
        for (var d = startDay; d <= endDay; d = d.AddDays(1))
        {
            var a = activeCounts.GetValueOrDefault(d);
            var c = cpCounts.GetValueOrDefault(d);
            var n = needsCounts.GetValueOrDefault(d);
            var o = overdueCounts.GetValueOrDefault(d);
            if (a > 0 || c > 0 || n > 0 || o > 0)
            {
                result[d] = new BotCalendarDaySummary(d, a, c, n, o);
            }
        }
        return result;
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var line = text.Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        return line.Length > 80 ? line[..80] + "…" : line;
    }
}

/// <summary>Exports scheduled Bot work items and reminders as an RFC 5545 iCalendar (<c>.ics</c>) document.</summary>
public static class BotCalendarIcsExporter
{
    public static string Export(
        IEnumerable<BotDefinition> bots,
        string? scopeBotId = null,
        TimeZoneInfo? timeZone = null,
        DateTimeOffset? now = null)
    {
        var tz = timeZone ?? TimeZoneInfo.Local;
        var stamp = (now ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.Append("BEGIN:VCALENDAR\r\n");
        sb.Append("VERSION:2.0\r\n");
        sb.Append("PRODID:-//Octopus//Bot Calendar//EN\r\n");
        sb.Append("CALSCALE:GREGORIAN\r\n");

        foreach (var bot in bots)
        {
            if (!string.IsNullOrWhiteSpace(scopeBotId)
                && !string.Equals(bot.Id, scopeBotId, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var item in bot.Items)
            {
                if (!item.HasScheduleDates) continue;
                var (start, end) = BotCalendarProjector.ResolveEffectiveRange(item, now ?? DateTimeOffset.UtcNow);
                sb.Append("BEGIN:VEVENT\r\n");
                sb.Append("UID:workitem-").Append(item.Id).Append("@octopus\r\n");
                sb.Append("DTSTAMP:").Append(stamp).Append("\r\n");
                if (item.IsAllDay)
                {
                    var sDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, tz).DateTime);
                    var eDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(end, tz).DateTime).AddDays(1);
                    sb.Append("DTSTART;VALUE=DATE:").Append(sDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
                    sb.Append("DTEND;VALUE=DATE:").Append(eDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append("\r\n");
                }
                else
                {
                    sb.Append("DTSTART:").Append(start.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
                    sb.Append("DTEND:").Append(end.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
                }
                sb.Append("SUMMARY:").Append(Escape($"[{bot.Name}] #{item.Number} {item.Title}")).Append("\r\n");
                var desc = $"Status: {item.Status}";
                if (!string.IsNullOrWhiteSpace(item.Question)) desc += $"\n{item.Question}";
                if (!string.IsNullOrWhiteSpace(item.Meta)) desc += $"\nNote: {item.Meta}";
                sb.Append("DESCRIPTION:").Append(Escape(desc)).Append("\r\n");
                sb.Append("END:VEVENT\r\n");
            }

            foreach (var sch in bot.Schedules)
            {
                if (sch.IsBuiltIn || sch.IsCompleted || !sch.Enabled) continue;
                if (!string.IsNullOrWhiteSpace(sch.WorkItemId)) continue;
                var when = sch.NextRunAt ?? sch.RunAt;
                if (when is null) continue;
                sb.Append("BEGIN:VEVENT\r\n");
                sb.Append("UID:schedule-").Append(sch.Id).Append("@octopus\r\n");
                sb.Append("DTSTAMP:").Append(stamp).Append("\r\n");
                sb.Append("DTSTART:").Append(when.Value.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
                sb.Append("DTEND:").Append(when.Value.AddMinutes(15).ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)).Append("\r\n");
                var label = !string.IsNullOrWhiteSpace(sch.Title) ? sch.Title! : sch.Prompt;
                sb.Append("SUMMARY:").Append(Escape($"[{bot.Name}] {label}")).Append("\r\n");
                sb.Append("DESCRIPTION:").Append(Escape(sch.Prompt)).Append("\r\n");
                sb.Append("END:VEVENT\r\n");
            }
        }

        sb.Append("END:VCALENDAR\r\n");
        return sb.ToString();
    }

    private static string Escape(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace(";", "\\;", StringComparison.Ordinal)
        .Replace(",", "\\,", StringComparison.Ordinal)
        .Replace("\r\n", "\\n", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);
}
