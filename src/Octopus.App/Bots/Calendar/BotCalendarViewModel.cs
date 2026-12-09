using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Bots;
using TKCode.Arc;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots.Calendar;

public enum BotCalendarViewMode
{
    Timeline,
    Month,
    Week
}

public sealed class BotCalendarDayHeaderVm
{
    public required DateOnly Date { get; init; }
    public required string WeekdayText { get; init; }
    public required string DayNumberText { get; init; }
    public required bool IsToday { get; init; }
    public required bool IsWeekend { get; init; }
}

public sealed partial class BotCalendarCheckpointMarkerVm(
    BotCalendarCheckpoint cp,
    double centerFraction,
    string timeText,
    string tooltip,
    Action select) : ObservableObject
{
    public string ScheduleId => cp.ScheduleId;
    public string? WorkItemId => cp.WorkItemId;
    public string Title => cp.Title;
    public double CenterFraction { get; } = centerFraction;
    public string TimeText { get; } = timeText;
    public string Tooltip { get; } = tooltip;
    public bool IsPast => cp.IsPast;
    public bool IsSent => cp.IsPast && string.Equals(cp.RunStatus, BotScheduleRunStatus.Sent, StringComparison.Ordinal);
    public bool IsFailedOrMissed => cp.IsPast && (string.Equals(cp.RunStatus, BotScheduleRunStatus.Failed, StringComparison.Ordinal)
        || string.Equals(cp.RunStatus, BotScheduleRunStatus.Missed, StringComparison.Ordinal));
    public bool IsFuture => !cp.IsPast;

    [RelayCommand]
    private void Select() => select();
}

public sealed partial class BotCalendarTimelineRowVm(
    BotCalendarTaskBar bar,
    bool isSelected,
    string dateRangeText,
    string followUpText,
    string barLabel,
    bool hasVisibleBar,
    double startFraction,
    double widthFraction,
    double progressWidthFraction,
    bool hasOverdueTail,
    double overdueTailStart,
    double overdueTailWidth,
    IReadOnlyList<BotCalendarCheckpointMarkerVm> checkpoints,
    Action select) : ObservableObject
{
    public string BotId => bar.BotId;
    public string BotName => bar.BotName;
    public string WorkItemId => bar.Item.Id;
    public string NumberText => $"#{bar.Item.Number}";
    public string Title => bar.Item.Title;
    public string DateRangeText { get; } = dateRangeText;
    public string FollowUpText { get; } = followUpText;
    public string BarLabel { get; } = barLabel;
    public bool IsSelected { get; } = isSelected;
    public bool IsClosed => bar.Item.IsClosed;
    public bool IsOverdue => bar.IsOverdue;
    public bool IsWorking => !bar.IsOverdue && bar.Item.Status == BotWorkItemStatus.Working;
    public bool IsNeedsYou => !bar.IsOverdue && bar.Item.Status == BotWorkItemStatus.NeedsYou;
    public bool IsDone => bar.Item.Status == BotWorkItemStatus.Done;
    public bool IsPlanned => !bar.IsOverdue && bar.Item.Status is BotWorkItemStatus.Planned or BotWorkItemStatus.Canceled;
    public bool HasProgress => bar.Item.Progress is > 0;
    public string ProgressText => bar.Item.Progress is { } p ? $"{p}%" : "";
    public bool HasVisibleBar { get; } = hasVisibleBar;
    public double StartFraction { get; } = startFraction;
    public double WidthFraction { get; } = widthFraction;
    public double ProgressWidthFraction { get; } = progressWidthFraction;
    public bool HasOverdueTail { get; } = hasOverdueTail;
    public double OverdueTailStart { get; } = overdueTailStart;
    public double OverdueTailWidth { get; } = overdueTailWidth;
    public IReadOnlyList<BotCalendarCheckpointMarkerVm> Checkpoints { get; } = checkpoints;

    [RelayCommand]
    private void Select() => select();
}

public sealed class BotCalendarBotGroupVm
{
    public required string BotId { get; init; }
    public required string BotName { get; init; }
    public required string Initial { get; init; }
    public required IBrush AvatarBrush { get; init; }
    public required IReadOnlyList<BotCalendarTimelineRowVm> Rows { get; init; }
}

public sealed partial class BotCalendarStandaloneRowVm(
    string botId,
    string botName,
    string initial,
    IBrush avatarBrush,
    string scheduleId,
    string title,
    string scheduleText,
    bool isSelected,
    IReadOnlyList<BotCalendarCheckpointMarkerVm> markers,
    Action select) : ObservableObject
{
    public string BotId { get; } = botId;
    public string BotName { get; } = botName;
    public string Initial { get; } = initial;
    public IBrush AvatarBrush { get; } = avatarBrush;
    public string ScheduleId { get; } = scheduleId;
    public string Title { get; } = title;
    public string ScheduleText { get; } = scheduleText;
    public bool IsSelected { get; } = isSelected;
    public IReadOnlyList<BotCalendarCheckpointMarkerVm> Markers { get; } = markers;

    [RelayCommand]
    private void Select() => select();
}

public sealed partial class BotCalendarUnscheduledVm(
    BotCalendarUnscheduledTask item,
    IBrush avatarBrush,
    Action select,
    Action scheduleThisWeek) : ObservableObject
{
    public string BotId => item.BotId;
    public string BotName => item.BotName;
    public string Initial => string.IsNullOrWhiteSpace(item.BotName) ? "B" : item.BotName[..1].ToUpperInvariant();
    public IBrush AvatarBrush { get; } = avatarBrush;
    public string WorkItemId => item.Item.Id;
    public string NumberText => $"#{item.Item.Number}";
    public string Title => item.Item.Title;
    public string StatusLabel => BotWorkItemStatusFormatter.Label(item.Item.Status);

    [RelayCommand]
    private void Select() => select();

    [RelayCommand]
    private void ScheduleThisWeek() => scheduleThisWeek();
}

public sealed partial class BotCalendarCellEntryVm(
    string label,
    string tone,
    bool isCheckpoint,
    Action select) : ObservableObject
{
    public string Label { get; } = label;
    public bool IsCheckpoint { get; } = isCheckpoint;
    public bool IsOverdue => tone == "overdue";
    public bool IsWorking => tone == "working";
    public bool IsNeedsYou => tone == "needsYou";
    public bool IsDone => tone == "done";
    public bool IsPlanned => tone == "planned";
    public bool IsFolded => tone == "folded";

    [RelayCommand]
    private void Select() => select();
}

public sealed class BotCalendarMonthCellVm
{
    public required DateOnly Date { get; init; }
    public required string DayText { get; init; }
    public required bool IsCurrentMonth { get; init; }
    public required bool IsToday { get; init; }
    public required IReadOnlyList<BotCalendarCellEntryVm> Entries { get; init; }
    public string? OverflowText { get; init; }
    public bool HasOverflow => !string.IsNullOrEmpty(OverflowText);
}

