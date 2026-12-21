using System.Globalization;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Core.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileSwitch = AwA.Arc.Mobile.Switch;

namespace Octopus.Mobile.Bots;

/// <summary>Projected day chip metadata for the 7-day Bot Calendar week strip.</summary>
public sealed record BotCalendarDayChip(
    DateOnly Date,
    bool IsToday,
    bool IsSelected,
    int ActiveCount,
    int NeedsYouCount,
    int OverdueCount)
{
    public bool HasOverdueDot => OverdueCount > 0;
    public bool HasNeedsDot => OverdueCount == 0 && NeedsYouCount > 0;
    public bool HasActiveDot => OverdueCount == 0 && NeedsYouCount == 0 && ActiveCount > 0;
}

/// <summary>Projected Bot Calendar task entry bound to its owning <see cref="RemoteBot"/> and <see cref="RemoteBotWorkItem"/>.</summary>
public sealed record BotCalendarTaskItem(
    RemoteBot Bot,
    RemoteBotWorkItem Item,
    DateTimeOffset? Start,
    DateTimeOffset? End,
    bool IsOverdue);

/// <summary>
/// Bot Calendar &amp; Follow-up agenda page with a 7-day week-strip date selector powered by
/// <see cref="BotCalendarProjector"/> (<c>Octopus.Core.Bots</c>), active/overdue indicator dots,
/// filtered day items, unscheduled tasks section, and Mark Done actions.
/// </summary>
public sealed class BotCalendarPage : Component
{
    private DateOnly _selectedDate;
    private DateOnly _weekStart;
    private string? _errorText;
    private List<BotCalendarDayChip> _weekDays = [];
    private List<BotCalendarTaskItem> _selectedDayItems = [];
    private List<BotCalendarTaskItem> _unscheduledItems = [];

