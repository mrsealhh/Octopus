using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Projects;
using TKCode.Arc;

namespace Octopus.App.Explorer.Schedules;

/// <summary>ViewModel for the right-panel Schedules tab (Issue #285).</summary>
public sealed partial class SchedulesPanelViewModel : ObservableObject, IDisposable
{
    private readonly IProjectScheduler _scheduler;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner? _scanner;
    private readonly TimeProvider _time;
    private readonly HashSet<string> _expandedRunIds = new(StringComparer.Ordinal);
    private string? _projectId;
    private string? _editingScheduleId;
    private bool _disposed;

    public SchedulesPanelViewModel(
        IProjectScheduler scheduler,
        IAgentCatalog catalog,
        IAgentScanner? scanner = null,
        TimeProvider? timeProvider = null)
    {
        _scheduler = scheduler;
        _catalog = catalog;
        _scanner = scanner;
        _time = timeProvider ?? TimeProvider.System;

        KindOptions =
        [
            new("daily", AppLangResources.Get(AppLangResourceKind.SchedulesKindDaily)),
            new("weekly", AppLangResources.Get(AppLangResourceKind.SchedulesKindWeekly)),
            new("once", AppLangResources.Get(AppLangResourceKind.SchedulesKindOnce)),
            new("cron", AppLangResources.Get(AppLangResourceKind.SchedulesKindCron)),
        ];

        MisfireOptions =
        [
            new("skip", AppLangResources.Get(AppLangResourceKind.SchedulesMisfireSkip)),
            new("runOnce", AppLangResources.Get(AppLangResourceKind.SchedulesMisfireRunOnce)),
        ];

        EffortOptions =
        [
            new("", AppLangResources.Get(AppLangResourceKind.SchedulesFieldEffortDefault)),
            new("low", "low"),
            new("medium", "medium"),
            new("high", "high"),
            new("xhigh", "xhigh"),
        ];

        RebuildAgentOptions();
        _scheduler.Changed += OnSchedulerChanged;
        _catalog.Changed += OnCatalogChanged;
    }

