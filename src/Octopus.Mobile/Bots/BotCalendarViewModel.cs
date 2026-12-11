using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Bots;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Bots;

public sealed partial class BotCalendarDayChipViewModel : ObservableObject
{
    private readonly Action<DateOnly> _select;

    public BotCalendarDayChipViewModel(
        DateOnly date,
        bool isToday,
        bool isSelected,
        int activeCount,
        int needsYouCount,
        int overdueCount,
        Action<DateOnly> select)
    {
        Date = date;
        IsToday = isToday;
        IsSelected = isSelected;
        ActiveCount = activeCount;
        NeedsYouCount = needsYouCount;
        OverdueCount = overdueCount;
        _select = select;

        WeekdayText = date.ToDateTime(TimeOnly.MinValue).ToString("ddd", CultureInfo.CurrentUICulture);
        DayNumberText = date.Day.ToString(CultureInfo.InvariantCulture);
    }

    public DateOnly Date { get; }
    public bool IsToday { get; }
    public bool IsSelected { get; }
    public int ActiveCount { get; }
    public int NeedsYouCount { get; }
    public int OverdueCount { get; }
    public string WeekdayText { get; }
    public string DayNumberText { get; }
    public bool HasOverdueDot => OverdueCount > 0;
    public bool HasNeedsDot => OverdueCount == 0 && NeedsYouCount > 0;
    public bool HasActiveDot => OverdueCount == 0 && NeedsYouCount == 0 && ActiveCount > 0;

    [RelayCommand]
    private void Select() => _select(Date);
}

public sealed partial class BotCalendarTaskCardViewModel : ObservableObject
{
    private readonly Action<RemoteBot> _openBot;
    private readonly Func<RemoteBot, RemoteBotWorkItem, Task>? _markDone;

    public BotCalendarTaskCardViewModel(
        RemoteBot bot,
        RemoteBotWorkItem item,
        DateTimeOffset? start,
        DateTimeOffset? end,
        bool isOverdue,
        Action<RemoteBot> openBot,
        Func<RemoteBot, RemoteBotWorkItem, Task>? markDone)
    {
        Bot = bot;
        Item = item;
        _openBot = openBot;
        _markDone = markDone;

        BotName = bot.Name;
        BotInitial = bot.Name.Length > 0 ? bot.Name[..1].ToUpperInvariant() : "B";
        AvatarBrush = Color.TryParse(bot.Color, out var color)
            ? new ImmutableSolidColorBrush(color)
            : new ImmutableSolidColorBrush(Color.Parse("#5B5BD6"));
        HeaderLine = $"{bot.Name} · #{item.Number}";
        Title = item.Title;
        Question = item.Question;
        HasQuestion = !string.IsNullOrWhiteSpace(item.Question);
        IsOverdue = isOverdue;
        IsNeedsYou = item.IsNeedsYou;
        CanMarkDone = !item.IsClosed && _markDone is not null && bot.Host.IsOnline;

        if (start is { } s && end is { } e)
        {
            SpanText = $"{s.LocalDateTime:MM/dd} - {e.LocalDateTime:MM/dd}";
        }
        else if (end is { } due)
        {
            SpanText = due.LocalDateTime.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
        }
        else
        {
            SpanText = "";
        }
        HasSpan = !string.IsNullOrEmpty(SpanText);

        ProgressValue = item.Progress is { } p ? Math.Clamp(p, 0, 100) : 0;
        HasProgress = item.Progress.HasValue;
        ProgressText = HasProgress
            ? MobileLangResources.Format(MobileLangResourceKind.BotCalendarProgressFormat, ProgressValue)
            : "";
    }

    public RemoteBot Bot { get; }
    public RemoteBotWorkItem Item { get; }
    public string BotName { get; }
    public string BotInitial { get; }
    public IBrush AvatarBrush { get; }
    public string HeaderLine { get; }
    public string Title { get; }
    public string? Question { get; }
    public bool HasQuestion { get; }
    public bool IsOverdue { get; }
    public bool IsNeedsYou { get; }
    public bool CanMarkDone { get; }
    public string SpanText { get; }
    public bool HasSpan { get; }
    public int ProgressValue { get; }
    public bool HasProgress { get; }
    public string ProgressText { get; }

