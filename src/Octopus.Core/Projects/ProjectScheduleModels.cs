using System.Globalization;
using System.Text.Json.Serialization;
using Octopus.Core.Bots;

namespace Octopus.Core.Projects;

/// <summary>Recurrence shape of a project-level scheduled agent task (Issue #285).</summary>
public enum ProjectScheduleKind
{
    /// <summary>Run once at <see cref="ProjectSchedule.RunAt"/> and then mark completed.</summary>
    Once,
    /// <summary>Run every day at <see cref="ProjectSchedule.TimeOfDay"/> in <see cref="ProjectSchedule.TimeZoneId"/>.</summary>
    Daily,
    /// <summary>Run on selected <see cref="ProjectSchedule.DaysOfWeek"/> at <see cref="ProjectSchedule.TimeOfDay"/>.</summary>
    Weekly,
    /// <summary>Run on a 5-field Vixie cron expression evaluated in <see cref="ProjectSchedule.TimeZoneId"/>.</summary>
    Cron,
}

/// <summary>How a project schedule behaves when its planned time passed while Octopus was closed or asleep.</summary>
public enum ProjectScheduleMisfirePolicy
{
    /// <summary>Record the missed occurrence, do not catch up, and advance to the next future slot (default).</summary>
    Skip,
    /// <summary>Collapse any number of missed occurrences into a single catch-up run now, then advance past now.</summary>
    RunOnce,
}

/// <summary>Outcome of one scheduled run recorded in <see cref="ProjectSchedule.RecentRuns"/>.</summary>
public enum ProjectScheduleRunStatus
{
    /// <summary>The agent session was launched and the prompt delivered.</summary>
    Started,
    /// <summary>The agent finished its turn successfully.</summary>
    Completed,
    /// <summary>Launch or turn execution failed.</summary>
    Failed,
    /// <summary>The planned slot elapsed while Octopus was offline and <see cref="ProjectScheduleMisfirePolicy.Skip"/> applied.</summary>
    Missed,
}

/// <summary>One execution attempt of a <see cref="ProjectSchedule"/>.</summary>
public sealed class ProjectScheduleRunRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public DateTimeOffset ScheduledAt { get; set; }
    public DateTimeOffset ExecutedAt { get; set; }
    public ProjectScheduleRunStatus Status { get; set; } = ProjectScheduleRunStatus.Started;
    /// <summary>Id of the <see cref="ProjectItem"/> session created in the owning project (clickable to jump straight to the session).</summary>
    public string? SessionItemId { get; set; }
    public string? Summary { get; set; }
    public string? Error { get; set; }
}

