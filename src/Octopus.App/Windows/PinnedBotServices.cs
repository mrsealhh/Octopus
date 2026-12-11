using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Projects;

namespace Octopus.App.Windows;

/// <summary>
/// Decorator around <see cref="IBotGroupService"/> that pins <see cref="CurrentGroup"/> and
/// <see cref="CurrentThreadId"/> to one specific Bot Group for a detached window so main-window
/// navigation never hijacks or clears the detached room.
/// </summary>
internal sealed class PinnedBotGroupService : IBotGroupService, IDisposable
{
    private readonly IBotGroupService _inner;
    private readonly string _groupId;
    private string? _threadId;
    private bool _disposed;

    public PinnedBotGroupService(IBotGroupService inner, string groupId, string? threadId)
    {
        _inner = inner;
        _groupId = groupId;
        _threadId = threadId;
        _inner.Changed += OnInnerChanged;
        _inner.StreamingUpdated += OnInnerStreamingUpdated;
    }

    public IReadOnlyList<BotGroupDefinition> Groups => _inner.Groups;
    public BotGroupDefinition? CurrentGroup => _inner.FindGroup(_groupId);
    public string? CurrentThreadId => _threadId;

    public event EventHandler<BotGroupChangedEventArgs>? Changed;
    public event EventHandler<BotGroupStreamingEventArgs>? StreamingUpdated;

    private void OnInnerChanged(object? sender, BotGroupChangedEventArgs e)
    {
        if (_disposed) return;
        // Ignore main-window room selection changes; keep this detached window pinned.
        if (e.Kind == BotGroupChangeKind.Selection)
        {
            return;
        }
        // If our pinned thread was deleted, fall back to the group's main room.
        if (_threadId is not null
            && _inner.FindGroup(_groupId) is { } group
            && group.Threads.All(t => !string.Equals(t.Id, _threadId, StringComparison.Ordinal)))
        {
            _threadId = null;
        }
        Changed?.Invoke(this, e);
    }

    private void OnInnerStreamingUpdated(object? sender, BotGroupStreamingEventArgs e)
    {
        if (_disposed) return;
        StreamingUpdated?.Invoke(this, e);
    }

    public void SelectGroup(string groupId, string? threadId = null)
    {
        if (!string.Equals(groupId, _groupId, StringComparison.Ordinal))
        {
            _inner.SelectGroup(groupId, threadId);
            return;
        }
        if (string.Equals(_threadId, threadId, StringComparison.Ordinal))
        {
            return;
        }
        _threadId = threadId;
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Selection, _groupId, _threadId));
    }

    public void Load() => _inner.Load();
    public Task ResumePendingDeliveriesAsync(CancellationToken cancellationToken = default) => _inner.ResumePendingDeliveriesAsync(cancellationToken);
    public BotGroupDefinition? FindGroup(string groupId) => _inner.FindGroup(groupId);
    public BotGroupDefinition CreateGroup(CreateBotGroupRequest request) => _inner.CreateGroup(request);
    public Task<BotGroupDefinition> UpdateGroupAsync(UpdateBotGroupRequest request, CancellationToken cancellationToken = default) => _inner.UpdateGroupAsync(request, cancellationToken);
    public Task<BotGroupDefinition> SetPermissionModeAsync(string groupId, string? permissionMode, CancellationToken cancellationToken = default) => _inner.SetPermissionModeAsync(groupId, permissionMode, cancellationToken);
    public Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default) => _inner.DeleteGroupAsync(groupId, cancellationToken);
    public Task<BotGroupThread> CreateThreadAsync(string groupId, CancellationToken cancellationToken = default) => _inner.CreateThreadAsync(groupId, cancellationToken);
    public Task DeleteThreadAsync(string groupId, string threadId, CancellationToken cancellationToken = default) => _inner.DeleteThreadAsync(groupId, threadId, cancellationToken);
    public void SetGroupExpanded(string groupId, bool expanded) => _inner.SetGroupExpanded(groupId, expanded);
    public void MarkGroupRead(string groupId) => _inner.MarkGroupRead(groupId);
    public BotGroupRoomPage ReadRoom(string groupId, string? threadId = null, long? beforeSequence = null, int limit = 60) => _inner.ReadRoom(groupId, threadId, beforeSequence, limit);
    public Task<BotGroupRoomPage> ReadEarlierAsync(string groupId, string? threadId, long beforeSequence, int limit) => _inner.ReadEarlierAsync(groupId, threadId, beforeSequence, limit);
    public BotGroupRoomPage ReadRoomWindow(string groupId, string? threadId, long? oldestSequence, int limit) => _inner.ReadRoomWindow(groupId, threadId, oldestSequence, limit);
    public Task<BotGroupMessage> SendMessageAsync(string groupId, int revision, string text, string? threadId = null, string? messageId = null, CancellationToken cancellationToken = default) => _inner.SendMessageAsync(groupId, revision, text, threadId, messageId, cancellationToken);
    public Task StopAsync(string groupId, string? threadId = null, string? botId = null, CancellationToken cancellationToken = default) => _inner.StopAsync(groupId, threadId, botId, cancellationToken);
    public Task StopAllRoomsAsync(string groupId, CancellationToken cancellationToken = default) => _inner.StopAllRoomsAsync(groupId, cancellationToken);
    public Task<bool> ContinueHandoffAsync(string groupId, string pausedMessageId, int extraHops = 3, CancellationToken cancellationToken = default) => _inner.ContinueHandoffAsync(groupId, pausedMessageId, extraHops, cancellationToken);
    public IReadOnlyList<BotGroupPendingApproval> GetPendingApprovals(string? groupId = null, string? threadId = null) => _inner.GetPendingApprovals(groupId, threadId);
    public bool RespondApproval(string approvalId, string? optionId) => _inner.RespondApproval(approvalId, optionId);
    public string? GetStreamingPreview(string operationId) => _inner.GetStreamingPreview(operationId);
    public IReadOnlyList<BotGroupImpactedFile> GetImpactedFiles(string groupId, string? threadId = null) => _inner.GetImpactedFiles(groupId, threadId);
    public int TotalPendingApprovalCount() => _inner.TotalPendingApprovalCount();
    public bool HasWorkingGroups() => _inner.HasWorkingGroups();
    public bool IsGroupWorking(string groupId) => _inner.IsGroupWorking(groupId);
    public void OpenMemberSessionInspector(string botId, string chatId) => _inner.OpenMemberSessionInspector(botId, chatId);
    public BotGroupMemberLiveActivity? GetMemberLiveActivity(string groupId, string? threadId, string botId) => _inner.GetMemberLiveActivity(groupId, threadId, botId);
    public IReadOnlyList<BotGroupTraceStep> GetMemberTraceSteps(string groupId, string? threadId, string botId) => _inner.GetMemberTraceSteps(groupId, threadId, botId);
    public string? ResolveHandoffContent(string groupId, BotGroupMessage message) => _inner.ResolveHandoffContent(groupId, message);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _inner.Changed -= OnInnerChanged;
        _inner.StreamingUpdated -= OnInnerStreamingUpdated;
    }
}

