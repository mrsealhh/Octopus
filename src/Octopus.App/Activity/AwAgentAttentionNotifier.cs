using AwA.Arc;
using AwAUI.Platform;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.App.Plugins.Live;
using Octopus.App.Services;
using Octopus.Core.Bots;
using Octopus.Core.Settings;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.App.Activity;

/// <summary>
/// Watches <see cref="IItemActivityService"/>, optional <see cref="IBotService"/>, and optional
/// <see cref="AwPluginWorkbenchApiModule"/> toast/notification streams to surface in-app toasts
/// (via <see cref="AwToastService"/>) with click-to-jump callbacks and OS system notifications
/// (via <see cref="AwPlatformServices.Notifications"/>), honoring <see cref="NotificationSettings"/>.
/// </summary>
public sealed class AwAgentAttentionNotifier : IDisposable
{
    public const int DefaultToastDurationMs = 12_000;

    private readonly AwToastService _toasts;
    private readonly IItemActivityService? _activity;
    private readonly IProjectService? _projects;
    private readonly IBotService? _bots;
    private readonly ISettingsStore? _settings;
    private readonly AwPlatformServices? _platformServices;
    private readonly AwPluginWorkbenchApiModule? _pluginWorkbenchApi;
    private readonly Func<string, PluginHost?>? _resolvePluginHost;
    private readonly Func<bool>? _isWindowFocused;
    private readonly Func<bool>? _isBotMode;
    private readonly Action<string, string>? _onNavigateToItem;
    private readonly Action<string, string?>? _onNavigateToBotChat;
    private readonly Action<string, string?>? _onNavigateToBotGroup;
    private readonly Action? _onBringWindowToFront;
    private readonly Action<Action>? _dispatchUi;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, ItemActivity> _lastActivity = new(StringComparer.Ordinal);
    private readonly HashSet<string> _cancelledTransitions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _notifiedNeedsYouItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset?> _notifiedFailedSchedules = new(StringComparer.Ordinal);

    private bool _started;
    private bool _disposed;

    public AwAgentAttentionNotifier(
        AwToastService toasts,
        IItemActivityService? activity = null,
        IProjectService? projects = null,
        IBotService? bots = null,
        ISettingsStore? settings = null,
        AwPlatformServices? platformServices = null,
        AwPluginWorkbenchApiModule? pluginWorkbenchApi = null,
        Func<string, PluginHost?>? resolvePluginHost = null,
        Func<bool>? isWindowFocused = null,
        Func<bool>? isBotMode = null,
        Action<string, string>? onNavigateToItem = null,
        Action<string, string?>? onNavigateToBotChat = null,
        Action<string, string?>? onNavigateToBotGroup = null,
        Action? onBringWindowToFront = null,
        Action<Action>? dispatchUi = null)
    {
        _toasts = toasts ?? throw new ArgumentNullException(nameof(toasts));
        _activity = activity;
        _projects = projects;
        _bots = bots;
        _settings = settings;
        _platformServices = platformServices;
        _pluginWorkbenchApi = pluginWorkbenchApi;
        _resolvePluginHost = resolvePluginHost;
        _isWindowFocused = isWindowFocused;
        _isBotMode = isBotMode;
        _onNavigateToItem = onNavigateToItem;
        _onNavigateToBotChat = onNavigateToBotChat;
        _onNavigateToBotGroup = onNavigateToBotGroup;
        _onBringWindowToFront = onBringWindowToFront;
        _dispatchUi = dispatchUi;
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;
        }

        if (_activity is not null)
        {
            _activity.TurnCancelled += OnTurnCancelled;
            _activity.Changed += OnActivityChanged;
        }

        if (_bots is not null)
        {
            SeedExistingBotState();
            _bots.Changed += OnBotsChanged;
        }

        if (_pluginWorkbenchApi is not null)
        {
            _pluginWorkbenchApi.ToastShown += OnPluginToastShown;
            _pluginWorkbenchApi.NotificationShown += OnPluginNotificationShown;
        }

