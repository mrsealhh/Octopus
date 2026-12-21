using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Bots.Calendar;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.App.Composition;
using Octopus.App.Platform;
using Octopus.App.Sidebar;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.App.Bots.Live;

/// <summary>
/// Live bridge connecting <see cref="IBotService"/> (<see cref="BotService"/>), <see cref="BotHomeManager"/>,
/// <see cref="IBotStore"/>, and optional <see cref="IBotGroupService"/> to AwAUI Bot workspace, detail, group,
/// and calendar views. Enforces #391 (closed chats are never passively reopened) and #394 (deleting a bot clears
/// its disk manifest mirror and flushes persistence so it cannot resurrect on restart).
/// </summary>
public sealed partial class AwBotRuntimeBridge : ObservableObject, IDisposable
{
    private readonly IBotService _bots;
    private readonly IBotStore _botStore;
    private readonly IBotGroupService? _groups;
    private readonly AwSidebarState? _sidebarState;
    private readonly AwUiDispatcher? _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly BotChannelRuntime? _channelRuntime;
    private readonly ISecretStore? _secretStore;
    private readonly BotScheduler? _scheduler;
    private readonly BotScheduleMcpServer? _botScheduleMcp;
    private BotScheduleMcpServer? _resolvedBotScheduleMcp;
    private BotScheduleMcpServer? _ownedBotScheduleMcp;
    private bool _botScheduleMcpStarted;
    private readonly Lock _gate = new();
    private bool _disposed;

    public AwBotRuntimeBridge(
        IBotService bots,
        IBotStore botStore,
        IBotGroupService? groups = null,
        AwSidebarState? sidebarState = null,
        AwUiDispatcher? dispatcher = null,
        TimeProvider? timeProvider = null,
        BotChannelRuntime? channelRuntime = null,
        ISecretStore? secretStore = null,
        BotScheduler? scheduler = null,
        BotScheduleMcpServer? botScheduleMcp = null)
    {
        _bots = bots ?? throw new ArgumentNullException(nameof(bots));
        _botStore = botStore ?? throw new ArgumentNullException(nameof(botStore));
        _groups = groups;
        _sidebarState = sidebarState;
        _dispatcher = dispatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _channelRuntime = channelRuntime;
        _secretStore = secretStore;
        _scheduler = scheduler;
        _botScheduleMcp = botScheduleMcp;

        _bots.Changed += OnBotServiceChanged;
        _groups?.Changed += OnBotGroupServiceChanged;
        _channelRuntime?.StatusChanged += OnChannelRuntimeStatusChanged;

        SyncSnapshots();
    }

    public IBotService BotService => _bots;

    public BotHomeManager Home => _bots.Home;

    public IBotStore BotStore => _botStore;

