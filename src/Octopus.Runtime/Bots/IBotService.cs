using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Projects;

namespace Octopus.App.Bots;

public enum BotChangeKind
{
    Mode,
    Bots,
    CurrentBot,
    Chats,
    ActiveChat,
    Connectors,
    Items,
    Files,
    Schedules,
    Channels,
    Calendar
}

public sealed record BotChangedEventArgs(BotChangeKind Kind, BotDefinition? Bot = null, BotChat? Chat = null, ProjectItem? Item = null);

public sealed record NewBotRequest(
    string Name,
    string AgentId,
    string Color,
    string? TemplateId,
    string? Soul,
    string HostDeviceKey = "local",
    string? Image = null,
    string? Model = null,
    string? WorkingDirectory = null,
    string? Group = null,
    string? Surface = null,
    string? BackendRef = null,
    bool Activate = true,
    bool LookAroundEnabled = true,
    bool TidyUpMemoryEnabled = true);

/// <summary>
/// Manages Bots, Bot mode switching, home directories, chats, connectors, and backing projects for the workspace dock.
/// </summary>
public interface IBotService
{
    IReadOnlyList<BotDefinition> Bots { get; }
    bool IsBotMode { get; }
    BotDefinition? CurrentBot { get; }
    BotChat? CurrentChat { get; }
    string? ActiveGroupId { get; }
    string? ActiveGroupThreadId { get; }
    bool IsCalendarActive { get; }
    string? CalendarScopeBotId { get; }
    BotHomeManager Home { get; }
    BotConnectorRuntime ConnectorRuntime { get; }

    event EventHandler<BotChangedEventArgs>? Changed;

    void Load();
    void SetBotMode(bool enabled);
    void ToggleBotMode();

    BotDefinition CreateBot(NewBotRequest request);
    void SelectBot(string botId);
    void SelectGroup(string groupId, string? threadId = null);
    void ClearActiveGroup();
    void OpenCalendar(string? botId = null);
    void CloseCalendar();
    void SetBotExpanded(string botId, bool expanded);
    void RenameBot(string botId, string name);
    void SetBotPaused(string botId, bool paused);
    void SetBotUnread(string botId, bool unread);
    void SetBotAppearance(string botId, string color, string? icon, string? image);
    void UpdateBotSettings(string botId, Action<BotDefinition> mutate, bool modelExplicit = false);
    void DeleteBot(string botId);

    BotChat? CreateChat(string botId, string? agentId = null, string? title = null, bool activate = true);
    /// <summary>Creates a bot chat seeded with explicit launch options (e.g. forked session or terminal handoff).</summary>
    BotChat? CreateChat(string botId, string? agentId, string? title, bool activate, AgentLaunchOptions? launch) =>
        CreateChat(botId, agentId, title, activate);
    /// <summary>
    /// Creates the background chat that runs a task delegated by another chat: it nests under <paramref name="parentChatId"/>,
    /// runs in <paramref name="workingDirectory"/> when a local project is bound, and never becomes the active chat.
    /// </summary>
    BotChat? CreateDelegatedChat(string botId, string title, string parentChatId, string? projectId, string? workingDirectory) =>
        CreateChat(botId, title: title, activate: false);
    /// <summary>Creates an isolated background chat owned by a bot inside a Bot Group room or thread.</summary>
    BotChat? CreateGroupMemberChat(string botId, string groupId, string? threadId, string title);
    /// <summary>Creates a conversation chat bound to an external messaging channel.</summary>
    BotChat? CreateChannelChat(string botId, string bindingId, string conversationKey, string title, bool activate = false);
    /// <summary>Mutates a bot's channel bindings atomically, persisting and syncing AGENTS.md when changed.</summary>
    bool MutateChannels(string botId, Func<List<BotChannelBinding>, bool> mutate);
    /// <summary>Returns a <see cref="ProjectItem"/> for a group member chat without inserting it into the single-bot dock.</summary>
    ProjectItem? GetGroupMemberBackingItem(string botId, string chatId);
    void OpenChat(string botId, string chatId);
    void CloseChat(string botId, string chatId);
    void RenameChat(string botId, string chatId, string? customTitle);
    /// <summary>Updates the auto-generated title of a regular bot chat without overwriting <see cref="BotChat.CustomTitle"/>.</summary>
    /// <returns>false when <paramref name="chatId"/> does not belong to a bot chat.</returns>
    bool SetChatTitle(string chatId, string title);
    void DeleteChat(string botId, string chatId);
    /// <summary>Persists the live or resumed agent session id of a bot chat and mirrors it into its backing item.</summary>
    /// <returns>false when the id does not belong to a bot chat.</returns>
    bool SetChatSessionId(string chatId, string? sessionId, bool isAcp = false);
    /// <summary>Persists runtime launch overrides (model, effort, fast, permission, backend, account) for a bot chat.</summary>
    /// <returns>false when <paramref name="chatId"/> does not belong to a bot chat.</returns>
    bool UpdateChatLaunch(string chatId, Action<BotChat> mutate) => false;