public sealed class BotCalendarWeekDayVm
{
    public required DateOnly Date { get; init; }
    public required string WeekdayText { get; init; }
    public required string DateText { get; init; }
    public required bool IsToday { get; init; }
    public required IReadOnlyList<BotCalendarCellEntryVm> Tasks { get; init; }
    public required IReadOnlyList<BotCalendarCellEntryVm> Checkpoints { get; init; }
}

public sealed class BotCalendarRunHistoryVm
{
    public required string TimeText { get; init; }
    public required string StatusText { get; init; }
    public required bool IsSent { get; init; }
    public required bool IsFailed { get; init; }
    public required bool IsMissed { get; init; }
    public string? Summary { get; init; }
    public bool HasSummary => !string.IsNullOrWhiteSpace(Summary);
}

public sealed partial class BotCalendarUrgentItemVm(
    string botName,
    IBrush avatarBrush,
    string initial,
    string numberText,
    string title,
    string badgeText,
    bool isOverdue,
    Action select) : ObservableObject
{
    public string BotName { get; } = botName;
    public IBrush AvatarBrush { get; } = avatarBrush;
    public string Initial { get; } = initial;
    public string NumberText { get; } = numberText;
    public string Title { get; } = title;
    public string BadgeText { get; } = badgeText;
    public bool IsOverdue { get; } = isOverdue;

    [RelayCommand]
    private void Select() => select();
}

public sealed partial class BotCalendarInspectorOptionVm(string label, Action choose)
{
    public string Label { get; } = label;

    [RelayCommand]
    private void Choose() => choose();
}

/// <summary>
/// ViewModel for the Bot Task Calendar center workspace view and its companion right-panel Inspector.
/// Projects <see cref="BotWorkItem"/> spans and <see cref="BotSchedule"/> checkpoints through <see cref="BotCalendarProjector"/>.
/// </summary>
public sealed partial class BotCalendarViewModel : ObservableObject, IDisposable
{
    private const int TimelineDayCount = 14;
    private const int HighFrequencyFoldThreshold = 3;

    private readonly IBotService _bots;
    private readonly BotScheduler _scheduler;
    private readonly IDialogService _dialogs;
    private readonly TimeProvider _time;
    private bool _disposed;
    private bool _hydrating;

    private string? _selectedBotId;
    private string? _selectedWorkItemId;
    private string? _selectedScheduleId;

    public BotCalendarViewModel(
        IBotService bots,
        BotScheduler scheduler,
        IDialogService dialogs,
        TimeProvider? time = null)
    {
        _bots = bots;
        _scheduler = scheduler;
        _dialogs = dialogs;
        _time = time ?? TimeProvider.System;

        AnchorDate = ComputeStartOfWeek(LocalToday);
        _bots.Changed += OnBotsChanged;
        ArcLanguage.Changed += OnLanguageChanged;
        Refresh();
    }