    public IBotGroupService? GroupService => _groups ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<IBotGroupService>() : null);

    public BotChannelRuntime? ChannelRuntime => _channelRuntime ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<BotChannelRuntime>() : null);

    public ISecretStore? SecretStore => _secretStore ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<ISecretStore>() : null);

    public BotScheduler? Scheduler => _scheduler ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<BotScheduler>() : null);

    public BotScheduleMcpServer? BotScheduleMcp =>
        _botScheduleMcp
        ?? _resolvedBotScheduleMcp
        ?? _ownedBotScheduleMcp
        ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<BotScheduleMcpServer>() : null);

    [ObservableProperty]
    public partial IReadOnlyList<BotDefinition> Bots { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwBotGroupEntry> Groups { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<AwBotChannelEntry> Channels { get; private set; } = [];

    [ObservableProperty]
    public partial bool IsBotMode { get; private set; }

    [ObservableProperty]
    public partial string ActiveMode { get; private set; } = "bot";

    [ObservableProperty]
    public partial string? SelectedBotId { get; private set; }

    [ObservableProperty]
    public partial string? SelectedChatId { get; private set; }

    [ObservableProperty]
    public partial string? SelectedGroupId { get; private set; }

    [ObservableProperty]
    public partial BotCalendarSnapshot? CalendarSnapshot { get; private set; }

    public BotDefinition? SelectedBot =>
        Bots.FirstOrDefault(b => string.Equals(b.Id, SelectedBotId, StringComparison.Ordinal))
        ?? _bots.CurrentBot
        ?? Bots.FirstOrDefault();

    public AwBotGroupEntry? SelectedGroup =>
        Groups.FirstOrDefault(g => string.Equals(g.Id, SelectedGroupId, StringComparison.Ordinal))
        ?? Groups.FirstOrDefault();

    public event EventHandler? Changed;

    /// <summary>Loads persisted bots and bot groups from disk and projects live view snapshots.</summary>
    public void Load()
    {
        ThrowIfDisposed();
        _bots.Load();
        _groups?.Load();
        if (_botScheduleMcp is not null || (_bots.Bots.Count > 0 && (BotScheduleMcp is not null || Scheduler is not null)))
        {
            EnsureBotScheduleMcpStarted();
        }

        SyncSnapshots();
    }

    /// <summary>
    /// Resolves (or lazily creates) and starts the local <see cref="BotScheduleMcpServer"/> so desktop Bot ACP
    /// sessions can invoke <c>octopus-bot</c> schedule, calendar, work-item, and channel tools. Guarded against
    /// headless/test socket conflicts so it never crashes startup.
    /// </summary>
    public bool EnsureBotScheduleMcpStarted()
    {
        BotScheduleMcpServer? server;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            server = _botScheduleMcp
                ?? _resolvedBotScheduleMcp
                ?? _ownedBotScheduleMcp
                ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<BotScheduleMcpServer>() : null);

            if (server is null && AwAppHost.IsInitialized)
            {
                server = AwAppHost.TryGet<BotScheduleMcpServer>();
                _resolvedBotScheduleMcp = server;
            }

            if (server is null && Scheduler is { } scheduler)
            {
                _ownedBotScheduleMcp = new BotScheduleMcpServer(
                    _bots,
                    scheduler,
                    _timeProvider,
                    () => ChannelRuntime);
                server = _ownedBotScheduleMcp;
            }

            if (server is null)
            {
                return false;
            }

            if (_botScheduleMcpStarted)
            {
                return true;
            }
        }

        try
        {
            var started = server.Start();
            if (started)
            {
                lock (_gate)
                {
                    if (!_disposed)
                    {
                        _botScheduleMcpStarted = true;
                    }
                }
            }

            return started;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    /// <summary>
    /// Builds the <c>octopus-bot</c> <see cref="AcpMcpServerConfig"/> for a Bot session (matching
    /// <c>HeadlessAcpConversation.cs</c>). Accepts either a <paramref name="botId"/> with an optional
    /// <paramref name="chatId"/>, or a chat id passed directly as the first argument.
    /// </summary>
    public AcpMcpServerConfig? BuildBotScheduleMcpConfig(string botId, string? chatId = null)
    {
        if (_disposed || (string.IsNullOrWhiteSpace(botId) && string.IsNullOrWhiteSpace(chatId)))
        {
            return null;
        }

        if (!EnsureBotScheduleMcpStarted() || BotScheduleMcp is not { } server)
        {
            return null;
        }

        var resolvedChatId = ResolveBotScheduleChatId(botId, chatId);
        if (string.IsNullOrWhiteSpace(resolvedChatId))
        {
            return null;
        }

        try
        {
            return server.BuildAcpServerConfig(resolvedChatId);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the extra session-scoped MCP server list (including <c>octopus-bot</c>) to pass into
    /// <see cref="Octopus.App.AgentGui.Live.AwAcpSessionController.ExtraMcpServersProvider"/>.
    /// </summary>
    public IReadOnlyList<AcpMcpServerConfig> BuildBotExtraMcpServers(string botId, string? chatId = null) =>
        BuildBotScheduleMcpConfig(botId, chatId) is { } config ? [config] : [];

    private string? ResolveBotScheduleChatId(string botId, string? chatId)
    {
        if (!string.IsNullOrWhiteSpace(chatId))
        {
            return chatId.Trim();
        }

        var candidate = botId.Trim();
        if (_bots.FindBotByChatId(candidate) is not null)
        {
            return candidate;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, candidate, StringComparison.Ordinal));
        if (bot is null)
        {
            return null;
        }

        var active = !string.IsNullOrWhiteSpace(bot.ActiveChatId)
            ? bot.Chats.FirstOrDefault(c =>
                string.Equals(c.Id, bot.ActiveChatId, StringComparison.Ordinal)
                && c.Status != BotChatStatus.Closed
                && (c.IsOpen || c.Kind == BotChatKind.GroupMember))
            : null;
        if (active is not null)
        {
            return active.Id;
        }

        var firstEligible = bot.Chats.FirstOrDefault(static c =>
            c.Status != BotChatStatus.Closed
            && (c.IsOpen || c.Kind == BotChatKind.GroupMember));
        return firstEligible?.Id;
    }

    /// <summary>
    /// Refreshes UI projections from the underlying services without mutating chat open state (#391).
    /// Closed chats stay closed across passive refreshes and remounts.
    /// </summary>
    public void PassiveSync()
    {
        if (_disposed)
        {
            return;
        }

        SyncSnapshots();
    }

    public void SetBotMode(bool enabled)
    {
        ThrowIfDisposed();
        _bots.SetBotMode(enabled);
        SyncSnapshots();
    }

    public BotDefinition CreateBot(NewBotRequest request)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var created = _bots.CreateBot(request);
        _botStore.Flush();
        SyncSnapshots();
        return created;
    }

    public void SelectBot(string botId)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        _bots.SelectBot(botId);
        SyncSnapshots();
    }

    public void RenameBot(string botId, string name)
    {
        ThrowIfDisposed();
        _bots.RenameBot(botId, name);
        _botStore.Flush();
        SyncSnapshots();
    }

    public void SetBotPaused(string botId, bool paused)
    {
        ThrowIfDisposed();
        _bots.SetBotPaused(botId, paused);
        _botStore.Flush();
        SyncSnapshots();
    }

    public void UpdateBotSettings(string botId, Action<BotDefinition> mutate, bool modelExplicit = false)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentNullException.ThrowIfNull(mutate);
        _bots.UpdateBotSettings(botId, mutate, modelExplicit);
        _botStore.Flush();
        SyncSnapshots();
    }

    public void SetBotAppearance(string botId, string color, string? icon, string? image)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        _bots.SetBotAppearance(botId, color, icon, image);
        _botStore.Flush();
        SyncSnapshots();
    }

    public IReadOnlyList<AwBotAuthorizedRoot> GetAuthorizedRoots(string botId)
    {
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null)
        {
            return [];
        }

        var isRemote = AwBotUiHelpers.IsRemote(bot);
        var defaultScope = AwBotUiHelpers.FormatHostLabel(bot.HostDeviceKey);
        var filePath = GetAuthorizedRootsFilePath(bot);
        if (File.Exists(filePath))
        {
            try
            {
                var raw = File.ReadAllText(filePath, Encoding.UTF8);
                if (JsonNode.Parse(raw) is JsonArray arr)
                {
                    var loaded = new List<AwBotAuthorizedRoot>(arr.Count);
                    foreach (var node in arr)
                    {
                        if (node is not JsonObject obj)
                        {
                            continue;
                        }

                        var path = obj["path"]?.GetValue<string>()?.Trim();
                        if (string.IsNullOrWhiteSpace(path))
                        {
                            continue;
                        }

                        var scope = obj["scope"]?.GetValue<string>() is { Length: > 0 } sc ? sc : defaultScope;
                        var readOnly = obj["readOnly"]?.GetValue<bool>() ?? false;
                        var exists = !isRemote && Directory.Exists(path);
                        loaded.Add(new AwBotAuthorizedRoot(path, scope, readOnly, exists));
                    }

                    if (loaded.Count > 0)
                    {
                        return loaded;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        if (string.IsNullOrWhiteSpace(bot.WorkingDirectory))
        {
            return [];
        }

        var primary = bot.WorkingDirectory.Trim();
        var primaryReadOnly = string.Equals(bot.PermissionMode, "read_only", StringComparison.OrdinalIgnoreCase);
        return [new AwBotAuthorizedRoot(primary, defaultScope, primaryReadOnly, !isRemote && Directory.Exists(primary))];
    }

    public void SaveAuthorizedRoots(string botId, IReadOnlyList<AwBotAuthorizedRoot> roots)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentNullException.ThrowIfNull(roots);

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null)
        {
            return;
        }

        var normalized = roots
            .Where(r => !string.IsNullOrWhiteSpace(r.Path))
            .GroupBy(r => r.Path.Trim(), StringComparer.Ordinal)
            .Select(g => g.First() with { Path = g.Key })
            .ToList();

        var primary = normalized.FirstOrDefault();
        var primaryPath = primary?.Path;

        _bots.UpdateBotSettings(botId, target =>
        {
            target.WorkingDirectory = primaryPath;
            if (primary is { ReadOnly: true })
            {
                target.PermissionMode = "read_only";
            }
            else if (primary is not null && string.Equals(target.PermissionMode, "read_only", StringComparison.OrdinalIgnoreCase))
            {
                target.PermissionMode = "same_as_chat";
            }
        });

        try
        {
            var filePath = GetAuthorizedRootsFilePath(bot);
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (normalized.Count == 0)
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
            else
            {
                var arr = new JsonArray();
                foreach (var root in normalized)
                {
                    var obj = new JsonObject
                    {
                        ["path"] = root.Path,
                        ["scope"] = root.Scope,
                        ["readOnly"] = root.ReadOnly,
                    };
                    arr.Add((JsonNode)obj);
                }

                File.WriteAllText(filePath, arr.ToJsonString(), Encoding.UTF8);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        _botStore.Flush();
        SyncSnapshots();
    }

    /// <summary>
    /// Permanently deletes <paramref name="botId"/> from the registry, removes its disk <c>bot.json</c> manifest
    /// mirror (#394), and flushes <see cref="IBotStore"/> so restarts cannot resurrect it. When
    /// <paramref name="deleteHomeDirectory"/> is true, removes the bot's entire home folder on disk as well.
    /// </summary>
    public bool DeleteBot(string botId, bool deleteHomeDirectory = false)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(botId))
        {
            return false;
        }

        var existing = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (existing is null)
        {
            return false;
        }

        var homePath = _bots.GetHomePath(existing);
        _bots.DeleteBot(botId);

        // Enforce #394 disk cleanup: ensure the Octopus-owned bot.json mirror is gone and registry is flushed.
        _bots.Home.DeleteManifest(existing);
        if (deleteHomeDirectory && Directory.Exists(homePath))
        {
            try
            {
                Directory.Delete(homePath, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Best-effort home cleanup; manifest deletion and registry removal already prevent resurrection.
            }
        }

        _botStore.Flush();
        SyncSnapshots();
        return true;
    }

    /// <summary>
    /// Checks whether a bot home folder on disk would be eligible for orphan recovery (#394):
    /// recovery is allowed ONLY when the registry file (<c>bots.json</c>) itself is missing AND <c>bot.json</c> exists.
    /// </summary>
    public bool CanRecoverOrphanFromDisk(string registryFilePath, BotDefinition bot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryFilePath);
        ArgumentNullException.ThrowIfNull(bot);
        if (File.Exists(registryFilePath))
        {
            return false;
        }

        return File.Exists(_bots.Home.GetManifestPath(bot));
    }

    public BotChat? CreateChat(string botId, string? agentId = null, string? title = null, bool activate = true)
    {
        ThrowIfDisposed();
        var chat = _bots.CreateChat(botId, agentId, title, activate);
        _botStore.Flush();
        SyncSnapshots();
        return chat;
    }

    /// <summary>Explicitly closes a bot chat (#391) and flushes persistence so passive operations cannot reopen it.</summary>
    public void CloseChat(string botId, string chatId)
    {
        ThrowIfDisposed();
        _bots.CloseChat(botId, chatId);
        _botStore.Flush();
        SyncSnapshots();
    }

    /// <summary>Explicit user-initiated reopen of a previously closed bot chat (#391).</summary>
    public void OpenChatExplicitly(string botId, string chatId)
    {
        ThrowIfDisposed();
        _bots.OpenChat(botId, chatId);
        _botStore.Flush();
        SyncSnapshots();
    }

    /// <summary>
    /// Passive attach path used by reconnecting views or dock remounts (#391).
    /// Returns <see langword="false"/> without mutating state whenever the chat is closed, ensuring passive attach
    /// never resurrects a user-closed chat.
    /// </summary>
    public bool TryPassiveAttachChat(string botId, string chatId, out ProjectItem? backingItem)
    {
        backingItem = null;
        if (_disposed || string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(chatId))
        {
            return false;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        var chat = bot?.Chats.FirstOrDefault(c => string.Equals(c.Id, chatId, StringComparison.Ordinal));
        if (bot is null || chat is null || !chat.IsOpen || chat.Status == BotChatStatus.Closed)
        {
            return false;
        }

        backingItem = _bots.FindItem(chatId)
            ?? _bots.GetBackingProject(bot).Items.FirstOrDefault(i => string.Equals(i.Id, chatId, StringComparison.Ordinal));
        return backingItem is not null;
    }

    public BotGroupDefinition? CreateGroup(CreateBotGroupRequest request)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var groups = GroupService;
        if (groups is null)
        {
            return null;
        }

        var created = groups.CreateGroup(request);
        SyncSnapshots();
        return created;
    }

    public async Task<BotGroupDefinition?> UpdateGroupAsync(UpdateBotGroupRequest request, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);
        var groups = GroupService;
        if (groups is null)
        {
            return null;
        }

        var updated = await groups.UpdateGroupAsync(request, cancellationToken).ConfigureAwait(false);
        SyncSnapshots();
        return updated;
    }

    public async Task<BotGroupThread?> CreateGroupThreadAsync(string groupId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        var groups = GroupService;
        if (groups is null)
        {
            return null;
        }

        var thread = await groups.CreateThreadAsync(groupId, cancellationToken).ConfigureAwait(false);
        SyncSnapshots();
        return thread;
    }

    public async Task DeleteGroupThreadAsync(string groupId, string threadId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        var groups = GroupService;
        if (groups is null)
        {
            return;
        }

        await groups.DeleteThreadAsync(groupId, threadId, cancellationToken).ConfigureAwait(false);
        SyncSnapshots();
    }

    public async Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var groups = GroupService;
        if (groups is null)
        {
            return;
        }

        await groups.DeleteGroupAsync(groupId, cancellationToken).ConfigureAwait(false);
        SyncSnapshots();
    }

    public void SelectGroup(string groupId, string? threadId = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        _bots.SelectGroup(groupId, threadId);
        GroupService?.SelectGroup(groupId, threadId);
        SyncSnapshots();
    }

    public void OpenCalendar(string? botId = null)
    {
        ThrowIfDisposed();
        _bots.OpenCalendar(botId);
        SyncSnapshots();
    }

    public void CloseCalendar()
    {
        ThrowIfDisposed();
        _bots.CloseCalendar();
        SyncSnapshots();
    }

    public BotWorkItem? AddWorkItem(
        string botId,
        string title,
        BotWorkItemStatus status = BotWorkItemStatus.Planned,
        DateTimeOffset? startAt = null,
        DateTimeOffset? dueAt = null,
        bool isAllDay = false,
        BotWorkItemPriority priority = BotWorkItemPriority.Normal,
        int? progress = null,
        string? question = null,
        IReadOnlyList<string>? options = null,
        string? chatId = null,
        string? meta = null)
    {
        ThrowIfDisposed();
        var item = _bots.AddWorkItem(
            botId,
            title,
            status: status,
            question: question,
            options: options,
            chatId: chatId,
            meta: meta,
            startAt: startAt,
            dueAt: dueAt,
            isAllDay: isAllDay,
            priority: priority,
            progress: progress);
        _botStore.Flush();
        SyncSnapshots();
        return item;
    }

    public BotWorkItem? UpdateWorkItem(
        string botId,
        string itemId,
        string? title = null,
        BotWorkItemStatus? status = null,
        string? question = null,
        bool updateQuestion = false,
        DateTimeOffset? startAt = null,
        bool updateStartAt = false,
        DateTimeOffset? dueAt = null,
        bool updateDueAt = false,
        bool? isAllDay = null,
        BotWorkItemPriority? priority = null,
        int? progress = null,
        bool updateProgress = false)
    {
        ThrowIfDisposed();
        var updated = _bots.UpdateWorkItem(
            botId,
            itemId,
            title: title,
            status: status,
            question: question,
            updateQuestion: updateQuestion,
            startAt: startAt,
            updateStartAt: updateStartAt,
            dueAt: dueAt,
            updateDueAt: updateDueAt,
            isAllDay: isAllDay,
            priority: priority,
            progress: progress,
            updateProgress: updateProgress);
        if (updated is not null)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return updated;
    }

    public BotWorkItem? SetWorkItemStatus(string botId, string itemId, BotWorkItemStatus status)
    {
        ThrowIfDisposed();
        var updated = _bots.SetWorkItemStatus(botId, itemId, status);
        _botStore.Flush();
        SyncSnapshots();
        return updated;
    }

    public bool DeleteWorkItem(string botId, string itemId)
    {
        ThrowIfDisposed();
        var removed = _bots.DeleteWorkItem(botId, itemId);
        if (removed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return removed;
    }

    /// <summary>Adds or updates a <see cref="BotSchedule"/> on <paramref name="botId"/> and refreshes calendar projections.</summary>
    public bool UpsertSchedule(string botId, BotSchedule schedule)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentNullException.ThrowIfNull(schedule);

        var changed = _bots.MutateSchedules(botId, schedules =>
        {
            var idx = schedules.FindIndex(s => string.Equals(s.Id, schedule.Id, StringComparison.Ordinal));
            if (idx >= 0)
            {
                schedules[idx] = schedule;
            }
            else
            {
                schedules.Add(schedule);
            }

            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    public bool SetScheduleEnabled(string botId, string scheduleId, bool enabled)
    {
        ThrowIfDisposed();
        var changed = _bots.MutateSchedules(botId, schedules =>
        {
            var target = schedules.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal));
            if (target is null || target.Enabled == enabled)
            {
                return false;
            }

            target.Enabled = enabled;
            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    public BotSchedule CreateSchedule(
        string botId,
        string prompt,
        string? cron,
        DateTimeOffset? runAt,
        string? title = null,
        string? deliverToChannel = null,
        string? workItemId = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);

        BotSchedule created;
        if (Scheduler is { } scheduler)
        {
            created = scheduler.Create(
                botId,
                prompt,
                cron,
                runAt,
                title: title,
                createdBy: "user",
                deliverToChannel: deliverToChannel,
                workItemId: workItemId);
            _botStore.Flush();
            SyncSnapshots();
            return created;
        }

        var now = _timeProvider.GetUtcNow();
        var hasCron = !string.IsNullOrWhiteSpace(cron);
        if (hasCron && !CronExpression.TryParse(cron, out _))
        {
            throw new ArgumentException($"'{cron}' is not a valid 5-field cron expression.");
        }

        created = new BotSchedule
        {
            Kind = BotScheduleKinds.Custom,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Prompt = prompt.Trim(),
            Cron = hasCron ? cron!.Trim() : null,
            RunAt = hasCron ? null : runAt,
            DeliverToChannel = string.IsNullOrWhiteSpace(deliverToChannel) ? null : deliverToChannel.Trim(),
            WorkItemId = string.IsNullOrWhiteSpace(workItemId) ? null : workItemId.Trim(),
            CreatedBy = "user",
            CreatedAt = now,
            Enabled = true,
        };
        created.NextRunAt = BotScheduler.ComputeNext(created, now, _timeProvider.LocalTimeZone);
        UpsertSchedule(botId, created);
        return created;
    }

    public BotSchedule UpdateSchedule(
        string botId,
        string scheduleId,
        string? title,
        string prompt,
        string? cron,
        DateTimeOffset? runAt,
        bool enabled,
        string? deliverToChannel = null)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scheduleId);

        if (Scheduler is { } scheduler)
        {
            var hasCron = !string.IsNullOrWhiteSpace(cron);
            var updated = scheduler.Update(
                botId,
                scheduleId,
                title: title,
                updateTitle: true,
                prompt: prompt,
                cron: hasCron ? cron!.Trim() : null,
                updateCron: true,
                runAt: hasCron ? null : runAt,
                updateRunAt: true,
                enabled: enabled,
                deliverToChannel: deliverToChannel,
                updateDeliverToChannel: deliverToChannel is not null);
            _botStore.Flush();
            SyncSnapshots();
            return updated;
        }

        var now = _timeProvider.GetUtcNow();
        BotSchedule? result = null;
        var changed = _bots.MutateSchedules(botId, list =>
        {
            var target = list.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal));
            if (target is null)
            {
                return false;
            }

            target.Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
            target.Prompt = prompt.Trim();
            var hasCron = !string.IsNullOrWhiteSpace(cron);
            target.Cron = hasCron ? cron!.Trim() : null;
            target.RunAt = hasCron ? null : runAt;
            target.Enabled = enabled;
            if (deliverToChannel is not null)
            {
                target.DeliverToChannel = string.IsNullOrWhiteSpace(deliverToChannel) ? null : deliverToChannel.Trim();
            }

            target.NextRunAt = enabled ? BotScheduler.ComputeNext(target, now, _timeProvider.LocalTimeZone) : null;
            result = target;
            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return result ?? throw new ArgumentException($"Schedule '{scheduleId}' not found.");
    }

    public async Task<bool> RunScheduleNowAsync(string botId, string scheduleId)
    {
        ThrowIfDisposed();
        if (Scheduler is { } scheduler)
        {
            var ok = await scheduler.RunNowAsync(botId, scheduleId).ConfigureAwait(false);
            _botStore.Flush();
            SyncSnapshots();
            return ok;
        }

        var now = _timeProvider.GetUtcNow();
        var ran = _bots.MutateSchedules(botId, list =>
        {
            var target = list.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal));
            if (target is null)
            {
                return false;
            }

            target.LastRunAt = now;
            target.LastRunStatus = BotScheduleRunStatus.Sent;
            target.LastRunError = null;
            target.RunCount++;
            target.RecentRuns.Add(new BotScheduleRunRecord
            {
                ScheduledAt = now,
                ExecutedAt = now,
                Status = BotScheduleRunStatus.Sent,
            });
            if (target.RecentRuns.Count > BotScheduler.MaxRecentRuns)
            {
                target.RecentRuns.RemoveRange(0, target.RecentRuns.Count - BotScheduler.MaxRecentRuns);
            }

            return true;
        });

        if (ran)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return ran;
    }

    public bool RemoveSchedule(string botId, string scheduleId)
    {
        ThrowIfDisposed();
        var changed = Scheduler is { } scheduler
            ? scheduler.Delete(botId, scheduleId)
            : _bots.MutateSchedules(botId, schedules =>
                schedules.RemoveAll(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal)) > 0);

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    // ---------------------------------------------------------------- Channels runtime & ISecretStore

    public BotChannelBinding? FindChannelBinding(string? botId, string? bindingId)
    {
        if (string.IsNullOrWhiteSpace(bindingId))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(botId))
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
            return bot?.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
        }

        foreach (var bot in _bots.Bots)
        {
            var match = bot.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    public async Task<AwChannelVerifyResult> VerifyChannelCredentialsAsync(
        string providerId,
        IReadOnlyDictionary<string, string> credentials,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var runtime = ChannelRuntime;
        if (runtime is null)
        {
            return new AwChannelVerifyResult(Ok: true);
        }

        try
        {
            var payload = new JsonObject();
            foreach (var (key, value) in credentials)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    payload[key] = value.Trim();
                }
            }

            var res = await runtime.VerifyCredentialsAsync(providerId, payload, cancellationToken).ConfigureAwait(false);
            var ok = res["ok"]?.GetValue<bool>() ?? false;
            var accountObj = res["account"] as JsonObject;
            var accountId = accountObj?["handle"]?.GetValue<string>()
                ?? accountObj?["id"]?.GetValue<string>()
                ?? res["accountId"]?.GetValue<string>();
            var displayName = accountObj?["name"]?.GetValue<string>()
                ?? res["displayName"]?.GetValue<string>();
            var error = res["error"]?.GetValue<string>();
            return new AwChannelVerifyResult(ok, accountId, displayName, error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AwChannelVerifyResult(Ok: false, Error: ex.Message);
        }
    }

    public async Task<AwChannelQrSession> StartChannelQrLoginAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var runtime = ChannelRuntime;
        if (runtime is null)
        {
            return new AwChannelQrSession(string.Empty, string.Empty, 0, "Channel runtime is unavailable.");
        }

        try
        {
            var res = await runtime.StartQrLoginAsync(providerId, cancellationToken).ConfigureAwait(false);
            var sessionId = res["sessionId"]?.GetValue<string>() ?? string.Empty;
            var qrUrl = res["qrUrl"]?.GetValue<string>() ?? res["qrText"]?.GetValue<string>() ?? string.Empty;
            var expiresIn = res["expiresInSec"]?.GetValue<int>() ?? 180;
            var error = res["error"]?.GetValue<string>();
            return new AwChannelQrSession(sessionId, qrUrl, expiresIn, error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AwChannelQrSession(string.Empty, string.Empty, 0, ex.Message);
        }
    }

    public async Task<AwChannelQrPollResult> PollChannelQrLoginAsync(
        string providerId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var runtime = ChannelRuntime;
        if (runtime is null)
        {
            return new AwChannelQrPollResult("failed", Message: "Channel runtime is unavailable.");
        }

        try
        {
            var poll = await runtime.PollQrLoginAsync(providerId, sessionId, cancellationToken).ConfigureAwait(false);
            var state = (poll["state"]?.GetValue<string>() ?? "waiting").ToLowerInvariant();
            var message = poll["message"]?.GetValue<string>();
            var creds = new Dictionary<string, string>(StringComparer.Ordinal);
            if (poll["credentials"] is JsonObject credsObj)
            {
                foreach (var (k, v) in credsObj)
                {
                    if (v is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    {
                        creds[k] = s;
                    }
                }
            }

            var token = poll["token"]?.GetValue<string>() ?? poll["botToken"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(token) && !creds.ContainsKey("token"))
            {
                creds["token"] = token;
            }

            string? accountId;
            string? displayName = null;
            if (poll["account"] is JsonObject accObj)
            {
                accountId = accObj["handle"]?.GetValue<string>() ?? accObj["id"]?.GetValue<string>();
                displayName = accObj["name"]?.GetValue<string>();
            }
            else
            {
                accountId = poll["accountId"]?.GetValue<string>();
            }

            ChannelIdentity? owner = null;
            if (poll["owner"] is JsonObject ownerObj && ownerObj["id"]?.GetValue<string>() is { Length: > 0 } ownerId)
            {
                owner = new ChannelIdentity
                {
                    Id = ownerId.Trim(),
                    Name = ownerObj["name"]?.GetValue<string>() ?? ownerId.Trim(),
                };
            }

            return new AwChannelQrPollResult(state, accountId, displayName, message, creds, owner);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new AwChannelQrPollResult("failed", Message: ex.Message);
        }
    }

    public async Task<AwCreatedChannelResult> CreateChannelAsync(
        string botId,
        string providerId,
        string displayName,
        string streamMode,
        string groupPolicy,
        string permissionMode,
        IReadOnlyDictionary<string, string> credentials,
        string? accountId = null,
        ChannelIdentity? owner = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);

        var runtime = ChannelRuntime;
        var provider = runtime?.FindProvider(providerId);
        var resolvedProviderId = provider?.ProviderId ?? providerId.Trim();
        var binding = new BotChannelBinding
        {
            ProviderId = resolvedProviderId,
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? provider?.Title ?? AwBotUiHelpers.FormatChannelPlatformTitle(providerId)
                : displayName.Trim(),
            AccountId = string.IsNullOrWhiteSpace(accountId) ? null : accountId.Trim(),
            Enabled = true,
            Permission = ChannelPermissions.Normalize(permissionMode),
            Access = new ChannelAccess
            {
                GroupPolicy = ChannelGroupPolicies.Normalize(groupPolicy),
            },
            Delivery = new ChannelDelivery
            {
                StreamMode = ChannelStreamModes.Normalize(streamMode),
            },
        };

        if (owner is { Id.Length: > 0 })
        {
            binding.Access.Owners.Add(owner);
        }

        var cleanedSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in credentials)
        {
            if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
            {
                cleanedSecrets[k.Trim()] = v.Trim();
            }
        }

        if (cleanedSecrets.Count > 0)
        {
            if (runtime is not null)
            {
                await runtime.SaveCredentialsAsync(binding.Id, cleanedSecrets, cancellationToken).ConfigureAwait(false);
            }
            else if (SecretStore is { } secrets)
            {
                await JsonBotChannelStore.SaveCredentialsBundleAsync(secrets, binding.Id, cleanedSecrets, cancellationToken).ConfigureAwait(false);
            }
        }

        _bots.MutateChannels(botId, list =>
        {
            list.Add(binding);
            return true;
        });

        var pairingCode = string.Empty;
        string? pairingDeepLink = null;
        var isPaired = binding.Access.Owners.Count > 0;
        if (!isPaired)
        {
            ChannelPendingRequest? pairingReq = null;
            if (runtime is not null)
            {
                pairingReq = runtime.CreateHostPairingCode(botId, binding.Id);
            }
            else
            {
                _bots.MutateChannels(botId, list =>
                {
                    var target = list.FirstOrDefault(c => string.Equals(c.Id, binding.Id, StringComparison.Ordinal));
                    if (target is null)
                    {
                        return false;
                    }

                    pairingReq = ChannelPairingManager.CreateHostIssuedCode(target.Access, _timeProvider.GetUtcNow());
                    return true;
                });
            }

            pairingCode = pairingReq?.Code ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(pairingCode)
                && resolvedProviderId.Contains("telegram", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(binding.AccountId))
            {
                var handle = binding.AccountId.TrimStart('@');
                pairingDeepLink = $"https://t.me/{handle}?start=pair-{pairingCode.Replace("-", string.Empty, StringComparison.Ordinal)}";
            }
        }

        _botStore.Flush();

        if (runtime is not null)
        {
            _ = runtime.RestartChannelAsync(binding.Id, CancellationToken.None);
        }

        SyncSnapshots();

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        var entry = ProjectChannel(bot, binding);
        return new AwCreatedChannelResult(entry, pairingCode, pairingDeepLink, isPaired);
    }

    public async Task<bool> UpdateChannelAsync(
        string botId,
        string bindingId,
        Action<BotChannelBinding> mutate,
        bool restartRuntime = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        ArgumentNullException.ThrowIfNull(mutate);

        var changed = _bots.MutateChannels(botId, list =>
        {
            var target = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (target is null)
            {
                return false;
            }

            mutate(target);
            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            if (restartRuntime && ChannelRuntime is { } runtime)
            {
                await runtime.RestartChannelAsync(bindingId, cancellationToken).ConfigureAwait(false);
            }

            SyncSnapshots();
        }

        return changed;
    }

    public async Task ReconnectChannelAsync(string bindingId, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);
        if (ChannelRuntime is { } runtime)
        {
            await runtime.RestartChannelAsync(bindingId, cancellationToken).ConfigureAwait(false);
        }

        SyncSnapshots();
    }

    public async Task<bool> DeleteChannelAsync(
        string botId,
        string bindingId,
        string? providerId = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(botId);
        ArgumentException.ThrowIfNullOrWhiteSpace(bindingId);

        var existingProviderId = providerId ?? FindChannelBinding(botId, bindingId)?.ProviderId;
        var changed = _bots.MutateChannels(botId, list =>
            list.RemoveAll(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal)) > 0);

        if (ChannelRuntime is { } runtime)
        {
            await runtime.CleanupBindingAsync(bindingId, existingProviderId, cancellationToken).ConfigureAwait(false);
        }
        else if (SecretStore is { } secrets)
        {
            await JsonBotChannelStore.DeleteCredentialsBundleAsync(secrets, bindingId, cancellationToken).ConfigureAwait(false);
        }

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return changed;
    }

    public ChannelPendingRequest? CreateChannelPairingCode(string botId, string bindingId)
    {
        ThrowIfDisposed();
        if (ChannelRuntime is { } runtime)
        {
            var code = runtime.CreateHostPairingCode(botId, bindingId);
            _botStore.Flush();
            SyncSnapshots();
            return code;
        }

        ChannelPendingRequest? created = null;
        var changed = _bots.MutateChannels(botId, list =>
        {
            var target = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (target is null)
            {
                return false;
            }

            created = ChannelPairingManager.CreateHostIssuedCode(target.Access, _timeProvider.GetUtcNow());
            return true;
        });

        if (changed)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return created;
    }

    public bool ApproveChannelPendingRequest(string botId, string bindingId, string code, bool asOwner = false)
    {
        ThrowIfDisposed();
        var ok = ChannelRuntime is { } runtime
            ? runtime.ApprovePendingRequest(botId, bindingId, code, asOwner)
            : _bots.MutateChannels(botId, list =>
            {
                var target = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
                var req = target?.Access.PendingRequests.FirstOrDefault(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));
                if (target is null || req is null)
                {
                    return false;
                }

                target.Access.PendingRequests.Remove(req);
                if (!string.IsNullOrWhiteSpace(req.Sender.Id))
                {
                    if (asOwner || target.Access.Owners.Count == 0)
                    {
                        if (!target.Access.IsOwner(req.Sender.Id))
                        {
                            target.Access.Owners.Add(req.Sender);
                        }
                    }
                    else if (!target.Access.IsAllowed(req.Sender.Id))
                    {
                        target.Access.Allowed.Add(req.Sender);
                    }
                }

                return true;
            });

        if (ok)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return ok;
    }

    public bool RejectChannelPendingRequest(string botId, string bindingId, string code)
    {
        ThrowIfDisposed();
        var ok = ChannelRuntime is { } runtime
            ? runtime.RejectPendingRequest(botId, bindingId, code)
            : _bots.MutateChannels(botId, list =>
            {
                var target = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
                return target is not null
                    && target.Access.PendingRequests.RemoveAll(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase)) > 0;
            });

        if (ok)
        {
            _botStore.Flush();
            SyncSnapshots();
        }

        return ok;
    }

    // ---------------------------------------------------------------- Bot Share & Import via BotShareCodec

    public BotShareBundle? ExportShareBundle(string botId, bool includeMemory = false, string? setupNotes = null)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(botId))
        {
            return null;
        }

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null)
        {
            return null;
        }

        if (setupNotes is not null)
        {
            var trimmed = string.IsNullOrWhiteSpace(setupNotes) ? null : setupNotes.Trim();
            if (!string.Equals(bot.SetupNotes, trimmed, StringComparison.Ordinal))
            {
                _bots.UpdateBotSettings(bot.Id, target => target.SetupNotes = trimmed);
                _botStore.Flush();
            }
        }

        var payload = BotShareCodec.BuildPayload(bot, _bots.Home, includeMemory);
        var shareUri = BotShareCodec.Encode(payload);
        var json = JsonSerializer.Serialize(payload, OctopusJsonContext.FileTypeInfo<BotSharePayload>());
        var findings = _bots.Home.RunSecurityCheck(bot, includeMemory);
        var soulLines = _bots.Home.CountSoulLines(bot);
        var skillCount = _bots.Home.CountSkillEntries(bot);
        var scheduleCount = bot.Schedules.Count + (bot.LookAroundEnabled ? 1 : 0) + (bot.TidyUpMemoryEnabled ? 1 : 0);
        var connectorCount = payload.Connectors.Count;

        return new BotShareBundle(
            Payload: payload,
            ShareUri: shareUri,
            Json: json,
            SecurityFindings: findings,
            SoulLineCount: soulLines,
            SkillCount: skillCount,
            ScheduleCount: scheduleCount,
            ConnectorCount: connectorCount,
            HasMemory: !string.IsNullOrWhiteSpace(payload.MemoryMarkdown));
    }

    public (BotShareBundle? Bundle, string? Error) PreviewImport(string rawInputOrFilePath) =>
        DecodeShareBundle(rawInputOrFilePath);

    public static (BotShareBundle? Bundle, string? Error) DecodeShareBundle(string? rawInputOrFilePath)
    {
        if (string.IsNullOrWhiteSpace(rawInputOrFilePath))
        {
            return (null, "Share link or JSON file path is empty.");
        }

        var trimmed = rawInputOrFilePath.Trim();
        BotSharePayload? payload;
        if (trimmed.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase))
        {
            if (!BotShareCodec.TryDecodeString(trimmed, out payload, out var decodeError) || payload is null)
            {
                return (null, decodeError ?? "Invalid octopus://bot/import link.");
            }
        }
        else
        {
            var jsonText = trimmed;
            if (!trimmed.StartsWith('{') && File.Exists(trimmed))
            {
                try
                {
                    jsonText = File.ReadAllText(trimmed, Encoding.UTF8).Trim();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return (null, ex.Message);
                }
            }

            if (jsonText.StartsWith("octopus://", StringComparison.OrdinalIgnoreCase))
            {
                if (!BotShareCodec.TryDecodeString(jsonText, out payload, out var decodeError) || payload is null)
                {
                    return (null, decodeError ?? "Invalid octopus://bot/import link.");
                }
            }
            else
            {
                try
                {
                    payload = JsonSerializer.Deserialize(jsonText, OctopusJsonContext.FileTypeInfo<BotSharePayload>());
                }
                catch (JsonException ex)
                {
                    return (null, ex.Message);
                }

                if (payload is null || string.IsNullOrWhiteSpace(payload.Name))
                {
                    return (null, "Invalid Bot bundle JSON.");
                }
            }
        }

        var shareUri = BotShareCodec.Encode(payload);
        var json = JsonSerializer.Serialize(payload, OctopusJsonContext.FileTypeInfo<BotSharePayload>());
        var findings = BotShareCodec.ScanPayloadForSecrets(payload);
        var soulLines = string.IsNullOrWhiteSpace(payload.SoulMarkdown)
            ? 0
            : payload.SoulMarkdown.Split('\n').Count(static l => !string.IsNullOrWhiteSpace(l));
        var scheduleCount = (payload.LookAroundEnabled ? 1 : 0) + (payload.TidyUpMemoryEnabled ? 1 : 0);

        return (new BotShareBundle(
            Payload: payload,
            ShareUri: shareUri,
            Json: json,
            SecurityFindings: findings,
            SoulLineCount: soulLines,
            SkillCount: 0,
            ScheduleCount: scheduleCount,
            ConnectorCount: payload.Connectors.Count,
            HasMemory: !string.IsNullOrWhiteSpace(payload.MemoryMarkdown)), null);
    }

    public BotDefinition CommitImport(BotShareBundle bundle, string hostDeviceKey = "local")
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(bundle);
        var imported = _bots.ImportBot(bundle.Payload, hostDeviceKey);
        _botStore.Flush();
        SyncSnapshots();
        return imported;
    }

    /// <summary>Projects live bots, work items, and cron schedules into a <see cref="BotCalendarSnapshot"/>.</summary>
    public BotCalendarSnapshot BuildCalendarSnapshot(
        DateTimeOffset? rangeStart = null,
        DateTimeOffset? rangeEnd = null,
        string? scopeBotId = null,
        bool includeCompleted = true,
        bool includeBuiltIn = true,
        TimeZoneInfo? timeZone = null)
    {
        var now = _timeProvider.GetUtcNow();
        var query = new BotCalendarQuery(
            RangeStart: rangeStart ?? now.AddDays(-7),
            RangeEnd: rangeEnd ?? now.AddDays(30),
            TimeZone: timeZone ?? TimeZoneInfo.Local,
            ScopeBotId: scopeBotId ?? _bots.CalendarScopeBotId,
            IncludeCompleted: includeCompleted,
            IncludeBuiltIn: includeBuiltIn);

        return BotCalendarProjector.Project(_bots.Bots, query, now);
    }

    /// <summary>Exports scheduled work items and custom schedules as an RFC 5545 <c>.ics</c> string.</summary>
    public string ExportCalendarIcs(string? scopeBotId = null, TimeZoneInfo? timeZone = null) =>
        BotCalendarIcsExporter.Export(_bots.Bots, scopeBotId ?? _bots.CalendarScopeBotId, timeZone, _timeProvider.GetUtcNow());

    /// <summary>Creates a live <see cref="AwBotsWorkspaceView"/> bound directly to this bridge.</summary>
    public AwBotsWorkspaceView CreateWorkspaceView(string? initialMode = null) => new()
    {
        Bridge = this,
        InitialBots = Bots,
        InitialMode = string.IsNullOrWhiteSpace(initialMode) ? ActiveMode : initialMode,
    };

    /// <summary>Creates a live <see cref="AwBotDetailView"/> bound to the requested or currently selected bot.</summary>
    public AwBotDetailView CreateBotDetailView(
        string? botId = null,
        Action? onAddWorkItem = null,
        Action? onAddChannel = null,
        Action? onShareRequested = null,
        Action<AwBotChannelEntry>? onSelectChannel = null)
    {
        var bot = string.IsNullOrWhiteSpace(botId)
            ? SelectedBot
            : Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));

        return new AwBotDetailView
        {
            Bridge = this,
            Bot = bot,
            Channels = bot is null ? [] : ProjectChannels(bot),
            SelectedChatId = SelectedChatId,
            OnAddWorkItem = onAddWorkItem,
            OnAddChannel = onAddChannel,
            OnShareRequested = onShareRequested,
            OnSelectChannel = onSelectChannel,
        };
    }

    /// <summary>Creates a live <see cref="AwBotGroupRoomView"/> bound to the requested or active Bot Group.</summary>
    public AwBotGroupRoomView CreateGroupRoomView(string? groupId = null)
    {
        var group = string.IsNullOrWhiteSpace(groupId)
            ? SelectedGroup
            : Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));

        var members = group is null
            ? []
            : Bots.Where(b => group.MemberBotIds.Contains(b.Id, StringComparer.Ordinal)).ToList();

        return new AwBotGroupRoomView
        {
            Bridge = this,
            Group = group,
            Members = members,
            AvailableBots = Bots,
        };
    }

    /// <summary>Creates a live <see cref="AwBotCalendarView"/> backed by the real bots' work items and schedules.</summary>
    public AwBotCalendarView CreateCalendarView(Action? onCreateScheduleRequested = null) => new()
    {
        Bridge = this,
        Bots = Bots,
        OnCreateScheduleRequested = onCreateScheduleRequested,
    };

    public void Dispose()
    {
        BotScheduleMcpServer? ownedMcp;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _botScheduleMcpStarted = false;
            ownedMcp = _ownedBotScheduleMcp;
            _ownedBotScheduleMcp = null;
        }

        _bots.Changed -= OnBotServiceChanged;
        _groups?.Changed -= OnBotGroupServiceChanged;
        _channelRuntime?.StatusChanged -= OnChannelRuntimeStatusChanged;
        ownedMcp?.Dispose();
    }

    private void OnBotServiceChanged(object? sender, BotChangedEventArgs e) => DispatchSync();

    private void OnBotGroupServiceChanged(object? sender, BotGroupChangedEventArgs e) => DispatchSync();

    private void OnChannelRuntimeStatusChanged(ChannelRuntimeStatus _) => DispatchSync();

    private void DispatchSync()
    {
        if (_disposed)
        {
            return;
        }

        if (_dispatcher is not null && !_dispatcher.CheckAccess())
        {
            _dispatcher.Post(() =>
            {
                if (!_disposed)
                {
                    SyncSnapshots();
                }
            });
            return;
        }

        SyncSnapshots();
    }

    private void SyncSnapshots()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var liveBots = _bots.Bots.ToList();
            var liveGroups = ProjectGroups();
            var liveChannels = liveBots.SelectMany(ProjectChannels).ToList();
            var calendar = BuildCalendarSnapshot();

            Bots = liveBots;
            Groups = liveGroups;
            Channels = liveChannels;
            IsBotMode = _bots.IsBotMode;
            SelectedBotId = _bots.CurrentBot?.Id ?? liveBots.FirstOrDefault()?.Id;
            SelectedChatId = _bots.CurrentChat?.Id;
            SelectedGroupId = _bots.ActiveGroupId ?? _groups?.CurrentGroup?.Id ?? liveGroups.FirstOrDefault()?.Id;
            ActiveMode = _bots.IsCalendarActive
                ? "calendar"
                : !string.IsNullOrWhiteSpace(_bots.ActiveGroupId)
                    ? "group"
                    : "bot";
            CalendarSnapshot = calendar;

            if (_sidebarState is not null)
            {
                _sidebarState.BotCount = liveBots.Count;
                _sidebarState.IsBotMode = _bots.IsBotMode;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<AwBotGroupEntry> ProjectGroups()
    {
        var groups = GroupService;
        if (groups is null)
        {
            return [];
        }

        var result = new List<AwBotGroupEntry>(groups.Groups.Count);
        foreach (var g in groups.Groups)
        {
            var memberIds = g.Members.Select(static m => m.BotId).Distinct(StringComparer.Ordinal).ToList();
            var pendingApprovals = groups.GetPendingApprovals(g.Id).Count;
            result.Add(new AwBotGroupEntry(
                Id: g.Id,
                Name: g.Name,
                HostDeviceKey: string.IsNullOrWhiteSpace(g.HostDeviceKey) ? "local" : g.HostDeviceKey,
                MemberBotIds: memberIds,
                SharedDirectory: g.WorkingDirectory ?? string.Empty,
                PendingApprovals: pendingApprovals));
        }

        return result;
    }

    private List<AwBotChannelEntry> ProjectChannels(BotDefinition bot)
    {
        if (bot.Channels.Count == 0)
        {
            return [];
        }

        var entries = new List<AwBotChannelEntry>(bot.Channels.Count);
        foreach (var ch in bot.Channels)
        {
            entries.Add(ProjectChannel(bot, ch));
        }

        return entries;
    }

    private AwBotChannelEntry ProjectChannel(BotDefinition? bot, BotChannelBinding ch)
    {
        var isRemoteHost = bot is not null && !string.Equals(bot.HostDeviceKey, "local", StringComparison.Ordinal);
        var platform = ExtractPlatformName(ch.ProviderId);
        var botName = bot?.Name ?? "Bot";
        var statusText = ch.Enabled ? "Enabled" : "Disabled";
        var isConnected = ch.Enabled;
        if (ChannelRuntime is { } runtime)
        {
            var live = runtime.GetStatus(ch.Id);
            if (!string.IsNullOrWhiteSpace(live.State)
                && !string.Equals(live.State, ChannelConnectionStates.Offline, StringComparison.OrdinalIgnoreCase))
            {
                statusText = live.State;
                isConnected = string.Equals(live.State, ChannelConnectionStates.Online, StringComparison.OrdinalIgnoreCase)
                    || (ch.Enabled && string.Equals(live.State, ChannelConnectionStates.Connecting, StringComparison.OrdinalIgnoreCase));
            }
        }

        return new AwBotChannelEntry(
            Id: ch.Id,
            Platform: platform,
            DisplayName: string.IsNullOrWhiteSpace(ch.DisplayName) ? $"{platform} · {botName}" : ch.DisplayName,
            DeliveryMode: ch.Delivery.StreamMode,
            GroupPolicy: ch.Access.GroupPolicy,
            PermissionMode: ch.Permission,
            IsConnected: isConnected,
            IsRemoteHost: isRemoteHost,
            StatusText: statusText);
    }

    private string GetAuthorizedRootsFilePath(BotDefinition bot) =>
        Path.Combine(_bots.GetHomePath(bot), ".octopus-authorized-roots.json");

    private static string ExtractPlatformName(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return "channel";
        }

        var slash = providerId.LastIndexOf('/');
        return slash >= 0 && slash + 1 < providerId.Length
            ? providerId[(slash + 1)..]
            : providerId;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}