    [RelayCommand]
    private void OpenBot() => _openBot(Bot);

    [RelayCommand]
    private Task MarkDoneAsync() => _markDone is not null ? _markDone(Bot, Item) : Task.CompletedTask;
}

public sealed class BotCalendarScopeOption(string? botId, string label)
{
    public string? BotId { get; } = botId;
    public string Label { get; } = label;
}

/// <summary>
/// Phase 3 mobile Bot Calendar &amp; Follow-up agenda (design: octopus-mobile-product-design.md §4.5):
/// reuses <see cref="BotCalendarProjector"/> from <c>Octopus.Core</c> for 100% parity with Desktop.
/// </summary>
public sealed partial class BotCalendarViewModel : ObservableObject
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly DateTimeOffset _now;

    public BotCalendarViewModel(IRemoteWorkspace workspace, INavigator navigator, RemoteBot? scopeBot = null, DateTimeOffset? now = null)
    {
        _workspace = workspace;
        _navigator = navigator;
        _now = now ?? DateTimeOffset.Now;
        SelectedDate = DateOnly.FromDateTime(_now.LocalDateTime);
        WeekStart = StartOfWeek(SelectedDate);
        ScopeBotId = scopeBot?.Id;

        BuildScopeChoices();
        Rebuild();
    }

    public ObservableCollection<BotCalendarDayChipViewModel> WeekDays { get; } = [];
    public ObservableCollection<BotCalendarTaskCardViewModel> SelectedDayTasks { get; } = [];
    public ObservableCollection<BotCalendarTaskCardViewModel> UnscheduledTasks { get; } = [];
    public ObservableCollection<BotCalendarScopeOption> ScopeChoices { get; } = [];

    [ObservableProperty] public partial DateOnly WeekStart { get; private set; }
    [ObservableProperty] public partial DateOnly SelectedDate { get; private set; }
    [ObservableProperty] public partial string? ScopeBotId { get; set; }
    [ObservableProperty] public partial int SelectedScopeIndex { get; set; }
    [ObservableProperty] public partial string MonthYearTitle { get; private set; } = "";
    [ObservableProperty] public partial string SelectedDayTitle { get; private set; } = "";
    [ObservableProperty] public partial int TotalOverdue { get; private set; }
    [ObservableProperty] public partial int TotalNeedsYou { get; private set; }
    [ObservableProperty] public partial string? ErrorText { get; private set; }

    public bool HasSelectedDayTasks => SelectedDayTasks.Count > 0;
    public bool IsSelectedDayEmpty => SelectedDayTasks.Count == 0;
    public bool HasUnscheduledTasks => UnscheduledTasks.Count > 0;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    partial void OnSelectedScopeIndexChanged(int value)
    {
        if (value >= 0 && value < ScopeChoices.Count)
        {
            ScopeBotId = ScopeChoices[value].BotId;
            Rebuild();
        }
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void PreviousWeek()
    {
        WeekStart = WeekStart.AddDays(-7);
        SelectedDate = WeekStart;
        Rebuild();
    }

    [RelayCommand]
    private void NextWeek()
    {
        WeekStart = WeekStart.AddDays(7);
        SelectedDate = WeekStart;
        Rebuild();
    }

    [RelayCommand]
    private void JumpToday()
    {
        SelectedDate = DateOnly.FromDateTime(_now.LocalDateTime);
        WeekStart = StartOfWeek(SelectedDate);
        Rebuild();
    }

    public void SelectDay(DateOnly date)
    {
        SelectedDate = date;
        Rebuild();
    }

    /// <summary>Builds a compact 1–3 item summary for today's follow-ups rendered inside Tab 1 Activity.</summary>
    public static IReadOnlyList<BotCalendarTaskCardViewModel> BuildTodayDigest(
        IRemoteWorkspace workspace,
        Action<RemoteBot> openBot,
        DateTimeOffset? now = null,
        int maxCount = 3)
    {
        var current = now ?? DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(current.LocalDateTime);
        var (defs, botMap, itemMap) = ProjectableBots(workspace);
        if (defs.Count == 0) return [];

        var start = new DateTimeOffset(today.ToDateTime(TimeOnly.MinValue), current.Offset);
        var end = start.AddDays(1);
        var snapshot = BotCalendarProjector.Project(defs, new BotCalendarQuery(start, end, TimeZoneInfo.Local), current);

        List<BotCalendarTaskCardViewModel> cards = [];
        foreach (var bar in snapshot.ScheduledTasks.OrderByDescending(b => b.IsOverdue).ThenBy(b => b.EffectiveEnd))
        {
            if (bar.Item.IsClosed) continue;
            if (!botMap.TryGetValue(bar.BotId, out var remoteBot)) continue;
            if (!itemMap.TryGetValue((bar.BotId, bar.Item.Id), out var remoteItem)) continue;
            cards.Add(new BotCalendarTaskCardViewModel(
                remoteBot,
                remoteItem,
                bar.EffectiveStart,
                bar.EffectiveEnd,
                bar.IsOverdue,
                openBot,
                markDone: null));
            if (cards.Count >= maxCount) break;
        }
        return cards;
    }

    private void BuildScopeChoices()
    {
        ScopeChoices.Clear();
        ScopeChoices.Add(new BotCalendarScopeOption(null, MobileLangResources.Get(MobileLangResourceKind.BotCalendarAllBots)));
        var selectedIdx = 0;
        foreach (var bot in _workspace.Hosts.SelectMany(h => h.Bots))
        {
            ScopeChoices.Add(new BotCalendarScopeOption(bot.Id, bot.Name));
            if (string.Equals(bot.Id, ScopeBotId, StringComparison.Ordinal))
            {
                selectedIdx = ScopeChoices.Count - 1;
            }
        }
        SelectedScopeIndex = selectedIdx;
    }

    public void Rebuild()
    {
        var today = DateOnly.FromDateTime(_now.LocalDateTime);
        var rangeStart = new DateTimeOffset(WeekStart.ToDateTime(TimeOnly.MinValue), _now.Offset);
        var rangeEnd = rangeStart.AddDays(7);

        var (defs, botMap, itemMap) = ProjectableBots(_workspace);
        var query = new BotCalendarQuery(rangeStart, rangeEnd, TimeZoneInfo.Local, ScopeBotId: ScopeBotId);
        var snapshot = BotCalendarProjector.Project(defs, query, _now);

        TotalOverdue = snapshot.TotalOverdue;
        TotalNeedsYou = snapshot.TotalNeedsYou;
        MonthYearTitle = SelectedDate.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM", CultureInfo.CurrentUICulture);
        SelectedDayTitle = SelectedDate == today
            ? $"{MobileLangResources.Get(MobileLangResourceKind.BotCalendarToday)} · {SelectedDate:MM/dd}"
            : SelectedDate.ToDateTime(TimeOnly.MinValue).ToString("MM/dd (ddd)", CultureInfo.CurrentUICulture);

        WeekDays.Clear();
        for (var i = 0; i < 7; i++)
        {
            var day = WeekStart.AddDays(i);
            snapshot.Days.TryGetValue(day, out var summary);
            WeekDays.Add(new BotCalendarDayChipViewModel(
                day,
                isToday: day == today,
                isSelected: day == SelectedDate,
                activeCount: summary?.ActiveTaskCount ?? 0,
                needsYouCount: summary?.NeedsYouCount ?? 0,
                overdueCount: summary?.OverdueCount ?? 0,
                SelectDay));
        }

        SelectedDayTasks.Clear();
        foreach (var bar in snapshot.ScheduledTasks)
        {
            var startDay = DateOnly.FromDateTime(bar.EffectiveStart.LocalDateTime);
            var endDay = DateOnly.FromDateTime(bar.EffectiveEnd.LocalDateTime);
            if (SelectedDate < startDay || SelectedDate > endDay) continue;
            if (!botMap.TryGetValue(bar.BotId, out var remoteBot)) continue;
            if (!itemMap.TryGetValue((bar.BotId, bar.Item.Id), out var remoteItem)) continue;

            SelectedDayTasks.Add(new BotCalendarTaskCardViewModel(
                remoteBot,
                remoteItem,
                bar.EffectiveStart,
                bar.EffectiveEnd,
                bar.IsOverdue,
                b => _navigator.ShowBot(b, BotDetailTab.Home),
                MarkItemDoneAsync));
        }

        UnscheduledTasks.Clear();
        foreach (var unscheduled in snapshot.UnscheduledTasks)
        {
            if (unscheduled.Item.IsClosed) continue;
            if (!botMap.TryGetValue(unscheduled.BotId, out var remoteBot)) continue;
            if (!itemMap.TryGetValue((unscheduled.BotId, unscheduled.Item.Id), out var remoteItem)) continue;

            UnscheduledTasks.Add(new BotCalendarTaskCardViewModel(
                remoteBot,
                remoteItem,
                start: null,
                end: null,
                isOverdue: false,
                b => _navigator.ShowBot(b, BotDetailTab.Home),
                MarkItemDoneAsync));
        }

        OnPropertyChanged(nameof(HasSelectedDayTasks));
        OnPropertyChanged(nameof(IsSelectedDayEmpty));
        OnPropertyChanged(nameof(HasUnscheduledTasks));
        OnPropertyChanged(nameof(HasError));
    }

    private async Task MarkItemDoneAsync(RemoteBot bot, RemoteBotWorkItem item)
    {
        ErrorText = null;
        try
        {
            await _workspace.ResolveBotWorkItemAsync(bot, item, chosenOption: null);
            item.Status = "done";
            Rebuild();
        }
        catch (IOException ex)
        {
            ErrorText = string.IsNullOrWhiteSpace(ex.Message)
                ? MobileLangResources.Get(MobileLangResourceKind.StatusError)
                : ex.Message;
            OnPropertyChanged(nameof(HasError));
        }
    }

    private static DateOnly StartOfWeek(DateOnly date)
    {
        var diff = ((int)date.DayOfWeek + 6) % 7; // Monday = 0
        return date.AddDays(-diff);
    }

    private static (List<BotDefinition> Defs, Dictionary<string, RemoteBot> BotMap, Dictionary<(string BotId, string ItemId), RemoteBotWorkItem> ItemMap)
        ProjectableBots(IRemoteWorkspace workspace)
    {
        List<BotDefinition> defs = [];
        Dictionary<string, RemoteBot> botMap = new(StringComparer.Ordinal);
        Dictionary<(string, string), RemoteBotWorkItem> itemMap = [];

        foreach (var host in workspace.Hosts)
        {
            foreach (var bot in host.Bots)
            {
                var def = new BotDefinition
                {
                    Id = bot.Id,
                    Name = bot.Name,
                    Color = bot.Color,
                };
                foreach (var item in bot.Items)
                {
                    def.Items.Add(new BotWorkItem
                    {
                        Id = item.Id,
                        Number = item.Number,
                        Title = item.Title,
                        Status = ParseStatus(item.Status),
                        Question = item.Question,
                        Options = [.. item.Options],
                        ChatId = item.ChatId,
                        Meta = item.Meta,
                        StartAt = item.StartAt,
                        DueAt = item.DueAt,
                        Progress = item.Progress,
                    });
                    itemMap[(bot.Id, item.Id)] = item;
                }
                defs.Add(def);
                botMap[bot.Id] = bot;
            }
        }
        return (defs, botMap, itemMap);
    }

    private static BotWorkItemStatus ParseStatus(string? status) => (status ?? "").ToLowerInvariant() switch
    {
        "working" => BotWorkItemStatus.Working,
        "needsyou" => BotWorkItemStatus.NeedsYou,
        "done" => BotWorkItemStatus.Done,
        "canceled" => BotWorkItemStatus.Canceled,
        _ => BotWorkItemStatus.Planned,
    };
}