/// <summary>A project-scoped scheduled agent task persisted in <c>schedules.json</c> (Issue #285).</summary>
public sealed class ProjectSchedule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string ProjectId { get; set; } = "";
    public string Title { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public string Prompt { get; set; } = "";

    public ProjectScheduleKind Kind { get; set; } = ProjectScheduleKind.Daily;
    /// <summary>Target instant for <see cref="ProjectScheduleKind.Once"/>.</summary>
    public DateTimeOffset? RunAt { get; set; }
    /// <summary><c>HH:mm</c> (24-hour) for <see cref="ProjectScheduleKind.Daily"/> and <see cref="ProjectScheduleKind.Weekly"/>.</summary>
    public string? TimeOfDay { get; set; }
    /// <summary>Days of week (<c>0</c>=Sun .. <c>6</c>=Sat) for <see cref="ProjectScheduleKind.Weekly"/>.</summary>
    public List<int>? DaysOfWeek { get; set; }
    /// <summary>5-field cron expression for <see cref="ProjectScheduleKind.Cron"/>.</summary>
    public string? Cron { get; set; }
    /// <summary>IANA or OS timezone id (e.g. <c>Asia/Shanghai</c>, <c>UTC</c>); empty defaults to machine local timezone.</summary>
    public string TimeZoneId { get; set; } = TimeZoneInfo.Local.Id;
    public ProjectScheduleMisfirePolicy MisfirePolicy { get; set; } = ProjectScheduleMisfirePolicy.Skip;

    public bool Enabled { get; set; } = true;
    public bool IsCompleted { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    /// <summary>
    /// Planned occurrence timestamp of the last trigger (or misfire skip). Persisted atomically before launching
    /// a session so restarts or overlapping ticks can never trigger the same scheduled slot twice.
    /// </summary>
    public DateTimeOffset? LastTriggeredScheduledAt { get; set; }
    public ProjectScheduleRunStatus? LastRunStatus { get; set; }
    public string? LastRunError { get; set; }
    public string? LastSessionItemId { get; set; }
    public int RunCount { get; set; }
    /// <summary>
    /// Set by external CLI (<c>octopus schedule run</c>) to ask the live desktop scheduler to execute this task immediately.
    /// Cleared atomically when consumed.
    /// </summary>
    public DateTimeOffset? RunNowRequestedAt { get; set; }
    public List<ProjectScheduleRunRecord> RecentRuns { get; set; } = [];

    [JsonIgnore]
    public bool IsRecurring => Kind != ProjectScheduleKind.Once;
}

/// <summary>Root document persisted in <c>~/.octopus/schedules.json</c>.</summary>
public sealed class ProjectSchedulesDocument
{
    public int Version { get; set; } = 1;
    public List<ProjectSchedule> Schedules { get; set; } = [];
}

/// <summary>Decision returned by <see cref="ProjectScheduleCalculator.EvaluateDue"/> for a single scheduler tick.</summary>
public enum ProjectScheduleDueAction
{
    NotDue,
    RunOnTime,
    RunMissedCatchUp,
    SkipMissed,
}

/// <summary>Pure, deterministic schedule validation, timezone resolution, next-run calculation, and misfire evaluation.</summary>
public static class ProjectScheduleCalculator
{
    /// <summary>Occurrences up to this far past their planned time are still treated as on-time (covers 20s tick jitter).</summary>
    public static readonly TimeSpan DefaultGraceWindow = TimeSpan.FromMinutes(2);

    /// <summary>Maximum number of run records retained per schedule.</summary>
    public const int MaxRecentRuns = 30;

    public static bool TryResolveTimeZone(string? timeZoneId, out TimeZoneInfo timeZone)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId)
            || string.Equals(timeZoneId.Trim(), "local", StringComparison.OrdinalIgnoreCase))
        {
            timeZone = TimeZoneInfo.Local;
            return true;
        }

        var trimmed = timeZoneId.Trim();
        if (string.Equals(trimmed, "UTC", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "Etc/UTC", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "GMT", StringComparison.OrdinalIgnoreCase))
        {
            timeZone = TimeZoneInfo.Utc;
            return true;
        }

        if (TimeZoneInfo.TryFindSystemTimeZoneById(trimmed, out var resolved))
        {
            timeZone = resolved;
            return true;
        }

        timeZone = TimeZoneInfo.Local;
        return false;
    }

    public static TimeZoneInfo ResolveTimeZoneOrLocal(string? timeZoneId) =>
        TryResolveTimeZone(timeZoneId, out var tz) ? tz : TimeZoneInfo.Local;

    public static bool TryParseTimeOfDay(string? text, out int hour, out int minute)
    {
        hour = 0;
        minute = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split(':');
        if (parts.Length != 2) return false;
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hour)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minute))
        {
            return false;
        }
        return hour is >= 0 and <= 23 && minute is >= 0 and <= 59;
    }

    public static bool TryParseDaysOfWeek(string? text, out List<int> days)
    {
        days = [];
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();
        if (string.Equals(trimmed, "weekdays", StringComparison.OrdinalIgnoreCase))
        {
            days = [1, 2, 3, 4, 5];
            return true;
        }
        if (string.Equals(trimmed, "weekends", StringComparison.OrdinalIgnoreCase))
        {
            days = [0, 6];
            return true;
        }
        if (string.Equals(trimmed, "daily", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "everyday", StringComparison.OrdinalIgnoreCase)
            || trimmed == "*")
        {
            days = [0, 1, 2, 3, 4, 5, 6];
            return true;
        }

        var seen = new SortedSet<int>();
        foreach (var raw in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (TryParseSingleDay(raw, out var d))
            {
                seen.Add(d);
            }
            else
            {
                return false;
            }
        }
        if (seen.Count == 0) return false;
        days = [.. seen];
        return true;
    }

    private static bool TryParseSingleDay(string token, out int day)
    {
        day = 0;
        if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            if (n is >= 0 and <= 6)
            {
                day = n;
                return true;
            }
            if (n == 7)
            {
                day = 0;
                return true;
            }
            return false;
        }

        switch (token.ToLowerInvariant())
        {
            case "sun" or "sunday" or "周日" or "星期日" or "日":
                day = 0;
                return true;
            case "mon" or "monday" or "周一" or "星期一" or "一":
                day = 1;
                return true;
            case "tue" or "tues" or "tuesday" or "周二" or "星期二" or "二":
                day = 2;
                return true;
            case "wed" or "wednesday" or "周三" or "星期三" or "三":
                day = 3;
                return true;
            case "thu" or "thur" or "thurs" or "thursday" or "周四" or "星期四" or "四":
                day = 4;
                return true;
            case "fri" or "friday" or "周五" or "星期五" or "五":
                day = 5;
                return true;
            case "sat" or "saturday" or "周六" or "星期六" or "六":
                day = 6;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Validates a schedule's trigger fields and returns its effective 5-field cron (null for <see cref="ProjectScheduleKind.Once"/>).</summary>
    public static bool TryValidateTrigger(ProjectSchedule schedule, out string? effectiveCron, out string? error)
    {
        effectiveCron = null;
        error = null;

        if (!TryResolveTimeZone(schedule.TimeZoneId, out _))
        {
            error = $"Unknown timezone '{schedule.TimeZoneId}'.";
            return false;
        }

        switch (schedule.Kind)
        {
            case ProjectScheduleKind.Once:
                if (schedule.RunAt is null)
                {
                    error = "One-time schedule requires a run date/time (runAt).";
                    return false;
                }
                return true;

            case ProjectScheduleKind.Daily:
                if (!TryParseTimeOfDay(schedule.TimeOfDay, out var dh, out var dm))
                {
                    error = "Daily schedule requires timeOfDay in HH:mm format (00:00–23:59).";
                    return false;
                }
                effectiveCron = $"{dm} {dh} * * *";
                return true;

            case ProjectScheduleKind.Weekly:
                if (!TryParseTimeOfDay(schedule.TimeOfDay, out var wh, out var wm))
                {
                    error = "Weekly schedule requires timeOfDay in HH:mm format (00:00–23:59).";
                    return false;
                }
                var normalizedDays = NormalizeDays(schedule.DaysOfWeek);
                if (normalizedDays.Count == 0)
                {
                    error = "Weekly schedule requires at least one day of week (0=Sun..6=Sat).";
                    return false;
                }
                effectiveCron = $"{wm} {wh} * * {string.Join(',', normalizedDays)}";
                return true;

            case ProjectScheduleKind.Cron:
                if (!CronExpression.TryParse(schedule.Cron, out _))
                {
                    error = $"Invalid 5-field cron expression '{schedule.Cron}'.";
                    return false;
                }
                effectiveCron = schedule.Cron!.Trim();
                return true;

            default:
                error = $"Unsupported schedule kind '{schedule.Kind}'.";
                return false;
        }
    }

    public static List<int> NormalizeDays(IEnumerable<int>? days)
    {
        if (days is null) return [];
        var set = new SortedSet<int>();
        foreach (var d in days)
        {
            if (d is >= 0 and <= 6) set.Add(d);
            else if (d == 7) set.Add(0);
        }
        return [.. set];
    }

    /// <summary>Computes the next occurrence strictly after <paramref name="after"/> (or <see cref="ProjectSchedule.RunAt"/> for one-shot).</summary>
    public static DateTimeOffset? ComputeNextRun(ProjectSchedule schedule, DateTimeOffset after)
    {
        if (!schedule.Enabled || schedule.IsCompleted) return null;
        if (!TryValidateTrigger(schedule, out var cron, out _)) return null;

        if (schedule.Kind == ProjectScheduleKind.Once)
        {
            if (schedule.RunAt is not { } runAt) return null;
            if (schedule.LastTriggeredScheduledAt is { } last && last == runAt) return null;
            return runAt;
        }

        if (string.IsNullOrWhiteSpace(cron) || !CronExpression.TryParse(cron, out var expr) || expr is null)
        {
            return null;
        }

        var tz = ResolveTimeZoneOrLocal(schedule.TimeZoneId);
        // Never re-schedule a slot that was already triggered or skipped.
        var cursor = schedule.LastTriggeredScheduledAt is { } lastTriggered && lastTriggered > after
            ? lastTriggered
            : after;
        return expr.Next(cursor, tz);
    }

    /// <summary>Evaluates whether <paramref name="schedule"/> is due at <paramref name="now"/>, respecting dedup and misfire policy.</summary>
    public static ProjectScheduleDueAction EvaluateDue(
        ProjectSchedule schedule,
        DateTimeOffset now,
        TimeSpan? graceWindow = null)
    {
        if (!schedule.Enabled || schedule.IsCompleted || schedule.NextRunAt is not { } scheduledAt)
        {
            return ProjectScheduleDueAction.NotDue;
        }

        if (scheduledAt > now)
        {
            return ProjectScheduleDueAction.NotDue;
        }

        // Deduplication guard: never fire the exact same planned slot twice.
        if (schedule.LastTriggeredScheduledAt is { } last && last == scheduledAt)
        {
            return ProjectScheduleDueAction.NotDue;
        }

        var grace = graceWindow ?? DefaultGraceWindow;
        var lateness = now - scheduledAt;
        if (lateness <= grace)
        {
            return ProjectScheduleDueAction.RunOnTime;
        }

        return schedule.MisfirePolicy == ProjectScheduleMisfirePolicy.RunOnce
            ? ProjectScheduleDueAction.RunMissedCatchUp
            : ProjectScheduleDueAction.SkipMissed;
    }

    /// <summary>Parses a date/time string in the given timezone (accepts ISO-8601 with offset or local <c>yyyy-MM-dd HH:mm</c>).</summary>
    public static bool TryParseRunAt(string? text, TimeZoneInfo timeZone, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var trimmed = text.Trim();

        // Explicit offset / Z -> preserve instant directly.
        if ((trimmed.EndsWith('Z') || trimmed.EndsWith('z') || HasExplicitOffset(trimmed))
            && DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            result = TimeZoneInfo.ConvertTime(dto, timeZone);
            return true;
        }

        string[] formats =
        [
            "yyyy-MM-dd HH:mm:ss",
            "yyyy-MM-dd HH:mm",
            "yyyy-MM-ddTHH:mm:ss",
            "yyyy-MM-ddTHH:mm",
            "yyyy/MM/dd HH:mm",
        ];
        if (DateTime.TryParseExact(trimmed, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)
            || DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.None, out local))
        {
            var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            var offset = timeZone.GetUtcOffset(unspecified);
            result = new DateTimeOffset(unspecified, offset);
            return true;
        }

        return false;
    }

    private static bool HasExplicitOffset(string text)
    {
        var tIndex = text.IndexOf('T');
        var spaceIndex = text.IndexOf(' ');
        var sep = Math.Max(tIndex, spaceIndex);
        if (sep < 0 || sep + 1 >= text.Length) return false;
        var timePart = text[(sep + 1)..];
        return timePart.Contains('+') || timePart.Contains('-');
    }
}
