using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.Core.Projects;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Explorer.Schedules;

/// <summary>One execution record inside a project schedule's expandable run history.</summary>
public sealed partial class ScheduleRunRowViewModel : ObservableObject
{
    private readonly Action<string> _openSession;

    public ScheduleRunRowViewModel(ProjectScheduleRunRecord record, TimeZoneInfo timeZone, Action<string> openSession)
    {
        _openSession = openSession;
        Record = record;
        var localTime = TimeZoneInfo.ConvertTime(record.ExecutedAt, timeZone);
        TimeText = localTime.ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
        StatusLabel = record.Status switch
        {
            ProjectScheduleRunStatus.Started => AppLangResources.Get(AppLangResourceKind.SchedulesStatusStarted),
            ProjectScheduleRunStatus.Completed => AppLangResources.Get(AppLangResourceKind.SchedulesStatusCompleted),
            ProjectScheduleRunStatus.Failed => AppLangResources.Get(AppLangResourceKind.SchedulesStatusFailed),
            ProjectScheduleRunStatus.Missed => AppLangResources.Get(AppLangResourceKind.SchedulesStatusMissed),
            _ => record.Status.ToString(),
        };
        StatusTone = record.Status switch
        {
            ProjectScheduleRunStatus.Completed => BadgeTone.Success,
            ProjectScheduleRunStatus.Failed => BadgeTone.Danger,
            ProjectScheduleRunStatus.Missed => BadgeTone.Warning,
            _ => BadgeTone.Info,
        };
        DetailText = !string.IsNullOrWhiteSpace(record.Error)
            ? record.Error!
            : !string.IsNullOrWhiteSpace(record.Summary)
                ? record.Summary!
                : "";
        HasDetail = DetailText.Length > 0;
        SessionItemId = record.SessionItemId;
        CanOpenSession = !string.IsNullOrWhiteSpace(record.SessionItemId);
    }

    public ProjectScheduleRunRecord Record { get; }
    public string TimeText { get; }
    public string StatusLabel { get; }
    public BadgeTone StatusTone { get; }
    public string DetailText { get; }
    public bool HasDetail { get; }
    public string? SessionItemId { get; }
    public bool CanOpenSession { get; }

    [RelayCommand]
    private void OpenSession()
    {
        if (SessionItemId is { Length: > 0 } id)
        {
            _openSession(id);
        }
    }
}

/// <summary>One scheduled task card inside the Explorer Schedules tab.</summary>
public sealed partial class ScheduleRowViewModel : ObservableObject
{
    private readonly Action<string, bool> _setEnabled;
    private readonly Func<string, Task> _runNow;
    private readonly Action<ProjectSchedule> _edit;
    private readonly Action<string> _delete;
    private readonly bool _ready;

    public ScheduleRowViewModel(
        ProjectSchedule schedule,
        string agentDisplayName,
        DateTimeOffset now,
        Action<string, bool> setEnabled,
        Func<string, Task> runNow,
        Action<ProjectSchedule> edit,
        Action<string> delete,
        Action<string> openSession,
        bool runsExpanded = false)
    {
        _setEnabled = setEnabled;
        _runNow = runNow;
        _edit = edit;
        _delete = delete;

        Schedule = schedule;
        Id = schedule.Id;
        Title = !string.IsNullOrWhiteSpace(schedule.Title) ? schedule.Title : FirstLine(schedule.Prompt);
        AgentLabel = string.IsNullOrWhiteSpace(agentDisplayName) ? schedule.AgentId : agentDisplayName;
        ModelLabel = BuildModelLabel(schedule.Model, schedule.Effort);
        HasModelLabel = ModelLabel.Length > 0;
        PromptPreview = FirstLine(schedule.Prompt);
        TimeZoneLabel = string.IsNullOrWhiteSpace(schedule.TimeZoneId) ? TimeZoneInfo.Local.Id : schedule.TimeZoneId;

        var tz = ProjectScheduleCalculator.ResolveTimeZoneOrLocal(schedule.TimeZoneId);
        TriggerSummary = ProjectScheduleFormatter.DescribeTrigger(schedule, tz);
        NextRunSummary = ProjectScheduleFormatter.DescribeNextRun(schedule, tz, now);
        MisfireLabel = schedule.MisfirePolicy == ProjectScheduleMisfirePolicy.RunOnce
            ? AppLangResources.Get(AppLangResourceKind.SchedulesMisfireRunOnce)
            : AppLangResources.Get(AppLangResourceKind.SchedulesMisfireSkip);

        RecentRuns = schedule.RecentRuns
            .Select(r => new ScheduleRunRowViewModel(r, tz, openSession))
            .ToList();
        HasRuns = RecentRuns.Count > 0;
        RunsHeaderText = AppLangResources.Format(AppLangResourceKind.SchedulesRunsSection, RecentRuns.Count);

        var latest = schedule.RecentRuns.FirstOrDefault();
        HasLastStatus = latest is not null;
        LastStatusLabel = latest?.Status switch
        {
            ProjectScheduleRunStatus.Started => AppLangResources.Get(AppLangResourceKind.SchedulesStatusStarted),
            ProjectScheduleRunStatus.Completed => AppLangResources.Get(AppLangResourceKind.SchedulesStatusCompleted),
            ProjectScheduleRunStatus.Failed => AppLangResources.Get(AppLangResourceKind.SchedulesStatusFailed),
            ProjectScheduleRunStatus.Missed => AppLangResources.Get(AppLangResourceKind.SchedulesStatusMissed),
            _ => "",
        };
        LastStatusTone = latest?.Status switch
        {
            ProjectScheduleRunStatus.Completed => BadgeTone.Success,
            ProjectScheduleRunStatus.Failed => BadgeTone.Danger,
            ProjectScheduleRunStatus.Missed => BadgeTone.Warning,
            _ => BadgeTone.Info,
        };

        IsEnabled = schedule.Enabled;
        IsRunsExpanded = runsExpanded;
        _ready = true;
    }

