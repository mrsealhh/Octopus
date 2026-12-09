using Avalonia.Controls;
using Octopus.App.Bots;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Bots;
using TKCode.Arc;

namespace Octopus.App.Activity;

internal enum BotNotificationKind
{
    NeedsPermission,
    TaskCompleted,
    UnableToComplete,
}

internal sealed record BotNotificationRecord(string BotId, string TargetId, BotNotificationKind Kind, string Message);

/// <summary>
/// Tells the user when an agent stops to ask something (a question, a permission request) and the user is not looking at
/// that tab: a yellow toast with a button that goes to the tab. For bots, also honors <see cref="BotDefinition.NotifyNeedsPermission"/>,
/// <see cref="BotDefinition.NotifyTaskCompleted"/>, and <see cref="BotDefinition.NotifyUnableToComplete"/>.
/// </summary>
internal sealed class AgentAttentionNotifier(
    IItemActivityService activity,
    IProjectService projects,
    IWindowAccessor windows,
    Shell.TrayService tray,
    IBotService? bots = null,
    Windows.IDetachedWindowService? detachedWindows = null)
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(12);
    private readonly Dictionary<string, ItemActivity> _lastActivity = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cancelledTransitions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _notifiedNeedsYouItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset?> _notifiedFailedSchedules = new(StringComparer.Ordinal);
    private bool _started;

    internal event Action<BotNotificationRecord>? BotNotificationShown;

    public void Start()
    {
        if (_started) return;
        _started = true;
        activity.TurnCancelled += (_, itemId) => _cancelledTransitions.Add(itemId);
        activity.Changed += (_, itemId) => OnChanged(itemId);
        if (bots is not null)
        {
            SeedExistingBotState();
            bots.Changed += OnBotsChanged;
        }
    }

    private void SeedExistingBotState()
    {
        if (bots is null) return;
        foreach (var bot in bots.Bots)
        {
            foreach (var item in bot.Items)
            {
                if (item.Status == BotWorkItemStatus.NeedsYou)
                {
                    _notifiedNeedsYouItems.Add(item.Id);
                }
            }
            foreach (var schedule in bot.Schedules)
            {
                if (string.Equals(schedule.LastRunStatus, BotScheduleRunStatus.Failed, StringComparison.Ordinal))
                {
                    _notifiedFailedSchedules[schedule.Id] = schedule.LastRunAt;
                }
            }
        }
    }

    private static string WaitingToastId(string itemId) => "agent-waiting-" + itemId;
    private static string DoneToastId(string itemId) => "bot-done-" + itemId;
    private static string FailedToastId(string itemId) => "bot-failed-" + itemId;
    private static string WorkItemToastId(string workItemId) => "bot-workitem-" + workItemId;
    private static string ScheduleFailedToastId(string scheduleId) => "bot-schedule-failed-" + scheduleId;

    private void OnChanged(string itemId)
    {
        var current = activity.Of(itemId);
        var previous = _lastActivity.GetValueOrDefault(itemId);
        if (current == ItemActivity.Idle) _lastActivity.Remove(itemId);
        else _lastActivity[itemId] = current;
        var wasCancelled = _cancelledTransitions.Remove(itemId);

        if (windows.Window is not { } window) return;

        if (bots is not null && bots.FindBotByChatId(itemId) is { } bot
            && bot.Chats.FirstOrDefault(c => string.Equals(c.Id, itemId, StringComparison.Ordinal)) is { } chat)
        {
            HandleBotChatActivity(window, itemId, previous, current, wasCancelled, bot, chat);
            return;
        }

        if (current != ItemActivity.Waiting)
        {
            // It went on, or ended: the question is answered.
            Toast.Dismiss(window, WaitingToastId(itemId));
            return;
        }
        if (projects.FindItem(itemId) is not { } item || projects.FindProjectOf(itemId) is not { } project) return;
        // Looking at it already: the tab is the one in front, in the project on screen, in a window that has the focus.
        if (window is Window { IsActive: true, IsVisible: true } && projects.Current?.Id == project.Id && project.ActiveItemId == itemId) return;
        Toast.Show(
            window,
            AppLangResources.Format(AppLangResourceKind.AgentWaitingToast, item.DisplayTitle),
            ToastKind.Warning,
            project.Name,
            new ToastAction(AppLangResources.Get(AppLangResourceKind.AgentWaitingView), () => Go(project.Id, itemId)),
            Duration,
            WaitingToastId(itemId));
    }

    private void HandleBotChatActivity(
        Avalonia.Controls.TopLevel window,
        string itemId,
        ItemActivity previous,
        ItemActivity current,
        bool wasCancelled,
        BotDefinition bot,
        BotChat chat)
    {
        if (current == ItemActivity.Working)
        {
            Toast.Dismiss(window, WaitingToastId(itemId));
            Toast.Dismiss(window, DoneToastId(itemId));
            Toast.Dismiss(window, FailedToastId(itemId));
            return;
        }

        if (current == ItemActivity.Waiting)
        {
            if (!bot.NotifyNeedsPermission)
            {
                Toast.Dismiss(window, WaitingToastId(itemId));
                return;
            }
            if (IsLookingAtBotChat(window, bot, chat)) return;
            var msg = AppLangResources.Format(AppLangResourceKind.BotNotifyWaitingToast, bot.Name, chat.DisplayTitle);
            ShowBotToast(window, WaitingToastId(itemId), msg, ToastKind.Warning, bot, chat, BotNotificationKind.NeedsPermission, itemId);
            return;
        }

        Toast.Dismiss(window, WaitingToastId(itemId));

        if (current == ItemActivity.Error)
        {
            if (!bot.NotifyUnableToComplete)
            {
                Toast.Dismiss(window, FailedToastId(itemId));
                return;
            }
            if (IsLookingAtBotChat(window, bot, chat)) return;
            var msg = AppLangResources.Format(AppLangResourceKind.BotNotifyFailedToast, bot.Name, chat.DisplayTitle);
            ShowBotToast(window, FailedToastId(itemId), msg, ToastKind.Error, bot, chat, BotNotificationKind.UnableToComplete, itemId);
            return;
        }

        if (!wasCancelled && (current == ItemActivity.Done || (previous == ItemActivity.Working && current == ItemActivity.Idle)))
        {
            if (!bot.NotifyTaskCompleted)
            {
                Toast.Dismiss(window, DoneToastId(itemId));
                return;
            }
            if (IsLookingAtBotChat(window, bot, chat)) return;
            var msg = AppLangResources.Format(AppLangResourceKind.BotNotifyDoneToast, bot.Name, chat.DisplayTitle);
            ShowBotToast(window, DoneToastId(itemId), msg, ToastKind.Success, bot, chat, BotNotificationKind.TaskCompleted, itemId);
            return;
        }

        if (current == ItemActivity.Idle && previous == ItemActivity.Done)
        {
            Toast.Dismiss(window, DoneToastId(itemId));
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (bots is null || windows.Window is not { } window) return;

        if (e.Kind == BotChangeKind.Bots && e.Bot is { } updatedBot)
        {
            if (!updatedBot.NotifyNeedsPermission)
            {
                foreach (var chat in updatedBot.Chats) Toast.Dismiss(window, WaitingToastId(chat.Id));
                foreach (var item in updatedBot.Items) Toast.Dismiss(window, WorkItemToastId(item.Id));
            }
            if (!updatedBot.NotifyTaskCompleted)
            {
                foreach (var chat in updatedBot.Chats) Toast.Dismiss(window, DoneToastId(chat.Id));
            }
            if (!updatedBot.NotifyUnableToComplete)
            {
                foreach (var chat in updatedBot.Chats) Toast.Dismiss(window, FailedToastId(chat.Id));
                foreach (var schedule in updatedBot.Schedules) Toast.Dismiss(window, ScheduleFailedToastId(schedule.Id));
            }
            PruneStaleWorkItemToasts(window);
            return;
        }

        if (e.Kind == BotChangeKind.Items && e.Bot is { } itemBot)
        {
            foreach (var workItem in itemBot.Items)
            {
                if (workItem.Status != BotWorkItemStatus.NeedsYou)
                {
                    Toast.Dismiss(window, WorkItemToastId(workItem.Id));
                    continue;
                }
                if (!_notifiedNeedsYouItems.Add(workItem.Id)) continue;
                if (!itemBot.NotifyNeedsPermission) continue;
                // Avoid duplicate toast if the linked chat is already in Waiting state.
                if (!string.IsNullOrWhiteSpace(workItem.ChatId) && activity.Of(workItem.ChatId) == ItemActivity.Waiting) continue;
                var targetChat = !string.IsNullOrWhiteSpace(workItem.ChatId)
                    ? itemBot.Chats.FirstOrDefault(c => string.Equals(c.Id, workItem.ChatId, StringComparison.Ordinal))
                    : null;
                if (IsLookingAtBotChat(window, itemBot, targetChat)) continue;
                var msg = AppLangResources.Format(AppLangResourceKind.BotNotifyWaitingToast, itemBot.Name, workItem.Title);
                ShowBotToast(window, WorkItemToastId(workItem.Id), msg, ToastKind.Warning, itemBot, targetChat, BotNotificationKind.NeedsPermission, workItem.Id);
            }
            PruneStaleWorkItemToasts(window);
            return;
        }

        if (e.Kind == BotChangeKind.Schedules && e.Bot is { } schedBot)
        {
            foreach (var schedule in schedBot.Schedules)
            {
                if (!string.Equals(schedule.LastRunStatus, BotScheduleRunStatus.Failed, StringComparison.Ordinal))
                {
                    _notifiedFailedSchedules.Remove(schedule.Id);
                    Toast.Dismiss(window, ScheduleFailedToastId(schedule.Id));
                    continue;
                }
                if (_notifiedFailedSchedules.TryGetValue(schedule.Id, out var seenAt) && seenAt == schedule.LastRunAt)
                {
                    continue;
                }
                _notifiedFailedSchedules[schedule.Id] = schedule.LastRunAt;
                if (!schedBot.NotifyUnableToComplete) continue;
                var targetChat = BotScheduler.ResolveTargetChatId(schedBot, schedule) is { } cid
                    ? schedBot.Chats.FirstOrDefault(c => string.Equals(c.Id, cid, StringComparison.Ordinal))
                    : null;
                if (IsLookingAtBotChat(window, schedBot, targetChat)) continue;
                var label = string.IsNullOrWhiteSpace(schedule.Title)
                    ? (targetChat?.DisplayTitle ?? schedBot.Name)
                    : schedule.Title!;
                var msg = AppLangResources.Format(AppLangResourceKind.BotNotifyFailedToast, schedBot.Name, label);
                ShowBotToast(window, ScheduleFailedToastId(schedule.Id), msg, ToastKind.Error, schedBot, targetChat, BotNotificationKind.UnableToComplete, schedule.Id);
            }
        }
    }

    private void ShowBotToast(
        Avalonia.Controls.TopLevel window,
        string toastId,
        string message,
        ToastKind kind,
        BotDefinition bot,
        BotChat? chat,
        BotNotificationKind notificationKind,
        string targetId)
    {
        Toast.Show(
            window,
            message,
            kind,
            bot.Name,
            new ToastAction(AppLangResources.Get(AppLangResourceKind.AgentWaitingView), () => GoToBotChat(bot.Id, chat)),
            Duration,
            toastId);
        BotNotificationShown?.Invoke(new BotNotificationRecord(bot.Id, targetId, notificationKind, message));
    }

    private bool IsLookingAtBotChat(Avalonia.Controls.TopLevel window, BotDefinition bot, BotChat? chat)
    {
        if (bots is null || window is not Window { IsActive: true, IsVisible: true } || !bots.IsBotMode)
        {
            return false;
        }
        if (chat is { Kind: BotChatKind.GroupMember })
        {
            return string.Equals(bots.ActiveGroupId, chat.GroupId, StringComparison.Ordinal)
                && string.Equals(bots.ActiveGroupThreadId, chat.GroupThreadId, StringComparison.Ordinal);
        }
        if (bots.ActiveGroupId is not null || !string.Equals(bots.CurrentBot?.Id, bot.Id, StringComparison.Ordinal))
        {
            return false;
        }
        return chat is null || string.Equals(bots.CurrentChat?.Id, chat.Id, StringComparison.Ordinal);
    }

    private void Go(string projectId, string itemId)
    {
        if (detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(itemId)) == true)
        {
            return;
        }
        if (projects.Current?.Id != projectId) projects.SetCurrent(projectId);
        projects.ActivateItem(itemId);
        // The window may be hidden in the tray or minimized.
        tray.ShowWindow();
    }

    private void PruneStaleWorkItemToasts(TopLevel window)
    {
        if (bots is null || _notifiedNeedsYouItems.Count == 0) return;
        var stillNeedsYou = bots.Bots
            .SelectMany(b => b.Items)
            .Where(i => i.Status == BotWorkItemStatus.NeedsYou)
            .Select(i => i.Id)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var staleId in _notifiedNeedsYouItems.Where(id => !stillNeedsYou.Contains(id)).ToList())
        {
            Toast.Dismiss(window, WorkItemToastId(staleId));
            _notifiedNeedsYouItems.Remove(staleId);
        }
    }

    private void GoToBotChat(string botId, BotChat? chat)
    {
        if (bots is null) return;
        if (chat is { Kind: BotChatKind.GroupMember, GroupId: { Length: > 0 } groupId })
        {
            if (detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForBotGroup(groupId, chat.GroupThreadId)) == true)
            {
                return;
            }
            bots.SelectGroup(groupId, chat.GroupThreadId);
        }
        else if (chat is not null)
        {
            if (detachedWindows?.FocusIfOpen(Windows.DetachedWindowKeys.ForItem(chat.Id)) == true)
            {
                return;
            }
            bots.OpenChat(botId, chat.Id);
        }
        else
        {
            bots.SelectBot(botId);
        }
        tray.ShowWindow();
    }
}