    private DateOnly LocalToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _time.LocalTimeZone).DateTime);
    private static bool IsZh => ArcLanguage.Current.ToString().StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public ObservableCollection<SelectOption> ScopeOptions { get; } = [];
    public ObservableCollection<BotCalendarDayHeaderVm> TimelineDays { get; } = [];
    public ObservableCollection<BotCalendarBotGroupVm> TimelineGroups { get; } = [];
    public ObservableCollection<BotCalendarStandaloneRowVm> StandaloneRows { get; } = [];
    public ObservableCollection<BotCalendarUnscheduledVm> UnscheduledTasks { get; } = [];
    public ObservableCollection<BotCalendarMonthCellVm> MonthCells { get; } = [];
    public ObservableCollection<BotCalendarWeekDayVm> WeekDays { get; } = [];
    public ObservableCollection<BotCalendarRunHistoryVm> SelectedRunHistory { get; } = [];
    public ObservableCollection<BotCalendarInspectorOptionVm> SelectedOptions { get; } = [];
    public ObservableCollection<BotCalendarUrgentItemVm> UrgentOverviewItems { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTimelineView), nameof(IsMonthView), nameof(IsWeekView))]
    public partial BotCalendarViewMode ViewMode { get; set; } = BotCalendarViewMode.Timeline;

    [ObservableProperty] public partial DateOnly AnchorDate { get; set; }
    [ObservableProperty] public partial string SelectedScopeBotId { get; set; } = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFilterAll), nameof(IsFilterActive), nameof(IsFilterNeedsYou), nameof(IsFilterOverdue), nameof(IsFilterDone))]
    public partial string StatusFilter { get; set; } = "all";
    [ObservableProperty] public partial bool ShowBuiltIn { get; set; }

    [ObservableProperty] public partial string RangeTitle { get; private set; } = "";
    [ObservableProperty] public partial bool ShowTodayMarker { get; private set; }
    [ObservableProperty] public partial double TodayMarkerFraction { get; private set; }
    [ObservableProperty] public partial bool HasScheduledTasks { get; private set; }
    [ObservableProperty] public partial bool HasStandaloneRows { get; private set; }
    [ObservableProperty] public partial bool HasUnscheduledTasks { get; private set; }
    [ObservableProperty] public partial bool IsCalendarEmpty { get; private set; }
    [ObservableProperty] public partial string? ExportNotice { get; private set; }
    [ObservableProperty] public partial bool HasExportNotice { get; private set; }

    // Inspector state
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverviewInspector))]
    public partial bool HasSelectedTask { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverviewInspector))]
    public partial bool HasSelectedStandaloneSchedule { get; private set; }

    public bool ShowOverviewInspector => !HasSelectedTask && !HasSelectedStandaloneSchedule;

    [ObservableProperty] public partial string SelectedBotName { get; private set; } = "";
    [ObservableProperty] public partial string SelectedBotInitial { get; private set; } = "B";
    [ObservableProperty] public partial IBrush SelectedBotBrush { get; private set; } = Brushes.SlateBlue;
    [ObservableProperty] public partial string SelectedNumberText { get; private set; } = "";
    [ObservableProperty] public partial string SelectedTitle { get; private set; } = "";
    [ObservableProperty] public partial string SelectedStatusLabel { get; private set; } = "";
    [ObservableProperty] public partial bool SelectedIsOverdue { get; private set; }
    [ObservableProperty] public partial bool SelectedIsClosed { get; private set; }
    [ObservableProperty] public partial string? SelectedQuestion { get; private set; }
    [ObservableProperty] public partial bool HasSelectedQuestion { get; private set; }
    [ObservableProperty] public partial string? SelectedMeta { get; private set; }
    [ObservableProperty] public partial bool HasSelectedMeta { get; private set; }
    [ObservableProperty] public partial bool ShowSelectedOptions { get; private set; }
    [ObservableProperty] public partial string SelectedStartText { get; private set; } = "—";
    [ObservableProperty] public partial string SelectedDueText { get; private set; } = "—";
    [ObservableProperty] public partial bool CanExtendSelected { get; private set; }
    [ObservableProperty] public partial double SelectedProgress { get; set; }
    [ObservableProperty] public partial string SelectedProgressText { get; private set; } = "0%";

    [ObservableProperty] public partial bool HasLinkedSchedule { get; private set; }
    [ObservableProperty] public partial string LinkedScheduleTitle { get; private set; } = "";
    [ObservableProperty] public partial string LinkedScheduleRuleText { get; private set; } = "";
    [ObservableProperty] public partial string LinkedScheduleWindowText { get; private set; } = "";
    [ObservableProperty] public partial string LinkedSchedulePolicyText { get; private set; } = "";
    [ObservableProperty] public partial bool LinkedScheduleEnabled { get; set; }
    [ObservableProperty] public partial bool HasRunHistory { get; private set; }
    [ObservableProperty] public partial bool HasUrgentOverviewItems { get; private set; }
    [ObservableProperty] public partial int SummaryTodayCount { get; private set; }
    [ObservableProperty] public partial int SummaryOverdueCount { get; private set; }
    [ObservableProperty] public partial int SummaryNeedsYouCount { get; private set; }

    public bool IsTimelineView => ViewMode == BotCalendarViewMode.Timeline;
    public bool IsMonthView => ViewMode == BotCalendarViewMode.Month;
    public bool IsWeekView => ViewMode == BotCalendarViewMode.Week;

    public bool IsFilterAll => StatusFilter == "all";
    public bool IsFilterActive => StatusFilter == "active";
    public bool IsFilterNeedsYou => StatusFilter == "needsYou";
    public bool IsFilterOverdue => StatusFilter == "overdue";
    public bool IsFilterDone => StatusFilter == "done";

    public IReadOnlyList<string> WeekdayHeaders => IsZh
        ? ["周一", "周二", "周三", "周四", "周五", "周六", "周日"]
        : ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

    partial void OnViewModeChanged(BotCalendarViewMode value)
    {
        if (!_hydrating) Refresh();
    }

    partial void OnSelectedScopeBotIdChanged(string value)
    {
        if (!_hydrating) Refresh();
    }

    partial void OnStatusFilterChanged(string value)
    {
        if (!_hydrating) Refresh();
    }

    partial void OnShowBuiltInChanged(bool value)
    {
        if (!_hydrating) Refresh();
    }

    partial void OnSelectedProgressChanged(double value)
    {
        var pct = Math.Clamp((int)Math.Round(value), 0, 100);
        SelectedProgressText = $"{pct}%";
        if (_hydrating || _selectedBotId is null || _selectedWorkItemId is null) return;
        var existing = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId)?.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId);
        if (existing is null || existing.Progress == pct) return;
        _bots.UpdateWorkItem(_selectedBotId, _selectedWorkItemId, progress: pct, updateProgress: true);
    }

    partial void OnLinkedScheduleEnabledChanged(bool value)
    {
        if (_hydrating || _selectedBotId is null || _selectedScheduleId is null) return;
        _scheduler.SetEnabled(_selectedBotId, _selectedScheduleId, value);
    }

    [RelayCommand]
    private void SetViewTimeline() => ViewMode = BotCalendarViewMode.Timeline;

    [RelayCommand]
    private void SetViewMonth() => ViewMode = BotCalendarViewMode.Month;

    [RelayCommand]
    private void SetViewWeek() => ViewMode = BotCalendarViewMode.Week;

    [RelayCommand]
    private void PrevRange()
    {
        AnchorDate = ViewMode == BotCalendarViewMode.Month
            ? new DateOnly(AnchorDate.Year, AnchorDate.Month, 1).AddMonths(-1)
            : AnchorDate.AddDays(-7);
        Refresh();
    }

    [RelayCommand]
    private void NextRange()
    {
        AnchorDate = ViewMode == BotCalendarViewMode.Month
            ? new DateOnly(AnchorDate.Year, AnchorDate.Month, 1).AddMonths(1)
            : AnchorDate.AddDays(7);
        Refresh();
    }

    [RelayCommand]
    private void GoToday()
    {
        AnchorDate = ViewMode == BotCalendarViewMode.Month
            ? new DateOnly(LocalToday.Year, LocalToday.Month, 1)
            : ComputeStartOfWeek(LocalToday);
        Refresh();
    }

    [RelayCommand]
    private void SetFilter(string filter) => StatusFilter = string.IsNullOrWhiteSpace(filter) ? "all" : filter;

    [RelayCommand]
    private void ToggleBuiltIn() => ShowBuiltIn = !ShowBuiltIn;

    [RelayCommand]
    private void DismissExportNotice()
    {
        ExportNotice = null;
        HasExportNotice = false;
    }

    [RelayCommand]
    private void ClearSelection()
    {
        _selectedBotId = null;
        _selectedWorkItemId = null;
        _selectedScheduleId = null;
        RefreshInspector();
    }

    [RelayCommand]
    private async Task CreateScheduledTaskAsync()
    {
        var targetBot = ResolveTargetBotForCreate();
        if (targetBot is null) return;

        var draft = await _dialogs.AskWorkItemAsync().ConfigureAwait(true);
        if (draft is null) return;

        var now = _time.GetUtcNow();
        var startAt = draft.StartAt;
        var dueAt = draft.DueAt;
        if (!startAt.HasValue && !dueAt.HasValue)
        {
            var local = TimeZoneInfo.ConvertTime(now, _time.LocalTimeZone).Date;
            startAt = new DateTimeOffset(local.AddHours(9), _time.LocalTimeZone.GetUtcOffset(local));
            dueAt = new DateTimeOffset(local.AddDays(3).AddHours(18), _time.LocalTimeZone.GetUtcOffset(local.AddDays(3)));
        }

        var created = _bots.AddWorkItem(
            targetBot.Id,
            draft.Title,
            draft.Status,
            draft.Question,
            draft.Options,
            targetBot.HomeChatId,
            meta: null,
            startAt: startAt,
            dueAt: dueAt,
            isAllDay: draft.IsAllDay);
        if (created is null) return;

        if (draft.FollowUp is { } fu)
        {
            var prompt = string.IsNullOrWhiteSpace(fu.Prompt)
                ? $"Follow up on work item #{created.Number} \"{created.Title}\": check latest progress, update status/progress, and report blockers."
                : fu.Prompt;
            try
            {
                _scheduler.Create(
                    targetBot.Id,
                    prompt,
                    fu.Cron,
                    runAt: null,
                    title: $"Follow up: {created.Title}",
                    chatId: targetBot.HomeChatId,
                    createdBy: "user",
                    workItemId: created.Id,
                    startsAt: startAt,
                    endsAt: dueAt is { } d && d > now ? d : null,
                    stopWhenWorkItemClosed: true);
            }
            catch (ArgumentException)
            {
                // Work item is still kept even if follow-up bounds were in the past.
            }
        }

        SelectTask(targetBot.Id, created.Id);
    }

    [RelayCommand]
    private async Task EditSelectedTaskAsync()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var item = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId)?.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId);
        if (item is null) return;

        var draft = await _dialogs.AskWorkItemAsync(item).ConfigureAwait(true);
        if (draft is null) return;

        _bots.UpdateWorkItem(
            _selectedBotId,
            item.Id,
            title: draft.Title,
            status: draft.Status,
            question: draft.Question,
            updateQuestion: true,
            options: draft.Options,
            updateOptions: true,
            startAt: draft.StartAt,
            updateStartAt: true,
            dueAt: draft.DueAt,
            updateDueAt: true,
            isAllDay: draft.IsAllDay);
    }

    [RelayCommand]
    private void OpenSelectedChat()
    {
        if (_selectedBotId is null) return;
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId);
        if (bot is null) return;

        string? chatId = null;
        if (_selectedWorkItemId is not null)
        {
            chatId = bot.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId)?.ChatId;
        }
        else if (_selectedScheduleId is not null)
        {
            var sch = bot.Schedules.FirstOrDefault(s => s.Id == _selectedScheduleId);
            chatId = sch is not null ? BotScheduler.ResolveTargetChatId(bot, sch) : null;
        }

        chatId ??= bot.HomeChatId ?? bot.Chats.FirstOrDefault()?.Id;
        if (!string.IsNullOrWhiteSpace(chatId))
        {
            _bots.OpenChat(bot.Id, chatId);
        }
        else
        {
            _bots.SelectBot(bot.Id);
        }
    }

    [RelayCommand]
    private void MarkSelectedDone()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        _bots.SetWorkItemStatus(_selectedBotId, _selectedWorkItemId, BotWorkItemStatus.Done);
    }

    [RelayCommand]
    private void ReopenSelected()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        _bots.SetWorkItemStatus(_selectedBotId, _selectedWorkItemId, BotWorkItemStatus.Working);
    }

    [RelayCommand]
    private void ExtendSelectedTwoDays()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId);
        var item = bot?.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId);
        if (bot is null || item?.DueAt is not { } due) return;

        var nextDue = due.AddDays(2);
        _bots.UpdateWorkItem(bot.Id, item.Id, dueAt: nextDue, updateDueAt: true);
        foreach (var sch in bot.Schedules.Where(s => !s.IsBuiltIn && string.Equals(s.WorkItemId, item.Id, StringComparison.Ordinal)).ToList())
        {
            if (sch.EndsAt is { } end)
            {
                try
                {
                    _scheduler.Update(bot.Id, sch.Id, endsAt: end.AddDays(2), updateEndsAt: true);
                }
                catch (ArgumentException)
                {
                }
            }
        }
    }

    [RelayCommand]
    private async Task RunLinkedScheduleNowAsync()
    {
        if (_selectedBotId is null || _selectedScheduleId is null) return;
        await _scheduler.RunNowAsync(_selectedBotId, _selectedScheduleId).ConfigureAwait(true);
    }

    [RelayCommand]
    private void AttachDefaultFollowUp()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var bot = _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId);
        var item = bot?.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId);
        if (bot is null || item is null) return;

        var now = _time.GetUtcNow();
        try
        {
            _scheduler.Create(
                bot.Id,
                $"Follow up on work item #{item.Number} \"{item.Title}\": check latest progress, update status/progress, and report blockers.",
                "0 10 * * *",
                runAt: null,
                title: $"Follow up: {item.Title}",
                chatId: item.ChatId ?? bot.HomeChatId,
                createdBy: "user",
                workItemId: item.Id,
                startsAt: item.StartAt,
                endsAt: item.DueAt is { } d && d > now ? d : null,
                stopWhenWorkItemClosed: true);
        }
        catch (ArgumentException)
        {
        }
    }

    [RelayCommand]
    private void DeleteSelectedTask()
    {
        if (_selectedBotId is null || _selectedWorkItemId is null) return;
        var botId = _selectedBotId;
        var itemId = _selectedWorkItemId;
        _selectedWorkItemId = null;
        _selectedScheduleId = null;
        _bots.DeleteWorkItem(botId, itemId);
    }

    [RelayCommand]
    private void DeleteSelectedSchedule()
    {
        if (_selectedBotId is null || _selectedScheduleId is null) return;
        var botId = _selectedBotId;
        var schId = _selectedScheduleId;
        _selectedScheduleId = null;
        _scheduler.Delete(botId, schId);
    }

    [RelayCommand]
    private void ExportIcs()
    {
        var scope = string.IsNullOrWhiteSpace(SelectedScopeBotId) ? null : SelectedScopeBotId;
        var content = BotCalendarIcsExporter.Export(_bots.Bots, scope, _time.LocalTimeZone, _time.GetUtcNow());
        var folder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(folder, "Downloads");
        var targetDir = Directory.Exists(downloads) ? downloads : folder;
        var path = Path.Combine(targetDir, "octopus-bot-calendar.ics");
        try
        {
            File.WriteAllText(path, content, Encoding.UTF8);
            ExportNotice = AppLangResources.Format(AppLangResourceKind.BotCalendarExportIcsDone, path);
            HasExportNotice = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExportNotice = ex.Message;
            HasExportNotice = true;
        }
    }

    public void SelectTask(string botId, string workItemId)
    {
        _selectedBotId = botId;
        _selectedWorkItemId = workItemId;
        _selectedScheduleId = _bots.Bots.FirstOrDefault(b => b.Id == botId)?.Schedules
            .FirstOrDefault(s => !s.IsBuiltIn && string.Equals(s.WorkItemId, workItemId, StringComparison.Ordinal))?.Id;
        Refresh();
    }

    public void SelectStandaloneSchedule(string botId, string scheduleId)
    {
        _selectedBotId = botId;
        _selectedWorkItemId = null;
        _selectedScheduleId = scheduleId;
        Refresh();
    }

    public void Refresh()
    {
        if (_disposed) return;
        _hydrating = true;
        try
        {
            SyncScopeOptions();
            var tz = _time.LocalTimeZone;
            var now = _time.GetUtcNow();
            var (rangeStartDay, rangeEndDay) = ComputeVisibleDayRange();
            var rangeStart = ToLocalStartOfDay(rangeStartDay, tz);
            var rangeEnd = ToLocalStartOfDay(rangeEndDay.AddDays(1), tz).AddTicks(-1);

            RangeTitle = FormatRangeTitle(rangeStartDay, rangeEndDay);

            var query = new BotCalendarQuery(
                rangeStart,
                rangeEnd,
                tz,
                ScopeBotId: string.IsNullOrWhiteSpace(SelectedScopeBotId) ? null : SelectedScopeBotId,
                IncludeCompleted: StatusFilter is "all" or "done",
                IncludeBuiltIn: ShowBuiltIn,
                StatusFilter: StatusFilter switch
                {
                    "needsYou" => BotWorkItemStatus.NeedsYou,
                    "done" => BotWorkItemStatus.Done,
                    _ => null,
                },
                OverdueOnly: StatusFilter == "overdue");

            var snapshot = BotCalendarProjector.Project(_bots.Bots, query, now);
            SummaryTodayCount = snapshot.TotalActiveToday;
            SummaryOverdueCount = snapshot.TotalOverdue;
            SummaryNeedsYouCount = snapshot.TotalNeedsYou;

            var tasks = StatusFilter == "active"
                ? snapshot.ScheduledTasks.Where(t => !t.Item.IsClosed).ToList()
                : snapshot.ScheduledTasks;

            BuildTimeline(rangeStartDay, rangeStart, rangeEnd, tasks, snapshot, now, tz);
            BuildMonth(rangeStartDay, rangeEndDay, tasks, snapshot.StandaloneCheckpoints, tz);
            BuildWeek(rangeStartDay, tasks, snapshot.StandaloneCheckpoints, tz);
            BuildUrgentOverview(now, tz);

            HasScheduledTasks = tasks.Count > 0;
            HasStandaloneRows = StandaloneRows.Count > 0;
            HasUnscheduledTasks = UnscheduledTasks.Count > 0;
            IsCalendarEmpty = !HasScheduledTasks && !HasStandaloneRows && !HasUnscheduledTasks;

            RefreshInspector();
        }
        finally
        {
            _hydrating = false;
        }
    }

    private void SyncScopeOptions()
    {
        ScopeOptions.Clear();
        ScopeOptions.Add(new("", AppLangResources.Get(AppLangResourceKind.BotCalendarScopeAllBots)));
        foreach (var bot in _bots.Bots)
        {
            ScopeOptions.Add(new(bot.Id, bot.Name));
        }
        if (!string.IsNullOrEmpty(SelectedScopeBotId) && _bots.Bots.All(b => b.Id != SelectedScopeBotId))
        {
            SelectedScopeBotId = "";
        }
    }

    private (DateOnly Start, DateOnly End) ComputeVisibleDayRange()
    {
        if (ViewMode == BotCalendarViewMode.Month)
        {
            var firstOfMonth = new DateOnly(AnchorDate.Year, AnchorDate.Month, 1);
            var lastOfMonth = new DateOnly(AnchorDate.Year, AnchorDate.Month, DateTime.DaysInMonth(AnchorDate.Year, AnchorDate.Month));
            var start = ComputeStartOfWeek(firstOfMonth);
            var end = ComputeStartOfWeek(lastOfMonth).AddDays(6);
            return (start, end);
        }
        if (ViewMode == BotCalendarViewMode.Week)
        {
            var start = ComputeStartOfWeek(AnchorDate);
            return (start, start.AddDays(6));
        }
        var tlStart = ComputeStartOfWeek(AnchorDate);
        return (tlStart, tlStart.AddDays(TimelineDayCount - 1));
    }

    private void BuildTimeline(
        DateOnly startDay,
        DateTimeOffset rangeStart,
        DateTimeOffset rangeEnd,
        IReadOnlyList<BotCalendarTaskBar> tasks,
        BotCalendarSnapshot snapshot,
        DateTimeOffset now,
        TimeZoneInfo tz)
    {
        TimelineDays.Clear();
        var today = LocalToday;
        string[] wdNames = IsZh ? ["日", "一", "二", "三", "四", "五", "六"] : ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
        for (var i = 0; i < TimelineDayCount; i++)
        {
            var d = startDay.AddDays(i);
            TimelineDays.Add(new BotCalendarDayHeaderVm
            {
                Date = d,
                WeekdayText = wdNames[(int)d.DayOfWeek],
                DayNumberText = d.Day.ToString(CultureInfo.InvariantCulture),
                IsToday = d == today,
                IsWeekend = d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday,
            });
        }

        var totalSeconds = Math.Max(1d, (rangeEnd - rangeStart).TotalSeconds);
        if (now >= rangeStart && now <= rangeEnd)
        {
            ShowTodayMarker = true;
            TodayMarkerFraction = Math.Clamp((now - rangeStart).TotalSeconds / totalSeconds, 0d, 1d);
        }
        else
        {
            ShowTodayMarker = false;
            TodayMarkerFraction = 0d;
        }

        TimelineGroups.Clear();
        var byBot = tasks.GroupBy(t => t.BotId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var bot in _bots.Bots)
        {
            if (!byBot.TryGetValue(bot.Id, out var botTasks) || botTasks.Count == 0) continue;
            var rows = new List<BotCalendarTimelineRowVm>(botTasks.Count);
            foreach (var bar in botTasks)
            {
                var clampedStart = bar.EffectiveStart < rangeStart ? rangeStart : bar.EffectiveStart;
                var clampedEnd = bar.EffectiveEnd > rangeEnd ? rangeEnd : bar.EffectiveEnd;
                var visible = bar.EffectiveEnd >= rangeStart && bar.EffectiveStart <= rangeEnd;
                var sf = visible ? Math.Clamp((clampedStart - rangeStart).TotalSeconds / totalSeconds, 0d, 1d) : 0d;
                var ef = visible ? Math.Clamp((clampedEnd - rangeStart).TotalSeconds / totalSeconds, sf, 1d) : 0d;
                var wf = visible ? Math.Max(1d / TimelineDayCount * 0.45, ef - sf) : 0d;
                if (sf + wf > 1d) wf = Math.Max(0.02, 1d - sf);

                var progFraction = bar.Item.Progress is > 0 ? wf * (bar.Item.Progress.Value / 100d) : 0d;

                var hasOvTail = false;
                var ovStart = 0d;
                var ovWidth = 0d;
                if (bar.IsOverdue && now > bar.EffectiveEnd && bar.EffectiveEnd < rangeEnd && now >= rangeStart)
                {
                    var tailStartTs = bar.EffectiveEnd < rangeStart ? rangeStart : bar.EffectiveEnd;
                    var tailEndTs = now > rangeEnd ? rangeEnd : now;
                    if (tailEndTs > tailStartTs)
                    {
                        hasOvTail = true;
                        ovStart = Math.Clamp((tailStartTs - rangeStart).TotalSeconds / totalSeconds, 0d, 1d);
                        ovWidth = Math.Clamp((tailEndTs - tailStartTs).TotalSeconds / totalSeconds, 0.01, 1d - ovStart);
                    }
                }

                var markers = new List<BotCalendarCheckpointMarkerVm>();
                foreach (var cp in bar.Checkpoints)
                {
                    if (cp.At < rangeStart || cp.At > rangeEnd) continue;
                    var frac = Math.Clamp((cp.At - rangeStart).TotalSeconds / totalSeconds, 0d, 1d);
                    var localAt = TimeZoneInfo.ConvertTime(cp.At, tz);
                    var tip = $"{localAt:MM/dd HH:mm} · {cp.Title}";
                    if (!string.IsNullOrWhiteSpace(cp.Summary)) tip += $"\n{cp.Summary}";
                    else if (!string.IsNullOrWhiteSpace(cp.Error)) tip += $"\n{cp.Error}";
                    var bId = bar.BotId;
                    var wId = bar.Item.Id;
                    markers.Add(new BotCalendarCheckpointMarkerVm(cp, frac, localAt.ToString("HH:mm", CultureInfo.InvariantCulture), tip, () => SelectTask(bId, wId)));
                }

                var sLocal = TimeZoneInfo.ConvertTime(bar.EffectiveStart, tz);
                var eLocal = TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz);
                var rangeText = $"{sLocal:MM/dd} → {eLocal:MM/dd}";
                var primarySch = bar.LinkedSchedules.FirstOrDefault(s => !s.IsBuiltIn);
                var followText = primarySch is not null
                    ? BotScheduleFormatter.Describe(primarySch, now)
                    : AppLangResources.Get(AppLangResourceKind.BotCalendarInspectorNoLinkedSchedule);
                var barLabel = bar.IsOverdue
                    ? $"! {bar.Item.Title}"
                    : bar.Item.Title;
                var isSelected = string.Equals(_selectedWorkItemId, bar.Item.Id, StringComparison.Ordinal);
                var capturedBotId = bar.BotId;
                var capturedItemId = bar.Item.Id;

                rows.Add(new BotCalendarTimelineRowVm(
                    bar,
                    isSelected,
                    rangeText,
                    followText,
                    barLabel,
                    visible,
                    sf,
                    wf,
                    progFraction,
                    hasOvTail,
                    ovStart,
                    ovWidth,
                    markers,
                    () => SelectTask(capturedBotId, capturedItemId)));
            }

            TimelineGroups.Add(new BotCalendarBotGroupVm
            {
                BotId = bot.Id,
                BotName = bot.Name,
                Initial = string.IsNullOrWhiteSpace(bot.Name) ? "B" : bot.Name[..1].ToUpperInvariant(),
                AvatarBrush = ParseBrush(bot.Color),
                Rows = rows,
            });
        }

        // Standalone schedules
        StandaloneRows.Clear();
        var standaloneBySch = snapshot.StandaloneCheckpoints
            .GroupBy(c => (c.BotId, c.ScheduleId))
            .ToList();
        foreach (var group in standaloneBySch)
        {
            var bot = _bots.Bots.FirstOrDefault(b => b.Id == group.Key.BotId);
            var sch = bot?.Schedules.FirstOrDefault(s => s.Id == group.Key.ScheduleId);
            if (bot is null || sch is null) continue;

            // Fold high-frequency per-day checkpoints so a 4h automation doesn't overlap dots.
            var markers = new List<BotCalendarCheckpointMarkerVm>();
            foreach (var dayGroup in group.GroupBy(c => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(c.At, tz).DateTime)))
            {
                var dayList = dayGroup.ToList();
                if (dayList.Count > HighFrequencyFoldThreshold)
                {
                    var mid = ToLocalStartOfDay(dayGroup.Key, tz).AddHours(12);
                    var frac = Math.Clamp((mid - rangeStart).TotalSeconds / totalSeconds, 0d, 1d);
                    var first = dayList[0];
                    var bId = bot.Id;
                    var sId = sch.Id;
                    markers.Add(new BotCalendarCheckpointMarkerVm(
                        first,
                        frac,
                        $"×{dayList.Count}",
                        $"{dayGroup.Key:MM/dd} · {first.Title} ({dayList.Count} runs)",
                        () => SelectStandaloneSchedule(bId, sId)));
                }
                else
                {
                    foreach (var cp in dayList)
                    {
                        var frac = Math.Clamp((cp.At - rangeStart).TotalSeconds / totalSeconds, 0d, 1d);
                        var localAt = TimeZoneInfo.ConvertTime(cp.At, tz);
                        var bId = bot.Id;
                        var sId = sch.Id;
                        markers.Add(new BotCalendarCheckpointMarkerVm(
                            cp,
                            frac,
                            localAt.ToString("HH:mm", CultureInfo.InvariantCulture),
                            $"{localAt:MM/dd HH:mm} · {cp.Title}",
                            () => SelectStandaloneSchedule(bId, sId)));
                    }
                }
            }

            var rowBotId = bot.Id;
            var rowSchId = sch.Id;
            StandaloneRows.Add(new BotCalendarStandaloneRowVm(
                bot.Id,
                bot.Name,
                string.IsNullOrWhiteSpace(bot.Name) ? "B" : bot.Name[..1].ToUpperInvariant(),
                ParseBrush(bot.Color),
                sch.Id,
                !string.IsNullOrWhiteSpace(sch.Title) ? sch.Title! : sch.Prompt,
                BotScheduleFormatter.Describe(sch, now),
                _selectedWorkItemId is null && string.Equals(_selectedScheduleId, sch.Id, StringComparison.Ordinal),
                markers,
                () => SelectStandaloneSchedule(rowBotId, rowSchId)));
        }

        // Unscheduled tasks
        UnscheduledTasks.Clear();
        foreach (var u in snapshot.UnscheduledTasks)
        {
            var bId = u.BotId;
            var wId = u.Item.Id;
            UnscheduledTasks.Add(new BotCalendarUnscheduledVm(
                u,
                ParseBrush(u.BotColor),
                () => SelectTask(bId, wId),
                () => ScheduleTaskForThisWeek(bId, wId)));
        }
    }

    private void BuildMonth(
        DateOnly gridStart,
        DateOnly gridEnd,
        IReadOnlyList<BotCalendarTaskBar> tasks,
        IReadOnlyList<BotCalendarCheckpoint> standalone,
        TimeZoneInfo tz)
    {
        MonthCells.Clear();
        if (ViewMode != BotCalendarViewMode.Month) return;

        var targetMonth = AnchorDate.Month;
        var today = LocalToday;

        for (var d = gridStart; d <= gridEnd; d = d.AddDays(1))
        {
            var entries = new List<BotCalendarCellEntryVm>();
            foreach (var bar in tasks)
            {
                var s = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveStart, tz).DateTime);
                var e = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz).DateTime);
                if (d < s || d > e) continue;
                var bId = bar.BotId;
                var wId = bar.Item.Id;
                entries.Add(new BotCalendarCellEntryVm(
                    $"#{bar.Item.Number} {bar.Item.Title}",
                    ResolveTone(bar.Item.Status, bar.IsOverdue),
                    isCheckpoint: false,
                    () => SelectTask(bId, wId)));
            }

            var allDayCps = tasks.SelectMany(t => t.Checkpoints)
                .Concat(standalone)
                .Where(cp => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cp.At, tz).DateTime) == d)
                .GroupBy(cp => (cp.BotId, cp.ScheduleId));

            foreach (var g in allDayCps)
            {
                var list = g.ToList();
                var first = list[0];
                var bId = first.BotId;
                var wId = first.WorkItemId;
                var sId = first.ScheduleId;
                Action onClick = !string.IsNullOrWhiteSpace(wId)
                    ? () => SelectTask(bId, wId)
                    : () => SelectStandaloneSchedule(bId, sId);
                if (list.Count > HighFrequencyFoldThreshold)
                {
                    entries.Add(new BotCalendarCellEntryVm($"{first.Title} ×{list.Count}", "folded", isCheckpoint: true, onClick));
                }
                else
                {
                    var local = TimeZoneInfo.ConvertTime(first.At, tz);
                    entries.Add(new BotCalendarCellEntryVm($"{local:HH:mm} {first.Title}", "planned", isCheckpoint: true, onClick));
                }
            }

            var visible = entries.Take(4).ToList();
            var overflow = entries.Count > 4 ? $"+{entries.Count - 4}" : null;

            MonthCells.Add(new BotCalendarMonthCellVm
            {
                Date = d,
                DayText = d.Day == 1 ? d.ToString("M/d", CultureInfo.InvariantCulture) : d.Day.ToString(CultureInfo.InvariantCulture),
                IsCurrentMonth = d.Month == targetMonth,
                IsToday = d == today,
                Entries = visible,
                OverflowText = overflow,
            });
        }
    }

    private void BuildWeek(
        DateOnly weekStart,
        IReadOnlyList<BotCalendarTaskBar> tasks,
        IReadOnlyList<BotCalendarCheckpoint> standalone,
        TimeZoneInfo tz)
    {
        WeekDays.Clear();
        if (ViewMode != BotCalendarViewMode.Week) return;

        var today = LocalToday;
        string[] wdNames = IsZh ? ["周日", "周一", "周二", "周三", "周四", "周五", "周六"] : ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

        for (var i = 0; i < 7; i++)
        {
            var d = weekStart.AddDays(i);
            var dayTasks = new List<BotCalendarCellEntryVm>();
            foreach (var bar in tasks)
            {
                var s = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveStart, tz).DateTime);
                var e = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(bar.EffectiveEnd, tz).DateTime);
                if (d < s || d > e) continue;
                var bId = bar.BotId;
                var wId = bar.Item.Id;
                dayTasks.Add(new BotCalendarCellEntryVm(
                    $"#{bar.Item.Number} {bar.Item.Title}",
                    ResolveTone(bar.Item.Status, bar.IsOverdue),
                    isCheckpoint: false,
                    () => SelectTask(bId, wId)));
            }

            var dayCps = tasks.SelectMany(t => t.Checkpoints)
                .Concat(standalone)
                .Where(cp => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(cp.At, tz).DateTime) == d)
                .OrderBy(cp => cp.At)
                .Select(cp =>
                {
                    var local = TimeZoneInfo.ConvertTime(cp.At, tz);
                    var bId = cp.BotId;
                    var wId = cp.WorkItemId;
                    var sId = cp.ScheduleId;
                    Action onClick = !string.IsNullOrWhiteSpace(wId)
                        ? () => SelectTask(bId, wId)
                        : () => SelectStandaloneSchedule(bId, sId);
                    var tone = cp.IsPast
                        ? (cp.RunStatus == BotScheduleRunStatus.Sent ? "done" : "overdue")
                        : "working";
                    return new BotCalendarCellEntryVm($"{local:HH:mm} {cp.Title}", tone, isCheckpoint: true, onClick);
                })
                .ToList();

            WeekDays.Add(new BotCalendarWeekDayVm
            {
                Date = d,
                WeekdayText = wdNames[(int)d.DayOfWeek],
                DateText = d.ToString("MM/dd", CultureInfo.InvariantCulture),
                IsToday = d == today,
                Tasks = dayTasks,
                Checkpoints = dayCps,
            });
        }
    }

    private void BuildUrgentOverview(DateTimeOffset now, TimeZoneInfo tz)
    {
        UrgentOverviewItems.Clear();
        foreach (var bot in _bots.Bots)
        {
            if (!string.IsNullOrWhiteSpace(SelectedScopeBotId) && bot.Id != SelectedScopeBotId) continue;
            foreach (var item in bot.Items)
            {
                if (item.IsClosed) continue;
                var overdue = BotCalendarProjector.IsOverdue(item, now);
                if (!overdue && item.Status != BotWorkItemStatus.NeedsYou) continue;
                var badge = overdue
                    ? AppLangResources.Get(AppLangResourceKind.BotCalendarOverdueBadge)
                    : BotWorkItemStatusFormatter.Label(item.Status);
                var bId = bot.Id;
                var wId = item.Id;
                UrgentOverviewItems.Add(new BotCalendarUrgentItemVm(
                    bot.Name,
                    ParseBrush(bot.Color),
                    string.IsNullOrWhiteSpace(bot.Name) ? "B" : bot.Name[..1].ToUpperInvariant(),
                    $"#{item.Number}",
                    item.Title,
                    badge,
                    overdue,
                    () => SelectTask(bId, wId)));
            }
        }
        HasUrgentOverviewItems = UrgentOverviewItems.Count > 0;
    }

    private void RefreshInspector()
    {
        var wasHydrating = _hydrating;
        _hydrating = true;
        try
        {
            SelectedRunHistory.Clear();
            SelectedOptions.Clear();

            var now = _time.GetUtcNow();
            var tz = _time.LocalTimeZone;
            var bot = _selectedBotId is not null ? _bots.Bots.FirstOrDefault(b => b.Id == _selectedBotId) : null;

            if (bot is not null && _selectedWorkItemId is not null
                && bot.Items.FirstOrDefault(i => i.Id == _selectedWorkItemId) is { } item)
            {
                HasSelectedTask = true;
                HasSelectedStandaloneSchedule = false;
                SelectedBotName = bot.Name;
                SelectedBotInitial = string.IsNullOrWhiteSpace(bot.Name) ? "B" : bot.Name[..1].ToUpperInvariant();
                SelectedBotBrush = ParseBrush(bot.Color);
                SelectedNumberText = $"#{item.Number}";
                SelectedTitle = item.Title;
                SelectedIsOverdue = BotCalendarProjector.IsOverdue(item, now);
                SelectedIsClosed = item.IsClosed;
                SelectedStatusLabel = SelectedIsOverdue
                    ? AppLangResources.Get(AppLangResourceKind.BotCalendarOverdueBadge)
                    : BotWorkItemStatusFormatter.Label(item.Status);
                SelectedQuestion = item.Question;
                HasSelectedQuestion = !string.IsNullOrWhiteSpace(item.Question);
                SelectedMeta = item.Meta;
                HasSelectedMeta = !string.IsNullOrWhiteSpace(item.Meta);
                SelectedStartText = FormatTimestamp(item.StartAt, item.IsAllDay, tz);
                SelectedDueText = FormatTimestamp(item.DueAt, item.IsAllDay, tz);
                CanExtendSelected = item.DueAt.HasValue && !item.IsClosed;
                SelectedProgress = item.Progress ?? 0;
                SelectedProgressText = $"{(int)SelectedProgress}%";

                if (item.Status == BotWorkItemStatus.NeedsYou && item.Options.Count > 0)
                {
                    var bId = bot.Id;
                    var wId = item.Id;
                    foreach (var opt in item.Options)
                    {
                        var captured = opt;
                        SelectedOptions.Add(new BotCalendarInspectorOptionVm(opt, () => _bots.ResolveWorkItem(bId, wId, captured)));
                    }
                }
                ShowSelectedOptions = SelectedOptions.Count > 0;

                var sch = bot.Schedules.FirstOrDefault(s => !s.IsBuiltIn && string.Equals(s.WorkItemId, item.Id, StringComparison.Ordinal));
                _selectedScheduleId = sch?.Id;
                PopulateScheduleSection(sch, now, tz);
                return;
            }

            if (bot is not null && _selectedScheduleId is not null
                && bot.Schedules.FirstOrDefault(s => s.Id == _selectedScheduleId) is { } standalone)
            {
                HasSelectedTask = false;
                HasSelectedStandaloneSchedule = true;
                SelectedBotName = bot.Name;
                SelectedBotInitial = string.IsNullOrWhiteSpace(bot.Name) ? "B" : bot.Name[..1].ToUpperInvariant();
                SelectedBotBrush = ParseBrush(bot.Color);
                SelectedNumberText = standalone.Id;
                SelectedTitle = !string.IsNullOrWhiteSpace(standalone.Title) ? standalone.Title! : standalone.Prompt;
                SelectedQuestion = standalone.Prompt;
                HasSelectedQuestion = !string.IsNullOrWhiteSpace(standalone.Prompt);
                PopulateScheduleSection(standalone, now, tz);
                return;
            }

            HasSelectedTask = false;
            HasSelectedStandaloneSchedule = false;
            HasLinkedSchedule = false;
            HasRunHistory = false;
        }
        finally
        {
            _hydrating = wasHydrating;
        }
    }

    private void PopulateScheduleSection(BotSchedule? sch, DateTimeOffset now, TimeZoneInfo tz)
    {
        if (sch is null)
        {
            HasLinkedSchedule = false;
            HasRunHistory = false;
            return;
        }

        HasLinkedSchedule = true;
        LinkedScheduleTitle = !string.IsNullOrWhiteSpace(sch.Title) ? sch.Title! : sch.Prompt;
        LinkedScheduleRuleText = BotScheduleFormatter.Describe(sch, now);
        var startStr = sch.StartsAt is { } s ? TimeZoneInfo.ConvertTime(s, tz).ToString("MM/dd HH:mm", CultureInfo.InvariantCulture) : "—";
        var endStr = sch.EndsAt is { } e ? TimeZoneInfo.ConvertTime(e, tz).ToString("MM/dd HH:mm", CultureInfo.InvariantCulture) : "—";
        LinkedScheduleWindowText = $"{startStr} → {endStr}";
        LinkedSchedulePolicyText = AppLangResources.Get(sch.StopWhenWorkItemClosed
            ? AppLangResourceKind.BotCalendarInspectorStopOnClose
            : AppLangResourceKind.BotCalendarInspectorManualStop);
        LinkedScheduleEnabled = sch.Enabled;

        foreach (var run in sch.RecentRuns.AsEnumerable().Reverse())
        {
            var ts = TimeZoneInfo.ConvertTime(run.ExecutedAt != default ? run.ExecutedAt : run.ScheduledAt, tz);
            SelectedRunHistory.Add(new BotCalendarRunHistoryVm
            {
                TimeText = ts.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture),
                StatusText = run.Status,
                IsSent = string.Equals(run.Status, BotScheduleRunStatus.Sent, StringComparison.Ordinal),
                IsFailed = string.Equals(run.Status, BotScheduleRunStatus.Failed, StringComparison.Ordinal),
                IsMissed = string.Equals(run.Status, BotScheduleRunStatus.Missed, StringComparison.Ordinal),
                Summary = !string.IsNullOrWhiteSpace(run.Summary) ? run.Summary : run.Error,
            });
        }
        HasRunHistory = SelectedRunHistory.Count > 0;
    }

    private void ScheduleTaskForThisWeek(string botId, string workItemId)
    {
        var tz = _time.LocalTimeZone;
        var today = LocalToday;
        var start = ToLocalStartOfDay(today, tz).AddHours(9);
        var due = ToLocalStartOfDay(today.AddDays(3), tz).AddHours(18);
        _bots.UpdateWorkItem(botId, workItemId, status: BotWorkItemStatus.Working, startAt: start, updateStartAt: true, dueAt: due, updateDueAt: true);
        SelectTask(botId, workItemId);
    }

    private BotDefinition? ResolveTargetBotForCreate()
    {
        if (!string.IsNullOrWhiteSpace(SelectedScopeBotId)
            && _bots.Bots.FirstOrDefault(b => b.Id == SelectedScopeBotId) is { } scoped)
        {
            return scoped;
        }
        return _bots.CurrentBot ?? _bots.Bots.FirstOrDefault();
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed) return;
        if (e.Kind == BotChangeKind.Calendar && _bots.IsCalendarActive)
        {
            _hydrating = true;
            SelectedScopeBotId = _bots.CalendarScopeBotId ?? "";
            _hydrating = false;
            Refresh();
            return;
        }
        if (e.Kind is BotChangeKind.Bots or BotChangeKind.Items or BotChangeKind.Schedules or BotChangeKind.Mode)
        {
            Refresh();
        }
    });

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        OnPropertyChanged(nameof(WeekdayHeaders));
        Refresh();
    });

    private static DateOnly ComputeStartOfWeek(DateOnly date)
    {
        var diff = ((int)date.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        return date.AddDays(-diff);
    }

    private static DateTimeOffset ToLocalStartOfDay(DateOnly date, TimeZoneInfo tz)
    {
        var dt = date.ToDateTime(TimeOnly.MinValue);
        var unspecified = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, tz.GetUtcOffset(unspecified));
    }

    private string FormatRangeTitle(DateOnly start, DateOnly end)
    {
        if (ViewMode == BotCalendarViewMode.Month)
        {
            return IsZh
                ? $"{AnchorDate.Year}年{AnchorDate.Month}月"
                : AnchorDate.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
        }
        return $"{start:MM/dd} — {end:MM/dd}";
    }

    private static string FormatTimestamp(DateTimeOffset? value, bool allDay, TimeZoneInfo tz)
    {
        if (value is not { } v) return "—";
        var local = TimeZoneInfo.ConvertTime(v, tz);
        return allDay
            ? local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : local.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    private static string ResolveTone(BotWorkItemStatus status, bool isOverdue) =>
        isOverdue ? "overdue" : status switch
        {
            BotWorkItemStatus.Working => "working",
            BotWorkItemStatus.NeedsYou => "needsYou",
            BotWorkItemStatus.Done => "done",
            _ => "planned",
        };

    private static IBrush ParseBrush(string? hex)
    {
        if (!string.IsNullOrWhiteSpace(hex) && Color.TryParse(hex, out var color))
        {
            return new SolidColorBrush(color);
        }
        return new SolidColorBrush(Color.Parse("#5b5bd6"));
    }

    public void Dispose()
    {
        _disposed = true;
        _bots.Changed -= OnBotsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }
}