    public ObservableCollection<ScheduleRowViewModel> Schedules { get; } = [];
    public ObservableCollection<SelectOption> AgentOptions { get; } = [];
    public IReadOnlyList<SelectOption> KindOptions { get; }
    public IReadOnlyList<SelectOption> MisfireOptions { get; }
    public IReadOnlyList<SelectOption> EffortOptions { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveCount), nameof(ActiveCountText))]
    public partial int ActiveCount { get; private set; }

    [ObservableProperty]
    public partial bool IsEmpty { get; private set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListPage), nameof(EditorHeader))]
    public partial bool IsEditing { get; private set; }

    [ObservableProperty]
    public partial bool IsEditExisting { get; private set; }

    [ObservableProperty] public partial string FormTitle { get; set; } = "";
    [ObservableProperty] public partial string FormAgentId { get; set; } = "";
    [ObservableProperty] public partial string FormModel { get; set; } = "";
    [ObservableProperty] public partial string FormEffort { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRunAtField), nameof(ShowTimeField), nameof(ShowDaysField), nameof(ShowCronField))]
    public partial string FormKind { get; set; } = "daily";

    [ObservableProperty] public partial string FormRunAt { get; set; } = "";
    [ObservableProperty] public partial string FormTimeOfDay { get; set; } = "09:00";
    [ObservableProperty] public partial string FormDaysOfWeek { get; set; } = "mon,tue,wed,thu,fri";
    [ObservableProperty] public partial string FormCron { get; set; } = "0 9 * * 1-5";
    [ObservableProperty] public partial string FormTimeZoneId { get; set; } = TimeZoneInfo.Local.Id;
    [ObservableProperty] public partial string FormMisfirePolicy { get; set; } = "skip";
    [ObservableProperty] public partial string FormPrompt { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFormError))]
    public partial string? FormError { get; private set; }

    public bool HasActiveCount => ActiveCount > 0;
    public string ActiveCountText => ActiveCount.ToString(CultureInfo.CurrentCulture);
    public bool IsListPage => !IsEditing;
    public bool HasFormError => !string.IsNullOrWhiteSpace(FormError);

    public string EditorHeader => IsEditExisting
        ? AppLangResources.Get(AppLangResourceKind.SchedulesFormEditTitle)
        : AppLangResources.Get(AppLangResourceKind.SchedulesFormNewTitle);

    public bool ShowRunAtField => string.Equals(FormKind, "once", StringComparison.OrdinalIgnoreCase);
    public bool ShowTimeField => string.Equals(FormKind, "daily", StringComparison.OrdinalIgnoreCase)
        || string.Equals(FormKind, "weekly", StringComparison.OrdinalIgnoreCase);
    public bool ShowDaysField => string.Equals(FormKind, "weekly", StringComparison.OrdinalIgnoreCase);
    public bool ShowCronField => string.Equals(FormKind, "cron", StringComparison.OrdinalIgnoreCase);

    public void SetProject(string? projectId)
    {
        if (string.Equals(_projectId, projectId, StringComparison.Ordinal)) return;
        _projectId = projectId;
        IsEditing = false;
        _editingScheduleId = null;
        FormError = null;
        Refresh();
    }

    [RelayCommand]
    public void Refresh()
    {
        if (_disposed) return;

        foreach (var existing in Schedules)
        {
            if (existing.IsRunsExpanded) _expandedRunIds.Add(existing.Id);
            else _expandedRunIds.Remove(existing.Id);
        }

        Schedules.Clear();
        if (string.IsNullOrWhiteSpace(_projectId))
        {
            ActiveCount = 0;
            IsEmpty = true;
            return;
        }

        var now = _time.GetUtcNow();
        var items = _scheduler.List(_projectId);
        var active = 0;
        foreach (var item in items)
        {
            if (item.Enabled) active++;
            var agentName = _catalog.Find(item.AgentId)?.Name ?? item.AgentId;
            Schedules.Add(new ScheduleRowViewModel(
                item,
                agentName,
                now,
                SetScheduleEnabled,
                RunScheduleNowAsync,
                BeginEdit,
                DeleteSchedule,
                OpenRunSession,
                runsExpanded: _expandedRunIds.Contains(item.Id)));
        }

        ActiveCount = active;
        IsEmpty = Schedules.Count == 0;
    }

    [RelayCommand]
    public void BeginCreate()
    {
        RebuildAgentOptions();
        _editingScheduleId = null;
        IsEditExisting = false;
        FormError = null;
        FormTitle = "";
        FormAgentId = PickDefaultAgentId();
        FormModel = "";
        FormEffort = "";
        FormKind = "daily";
        var defaultRunAt = TimeZoneInfo.ConvertTime(_time.GetUtcNow().AddHours(1), TimeZoneInfo.Local);
        FormRunAt = defaultRunAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        FormTimeOfDay = "09:00";
        FormDaysOfWeek = "mon,tue,wed,thu,fri";
        FormCron = "0 9 * * 1-5";
        FormTimeZoneId = TimeZoneInfo.Local.Id;
        FormMisfirePolicy = "skip";
        FormPrompt = "";
        IsEditing = true;
    }

    public void BeginEdit(ProjectSchedule schedule)
    {
        RebuildAgentOptions();
        EnsureAgentOptionPresent(schedule.AgentId);
        _editingScheduleId = schedule.Id;
        IsEditExisting = true;
        FormError = null;
        FormTitle = schedule.Title;
        FormAgentId = schedule.AgentId;
        FormModel = schedule.Model ?? "";
        FormEffort = schedule.Effort ?? "";
        FormKind = schedule.Kind switch
        {
            ProjectScheduleKind.Once => "once",
            ProjectScheduleKind.Daily => "daily",
            ProjectScheduleKind.Weekly => "weekly",
            ProjectScheduleKind.Cron => "cron",
            _ => "daily",
        };
        var tz = ProjectScheduleCalculator.ResolveTimeZoneOrLocal(schedule.TimeZoneId);
        FormRunAt = schedule.RunAt is { } at
            ? TimeZoneInfo.ConvertTime(at, tz).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
            : TimeZoneInfo.ConvertTime(_time.GetUtcNow().AddHours(1), tz).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        FormTimeOfDay = schedule.TimeOfDay ?? "09:00";
        FormDaysOfWeek = FormatDaysInput(schedule.DaysOfWeek);
        FormCron = schedule.Cron ?? "0 9 * * 1-5";
        FormTimeZoneId = string.IsNullOrWhiteSpace(schedule.TimeZoneId) ? TimeZoneInfo.Local.Id : schedule.TimeZoneId;
        FormMisfirePolicy = schedule.MisfirePolicy == ProjectScheduleMisfirePolicy.RunOnce ? "runOnce" : "skip";
        FormPrompt = schedule.Prompt;
        IsEditing = true;
    }

    [RelayCommand]
    public void CancelEditor()
    {
        IsEditing = false;
        _editingScheduleId = null;
        FormError = null;
    }

    [RelayCommand]
    public void SaveEditor() => TrySaveEditor();

    public bool TrySaveEditor()
    {
        FormError = null;
        if (string.IsNullOrWhiteSpace(_projectId))
        {
            FormError = AppLangResources.Get(AppLangResourceKind.SchedulesErrNoProject);
            return false;
        }
        if (string.IsNullOrWhiteSpace(FormAgentId))
        {
            FormError = AppLangResources.Get(AppLangResourceKind.SchedulesErrAgentRequired);
            return false;
        }
        if (string.IsNullOrWhiteSpace(FormPrompt))
        {
            FormError = AppLangResources.Get(AppLangResourceKind.SchedulesErrPromptRequired);
            return false;
        }

        var tzId = string.IsNullOrWhiteSpace(FormTimeZoneId) ? TimeZoneInfo.Local.Id : FormTimeZoneId.Trim();
        if (!ProjectScheduleCalculator.TryResolveTimeZone(tzId, out var tz) || tz is null)
        {
            FormError = AppLangResources.Format(AppLangResourceKind.SchedulesErrTimeZoneInvalid, tzId);
            return false;
        }

        var kind = FormKind.Trim().ToLowerInvariant() switch
        {
            "once" => ProjectScheduleKind.Once,
            "weekly" => ProjectScheduleKind.Weekly,
            "cron" => ProjectScheduleKind.Cron,
            _ => ProjectScheduleKind.Daily,
        };

        DateTimeOffset? runAt = null;
        string? timeOfDay = null;
        IReadOnlyList<int>? daysOfWeek = null;
        string? cron = null;

        switch (kind)
        {
            case ProjectScheduleKind.Once:
                if (!ProjectScheduleCalculator.TryParseRunAt(FormRunAt, tz, out var parsedRunAt))
                {
                    FormError = AppLangResources.Get(AppLangResourceKind.SchedulesErrRunAtInvalid);
                    return false;
                }
                runAt = parsedRunAt;
                break;

            case ProjectScheduleKind.Daily:
                if (!ProjectScheduleCalculator.TryParseTimeOfDay(FormTimeOfDay, out var dailyHour, out var dailyMinute))
                {
                    FormError = AppLangResources.Get(AppLangResourceKind.SchedulesErrTimeInvalid);
                    return false;
                }
                timeOfDay = string.Create(CultureInfo.InvariantCulture, $"{dailyHour:00}:{dailyMinute:00}");
                break;

            case ProjectScheduleKind.Weekly:
                if (!ProjectScheduleCalculator.TryParseTimeOfDay(FormTimeOfDay, out var weeklyHour, out var weeklyMinute))
                {
                    FormError = AppLangResources.Get(AppLangResourceKind.SchedulesErrTimeInvalid);
                    return false;
                }
                if (!ProjectScheduleCalculator.TryParseDaysOfWeek(FormDaysOfWeek, out var parsedDays))
                {
                    FormError = AppLangResources.Get(AppLangResourceKind.SchedulesErrDaysInvalid);
                    return false;
                }
                timeOfDay = string.Create(CultureInfo.InvariantCulture, $"{weeklyHour:00}:{weeklyMinute:00}");
                daysOfWeek = parsedDays;
                break;

            case ProjectScheduleKind.Cron:
                if (!Octopus.Core.Bots.CronExpression.TryParse(FormCron, out _))
                {
                    FormError = AppLangResources.Get(AppLangResourceKind.SchedulesErrCronInvalid);
                    return false;
                }
                cron = FormCron.Trim();
                break;
        }

        var misfire = string.Equals(FormMisfirePolicy, "runOnce", StringComparison.OrdinalIgnoreCase)
            ? ProjectScheduleMisfirePolicy.RunOnce
            : ProjectScheduleMisfirePolicy.Skip;

        var existing = _editingScheduleId is { Length: > 0 } id ? _scheduler.Find(id) : null;
        var spec = new ProjectScheduleSpec(
            ProjectId: _projectId,
            Title: FormTitle.Trim(),
            AgentId: FormAgentId.Trim(),
            Prompt: FormPrompt.Trim(),
            Kind: kind,
            RunAt: runAt,
            TimeOfDay: timeOfDay,
            DaysOfWeek: daysOfWeek,
            Cron: cron,
            TimeZoneId: tzId,
            MisfirePolicy: misfire,
            Model: string.IsNullOrWhiteSpace(FormModel) ? null : FormModel.Trim(),
            Effort: string.IsNullOrWhiteSpace(FormEffort) ? null : FormEffort.Trim(),
            Enabled: existing?.Enabled ?? true);

        try
        {
            if (existing is not null)
            {
                _scheduler.Update(existing.Id, spec);
            }
            else
            {
                _scheduler.Create(spec, createdBy: "ui");
            }
        }
        catch (ArgumentException ex)
        {
            FormError = ex.Message;
            return false;
        }

        IsEditing = false;
        _editingScheduleId = null;
        Refresh();
        return true;
    }

    private void SetScheduleEnabled(string id, bool enabled) => _scheduler.SetEnabled(id, enabled);

    private Task RunScheduleNowAsync(string id) => _scheduler.RunNowAsync(id);

    private void DeleteSchedule(string id)
    {
        _expandedRunIds.Remove(id);
        _scheduler.Delete(id);
    }

    private void OpenRunSession(string sessionItemId) => _scheduler.OpenRunSession(sessionItemId);

    private void OnSchedulerChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            Refresh();
        }
        else
        {
            Dispatcher.UIThread.Post(Refresh);
        }
    }

    private void OnCatalogChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            RebuildAgentOptions();
            Refresh();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                RebuildAgentOptions();
                Refresh();
            });
        }
    }

    private void RebuildAgentOptions()
    {
        AgentOptions.Clear();
        var definitions = _catalog.Definitions;
        if (_scanner is not null)
        {
            var ordered = definitions
                .OrderByDescending(d => _scanner.Find(d.Id) is not null)
                .ToList();
            foreach (var def in ordered)
            {
                AgentOptions.Add(new SelectOption(def.Id, def.Name));
            }
        }
        else
        {
            foreach (var def in definitions)
            {
                AgentOptions.Add(new SelectOption(def.Id, def.Name));
            }
        }
    }

    private void EnsureAgentOptionPresent(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId)) return;
        if (AgentOptions.Any(o => string.Equals(o.Value as string, agentId, StringComparison.OrdinalIgnoreCase))) return;
        AgentOptions.Insert(0, new SelectOption(agentId, agentId));
    }

    private string PickDefaultAgentId()
    {
        if (_scanner is not null)
        {
            var installed = _catalog.Definitions.FirstOrDefault(d => _scanner.Find(d.Id) is not null);
            if (installed is not null) return installed.Id;
        }
        return AgentOptions.FirstOrDefault()?.Value as string ?? "claude";
    }

    private static string FormatDaysInput(IReadOnlyList<int>? days)
    {
        string[] tokens = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];
        var normalized = ProjectScheduleCalculator.NormalizeDays(days);
        return normalized.Count == 0
            ? "mon,tue,wed,thu,fri"
            : string.Join(",", normalized.Select(d => tokens[d]));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scheduler.Changed -= OnSchedulerChanged;
        _catalog.Changed -= OnCatalogChanged;
    }
}