    BotConnectorBinding? AddConnector(string botId, string appId);
    Task<BotConnectorBinding?> AddConnectorWithConfigAsync(string botId, string appId, string? variableValue = null, string? bearerToken = null, string? urlOverride = null, CancellationToken ct = default);
    BotConnectorBinding? AddCustomUrlConnector(string botId, string name, string url);
    Task<BotConnectorBinding?> AddCustomUrlConnectorAsync(string botId, string name, string url, string transport = "http", string? bearerToken = null, CancellationToken ct = default);
    Task<BotConnectorBinding?> ConfigureConnectorAsync(string botId, string connectorId, string? url, string transport, string? variableValue, string? bearerToken, bool clearToken = false, CancellationToken ct = default);
    Task<BotMcpOAuthResult> SignInConnectorOAuthAsync(string botId, string connectorId, string? urlOverride = null, CancellationToken ct = default);
    void SetConnectorEnabled(string botId, string connectorId, bool enabled);
    void RemoveConnector(string botId, string connectorId);
    Task<IReadOnlyList<AcpMcpServerConfig>> BuildAcpMcpServersAsync(string botId, CancellationToken ct = default);

    BotDefinition ImportBot(BotSharePayload payload, string hostDeviceKey = "local");

    /// <summary>
    /// Changes the bot's schedules in one saved step. <paramref name="mutate"/> returns false when it changed nothing.
    /// Raises <see cref="BotChangeKind.Schedules"/> without rewriting the bot's home files.
    /// </summary>
    bool MutateSchedules(string botId, Func<List<BotSchedule>, bool> mutate);
    BotDefinition? FindBotByChatId(string chatId);
    /// <summary>
    /// Makes sure the chat is open as an item of the bot's backing project without switching to it, so a scheduled run
    /// can be delivered while the owner works elsewhere. Returns the backing item, or null when the chat is unknown.
    /// </summary>
    ProjectItem? EnsureChatOpenInBackground(string botId, string chatId);

    BotWorkItem? AddWorkItem(
        string botId,
        string title,
        BotWorkItemStatus status = BotWorkItemStatus.Planned,
        string? question = null,
        IReadOnlyList<string>? options = null,
        string? chatId = null,
        string? meta = null,
        DateTimeOffset? startAt = null,
        DateTimeOffset? dueAt = null,
        bool isAllDay = false,
        BotWorkItemPriority priority = BotWorkItemPriority.Normal,
        int? progress = null,
        IReadOnlyList<string>? dependsOn = null);
    BotWorkItem? UpdateWorkItem(
        string botId,
        string itemId,
        string? title = null,
        BotWorkItemStatus? status = null,
        string? question = null,
        bool updateQuestion = false,
        IReadOnlyList<string>? options = null,
        bool updateOptions = false,
        string? meta = null,
        bool updateMeta = false,
        DateTimeOffset? startAt = null,
        bool updateStartAt = false,
        DateTimeOffset? dueAt = null,
        bool updateDueAt = false,
        bool? isAllDay = null,
        BotWorkItemPriority? priority = null,
        int? progress = null,
        bool updateProgress = false,
        IReadOnlyList<string>? dependsOn = null,
        bool updateDependsOn = false);
    BotWorkItem? SetWorkItemStatus(string botId, string itemId, BotWorkItemStatus status, string? meta = null, bool updateMeta = false);
    bool DeleteWorkItem(string botId, string itemId);
    void ResolveWorkItem(string botId, string itemId, string? chosenOption = null);

    /// <summary>Opens a file from a bot's home directory as a tab inside that bot's center dock.</summary>
    ProjectItem? OpenFile(string botId, string filePath);
    /// <summary>Opens a file inside a bot's center dock and navigates to a 1-based line (and optional column).</summary>
    ProjectItem? OpenFile(string botId, string filePath, int? line, int? column = null) => OpenFile(botId, filePath);
    /// <summary>Opens a file inside a bot's center dock, navigates to a 1-based line/column, and selects <paramref name="length"/> characters.</summary>
    ProjectItem? OpenFile(string botId, string filePath, int? line, int? column, int? length) => OpenFile(botId, filePath, line, column);
    /// <summary>Opens a local HTML file or allowlisted preview URL in a built-in WebView tab inside that bot's dock.</summary>
    ProjectItem? OpenWebPreview(string botId, string urlOrHtmlPath) => null;

    /// <summary>Returns the synthetic backing <see cref="Project"/> used to host a bot's tabs in <c>WorkspaceViewModel</c>.</summary>
    Project GetBackingProject(BotDefinition bot);
    BotDefinition? FindBotByBackingProjectId(string projectId);
    ProjectItem? FindItem(string itemId);
    BotDefinition? FindItemOwner(string itemId);
    void ActivateBackingItem(string botId, string itemId);
    void CloseBackingItem(string botId, string itemId);
    void SetDockLayout(string botId, string? layout);

    string GetHomePath(BotDefinition bot);
    int TotalNeedsAttentionCount();
    bool HasWorkingBots();
}