        _platformServices?.Notifications.Activated += OnSystemNotificationActivated;
    }

    public void Dispose()
    {
        var wasStarted = false;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            wasStarted = _started;
            _started = false;
            _lastActivity.Clear();
            _cancelledTransitions.Clear();
            _notifiedNeedsYouItems.Clear();
            _notifiedFailedSchedules.Clear();
        }

        if (!wasStarted)
        {
            return;
        }

        if (_activity is not null)
        {
            _activity.TurnCancelled -= OnTurnCancelled;
            _activity.Changed -= OnActivityChanged;
        }

        _bots?.Changed -= OnBotsChanged;

        if (_pluginWorkbenchApi is not null)
        {
            _pluginWorkbenchApi.ToastShown -= OnPluginToastShown;
            _pluginWorkbenchApi.NotificationShown -= OnPluginNotificationShown;
        }

        _platformServices?.Notifications.Activated -= OnSystemNotificationActivated;
    }

    private void SeedExistingBotState()
    {
        if (_bots is null)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var bot in _bots.Bots)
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
    }

    private static string ItemActionId(string projectId, string itemId) => $"item\n{projectId}\n{itemId}";

    private static string BotActionId(string botId, string? chatId) =>
        string.IsNullOrWhiteSpace(chatId) ? $"bot\n{botId}" : $"bot\n{botId}\n{chatId}";

    private static string WaitingToastId(string itemId) => "agent-waiting-" + itemId;

    private static string AgentDoneToastId(string itemId) => "agent-done-" + itemId;

    private static string BotDoneToastId(string itemId) => "bot-done-" + itemId;

    private static string BotFailedToastId(string itemId) => "bot-failed-" + itemId;

    private static string WorkItemToastId(string workItemId) => "bot-workitem-" + workItemId;

    private static string ScheduleFailedToastId(string scheduleId) => "bot-schedule-failed-" + scheduleId;

    private void OnTurnCancelled(object? sender, string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        lock (_gate)
        {
            if (!_disposed)
            {
                _cancelledTransitions.Add(itemId);
            }
        }
    }

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_activity is null || string.IsNullOrWhiteSpace(itemId))
        {
            return;
        }

        var current = _activity.Of(itemId);
        ItemActivity previous;
        bool wasCancelled;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            previous = _lastActivity.GetValueOrDefault(itemId);
            if (current == ItemActivity.Idle)
            {
                _lastActivity.Remove(itemId);
            }
            else
            {
                _lastActivity[itemId] = current;
            }

            wasCancelled = _cancelledTransitions.Remove(itemId);
        }

        if (_bots is not null
            && _bots.FindBotByChatId(itemId) is { } bot
            && bot.Chats.FirstOrDefault(c => string.Equals(c.Id, itemId, StringComparison.Ordinal)) is { } chat)
        {
            HandleBotChatActivity(itemId, previous, current, wasCancelled, bot, chat);
            return;
        }

        if (current == ItemActivity.Working)
        {
            _toasts.Dismiss(WaitingToastId(itemId));
            _toasts.Dismiss(AgentDoneToastId(itemId));
            return;
        }

        var prefs = GetNotificationSettings();
        if (current == ItemActivity.Waiting)
        {
            if (!prefs.NotifyOnWaiting)
            {
                _toasts.Dismiss(WaitingToastId(itemId));
                return;
            }

            if (_projects is null || _projects.FindItem(itemId) is not { } waitItem || _projects.FindProjectOf(itemId) is not { } waitProject)
            {
                return;
            }

            var message = AppLangResources.Format(AppLangResourceKind.AgentWaitingToast, (object)waitItem.DisplayTitle);
            var lookingAt = IsWindowFocused()
                && !IsInBotMode()
                && string.Equals(_projects.Current?.Id, waitProject.Id, StringComparison.Ordinal)
                && string.Equals(waitProject.ActiveItemId, itemId, StringComparison.Ordinal);
            if (!lookingAt)
            {
                var capturedProjectId = waitProject.Id;
                var capturedItemId = itemId;
                _toasts.Show(
                    message: message,
                    title: waitProject.Name,
                    severity: AwToastSeverity.Warning,
                    actionLabel: AppLangResources.Get(AppLangResourceKind.AgentWaitingView),
                    actionCallback: () => NavigateToItem(capturedProjectId, capturedItemId),
                    autoDismissMs: DefaultToastDurationMs,
                    id: WaitingToastId(itemId));
            }

            TrySendSystemNotification(waitProject.Name, message, prefs, ItemActionId(waitProject.Id, itemId), WaitingToastId(itemId));
            return;
        }

        _toasts.Dismiss(WaitingToastId(itemId));

        if (!wasCancelled && (current == ItemActivity.Done || (previous == ItemActivity.Working && current == ItemActivity.Idle)))
        {
            if (!prefs.NotifyOnTaskComplete)
            {
                return;
            }

            if (_projects is null || _projects.FindItem(itemId) is not { } doneItem || _projects.FindProjectOf(itemId) is not { } doneProject)
            {
                return;
            }

            var message = AppLangResources.Format(AppLangResourceKind.AgentCompletedToast, (object)doneItem.DisplayTitle);
            var lookingAt = IsWindowFocused()
                && !IsInBotMode()
                && string.Equals(_projects.Current?.Id, doneProject.Id, StringComparison.Ordinal)
                && string.Equals(doneProject.ActiveItemId, itemId, StringComparison.Ordinal);
            if (!lookingAt)
            {
                var capturedProjectId = doneProject.Id;
                var capturedItemId = itemId;
                _toasts.Show(
                    message: message,
                    title: doneProject.Name,
                    severity: AwToastSeverity.Success,
                    actionLabel: AppLangResources.Get(AppLangResourceKind.AgentWaitingView),
                    actionCallback: () => NavigateToItem(capturedProjectId, capturedItemId),
                    autoDismissMs: DefaultToastDurationMs,
                    id: AgentDoneToastId(itemId));
            }

            TrySendSystemNotification(doneProject.Name, message, prefs, ItemActionId(doneProject.Id, itemId), AgentDoneToastId(itemId));
        }
    }

    private void HandleBotChatActivity(
        string itemId,
        ItemActivity previous,
        ItemActivity current,
        bool wasCancelled,
        BotDefinition bot,
        BotChat chat)
    {
        if (current == ItemActivity.Working)
        {
            _toasts.Dismiss(WaitingToastId(itemId));
            _toasts.Dismiss(BotDoneToastId(itemId));
            _toasts.Dismiss(BotFailedToastId(itemId));
            return;
        }

        var prefs = GetNotificationSettings();
        if (current == ItemActivity.Waiting)
        {
            if (!bot.NotifyNeedsPermission)
            {
                _toasts.Dismiss(WaitingToastId(itemId));
                return;
            }

            if (IsLookingAtBotChat(bot, chat))
            {
                return;
            }

            var message = AppLangResources.Format(AppLangResourceKind.BotNotifyWaitingToast, (object)bot.Name, chat.DisplayTitle);
            ShowBotToast(WaitingToastId(itemId), message, AwToastSeverity.Warning, bot, chat, prefs);
            return;
        }

        _toasts.Dismiss(WaitingToastId(itemId));

        if (current == ItemActivity.Error)
        {
            if (!bot.NotifyUnableToComplete)
            {
                _toasts.Dismiss(BotFailedToastId(itemId));
                return;
            }

            if (IsLookingAtBotChat(bot, chat))
            {
                return;
            }

            var message = AppLangResources.Format(AppLangResourceKind.BotNotifyFailedToast, (object)bot.Name, chat.DisplayTitle);
            ShowBotToast(BotFailedToastId(itemId), message, AwToastSeverity.Error, bot, chat, prefs);
            return;
        }

        if (!wasCancelled && (current == ItemActivity.Done || (previous == ItemActivity.Working && current == ItemActivity.Idle)))
        {
            if (!bot.NotifyTaskCompleted)
            {
                _toasts.Dismiss(BotDoneToastId(itemId));
                return;
            }

            if (IsLookingAtBotChat(bot, chat))
            {
                return;
            }

            var message = AppLangResources.Format(AppLangResourceKind.BotNotifyDoneToast, (object)bot.Name, chat.DisplayTitle);
            ShowBotToast(BotDoneToastId(itemId), message, AwToastSeverity.Success, bot, chat, prefs);
            return;
        }

        if (current == ItemActivity.Idle && previous == ItemActivity.Done)
        {
            _toasts.Dismiss(BotDoneToastId(itemId));
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (_bots is null || IsDisposed())
        {
            return;
        }

        var prefs = GetNotificationSettings();
        if (e.Kind == BotChangeKind.Bots && e.Bot is { } updatedBot)
        {
            if (!updatedBot.NotifyNeedsPermission)
            {
                foreach (var chat in updatedBot.Chats)
                {
                    _toasts.Dismiss(WaitingToastId(chat.Id));
                }

                foreach (var item in updatedBot.Items)
                {
                    _toasts.Dismiss(WorkItemToastId(item.Id));
                }
            }

            if (!updatedBot.NotifyTaskCompleted)
            {
                foreach (var chat in updatedBot.Chats)
                {
                    _toasts.Dismiss(BotDoneToastId(chat.Id));
                }
            }

            if (!updatedBot.NotifyUnableToComplete)
            {
                foreach (var chat in updatedBot.Chats)
                {
                    _toasts.Dismiss(BotFailedToastId(chat.Id));
                }

                foreach (var schedule in updatedBot.Schedules)
                {
                    _toasts.Dismiss(ScheduleFailedToastId(schedule.Id));
                }
            }

            PruneStaleWorkItemToasts();
            return;
        }

        if (e.Kind == BotChangeKind.Items && e.Bot is { } itemBot)
        {
            foreach (var workItem in itemBot.Items)
            {
                if (workItem.Status != BotWorkItemStatus.NeedsYou)
                {
                    _toasts.Dismiss(WorkItemToastId(workItem.Id));
                    continue;
                }

                bool newlyTracked;
                lock (_gate)
                {
                    newlyTracked = _notifiedNeedsYouItems.Add(workItem.Id);
                }

                if (!newlyTracked || !itemBot.NotifyNeedsPermission)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(workItem.ChatId) && _activity?.Of(workItem.ChatId) == ItemActivity.Waiting)
                {
                    continue;
                }

                var targetChat = !string.IsNullOrWhiteSpace(workItem.ChatId)
                    ? itemBot.Chats.FirstOrDefault(c => string.Equals(c.Id, workItem.ChatId, StringComparison.Ordinal))
                    : null;
                if (IsLookingAtBotChat(itemBot, targetChat))
                {
                    continue;
                }

                var message = AppLangResources.Format(AppLangResourceKind.BotNotifyWaitingToast, (object)itemBot.Name, workItem.Title);
                ShowBotToast(WorkItemToastId(workItem.Id), message, AwToastSeverity.Warning, itemBot, targetChat, prefs);
            }

            PruneStaleWorkItemToasts();
            return;
        }

        if (e.Kind == BotChangeKind.Schedules && e.Bot is { } schedBot)
        {
            foreach (var schedule in schedBot.Schedules)
            {
                if (!string.Equals(schedule.LastRunStatus, BotScheduleRunStatus.Failed, StringComparison.Ordinal))
                {
                    lock (_gate)
                    {
                        _notifiedFailedSchedules.Remove(schedule.Id);
                    }

                    _toasts.Dismiss(ScheduleFailedToastId(schedule.Id));
                    continue;
                }

                bool shouldNotify;
                lock (_gate)
                {
                    if (_notifiedFailedSchedules.TryGetValue(schedule.Id, out var seenAt) && seenAt == schedule.LastRunAt)
                    {
                        shouldNotify = false;
                    }
                    else
                    {
                        _notifiedFailedSchedules[schedule.Id] = schedule.LastRunAt;
                        shouldNotify = true;
                    }
                }

                if (!shouldNotify || !schedBot.NotifyUnableToComplete)
                {
                    continue;
                }

                var targetChat = BotScheduler.ResolveTargetChatId(schedBot, schedule) is { } cid
                    ? schedBot.Chats.FirstOrDefault(c => string.Equals(c.Id, cid, StringComparison.Ordinal))
                    : null;
                if (IsLookingAtBotChat(schedBot, targetChat))
                {
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(schedule.Title)
                    ? (targetChat?.DisplayTitle ?? schedBot.Name)
                    : schedule.Title;
                var message = AppLangResources.Format(AppLangResourceKind.BotNotifyFailedToast, (object)schedBot.Name, label);
                ShowBotToast(ScheduleFailedToastId(schedule.Id), message, AwToastSeverity.Error, schedBot, targetChat, prefs);
            }
        }
    }

    private void OnPluginToastShown(object? sender, AwPluginToastRecord record)
    {
        if (IsDisposed() || _pluginWorkbenchApi is null)
        {
            return;
        }

        var toastId = $"plugin-toast:{record.PluginId}:{record.Id}";
        var severity = MapTone(record.Tone);
        var autoDismissMs = record.Persistent
            ? 0
            : record.DurationMs is > 0
                ? (int)Math.Clamp(record.DurationMs.Value, 1_000, 60_000)
                : AwToastService.DefaultAutoDismissMs;

        var host = _resolvePluginHost?.Invoke(record.PluginId);
        var body = _pluginWorkbenchApi.CreateToastBody(
            record,
            host,
            onDismiss: () =>
            {
                _toasts.Dismiss(toastId);
                _pluginWorkbenchApi.DismissToast(record.PluginId, record.Id);
            });

        _toasts.ShowPluginToast(
            pluginBody: body,
            id: toastId,
            title: record.PluginId,
            message: record.Message,
            severity: severity,
            autoDismissMs: autoDismissMs);
    }

    private void OnPluginNotificationShown(object? sender, AwPluginNotificationRecord record)
    {
        if (IsDisposed())
        {
            return;
        }

        var toastId = $"plugin-notif:{record.PluginId}:{record.Id}";
        var severity = MapTone(record.Tone);
        var autoDismissMs = record.DurationMs is > 0
            ? (int)Math.Clamp(record.DurationMs.Value, 1_000, 60_000)
            : DefaultToastDurationMs;

        _toasts.Show(
            message: record.Body,
            title: record.Title,
            severity: severity,
            autoDismissMs: autoDismissMs,
            id: toastId);

        TrySendSystemNotification(record.Title, record.Body, GetNotificationSettings(), actionId: null, notificationId: toastId);
    }

    private void ShowBotToast(
        string toastId,
        string message,
        AwToastSeverity severity,
        BotDefinition bot,
        BotChat? chat,
        NotificationSettings prefs)
    {
        var capturedBotId = bot.Id;
        var capturedChat = chat;
        _toasts.Show(
            message: message,
            title: bot.Name,
            severity: severity,
            actionLabel: AppLangResources.Get(AppLangResourceKind.AgentWaitingView),
            actionCallback: () => NavigateToBotChat(capturedBotId, capturedChat),
            autoDismissMs: DefaultToastDurationMs,
            id: toastId);
        TrySendSystemNotification(bot.Name, message, prefs, BotActionId(bot.Id, chat?.Id), toastId);
    }

    private void TrySendSystemNotification(
        string title,
        string body,
        NotificationSettings prefs,
        string? actionId,
        string? notificationId)
    {
        if (_platformServices?.Notifications is not { IsSupported: true } notifications)
        {
            return;
        }

        if (!prefs.SystemNotificationsEnabled)
        {
            return;
        }

        if (prefs.OnlyWhenUnfocused && IsWindowFocused())
        {
            return;
        }

        var request = new NotificationRequest
        {
            Id = notificationId,
            Title = title,
            Body = body,
            Silent = !prefs.PlaySound,
            Payload = actionId,
        };

        _ = SendSystemNotificationSafelyAsync(notifications, request);
    }

    private static async Task SendSystemNotificationSafelyAsync(AwNotificationService notifications, NotificationRequest request)
    {
        try
        {
            await notifications.ShowAsync(request).ConfigureAwait(false);
        }
        catch (Exception e) when (e is InvalidOperationException
            or NotSupportedException
            or OperationCanceledException
            or IOException
            or UnauthorizedAccessException)
        {
        }
    }

    private void OnSystemNotificationActivated(NotificationActivatedEventArgs args)
    {
        if (IsDisposed())
        {
            return;
        }

        var payload = !string.IsNullOrWhiteSpace(args.Payload) ? args.Payload : args.ActionId;
        InvokeOnUi(() => HandleSystemNotificationActivated(payload));
    }

    private void HandleSystemNotificationActivated(string? payload)
    {
        if (IsDisposed())
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(payload))
        {
            var parts = payload.Split('\n');
            if (parts.Length == 3 && string.Equals(parts[0], "item", StringComparison.Ordinal))
            {
                NavigateToItem(parts[1], parts[2]);
                return;
            }

            if (parts.Length is 2 or 3 && string.Equals(parts[0], "bot", StringComparison.Ordinal))
            {
                var botId = parts[1];
                var chatId = parts.Length == 3 ? parts[2] : null;
                var bot = _bots?.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
                var chat = bot is not null && !string.IsNullOrWhiteSpace(chatId)
                    ? bot.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal))
                    : null;
                NavigateToBotChat(botId, chat);
                return;
            }
        }

        _onBringWindowToFront?.Invoke();
    }

    private void NavigateToItem(string projectId, string itemId)
    {
        InvokeOnUi(() =>
        {
            if (_onNavigateToItem is not null)
            {
                _onNavigateToItem(projectId, itemId);
            }
            else if (_projects is not null)
            {
                if (!string.Equals(_projects.Current?.Id, projectId, StringComparison.Ordinal))
                {
                    _projects.SetCurrent(projectId);
                }

                _projects.ActivateItem(itemId);
            }

            _onBringWindowToFront?.Invoke();
        });
    }

    private void NavigateToBotChat(string botId, BotChat? chat)
    {
        InvokeOnUi(() =>
        {
            if (chat is { Kind: BotChatKind.GroupMember, GroupId: { Length: > 0 } groupId })
            {
                if (_onNavigateToBotGroup is not null)
                {
                    _onNavigateToBotGroup(groupId, chat.GroupThreadId);
                }
                else
                {
                    _bots?.SelectGroup(groupId, chat.GroupThreadId);
                }
            }
            else if (_onNavigateToBotChat is not null)
            {
                _onNavigateToBotChat(botId, chat?.Id);
            }
            else if (_bots is not null)
            {
                if (chat is not null)
                {
                    _bots.OpenChat(botId, chat.Id);
                }
                else
                {
                    _bots.SelectBot(botId);
                }
            }

            _onBringWindowToFront?.Invoke();
        });
    }

    private void PruneStaleWorkItemToasts()
    {
        if (_bots is null)
        {
            return;
        }

        List<string> staleIds;
        lock (_gate)
        {
            if (_notifiedNeedsYouItems.Count == 0)
            {
                return;
            }

            var stillNeedsYou = _bots.Bots
                .SelectMany(static b => b.Items)
                .Where(static i => i.Status == BotWorkItemStatus.NeedsYou)
                .Select(static i => i.Id)
                .ToHashSet(StringComparer.Ordinal);
            staleIds = [.. _notifiedNeedsYouItems.Where(id => !stillNeedsYou.Contains(id))];
            foreach (var staleId in staleIds)
            {
                _notifiedNeedsYouItems.Remove(staleId);
            }
        }

        foreach (var staleId in staleIds)
        {
            _toasts.Dismiss(WorkItemToastId(staleId));
        }
    }

    private bool IsLookingAtBotChat(BotDefinition bot, BotChat? chat)
    {
        if (_bots is null || !IsWindowFocused() || !IsInBotMode())
        {
            return false;
        }

        if (chat is { Kind: BotChatKind.GroupMember })
        {
            return string.Equals(_bots.ActiveGroupId, chat.GroupId, StringComparison.Ordinal)
                && string.Equals(_bots.ActiveGroupThreadId, chat.GroupThreadId, StringComparison.Ordinal);
        }

        if (_bots.ActiveGroupId is not null || !string.Equals(_bots.CurrentBot?.Id, bot.Id, StringComparison.Ordinal))
        {
            return false;
        }

        return chat is null || string.Equals(_bots.CurrentChat?.Id, chat.Id, StringComparison.Ordinal);
    }

    private NotificationSettings GetNotificationSettings() =>
        _settings?.Current.Notifications ?? new NotificationSettings();

    private bool IsWindowFocused() => _isWindowFocused?.Invoke() ?? false;

    private bool IsInBotMode() => _isBotMode?.Invoke() ?? _bots?.IsBotMode ?? false;

    private bool IsDisposed()
    {
        lock (_gate)
        {
            return _disposed;
        }
    }

    private void InvokeOnUi(Action action)
    {
        if (_dispatchUi is not null)
        {
            _dispatchUi(action);
        }
        else if (_platformServices is not null)
        {
            _platformServices.Dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    private static AwToastSeverity MapTone(ToastTone tone) => tone switch
    {
        ToastTone.Success => AwToastSeverity.Success,
        ToastTone.Warning => AwToastSeverity.Warning,
        ToastTone.Danger => AwToastSeverity.Error,
        _ => AwToastSeverity.Info,
    };
}