    public ProjectSchedule Schedule { get; }
    public string Id { get; }
    public string Title { get; }
    public string AgentLabel { get; }
    public string ModelLabel { get; }
    public bool HasModelLabel { get; }
    public string PromptPreview { get; }
    public string TimeZoneLabel { get; }
    public string TriggerSummary { get; }
    public string NextRunSummary { get; }
    public string MisfireLabel { get; }
    public IReadOnlyList<ScheduleRunRowViewModel> RecentRuns { get; }
    public bool HasRuns { get; }
    public string RunsHeaderText { get; }
    public bool HasLastStatus { get; }
    public string LastStatusLabel { get; }
    public BadgeTone LastStatusTone { get; }

    public string ToggleTip => IsEnabled
        ? AppLangResources.Get(AppLangResourceKind.SchedulesPauseTip)
        : AppLangResources.Get(AppLangResourceKind.SchedulesResumeTip);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleTip))]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial bool IsRunsExpanded { get; set; }

    partial void OnIsEnabledChanged(bool value)
    {
        if (_ready) _setEnabled(Id, value);
    }

    [RelayCommand]
    private Task RunNowAsync() => _runNow(Id);

    [RelayCommand]
    private void Edit() => _edit(Schedule);

    [RelayCommand]
    private void Delete() => _delete(Id);

    [RelayCommand]
    private void ToggleRuns() => IsRunsExpanded = !IsRunsExpanded;

    private static string BuildModelLabel(string? model, string? effort)
    {
        var hasModel = !string.IsNullOrWhiteSpace(model);
        var hasEffort = !string.IsNullOrWhiteSpace(effort);
        if (hasModel && hasEffort) return $"{model!.Trim()} · {effort!.Trim()}";
        if (hasModel) return model!.Trim();
        if (hasEffort) return effort!.Trim();
        return "";
    }

    private static string FirstLine(string prompt)
    {
        var line = prompt.Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? "";
        return line.Length > 120 ? line[..120] + "…" : line;
    }
}

/// <summary>Human-readable localized descriptions for <see cref="ProjectSchedule"/>.</summary>
public static class ProjectScheduleFormatter
{
    private static readonly string[] ZhDays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];
    private static readonly string[] EnDays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

    private static bool IsZh => ArcLanguage.Current.ToString().StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string DescribeTrigger(ProjectSchedule schedule, TimeZoneInfo tz)
    {
        return schedule.Kind switch
        {
            ProjectScheduleKind.Once => schedule.RunAt is { } at
                ? $"{AppLangResources.Get(AppLangResourceKind.SchedulesKindOnce)} · {TimeZoneInfo.ConvertTime(at, tz):yyyy-MM-dd HH:mm}"
                : AppLangResources.Get(AppLangResourceKind.SchedulesKindOnce),
            ProjectScheduleKind.Daily => $"{AppLangResources.Get(AppLangResourceKind.SchedulesKindDaily)} {schedule.TimeOfDay ?? "09:00"}",
            ProjectScheduleKind.Weekly => $"{FormatDays(schedule.DaysOfWeek)} {schedule.TimeOfDay ?? "09:00"}",
            ProjectScheduleKind.Cron => $"Cron · {schedule.Cron ?? ""}",
            _ => schedule.Kind.ToString(),
        };
    }

    public static string DescribeNextRun(ProjectSchedule schedule, TimeZoneInfo tz, DateTimeOffset now)
    {
        if (!schedule.Enabled)
        {
            return schedule.Kind == ProjectScheduleKind.Once && schedule.LastRunAt is not null
                ? AppLangResources.Get(AppLangResourceKind.SchedulesCompleted)
                : AppLangResources.Get(AppLangResourceKind.SchedulesPaused);
        }

        if (schedule.NextRunAt is not { } next)
        {
            return AppLangResources.Get(AppLangResourceKind.SchedulesCompleted);
        }

        var localNext = TimeZoneInfo.ConvertTime(next, tz);
        var localNow = TimeZoneInfo.ConvertTime(now, tz);
        var formatted = localNext.Date == localNow.Date
            ? localNext.ToString("HH:mm", CultureInfo.CurrentCulture)
            : localNext.ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
        return AppLangResources.Format(AppLangResourceKind.SchedulesNextRun, formatted);
    }

    private static string FormatDays(IReadOnlyList<int>? days)
    {
        var normalized = ProjectScheduleCalculator.NormalizeDays(days);
        if (normalized.Count == 0) return AppLangResources.Get(AppLangResourceKind.SchedulesKindWeekly);
        var names = IsZh ? ZhDays : EnDays;
        return string.Join(IsZh ? "、" : ", ", normalized.Select(d => names[d]));
    }
}