/// <summary>
/// Decorator around <see cref="IBotService"/> that pins <see cref="CurrentBot"/> and <see cref="CurrentChat"/>
/// to one specific Bot so a detached Bot window's <see cref="BotRightPanelView"/> stays bound to that Bot
/// regardless of main-window navigation.
/// </summary>
internal sealed class PinnedBotService : IBotService, IDisposable
{
    private readonly IBotService _inner;
    private readonly string _botId;
    private readonly string? _chatId;
    private bool _disposed;

    public PinnedBotService(IBotService inner, string botId, string? chatId)
    {
        _inner = inner;
        _botId = botId;
        _chatId = chatId;
        _inner.Changed += OnInnerChanged;
    }

    public IReadOnlyList<BotDefinition> Bots => _inner.Bots;
    public bool IsBotMode => true;
    public BotDefinition? CurrentBot => _inner.Bots.FirstOrDefault(b => string.Equals(b.Id, _botId, StringComparison.Ordinal));
    public BotChat? CurrentChat => CurrentBot is { } bot
        ? (string.IsNullOrEmpty(_chatId)
            ? bot.Chats.FirstOrDefault(c => string.Equals(c.Id, bot.ActiveChatId, StringComparison.Ordinal)) ?? bot.Chats.FirstOrDefault()
            : bot.Chats.FirstOrDefault(c => string.Equals(c.Id, _chatId, StringComparison.Ordinal)) ?? bot.Chats.FirstOrDefault())
        : null;
    public string? ActiveGroupId => null;
    public string? ActiveGroupThreadId => null;
    public bool IsCalendarActive => false;
    public string? CalendarScopeBotId => null;
    public BotHomeManager Home => _inner.Home;
    public BotConnectorRuntime ConnectorRuntime => _inner.ConnectorRuntime;

    public event EventHandler<BotChangedEventArgs>? Changed;