    public BotCalendarPage()
    {
        var today = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);
        _selectedDate = today;
        _weekStart = StartOfWeek(today);
    }

    public RemoteBot? ScopeBot { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public DateOnly WeekStart => _weekStart;
    public DateOnly SelectedDate => _selectedDate;
    public IReadOnlyList<BotCalendarDayChip> WeekDays => _weekDays;
    public IReadOnlyList<BotCalendarTaskItem> SelectedDayItems => _selectedDayItems;
    public IReadOnlyList<BotCalendarTaskItem> UnscheduledItems => _unscheduledItems;

    public void SelectDay(DateOnly date)
    {
        _selectedDate = date;
        if (IsMounted) Invalidate();
    }

    public void PreviousWeek()
    {
        _weekStart = _weekStart.AddDays(-7);
        _selectedDate = _weekStart;
        if (IsMounted) Invalidate();
    }

    public void NextWeek()
    {
        _weekStart = _weekStart.AddDays(7);
        _selectedDate = _weekStart;
        if (IsMounted) Invalidate();
    }

    public void JumpToday()
    {
        var today = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);
        _selectedDate = today;
        _weekStart = StartOfWeek(today);
        if (IsMounted) Invalidate();
    }

    public async Task MarkDoneAsync(RemoteBot bot, RemoteBotWorkItem item, CancellationToken cancellationToken = default)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        _errorText = null;
        try
        {
            await workspace.ResolveBotWorkItemAsync(bot, item, "done", cancellationToken).ConfigureAwait(false);
            MobileUiDispatcher.Post(() =>
            {
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            MobileUiDispatcher.Post(() =>
            {
                _errorText = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    protected override void OnMount()
    {
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var now = DateTimeOffset.Now;
        var today = DateOnly.FromDateTime(now.LocalDateTime);

        ProjectWeek(workspace, now, today);

        var children = new List<Node>();

        if (!string.IsNullOrWhiteSpace(_errorText))
        {
            children.Add(new Div { Class = "mob-card", Children = [new Text(_errorText) { Class = "mob-pill mob-pill-danger" }] });
        }

        // Week navigation bar
        var monthTitle = _selectedDate.ToDateTime(TimeOnly.MinValue).ToString("yyyy-MM", CultureInfo.CurrentUICulture);
        children.Add(new Div
        {
            Class = "mob-row",
            Style = "justify-content: space-between;",
            Children =
            [
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.BotCalendarPrevWeek),
                    Variant = MobileButtonVariant.Tinted,
                    OnClick = _ => PreviousWeek(),
                },
                new MobileButton
                {
                    Label = $"{monthTitle} · {MobileLangResources.Get(MobileLangResourceKind.BotCalendarToday)}",
                    Variant = MobileButtonVariant.Plain,
                    OnClick = _ => JumpToday(),
                },
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.BotCalendarNextWeek),
                    Variant = MobileButtonVariant.Tinted,
                    OnClick = _ => NextWeek(),
                },
            ],
        });

        // 7-day week-strip selector
        var chipNodes = new List<Node>(7);
        for (var i = 0; i < _weekDays.Count; i++)
        {
            var chip = _weekDays[i];
            var capturedDate = chip.Date;
            var cls = chip.IsSelected
                ? "mob-day-chip mob-day-chip-selected"
                : chip.IsToday
                    ? "mob-day-chip mob-day-chip-today"
                    : "mob-day-chip";

            var weekdayText = chip.Date.ToDateTime(TimeOnly.MinValue).ToString("ddd", CultureInfo.CurrentUICulture);
            var dayNumText = chip.Date.Day.ToString(CultureInfo.InvariantCulture);

            var chipChildren = new List<Node>
            {
                new Text(weekdayText) { Style = "font-size: 11px; opacity: 0.8;" },
                new Text(dayNumText) { Style = "font-size: 15px; font-weight: 700;" },
            };

            if (chip.HasOverdueDot)
            {
                var dot = new Div { Class = "mob-day-dot mob-day-dot-overdue" };
                dot.Attributes["data-testid"] = $"bot-calendar-dot-overdue-{i}";
                chipChildren.Add(dot);
            }
            else if (chip.HasNeedsDot)
            {
                var dot = new Div { Class = "mob-day-dot mob-day-dot-needs" };
                dot.Attributes["data-testid"] = $"bot-calendar-dot-needs-{i}";
                chipChildren.Add(dot);
            }
            else if (chip.HasActiveDot)
            {
                var dot = new Div { Class = "mob-day-dot" };
                dot.Attributes["data-testid"] = $"bot-calendar-dot-active-{i}";
                chipChildren.Add(dot);
            }

            var dayBtn = new Div
            {
                Class = cls,
                OnClick = _ => SelectDay(capturedDate),
                Children = [.. chipChildren],
            };
            dayBtn.Attributes["data-testid"] = $"bot-calendar-day-{i}";
            dayBtn.Attributes["data-date"] = chip.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            chipNodes.Add(dayBtn);
        }

        var strip = new Div { Class = "mob-week-strip", Children = [.. chipNodes] };
        strip.Attributes["data-testid"] = "bot-calendar-week-strip";
        children.Add(strip);

        // Selected day header + filtered tasks
        var selectedDayTitle = _selectedDate == today
            ? $"{MobileLangResources.Get(MobileLangResourceKind.BotCalendarToday)} · {_selectedDate:MM/dd}"
            : _selectedDate.ToDateTime(TimeOnly.MinValue).ToString("MM/dd (ddd)", CultureInfo.CurrentUICulture);
        children.Add(new Text(selectedDayTitle) { Class = "mob-section-title" });

        if (_selectedDayItems.Count == 0)
        {
            children.Add(new Div
            {
                Class = "mob-card",
                Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotCalendarEmptyDay)) { Class = "mob-card-muted" }],
            });
        }
        else
        {
            foreach (var task in _selectedDayItems)
            {
                children.Add(BuildTaskCard(task));
            }
        }

        // Unscheduled tasks section
        if (_unscheduledItems.Count > 0)
        {
            var header = new Text(MobileLangResources.Get(MobileLangResourceKind.BotCalendarUnscheduledHeader)) { Class = "mob-section-title" };
            header.Attributes["data-testid"] = "bot-calendar-unscheduled-header";
            children.Add(header);
            foreach (var task in _unscheduledItems)
            {
                children.Add(BuildTaskCard(task));
            }
        }

        // Recurring schedules section (if any)
        var schedules = (ScopeBot is not null
            ? ScopeBot.Schedules.AsEnumerable()
            : workspace.Hosts.SelectMany(static h => h.Bots).SelectMany(static b => b.Schedules))
            .OrderBy(static s => s.NextRunAt)
            .ToList();

        if (schedules.Count > 0)
        {
            var scheduleRows = new List<Node>();
            foreach (var entry in schedules)
            {
                var captured = entry;
                scheduleRows.Add(new ListCell
                {
                    Title = captured.Title,
                    Subtitle = $"{captured.BotName} · {captured.CronSummary}",
                    Trailing = new MobileSwitch
                    {
                        Checked = captured.IsEnabled,
                        CheckedChanged = enabled => { _ = workspace.ToggleScheduleAsync(captured, enabled); },
                    },
                });
            }
            children.Add(new ListGroup { Inset = true, Children = [.. scheduleRows] });
        }

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.BotCalendarTitle),
                Subtitle = ScopeBot?.Name ?? MobileLangResources.Get(MobileLangResourceKind.BotCalendarAllBots),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }

    private Node BuildTaskCard(BotCalendarTaskItem task)
    {
        var captured = task;
        var spanText = captured.Start is { } s && captured.End is { } e
            ? $"{s.LocalDateTime:MM/dd} - {e.LocalDateTime:MM/dd}"
            : captured.End is { } due
                ? due.LocalDateTime.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture)
                : captured.Item.Meta ?? string.Empty;

        var badge = captured.IsOverdue
            ? new Span { Class = "mob-pill mob-pill-danger", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotCalendarOverdue))] }
            : captured.Item.IsNeedsYou
                ? new Span { Class = "mob-pill mob-pill-warning", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.BotsStatusNeeds))] }
                : new Span { Class = "mob-pill", Children = [new Text(captured.Item.Status)] };

        var cardChildren = new List<Node>
        {
            new Div
            {
                Class = "mob-row",
                Children =
                [
                    MobileAssets.BuildAgentBadge(captured.Bot.AgentId, captured.Bot.Name, captured.Bot.Color, 28),
                    new Div
                    {
                        Class = "mob-col",
                        Children =
                        [
                            new Text($"{captured.Bot.Name} · #{captured.Item.Number}") { Class = "mob-card-muted" },
                            new Text(captured.Item.Title) { Class = "mob-card-title" },
                        ],
                    },
                    badge,
                ],
            },
        };

        if (!string.IsNullOrWhiteSpace(spanText))
        {
            cardChildren.Add(new Text(spanText) { Class = "mob-card-muted" });
        }

        if (!string.IsNullOrWhiteSpace(captured.Item.Question))
        {
            cardChildren.Add(new Text(captured.Item.Question) { Class = "mob-card-muted" });
        }

        var actionButtons = new List<Node>
        {
            new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.BotCalendarOpenBot),
                Variant = MobileButtonVariant.Tinted,
                OnClick = _ => Navigator?.ShowBot(captured.Bot, BotDetailTab.Home),
            },
        };

        if (!captured.Item.IsClosed)
        {
            var markDoneBtn = new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.BotCalendarMarkDone),
                Variant = MobileButtonVariant.Filled,
                OnClick = ev => { _ = MarkDoneAsync(captured.Bot, captured.Item); },
            };
            var markDoneWrap = new Div { Children = [markDoneBtn] };
            markDoneWrap.Attributes["data-testid"] = $"bot-calendar-done-{captured.Item.Id}";
            actionButtons.Add(markDoneWrap);
        }

        cardChildren.Add(new Div { Class = "mob-chip-wrap", Children = [.. actionButtons] });

        var card = new Div { Class = "mob-card", Children = [.. cardChildren] };
        card.Attributes["data-testid"] = $"bot-calendar-task-{captured.Item.Id}";
        return card;
    }

    private void ProjectWeek(IRemoteWorkspace workspace, DateTimeOffset now, DateOnly today)
    {
        var rangeStart = new DateTimeOffset(_weekStart.ToDateTime(TimeOnly.MinValue), now.Offset);
        var rangeEnd = rangeStart.AddDays(7);

        var (defs, botMap, itemMap) = BuildProjectableBots(workspace);
        var query = new BotCalendarQuery(rangeStart, rangeEnd, TimeZoneInfo.Local, ScopeBotId: ScopeBot?.Id);
        var snapshot = BotCalendarProjector.Project(defs, query, now);

        _weekDays = new List<BotCalendarDayChip>(7);
        for (var i = 0; i < 7; i++)
        {
            var day = _weekStart.AddDays(i);
            snapshot.Days.TryGetValue(day, out var summary);
            _weekDays.Add(new BotCalendarDayChip(
                day,
                IsToday: day == today,
                IsSelected: day == _selectedDate,
                ActiveCount: summary?.ActiveTaskCount ?? 0,
                NeedsYouCount: summary?.NeedsYouCount ?? 0,
                OverdueCount: summary?.OverdueCount ?? 0));
        }

        _selectedDayItems = [];
        foreach (var bar in snapshot.ScheduledTasks)
        {
            var startDay = DateOnly.FromDateTime(bar.EffectiveStart.LocalDateTime);
            var endDay = DateOnly.FromDateTime(bar.EffectiveEnd.LocalDateTime);
            if (_selectedDate < startDay || _selectedDate > endDay) continue;
            if (!botMap.TryGetValue(bar.BotId, out var remoteBot)) continue;
            if (!itemMap.TryGetValue((bar.BotId, bar.Item.Id), out var remoteItem)) continue;

            _selectedDayItems.Add(new BotCalendarTaskItem(remoteBot, remoteItem, bar.EffectiveStart, bar.EffectiveEnd, bar.IsOverdue));
        }

        _unscheduledItems = [];
        foreach (var unscheduled in snapshot.UnscheduledTasks)
        {
            if (unscheduled.Item.IsClosed) continue;
            if (!botMap.TryGetValue(unscheduled.BotId, out var remoteBot)) continue;
            if (!itemMap.TryGetValue((unscheduled.BotId, unscheduled.Item.Id), out var remoteItem)) continue;

            _unscheduledItems.Add(new BotCalendarTaskItem(remoteBot, remoteItem, Start: null, End: null, IsOverdue: false));
        }
    }

    private static DateOnly StartOfWeek(DateOnly date)
    {
        var diff = ((int)date.DayOfWeek + 6) % 7;
        return date.AddDays(-diff);
    }

    private static (List<BotDefinition> Defs, Dictionary<string, RemoteBot> BotMap, Dictionary<(string BotId, string ItemId), RemoteBotWorkItem> ItemMap)
        BuildProjectableBots(IRemoteWorkspace workspace)
    {
        var defs = new List<BotDefinition>();
        var botMap = new Dictionary<string, RemoteBot>(StringComparer.Ordinal);
        var itemMap = new Dictionary<(string, string), RemoteBotWorkItem>();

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

    private static BotWorkItemStatus ParseStatus(string? status) => (status ?? string.Empty).ToLowerInvariant() switch
    {
        "working" => BotWorkItemStatus.Working,
        "needsyou" => BotWorkItemStatus.NeedsYou,
        "done" => BotWorkItemStatus.Done,
        "canceled" => BotWorkItemStatus.Canceled,
        _ => BotWorkItemStatus.Planned,
    };
}