    private void OnInnerChanged(object? sender, BotChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.Kind is BotChangeKind.Mode or BotChangeKind.CurrentBot)
        {
            return;
        }
        if (e.Bot is not null && !string.Equals(e.Bot.Id, _botId, StringComparison.Ordinal))
        {
            return;
        }
        Changed?.Invoke(this, e);
    }

    public void Load() => _inner.Load();
    public void SetBotMode(bool enabled) => _inner.SetBotMode(enabled);
    public void ToggleBotMode() => _inner.ToggleBotMode();
    public BotDefinition CreateBot(NewBotRequest request) => _inner.CreateBot(request);
    public void SelectBot(string botId) => _inner.SelectBot(botId);
    public void SelectGroup(string groupId, string? threadId = null) => _inner.SelectGroup(groupId, threadId);
    public void ClearActiveGroup() => _inner.ClearActiveGroup();
    public void OpenCalendar(string? botId = null) => _inner.OpenCalendar(botId ?? _botId);
    public void CloseCalendar() => _inner.CloseCalendar();
    public void SetBotExpanded(string botId, bool expanded) => _inner.SetBotExpanded(botId, expanded);
    public void RenameBot(string botId, string name) => _inner.RenameBot(botId, name);
    public void SetBotPaused(string botId, bool paused) => _inner.SetBotPaused(botId, paused);
    public void SetBotUnread(string botId, bool unread) => _inner.SetBotUnread(botId, unread);
    public void SetBotAppearance(string botId, string color, string? icon, string? image) => _inner.SetBotAppearance(botId, color, icon, image);
    public void UpdateBotSettings(string botId, Action<BotDefinition> mutate, bool modelExplicit = false) => _inner.UpdateBotSettings(botId, mutate, modelExplicit);
    public void DeleteBot(string botId) => _inner.DeleteBot(botId);
    public BotChat? CreateChat(string botId, string? agentId = null, string? title = null, bool activate = true) => _inner.CreateChat(botId, agentId, title, activate);
    public BotChat? CreateChat(string botId, string? agentId, string? title, bool activate, AgentLaunchOptions? launch) => _inner.CreateChat(botId, agentId, title, activate, launch);
    public BotChat? CreateDelegatedChat(string botId, string title, string parentChatId, string? projectId, string? workingDirectory) =>
        _inner.CreateDelegatedChat(botId, title, parentChatId, projectId, workingDirectory);
    public BotChat? CreateGroupMemberChat(string botId, string groupId, string? threadId, string title) => _inner.CreateGroupMemberChat(botId, groupId, threadId, title);
    public BotChat? CreateChannelChat(string botId, string bindingId, string conversationKey, string title, bool activate = false) => _inner.CreateChannelChat(botId, bindingId, conversationKey, title, activate);
    public bool MutateChannels(string botId, Func<List<BotChannelBinding>, bool> mutate) => _inner.MutateChannels(botId, mutate);
    public ProjectItem? GetGroupMemberBackingItem(string botId, string chatId) => _inner.GetGroupMemberBackingItem(botId, chatId);
    public void OpenChat(string botId, string chatId) => _inner.OpenChat(botId, chatId);
    public void CloseChat(string botId, string chatId) => _inner.CloseChat(botId, chatId);
    public void RenameChat(string botId, string chatId, string? customTitle) => _inner.RenameChat(botId, chatId, customTitle);
    public bool SetChatTitle(string chatId, string title) => _inner.SetChatTitle(chatId, title);
    public void DeleteChat(string botId, string chatId) => _inner.DeleteChat(botId, chatId);
    public bool SetChatSessionId(string chatId, string? sessionId, bool isAcp = false) => _inner.SetChatSessionId(chatId, sessionId, isAcp);
    public bool UpdateChatLaunch(string chatId, Action<BotChat> mutate) => _inner.UpdateChatLaunch(chatId, mutate);
    public BotConnectorBinding? AddConnector(string botId, string appId) => _inner.AddConnector(botId, appId);
    public Task<BotConnectorBinding?> AddConnectorWithConfigAsync(string botId, string appId, string? variableValue = null, string? bearerToken = null, string? urlOverride = null, CancellationToken ct = default) => _inner.AddConnectorWithConfigAsync(botId, appId, variableValue, bearerToken, urlOverride, ct);
    public BotConnectorBinding? AddCustomUrlConnector(string botId, string name, string url) => _inner.AddCustomUrlConnector(botId, name, url);
    public Task<BotConnectorBinding?> AddCustomUrlConnectorAsync(string botId, string name, string url, string transport = "http", string? bearerToken = null, CancellationToken ct = default) => _inner.AddCustomUrlConnectorAsync(botId, name, url, transport, bearerToken, ct);
    public Task<BotConnectorBinding?> ConfigureConnectorAsync(string botId, string connectorId, string? url, string transport, string? variableValue, string? bearerToken, bool clearToken = false, CancellationToken ct = default) => _inner.ConfigureConnectorAsync(botId, connectorId, url, transport, variableValue, bearerToken, clearToken, ct);
    public Task<BotMcpOAuthResult> SignInConnectorOAuthAsync(string botId, string connectorId, string? urlOverride = null, CancellationToken ct = default) => _inner.SignInConnectorOAuthAsync(botId, connectorId, urlOverride, ct);
    public void SetConnectorEnabled(string botId, string connectorId, bool enabled) => _inner.SetConnectorEnabled(botId, connectorId, enabled);
    public void RemoveConnector(string botId, string connectorId) => _inner.RemoveConnector(botId, connectorId);
    public Task<IReadOnlyList<AcpMcpServerConfig>> BuildAcpMcpServersAsync(string botId, CancellationToken ct = default) => _inner.BuildAcpMcpServersAsync(botId, ct);
    public BotDefinition ImportBot(BotSharePayload payload, string hostDeviceKey = "local") => _inner.ImportBot(payload, hostDeviceKey);
    public bool MutateSchedules(string botId, Func<List<BotSchedule>, bool> mutate) => _inner.MutateSchedules(botId, mutate);
    public BotDefinition? FindBotByChatId(string chatId) => _inner.FindBotByChatId(chatId);
    public ProjectItem? EnsureChatOpenInBackground(string botId, string chatId) => _inner.EnsureChatOpenInBackground(botId, chatId);
    public BotWorkItem? AddWorkItem(string botId, string title, BotWorkItemStatus status = BotWorkItemStatus.Planned, string? question = null, IReadOnlyList<string>? options = null, string? chatId = null, string? meta = null, DateTimeOffset? startAt = null, DateTimeOffset? dueAt = null, bool isAllDay = false, BotWorkItemPriority priority = BotWorkItemPriority.Normal, int? progress = null) =>
        _inner.AddWorkItem(botId, title, status, question, options, chatId, meta, startAt, dueAt, isAllDay, priority, progress);
    public BotWorkItem? UpdateWorkItem(string botId, string itemId, string? title = null, BotWorkItemStatus? status = null, string? question = null, bool updateQuestion = false, IReadOnlyList<string>? options = null, bool updateOptions = false, string? meta = null, bool updateMeta = false, DateTimeOffset? startAt = null, bool updateStartAt = false, DateTimeOffset? dueAt = null, bool updateDueAt = false, bool? isAllDay = null, BotWorkItemPriority? priority = null, int? progress = null, bool updateProgress = false) =>
        _inner.UpdateWorkItem(botId, itemId, title, status, question, updateQuestion, options, updateOptions, meta, updateMeta, startAt, updateStartAt, dueAt, updateDueAt, isAllDay, priority, progress, updateProgress);
    public BotWorkItem? SetWorkItemStatus(string botId, string itemId, BotWorkItemStatus status, string? meta = null, bool updateMeta = false) => _inner.SetWorkItemStatus(botId, itemId, status, meta, updateMeta);
    public bool DeleteWorkItem(string botId, string itemId) => _inner.DeleteWorkItem(botId, itemId);
    public void ResolveWorkItem(string botId, string itemId, string? chosenOption = null) => _inner.ResolveWorkItem(botId, itemId, chosenOption);
    public ProjectItem? OpenFile(string botId, string filePath) => _inner.OpenFile(botId, filePath);
    public ProjectItem? OpenFile(string botId, string filePath, int? line, int? column = null) => _inner.OpenFile(botId, filePath, line, column);
    public ProjectItem? OpenFile(string botId, string filePath, int? line, int? column, int? length) => _inner.OpenFile(botId, filePath, line, column, length);
    public ProjectItem? OpenWebPreview(string botId, string urlOrHtmlPath) => _inner.OpenWebPreview(botId, urlOrHtmlPath);
    public Project GetBackingProject(BotDefinition bot) => _inner.GetBackingProject(bot);
    public BotDefinition? FindBotByBackingProjectId(string projectId) => _inner.FindBotByBackingProjectId(projectId);
    public ProjectItem? FindItem(string itemId) => _inner.FindItem(itemId);
    public BotDefinition? FindItemOwner(string itemId) => _inner.FindItemOwner(itemId);
    public void ActivateBackingItem(string botId, string itemId) => _inner.ActivateBackingItem(botId, itemId);
    public void CloseBackingItem(string botId, string itemId) => _inner.CloseBackingItem(botId, itemId);
    public void SetDockLayout(string botId, string? layout) => _inner.SetDockLayout(botId, layout);
    public string GetHomePath(BotDefinition bot) => _inner.GetHomePath(bot);
    public int TotalNeedsAttentionCount() => _inner.TotalNeedsAttentionCount();
    public bool HasWorkingBots() => _inner.HasWorkingBots();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _inner.Changed -= OnInnerChanged;
    }
}
