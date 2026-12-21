using System.Runtime.ExceptionServices;
using System.Text;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.App.Preview;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Projects;
using Octopus.Runtime;
using Octopus.Storage;

namespace Octopus.App.Bots;

/// <summary>Optional localized string overrides wired by <c>Octopus.App</c>; headless hosts fall back to built-in defaults.</summary>
public static class BotServiceStrings
{
    public static Func<string> DefaultBotName { get; set; } = static () => "My Bot";
    public static Func<string, string> HomeChatSubtitle { get; set; } = static name => $"Home chat with {name}";
    public static Func<string> ConnectorConnected { get; set; } = static () => "Connected";
    public static Func<string> ConnectorAuthOAuthSignedIn { get; set; } = static () => "OAuth signed in";
    public static Action<string, int, int?, int?>? FileLineNavigationHandler { get; set; }
}

/// <summary>In-memory coordinator for Bots, persisted via <see cref="IBotStore"/> and backed by <see cref="BotHomeManager"/>.</summary>
public sealed class BotService : IBotService
{
    public const string BackingProjectPrefix = "bot:";

    private readonly IBotStore _store;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly PathComparer _paths;
    private readonly IItemActivityService? _activity;
    private readonly Func<IRuntimeSessionHost?>? _tabs;
    private readonly Dictionary<string, Project> _backingProjects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ProjectItem> _groupMemberItems = new(StringComparer.Ordinal);
    private bool _loaded;

    public BotService(
        IBotStore store,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        PathComparer paths,
        BotHomeManager home,
        IItemActivityService? activity = null,
        BotConnectorRuntime? connectorRuntime = null,
        Func<IRuntimeSessionHost?>? tabs = null)
    {
        _store = store;
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _paths = paths;
        Home = home;
        _activity = activity;
        ConnectorRuntime = connectorRuntime ?? new BotConnectorRuntime();
        _tabs = tabs;
    }

    public BotHomeManager Home { get; }
    public BotConnectorRuntime ConnectorRuntime { get; }

    public IReadOnlyList<BotDefinition> Bots
    {
        get
        {
            EnsureLoaded();
            return _store.Current.Bots;
        }
    }

    public bool IsBotMode
    {
        get
        {
            EnsureLoaded();
            return _store.Current.IsBotMode;
        }
    }

    public BotDefinition? CurrentBot
    {
        get
        {
            EnsureLoaded();
            var doc = _store.Current;
            return doc.Bots.FirstOrDefault(b => b.Id == doc.ActiveBotId) ?? doc.Bots.FirstOrDefault();
        }
    }

    public BotChat? CurrentChat
    {
        get
        {
            var bot = CurrentBot;
            if (bot is null) return null;
            return bot.Chats.FirstOrDefault(c => c.Id == bot.ActiveChatId && c.Kind != BotChatKind.GroupMember)
                ?? bot.Chats.FirstOrDefault(c => c.Id == bot.HomeChatId)
                ?? bot.Chats.FirstOrDefault(c => c.Kind != BotChatKind.GroupMember);
        }
    }

    public string? ActiveGroupId
    {
        get
        {
            EnsureLoaded();
            return _store.Current.ActiveGroupId;
        }
    }

    public string? ActiveGroupThreadId
    {
        get
        {
            EnsureLoaded();
            return _store.Current.ActiveGroupThreadId;
        }
    }

    private bool _isCalendarActive;
    private string? _calendarScopeBotId;

    public bool IsCalendarActive => _isCalendarActive;
    public string? CalendarScopeBotId => _calendarScopeBotId;

    public event EventHandler<BotChangedEventArgs>? Changed;

    public void Load()
    {
        _store.Load();
        InitializeBackingProjects(ensureHomes: true);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots));
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        InitializeBackingProjects(ensureHomes: false);
    }

    private void InitializeBackingProjects(bool ensureHomes)
    {
        _loaded = true;
        Dictionary<string, string> replacedHomes = [with(StringComparer.Ordinal)];
        _store.TryUpdate(document =>
        {
            foreach (var bot in document.Bots)
            {
                if (ReplaceMismatchedHome(document, bot) is { } oldHomeId)
                    replacedHomes.Add(bot.Id, oldHomeId);
            }
            return replacedHomes.Count > 0;
        });
        foreach (var bot in _store.Current.Bots)
        {
            if (ensureHomes)
            {
                try
                {
                    Home.EnsureHome(bot);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A single inaccessible bot home directory (for example a stale root-owned
                    // directory in a restored cloud volume) must not prevent host startup.
                    Console.Error.WriteLine($"[octopus-bots] failed to ensure home for bot '{bot.Slug}': {e.Message}");
                }
            }

            var project = EnsureBackingProject(bot);
            if (replacedHomes.TryGetValue(bot.Id, out var oldHomeId) && project.ActiveItemId == oldHomeId)
                project.ActiveItemId = bot.HomeChatId;
        }
    }

    public void SetBotMode(bool enabled)
    {
        EnsureLoaded();
        var calendarCleared = !enabled && _isCalendarActive;
        if (calendarCleared) _isCalendarActive = false;
        if (_store.Current.IsBotMode == enabled)
        {
            if (calendarCleared) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Calendar));
            return;
        }
        _store.Update(d => d.IsBotMode = enabled);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Mode, CurrentBot, CurrentChat));
        if (calendarCleared) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Calendar));
    }

    public void ToggleBotMode() => SetBotMode(!IsBotMode);

    public BotDefinition CreateBot(NewBotRequest request)
    {
        if (request.HostDeviceKey?.StartsWith("ssh:", StringComparison.Ordinal) == true)
            throw new InvalidOperationException("通过 Octopus 连接该主机后才能在其上创建 Bot。");
        EnsureLoaded();
        var hostDeviceKey = string.IsNullOrWhiteSpace(request.HostDeviceKey) ? "local" : request.HostDeviceKey.Trim();
        if (string.Equals(request.TemplateId, "octopus-default", StringComparison.OrdinalIgnoreCase))
        {
            var existingDefault = _store.Current.Bots.FirstOrDefault(b =>
                string.Equals(b.HostDeviceKey, hostDeviceKey, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(b.TemplateId, "octopus-default", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(b.Slug, "octopus", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(b.Name, "Octopus", StringComparison.OrdinalIgnoreCase)));
            if (existingDefault is not null)
            {
                EnsureBackingProject(existingDefault);
                return existingDefault;
            }
        }
        var name = string.IsNullOrWhiteSpace(request.Name)
            ? BotServiceStrings.DefaultBotName()
            : request.Name.Trim();
        var agentId = ResolveAgentId(request.AgentId);
        var color = string.IsNullOrWhiteSpace(request.Color)
            ? BotCatalog.AvatarPalette[Bots.Count % BotCatalog.AvatarPalette.Count]
            : request.Color.Trim();

        var botId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var homeChat = new BotChat
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = BotChatKind.Home,
            Title = "Home Chat",
            AgentId = agentId,
            Subtitle = BotServiceStrings.HomeChatSubtitle(name),
            Surface = ResolveRequestedSurface(request.Surface, agentId),
            Status = BotChatStatus.Idle,
            IsOpen = true,
            CreatedAt = now,
            LastActivityAt = now,
        };

        var bot = new BotDefinition
        {
            Id = botId,
            Name = name,
            Slug = JsonBotStore.SanitizeSlug(null, name),
            AgentId = agentId,
            Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
            BackendRef = string.IsNullOrWhiteSpace(request.BackendRef) ? null : request.BackendRef.Trim(),
            HostDeviceKey = string.IsNullOrWhiteSpace(request.HostDeviceKey) ? "local" : request.HostDeviceKey.Trim(),
            WorkingDirectory = NormalizeWorkingDirectory(request.WorkingDirectory),
            Group = NormalizeGroup(request.Group),
            Color = color,
            Image = string.IsNullOrWhiteSpace(request.Image) ? null : request.Image.Trim(),
            TemplateId = request.TemplateId,
            Soul = string.IsNullOrWhiteSpace(request.Soul) ? null : request.Soul.Trim(),
            IsPaused = false,
            IsExpanded = true,
            LookAroundEnabled = request.LookAroundEnabled,
            TidyUpMemoryEnabled = request.TidyUpMemoryEnabled,
            HomeChatId = homeChat.Id,
            ActiveChatId = homeChat.Id,
            Chats = [homeChat],
            CreatedAt = now,
        };

        _store.Update(d =>
        {
            bot.Slug = JsonBotStore.AllocateUniqueSlug(
                null,
                name,
                d.Bots.Select(b => b.Slug).Concat(Home.GetOccupiedSlugsOnDisk(botId)));
            if (request.Activate)
            {
                d.Bots.Insert(0, bot);
                d.ActiveBotId = bot.Id;
                d.ActiveChatId = homeChat.Id;
                d.ActiveGroupId = null;
                d.ActiveGroupThreadId = null;
                d.IsBotMode = true;
            }
            else
            {
                d.Bots.Add(bot);
            }
        });

        if (request.Activate)
        {
            _isCalendarActive = false;
        }
        var persisted = FindBot(botId)!;
        Home.EnsureHome(persisted);
        EnsureBackingProject(persisted);

        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, persisted, homeChat));
        if (request.Activate)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Mode, persisted, homeChat));
        }
        return persisted;
    }

    public void SelectBot(string botId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null) return;
        var modeChanged = !IsBotMode;
        var calendarCleared = _isCalendarActive;
        _isCalendarActive = false;
        var botChanged = _store.Current.ActiveBotId != bot.Id || _store.Current.ActiveGroupId is not null || calendarCleared;
        var activeChat = bot.Chats.FirstOrDefault(c => c.Id == bot.ActiveChatId && c.Kind != BotChatKind.GroupMember)
            ?? bot.Chats.FirstOrDefault(c => c.Id == bot.HomeChatId)
            ?? bot.Chats.FirstOrDefault(c => c.Kind != BotChatKind.GroupMember);

        _store.Update(d =>
        {
            d.IsBotMode = true;
            d.ActiveBotId = bot.Id;
            d.ActiveChatId = activeChat?.Id;
            d.ActiveGroupId = null;
            d.ActiveGroupThreadId = null;
        });
        EnsureBackingProject(bot);

        if (modeChanged) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Mode, bot, activeChat));
        if (calendarCleared) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Calendar, bot, activeChat));
        if (botChanged || modeChanged) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.CurrentBot, bot, activeChat));
    }

    public void SelectGroup(string groupId, string? threadId = null)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(groupId)) return;
        var modeChanged = !IsBotMode;
        var calendarCleared = _isCalendarActive;
        _isCalendarActive = false;
        var selectionChanged = !string.Equals(_store.Current.ActiveGroupId, groupId, StringComparison.Ordinal)
            || !string.Equals(_store.Current.ActiveGroupThreadId, threadId, StringComparison.Ordinal)
            || calendarCleared;

        _store.Update(d =>
        {
            d.IsBotMode = true;
            d.ActiveGroupId = groupId;
            d.ActiveGroupThreadId = string.IsNullOrWhiteSpace(threadId) ? null : threadId;
        });

        if (modeChanged) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Mode));
        if (calendarCleared) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Calendar));
        if (selectionChanged || modeChanged) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.CurrentBot));
    }

    public void ClearActiveGroup()
    {
        EnsureLoaded();
        if (_store.Current.ActiveGroupId is null && _store.Current.ActiveGroupThreadId is null) return;
        _store.Update(d =>
        {
            d.ActiveGroupId = null;
            d.ActiveGroupThreadId = null;
        });
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.CurrentBot, CurrentBot, CurrentChat));
    }

    public void OpenCalendar(string? botId = null)
    {
        EnsureLoaded();
        var normalizedScope = string.IsNullOrWhiteSpace(botId) ? null : botId.Trim();
        var modeChanged = !IsBotMode;
        var groupCleared = _store.Current.ActiveGroupId is not null || _store.Current.ActiveGroupThreadId is not null;
        var stateChanged = !_isCalendarActive || !string.Equals(_calendarScopeBotId, normalizedScope, StringComparison.Ordinal);

        _isCalendarActive = true;
        _calendarScopeBotId = normalizedScope;

        if (modeChanged || groupCleared)
        {
            _store.Update(d =>
            {
                d.IsBotMode = true;
                d.ActiveGroupId = null;
                d.ActiveGroupThreadId = null;
            });
        }

        if (modeChanged) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Mode, CurrentBot, CurrentChat));
        if (groupCleared) Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.CurrentBot, CurrentBot, CurrentChat));
        if (stateChanged || modeChanged || groupCleared)
        {
            var scopedBot = normalizedScope is not null ? FindBot(normalizedScope) : null;
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Calendar, scopedBot));
        }
    }

    public void CloseCalendar()
    {
        EnsureLoaded();
        if (!_isCalendarActive) return;
        _isCalendarActive = false;
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Calendar, CurrentBot, CurrentChat));
    }

    public void SetBotExpanded(string botId, bool expanded)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null || bot.IsExpanded == expanded) return;
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.IsExpanded = expanded;
            }
        });
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, FindBot(botId)));
    }

    public void RenameBot(string botId, string name)
    {
        EnsureLoaded();
        var trimmed = name.Trim();
        if (trimmed.Length == 0 || FindBot(botId) is null) return;
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.Name = trimmed;
            }
        });
        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        if (_backingProjects.TryGetValue(updated.Id, out var proj))
        {
            proj.Name = updated.Name;
        }
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, updated));
    }

    public void SetBotPaused(string botId, bool paused)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null || bot.IsPaused == paused) return;
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.IsPaused = paused;
            }
        });
        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, updated));
    }

    public void SetBotUnread(string botId, bool unread)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null || bot.IsUnread == unread) return;
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.IsUnread = unread;
            }
        });
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, FindBot(botId)));
    }

    public void SetBotAppearance(string botId, string color, string? icon, string? image)
    {
        EnsureLoaded();
        if (FindBot(botId) is null) return;
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                if (!string.IsNullOrWhiteSpace(color)) target.Color = color.Trim();
                target.Icon = string.IsNullOrWhiteSpace(icon) ? null : icon.Trim();
                target.Image = string.IsNullOrWhiteSpace(image) ? null : image.Trim();
            }
        });
        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        if (_backingProjects.TryGetValue(updated.Id, out var proj))
        {
            proj.Color = updated.Color;
        }
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, updated));
    }

    public void UpdateBotSettings(string botId, Action<BotDefinition> mutate, bool modelExplicit = false)
    {
        EnsureLoaded();
        if (FindBot(botId) is null) return;
        string? replacedHomeId = null;
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return;
            var previousAgent = target.AgentId;
            var previousModel = target.Model;
            var previousBackend = target.BackendRef;
            mutate(target);
            target.WorkingDirectory = NormalizeWorkingDirectory(target.WorkingDirectory);
            target.Group = NormalizeGroup(target.Group);
            var agentChanged = !string.Equals(previousAgent, target.AgentId, StringComparison.OrdinalIgnoreCase);
            if (agentChanged && !modelExplicit && string.Equals(previousModel, target.Model, StringComparison.Ordinal))
                target.Model = null;
            if (agentChanged && string.Equals(previousBackend, target.BackendRef, StringComparison.Ordinal))
                target.BackendRef = null;
            target.Model = string.IsNullOrWhiteSpace(target.Model) ? null : target.Model.Trim();
            target.BackendRef = string.IsNullOrWhiteSpace(target.BackendRef) ? null : target.BackendRef.Trim();

            if (agentChanged)
            {
                // Existing sessions without an explicit agent belong to the former default.
                foreach (var chat in target.Chats.Where(c => string.IsNullOrWhiteSpace(c.AgentId)))
                    chat.AgentId = previousAgent;
            }
            replacedHomeId = ReplaceMismatchedHome(d, target, previousAgent, previousModel, previousBackend);
        });
        var updated = FindBot(botId)!;
        if (replacedHomeId is not null)
        {
            var backing = EnsureBackingProject(updated);
            if (backing.ActiveItemId == replacedHomeId) backing.ActiveItemId = updated.HomeChatId;
        }
        SyncBackingItemModels(updated);
        SyncBackingItemWorkingDirectories(updated);
        Home.SyncManagedFiles(updated);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, updated));
    }

    private string? ReplaceMismatchedHome(BotsDocument document, BotDefinition bot, string? previousAgent = null, string? previousModel = null, string? previousBackend = null)
    {
        var oldHome = bot.Chats.FirstOrDefault(c => c.Id == bot.HomeChatId);
        // A stored Home without an explicit agent already inherits the bot's default.
        if (oldHome is null || string.IsNullOrWhiteSpace(oldHome.AgentId)
            || string.Equals(oldHome.AgentId, bot.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        // Preserve the original provider's session, including any in-flight turn, as an ordinary chat.
        var now = DateTimeOffset.UtcNow;
        var newHome = new BotChat
        {
            Kind = BotChatKind.Home,
            Title = "Home Chat",
            Subtitle = BotServiceStrings.HomeChatSubtitle(bot.Name),
            AgentId = bot.AgentId,
            Surface = ResolveSurface(bot.AgentId),
            CreatedAt = now,
            LastActivityAt = now,
        };
        if (string.IsNullOrWhiteSpace(oldHome.Model)
            && string.Equals(oldHome.AgentId, previousAgent, StringComparison.OrdinalIgnoreCase))
        {
            oldHome.Model = previousModel;
        }
        if (oldHome.BackendRef is null
            && !string.IsNullOrWhiteSpace(previousBackend)
            && string.Equals(oldHome.AgentId, previousAgent, StringComparison.OrdinalIgnoreCase))
        {
            oldHome.BackendRef = previousBackend;
        }
        oldHome.Kind = BotChatKind.Chat;
        bot.Chats.Insert(0, newHome);
        bot.HomeChatId = newHome.Id;
        if (bot.ActiveChatId == oldHome.Id) bot.ActiveChatId = newHome.Id;
        if (document.ActiveBotId == bot.Id && document.ActiveChatId == oldHome.Id)
            document.ActiveChatId = newHome.Id;
        return oldHome.Id;
    }

    public void DeleteBot(string botId)
    {
        EnsureLoaded();
        var removed = FindBot(botId);
        if (removed is null) return;

        var itemIds = CollectBotItemIds(removed);
        RetireAndMutate(
            itemIds,
            () =>
            {
                try
                {
                    _store.Update(d =>
                    {
                        d.Bots.RemoveAll(b => b.Id == botId);
                        if (d.ActiveBotId == botId)
                        {
                            d.ActiveBotId = d.Bots.FirstOrDefault()?.Id;
                            d.ActiveChatId = d.Bots.FirstOrDefault()?.ActiveChatId;
                        }
                    });
                }
                finally
                {
                    if (FindBot(botId) is null)
                    {
                        _backingProjects.Remove(botId);
                        // Drop the Octopus-owned manifest mirror so host orphan recovery cannot resurrect the bot;
                        // user files in the home folder stay on disk as the delete confirmation promises.
                        Home.DeleteManifest(removed);
                        foreach (var chat in removed.Chats)
                        {
                            _groupMemberItems.Remove(chat.Id);
                        }
                        foreach (var conn in removed.Connectors)
                        {
                            _ = ConnectorRuntime.DeleteTokenAsync(removed.Id, conn.Id);
                        }
                        if (string.Equals(_calendarScopeBotId, botId, StringComparison.Ordinal))
                        {
                            _calendarScopeBotId = null;
                        }
                        if (_store.Current.Bots.Count == 0)
                        {
                            _isCalendarActive = false;
                        }
                    }
                }
                Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, removed));
                Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.CurrentBot, CurrentBot, CurrentChat));
            },
            isPermanentlyDeleted: _ => FindBot(botId) is null);
    }

    public BotChat? CreateChat(string botId, string? agentId = null, string? title = null, bool activate = true) =>
        CreateChat(botId, agentId, title, activate, launch: null);

    public BotChat? CreateChat(string botId, string? agentId, string? title, bool activate, AgentLaunchOptions? launch) =>
        CreateChatCore(botId, agentId, title, activate, launch, parentChatId: null, projectId: null, workingDirectory: null);

    public BotChat? CreateDelegatedChat(string botId, string title, string parentChatId, string? projectId, string? workingDirectory) =>
        CreateChatCore(botId, agentId: null, title, activate: false, launch: null, parentChatId, projectId, workingDirectory);

    private BotChat? CreateChatCore(
        string botId,
        string? agentId,
        string? title,
        bool activate,
        AgentLaunchOptions? launch,
        string? parentChatId,
        string? projectId,
        string? workingDirectory)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null) return null;

        var resolvedAgentId = ResolveAgentId(agentId ?? bot.AgentId);
        var agentName = _catalog.Find(resolvedAgentId)?.Name ?? resolvedAgentId;
        var chatTitle = string.IsNullOrWhiteSpace(title) ? $"{agentName} Chat" : title.Trim();
        var now = DateTimeOffset.UtcNow;
        var surface = launch?.Surface ?? ResolveSurface(resolvedAgentId);
        var chat = new BotChat
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = BotChatKind.Chat,
            Title = chatTitle,
            AgentId = resolvedAgentId,
            ParentChatId = string.IsNullOrWhiteSpace(parentChatId) ? null : parentChatId.Trim(),
            ProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim(),
            WorkingDirectory = NormalizeWorkingDirectory(workingDirectory),
            Model = string.IsNullOrWhiteSpace(launch?.Model) ? null : launch!.Model.Trim(),
            Effort = string.IsNullOrWhiteSpace(launch?.Effort) ? null : launch!.Effort.Trim(),
            Fast = launch?.Fast,
            Permission = string.IsNullOrWhiteSpace(launch?.Permission) ? null : launch!.Permission.Trim(),
            AccountId = string.IsNullOrWhiteSpace(launch?.AccountId) ? null : launch!.AccountId.Trim(),
            BackendRef = launch?.BackendRef is { } br && AgentBackendRefs.TryParseTunnel(br, out _) ? null : launch?.BackendRef,
            Env = launch?.Env is { Count: > 0 } launchEnv ? new Dictionary<string, string>(launchEnv, StringComparer.Ordinal) : null,
            AcpSessionId = surface == AgentSurface.Gui && !string.IsNullOrWhiteSpace(launch?.SessionId) ? launch!.SessionId.Trim() : null,
            SessionId = surface == AgentSurface.Terminal && !string.IsNullOrWhiteSpace(launch?.SessionId) ? launch!.SessionId.Trim() : null,
            Surface = surface,
            Status = BotChatStatus.Idle,
            IsOpen = true,
            CreatedAt = now,
            LastActivityAt = now,
        };

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return;
            var insertAt = target.Chats.FindIndex(c => c.Kind != BotChatKind.Home);
            if (insertAt < 0) target.Chats.Add(chat);
            else target.Chats.Insert(insertAt, chat);
            target.IsExpanded = true;
            if (activate)
            {
                target.ActiveChatId = chat.Id;
                d.ActiveBotId = target.Id;
                d.ActiveChatId = chat.Id;
                d.ActiveGroupId = null;
                d.ActiveGroupThreadId = null;
                d.IsBotMode = true;
            }
        });

        var updated = FindBot(botId)!;
        var backing = EnsureBackingProject(updated);
        var backingItem = backing.Items.FirstOrDefault(i => i.Id == chat.Id);
        if (backingItem is null)
        {
            backingItem = ToProjectItem(updated, chat);
            backing.Items.Add(backingItem);
        }
        if (launch is not null)
        {
            // Preserve transient runtime-only fields (draft text, tunnel spec, resume/pinned flags) on the live backing item.
            backingItem.Launch ??= new AgentLaunchOptions();
            backingItem.Launch.Surface = launch.Surface ?? backingItem.Launch.Surface;
            backingItem.Launch.ModelPinned = launch.ModelPinned;
            backingItem.Launch.EffortPinned = launch.EffortPinned;
            backingItem.Launch.BackendPinned = launch.BackendPinned;
            backingItem.Launch.Resume = launch.Resume;
            if (!string.IsNullOrWhiteSpace(launch.SessionId)) backingItem.Launch.SessionId = launch.SessionId;
            if (!string.IsNullOrWhiteSpace(launch.Prompt)) backingItem.Launch.Prompt = launch.Prompt;
            if (!string.IsNullOrWhiteSpace(launch.DraftText)) backingItem.Launch.DraftText = launch.DraftText;
            if (!string.IsNullOrWhiteSpace(launch.DraftSourceItemId)) backingItem.Launch.DraftSourceItemId = launch.DraftSourceItemId;
            if (launch.TunnelProvider is not null) backingItem.Launch.TunnelProvider = launch.TunnelProvider;
            if (!string.IsNullOrWhiteSpace(launch.TunnelLoopbackBaseUrl)) backingItem.Launch.TunnelLoopbackBaseUrl = launch.TunnelLoopbackBaseUrl;
        }
        if (activate)
        {
            backing.ActiveItemId = backingItem.Id;
        }

        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Chats, updated, chat, backingItem));
        if (activate)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, updated, chat, backingItem));
        }
        return chat;
    }

    public BotChat? CreateGroupMemberChat(string botId, string groupId, string? threadId, string title)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null) return null;

        var resolvedAgentId = ResolveAgentId(bot.AgentId);
        var now = DateTimeOffset.UtcNow;
        var chat = new BotChat
        {
            Id = $"bot-group-member-{Guid.NewGuid():N}",
            Kind = BotChatKind.GroupMember,
            GroupId = groupId,
            GroupThreadId = string.IsNullOrWhiteSpace(threadId) ? null : threadId,
            Title = string.IsNullOrWhiteSpace(title) ? "Group Session" : title.Trim(),
            AgentId = resolvedAgentId,
            Surface = AgentSurface.Gui,
            Status = BotChatStatus.Idle,
            IsOpen = false,
            CreatedAt = now,
            LastActivityAt = now,
        };

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return;
            target.Chats.Add(chat);
        });

        return FindBot(botId)?.Chats.FirstOrDefault(c => c.Id == chat.Id) ?? chat;
    }

    public BotChat? CreateChannelChat(string botId, string bindingId, string conversationKey, string title, bool activate = false)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null) return null;

        var resolvedAgentId = ResolveAgentId(bot.AgentId);
        var now = DateTimeOffset.UtcNow;
        var chat = new BotChat
        {
            Id = $"bot-ch-{Guid.NewGuid():N}",
            Kind = BotChatKind.Channel,
            ChannelBindingId = bindingId.Trim(),
            ChannelConversationKey = conversationKey.Trim(),
            Title = string.IsNullOrWhiteSpace(title) ? "Channel Chat" : title.Trim(),
            AgentId = resolvedAgentId,
            Surface = AgentSurface.Gui,
            Status = BotChatStatus.Idle,
            IsOpen = true,
            CreatedAt = now,
            LastActivityAt = now,
        };

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return;
            var insertAt = target.Chats.FindIndex(c => c.Kind != BotChatKind.Home && c.Kind != BotChatKind.Channel);
            if (insertAt < 0) target.Chats.Add(chat);
            else target.Chats.Insert(insertAt, chat);
            if (activate)
            {
                target.ActiveChatId = chat.Id;
                d.ActiveBotId = target.Id;
                d.ActiveChatId = chat.Id;
                d.ActiveGroupId = null;
                d.ActiveGroupThreadId = null;
                d.IsBotMode = true;
            }
        });

        var updated = FindBot(botId)!;
        var backing = EnsureBackingProject(updated);
        var backingItem = backing.Items.FirstOrDefault(i => i.Id == chat.Id);
        if (backingItem is null)
        {
            backingItem = ToProjectItem(updated, chat);
            backing.Items.Add(backingItem);
        }
        if (activate)
        {
            backing.ActiveItemId = backingItem.Id;
        }

        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Chats, updated, chat, backingItem));
        if (activate)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, updated, chat, backingItem));
        }
        return updated.Chats.FirstOrDefault(c => c.Id == chat.Id) ?? chat;
    }

    public bool MutateChannels(string botId, Func<List<BotChannelBinding>, bool> mutate)
    {
        EnsureLoaded();
        var changed = false;
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return;
            target.Channels ??= [];
            changed = mutate(target.Channels);
        });
        if (!changed) return false;
        var updated = FindBot(botId);
        if (updated is not null)
        {
            Home.SyncManagedFiles(updated);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Channels, updated));
        }
        return true;
    }

    public ProjectItem? GetGroupMemberBackingItem(string botId, string chatId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var chat = bot?.Chats.FirstOrDefault(c => c.Id == chatId);
        if (bot is null || chat is null) return null;
        EnsureBackingProject(bot);
        if (!_groupMemberItems.TryGetValue(chatId, out var item))
        {
            item = ToProjectItem(bot, chat);
            _groupMemberItems[chatId] = item;
        }
        return item;
    }

    public void OpenChat(string botId, string chatId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var chat = bot?.Chats.FirstOrDefault(c => c.Id == chatId);
        if (bot is null || chat is null) return;

        var wasClosed = !chat.IsOpen || chat.Status == BotChatStatus.Closed;
        var wasUnread = bot.IsUnread;
        var modeChanged = !IsBotMode;
        var calendarCleared = _isCalendarActive;
        _isCalendarActive = false;
        var botChanged = _store.Current.ActiveBotId != bot.Id || _store.Current.ActiveGroupId is not null || calendarCleared;

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return;
            if (target.Chats.FirstOrDefault(c => c.Id == chatId) is not { } targetChat) return;
            target.IsUnread = false;
            targetChat.IsOpen = true;
            if (targetChat.Status == BotChatStatus.Closed) targetChat.Status = BotChatStatus.Idle;
            targetChat.ClosedAt = null;
            targetChat.LastActivityAt = DateTimeOffset.UtcNow;
            target.ActiveChatId = targetChat.Id;
            d.ActiveBotId = target.Id;
            d.ActiveChatId = targetChat.Id;
            d.ActiveGroupId = null;
            d.ActiveGroupThreadId = null;
            d.IsBotMode = true;
        });

        if (!TryGetOpenChat(botId, chatId, out var updated, out var updatedChat))
        {
            return;
        }
        var backing = EnsureBackingProject(updated);
        var backingItem = backing.Items.FirstOrDefault(i => i.Id == chatId);
        if (backingItem is null)
        {
            backingItem = ToProjectItem(updated, updatedChat);
            backing.Items.Add(backingItem);
        }
        backing.ActiveItemId = backingItem.Id;

        if (modeChanged)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Mode, updated, updatedChat, backingItem));
            if (!TryGetOpenChatWithBackingItem(botId, chatId, out updated, out updatedChat, out backingItem)) return;
        }
        if (calendarCleared)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Calendar, updated, updatedChat, backingItem));
            if (!TryGetOpenChatWithBackingItem(botId, chatId, out updated, out updatedChat, out backingItem)) return;
        }
        if (botChanged)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.CurrentBot, updated, updatedChat, backingItem));
            if (!TryGetOpenChatWithBackingItem(botId, chatId, out updated, out updatedChat, out backingItem)) return;
        }
        if (wasUnread)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, updated, updatedChat, backingItem));
            if (!TryGetOpenChatWithBackingItem(botId, chatId, out updated, out updatedChat, out backingItem)) return;
        }
        if (wasClosed)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Chats, updated, updatedChat, backingItem));
            if (!TryGetOpenChatWithBackingItem(botId, chatId, out updated, out updatedChat, out backingItem)) return;
        }
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, updated, updatedChat, backingItem));
    }

    private bool TryGetOpenChat(string botId, string chatId, out BotDefinition bot, out BotChat chat)
    {
        if (FindBot(botId) is { } currentBot
            && currentBot.Chats.FirstOrDefault(c => c.Id == chatId) is { IsOpen: true } currentChat
            && currentChat.Status != BotChatStatus.Closed)
        {
            bot = currentBot;
            chat = currentChat;
            return true;
        }
        bot = null!;
        chat = null!;
        return false;
    }

    private bool TryGetOpenChatWithBackingItem(
        string botId,
        string chatId,
        out BotDefinition bot,
        out BotChat chat,
        out ProjectItem item)
    {
        if (TryGetOpenChat(botId, chatId, out bot, out chat)
            && _backingProjects.TryGetValue(botId, out var currentBacking)
            && currentBacking.Items.FirstOrDefault(i => i.Id == chatId) is { } currentItem)
        {
            item = currentItem;
            return true;
        }
        item = null!;
        return false;
    }

    public void CloseChat(string botId, string chatId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var chat = bot?.Chats.FirstOrDefault(c => c.Id == chatId);
        if (bot is null || chat is null) return;

        RetireAndMutate([chatId], () =>
        {
            ProjectItem? removedItem = null;
            try
            {
                _store.Update(d =>
                {
                    if (d.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return;
                    if (target.Chats.FirstOrDefault(c => c.Id == chatId) is not { } targetChat) return;
                    targetChat.IsOpen = false;
                    targetChat.Status = BotChatStatus.Closed;
                    targetChat.ClosedAt = DateTimeOffset.UtcNow;
                    if (target.ActiveChatId == chatId)
                    {
                        target.ActiveChatId = target.Chats.FirstOrDefault(c => c.IsOpen)?.Id;
                        if (d.ActiveBotId == botId) d.ActiveChatId = target.ActiveChatId;
                    }
                });
            }
            finally
            {
                var currentBot = FindBot(botId);
                var currentChat = currentBot?.Chats.FirstOrDefault(c => c.Id == chatId);
                if ((currentChat is null || !currentChat.IsOpen)
                    && _backingProjects.TryGetValue(botId, out var backing))
                {
                    removedItem = backing.Items.FirstOrDefault(i => i.Id == chatId);
                    if (removedItem is not null)
                    {
                        backing.Items.Remove(removedItem);
                    }
                    if (removedItem is not null || backing.ActiveItemId == chatId)
                    {
                        backing.ActiveItemId = currentBot?.ActiveChatId ?? backing.Items.FirstOrDefault()?.Id;
                    }
                }
            }

            var updated = FindBot(botId);
            var updatedChat = updated?.Chats.FirstOrDefault(c => c.Id == chatId);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Chats, updated, updatedChat ?? chat, removedItem));
        });
    }

    public void RenameChat(string botId, string chatId, string? customTitle)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var chat = bot?.Chats.FirstOrDefault(c => c.Id == chatId);
        if (bot is null || chat is null) return;

        var collapsed = string.IsNullOrWhiteSpace(customTitle)
            ? null
            : string.Join(' ', customTitle.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var normalized = string.IsNullOrWhiteSpace(collapsed) || string.Equals(collapsed, chat.Title, StringComparison.Ordinal)
            ? null
            : collapsed;
        if (string.Equals(chat.CustomTitle, normalized, StringComparison.Ordinal))
        {
            return;
        }
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId)?.Chats.FirstOrDefault(c => c.Id == chatId) is { } targetChat)
            {
                targetChat.CustomTitle = normalized;
            }
        });
        ProjectItem? backingItem = null;
        if (_backingProjects.TryGetValue(botId, out var backing)
            && backing.Items.FirstOrDefault(i => i.Id == chatId) is { } item)
        {
            item.CustomTitle = normalized;
            backingItem = item;
        }
        var updated = FindBot(botId);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Chats, updated, updated?.Chats.FirstOrDefault(c => c.Id == chatId), backingItem));
    }

    public bool SetChatTitle(string chatId, string title)
    {
        EnsureLoaded();
        var owner = FindBotByChatId(chatId);
        if (owner is null) return false;
        var chat = owner.Chats.FirstOrDefault(c => c.Id == chatId);
        if (chat is null) return false;
        // Home Chat and specialized chats (Channel / GroupMember / Automation / Connector) keep their structural titles
        // unless the user manually renames them via RenameChat (CustomTitle).
        if (chat.Kind != BotChatKind.Chat) return true;

        var normalized = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
        if (normalized is null || string.Equals(chat.Title, normalized, StringComparison.Ordinal))
        {
            return true;
        }
        var hasCustomTitle = !string.IsNullOrWhiteSpace(chat.CustomTitle);
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == owner.Id)?.Chats.FirstOrDefault(c => c.Id == chatId) is { } targetChat)
            {
                targetChat.Title = normalized;
            }
        });
        ProjectItem? backingItem = null;
        if (_backingProjects.TryGetValue(owner.Id, out var backing)
            && backing.Items.FirstOrDefault(i => i.Id == chatId) is { } item)
        {
            item.Title = normalized;
            backingItem = item;
        }
        if (!hasCustomTitle)
        {
            var updated = FindBot(owner.Id);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Chats, updated, updated?.Chats.FirstOrDefault(c => c.Id == chatId), backingItem));
        }
        return true;
    }

    public void DeleteChat(string botId, string chatId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var chat = bot?.Chats.FirstOrDefault(c => c.Id == chatId);
        if (bot is null || chat is null || chat.Kind == BotChatKind.Home) return;

        RetireAndMutate(
            [chatId],
            () =>
            {
                ProjectItem? removedItem = null;
                try
                {
                    _store.Update(d =>
                    {
                        if (d.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return;
                        target.Chats.RemoveAll(c => c.Id == chatId);
                        if (target.ActiveChatId == chatId)
                        {
                            target.ActiveChatId = target.HomeChatId ?? target.Chats.FirstOrDefault()?.Id;
                            if (d.ActiveBotId == botId) d.ActiveChatId = target.ActiveChatId;
                        }
                    });
                }
                finally
                {
                    var currentBot = FindBot(botId);
                    if ((currentBot is null || currentBot.Chats.All(c => c.Id != chatId))
                        && _backingProjects.TryGetValue(botId, out var backing))
                    {
                        removedItem = backing.Items.FirstOrDefault(i => i.Id == chatId);
                        if (removedItem is not null)
                        {
                            backing.Items.Remove(removedItem);
                        }
                        if (removedItem is not null || backing.ActiveItemId == chatId)
                        {
                            backing.ActiveItemId = currentBot?.ActiveChatId ?? backing.Items.FirstOrDefault()?.Id;
                        }
                    }
                }

                var updated = FindBot(botId);
                Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Chats, updated, chat, removedItem));
            },
            isPermanentlyDeleted: id => FindBot(botId)?.Chats.All(c => c.Id != id) ?? true);
    }

    public bool SetChatSessionId(string chatId, string? sessionId, bool isAcp = false)
    {
        EnsureLoaded();
        if (_store.Current.Bots.All(b => b.Chats.All(c => c.Id != chatId))) return false;

        var normalized = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        _store.Update(d =>
        {
            var target = d.Bots.SelectMany(b => b.Chats).FirstOrDefault(c => c.Id == chatId);
            if (target is null) return;
            if (isAcp)
            {
                target.AcpSessionId = normalized;
                if (normalized is null)
                {
                    target.SessionId = null;
                }
            }
            else
            {
                target.SessionId = normalized;
            }
        });

        if (FindItem(chatId) is { } item)
        {
            ApplySessionIdToBackingItem(item, normalized, isAcp);
        }
        return true;
    }

    public bool UpdateChatLaunch(string chatId, Action<BotChat> mutate)
    {
        if (string.IsNullOrWhiteSpace(chatId) || mutate is null) return false;
        EnsureLoaded();
        var owner = FindBotByChatId(chatId);
        if (owner is null) return false;

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == owner.Id)?.Chats.FirstOrDefault(c => c.Id == chatId) is { } target)
            {
                mutate(target);
            }
        });

        var updatedBot = FindBot(owner.Id);
        var updatedChat = updatedBot?.Chats.FirstOrDefault(c => c.Id == chatId);
        if (updatedBot is not null && updatedChat is not null && FindItem(chatId) is { } item)
        {
            SyncBackingItemLaunch(updatedBot, updatedChat, item);
        }
        return true;
    }

    private static void ApplySessionIdToBackingItem(ProjectItem item, string? sessionId, bool isAcp)
    {
        if (isAcp)
        {
            item.AcpSessionId = sessionId;
            if (sessionId is null && item.Launch is not null)
            {
                item.Launch.SessionId = null;
            }
            return;
        }

        if (sessionId is not null)
        {
            item.Launch ??= new AgentLaunchOptions();
            item.Launch.SessionId = sessionId;
        }
        else
        {
            item.Launch?.SessionId = null;
        }
    }

    public BotConnectorBinding? AddConnector(string botId, string appId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var app = BotCatalog.FindConnectorApp(appId);
        if (bot is null || app is null) return null;

        if (bot.Connectors.FirstOrDefault(c => string.Equals(c.AppId, app.Id, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            SetConnectorEnabled(botId, existing.Id, true);
            return existing;
        }

        var resolvedUrl = BotCatalog.ResolveMcpUrl(app);
        var binding = new BotConnectorBinding
        {
            Id = Guid.NewGuid().ToString("N"),
            AppId = app.Id,
            DisplayName = app.Name,
            Category = app.CategoryId,
            Description = app.DescriptionZh,
            Url = resolvedUrl,
            Transport = app.Transport,
            AuthMode = app.AuthMode,
            VariableValue = app.UrlVariable?.DefaultValue,
            Enabled = true,
            StatusText = BotServiceStrings.ConnectorConnected(),
            ConnectedAt = DateTimeOffset.UtcNow,
        };

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.Connectors.Add(binding);
            }
        });

        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Connectors, updated));
        return binding;
    }

    public async Task<BotConnectorBinding?> AddConnectorWithConfigAsync(
        string botId,
        string appId,
        string? variableValue = null,
        string? bearerToken = null,
        string? urlOverride = null,
        CancellationToken ct = default)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var app = BotCatalog.FindConnectorApp(appId);
        if (bot is null || app is null) return null;

        var existing = bot.Connectors.FirstOrDefault(c => string.Equals(c.AppId, app.Id, StringComparison.OrdinalIgnoreCase));
        var resolvedUrl = !string.IsNullOrWhiteSpace(urlOverride)
            ? urlOverride.Trim()
            : BotCatalog.ResolveMcpUrl(app, variableValue);

        if (existing is not null)
        {
            return await ConfigureConnectorAsync(
                botId,
                existing.Id,
                resolvedUrl,
                existing.Transport,
                variableValue ?? existing.VariableValue,
                bearerToken,
                clearToken: false,
                ct).ConfigureAwait(false);
        }

        var hasToken = !string.IsNullOrWhiteSpace(bearerToken);
        var binding = new BotConnectorBinding
        {
            Id = Guid.NewGuid().ToString("N"),
            AppId = app.Id,
            DisplayName = app.Name,
            Category = app.CategoryId,
            Description = app.DescriptionZh,
            Url = resolvedUrl,
            Transport = app.Transport,
            AuthMode = hasToken ? "bearer" : app.AuthMode,
            HasSecret = hasToken,
            VariableValue = string.IsNullOrWhiteSpace(variableValue) ? app.UrlVariable?.DefaultValue : variableValue.Trim(),
            Enabled = true,
            StatusText = BotServiceStrings.ConnectorConnected(),
            ConnectedAt = DateTimeOffset.UtcNow,
        };

        if (hasToken)
        {
            await ConnectorRuntime.SetTokenAsync(botId, binding.Id, bearerToken, ct).ConfigureAwait(false);
        }

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.Connectors.Add(binding);
            }
        });

        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Connectors, updated));
        return binding;
    }

    public BotConnectorBinding? AddCustomUrlConnector(string botId, string name, string url)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var trimmedUrl = url.Trim();
        if (bot is null || trimmedUrl.Length == 0) return null;

        var displayName = string.IsNullOrWhiteSpace(name) ? trimmedUrl : name.Trim();
        var binding = new BotConnectorBinding
        {
            Id = Guid.NewGuid().ToString("N"),
            AppId = "custom-url",
            DisplayName = displayName,
            Category = "custom",
            Description = trimmedUrl,
            Url = trimmedUrl,
            Transport = "http",
            AuthMode = "none",
            Enabled = true,
            StatusText = BotServiceStrings.ConnectorConnected(),
            ConnectedAt = DateTimeOffset.UtcNow,
        };

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.Connectors.Add(binding);
            }
        });

        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Connectors, updated));
        return binding;
    }

    public async Task<BotConnectorBinding?> AddCustomUrlConnectorAsync(
        string botId,
        string name,
        string url,
        string transport = "http",
        string? bearerToken = null,
        CancellationToken ct = default)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var trimmedUrl = url.Trim();
        if (bot is null || trimmedUrl.Length == 0) return null;

        var displayName = string.IsNullOrWhiteSpace(name) ? trimmedUrl : name.Trim();
        var normalizedTransport = string.Equals(transport, "sse", StringComparison.OrdinalIgnoreCase) ? "sse" : "http";
        var hasToken = !string.IsNullOrWhiteSpace(bearerToken);
        var binding = new BotConnectorBinding
        {
            Id = Guid.NewGuid().ToString("N"),
            AppId = "custom-url",
            DisplayName = displayName,
            Category = "custom",
            Description = trimmedUrl,
            Url = trimmedUrl,
            Transport = normalizedTransport,
            AuthMode = hasToken ? "bearer" : "none",
            HasSecret = hasToken,
            Enabled = true,
            StatusText = BotServiceStrings.ConnectorConnected(),
            ConnectedAt = DateTimeOffset.UtcNow,
        };

        if (hasToken)
        {
            await ConnectorRuntime.SetTokenAsync(botId, binding.Id, bearerToken, ct).ConfigureAwait(false);
        }

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.Connectors.Add(binding);
            }
        });

        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Connectors, updated));
        return binding;
    }

    public async Task<BotConnectorBinding?> ConfigureConnectorAsync(
        string botId,
        string connectorId,
        string? url,
        string transport,
        string? variableValue,
        string? bearerToken,
        bool clearToken = false,
        CancellationToken ct = default)
    {
        EnsureLoaded();
        var existing = FindBot(botId)?.Connectors.FirstOrDefault(c => c.Id == connectorId);
        if (existing is null) return null;

        if (clearToken)
        {
            await ConnectorRuntime.DeleteTokenAsync(botId, connectorId, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            await ConnectorRuntime.SetTokenAsync(botId, connectorId, bearerToken, ct).ConfigureAwait(false);
        }

        var normalizedTransport = string.Equals(transport, "sse", StringComparison.OrdinalIgnoreCase) ? "sse" : "http";
        var app = BotCatalog.FindConnectorApp(existing.AppId);
        var trimmedVar = string.IsNullOrWhiteSpace(variableValue) ? null : variableValue.Trim();
        var resolvedUrl = !string.IsNullOrWhiteSpace(url)
            ? url.Trim()
            : (app is not null ? BotCatalog.ResolveMcpUrl(app, trimmedVar) : existing.Url);

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId)?.Connectors.FirstOrDefault(c => c.Id == connectorId) is not { } target)
            {
                return;
            }
            target.Url = resolvedUrl;
            target.Transport = normalizedTransport;
            target.VariableValue = trimmedVar;
            target.Enabled = true;
            if (clearToken)
            {
                target.HasSecret = false;
                target.AuthMode = app?.AuthMode ?? "none";
            }
            else if (!string.IsNullOrWhiteSpace(bearerToken))
            {
                target.HasSecret = true;
                target.AuthMode = "bearer";
            }
        });

        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Connectors, updated));
        return updated.Connectors.FirstOrDefault(c => c.Id == connectorId);
    }

    public async Task<BotMcpOAuthResult> SignInConnectorOAuthAsync(
        string botId,
        string connectorId,
        string? urlOverride = null,
        CancellationToken ct = default)
    {
        EnsureLoaded();
        var existing = FindBot(botId)?.Connectors.FirstOrDefault(c => c.Id == connectorId);
        if (existing is null)
        {
            return new BotMcpOAuthResult(false, Error: "Connector not found.");
        }

        var targetUrl = !string.IsNullOrWhiteSpace(urlOverride) ? urlOverride.Trim() : existing.Url;
        if (!BotConnectorRuntime.TryValidateHttpUrl(targetUrl, out var uri))
        {
            return new BotMcpOAuthResult(false, Error: "Invalid MCP URL.");
        }

        var result = await ConnectorRuntime.SignInOAuthAsync(botId, connectorId, uri.AbsoluteUri, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return result;
        }

        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId)?.Connectors.FirstOrDefault(c => c.Id == connectorId) is not { } target)
            {
                return;
            }
            target.Url = uri.AbsoluteUri;
            target.HasSecret = true;
            target.AuthMode = "oauth";
            target.Enabled = true;
            target.StatusText = BotServiceStrings.ConnectorAuthOAuthSignedIn();
        });

        var updated = FindBot(botId)!;
        Home.SyncManagedFiles(updated);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Connectors, updated));
        return result;
    }

    public void SetConnectorEnabled(string botId, string connectorId, bool enabled)
    {
        EnsureLoaded();
        var existing = FindBot(botId)?.Connectors.FirstOrDefault(c => c.Id == connectorId);
        if (existing is null || existing.Enabled == enabled) return;
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId)?.Connectors.FirstOrDefault(c => c.Id == connectorId) is { } conn)
            {
                conn.Enabled = enabled;
            }
        });
        if (FindBot(botId) is { } updated)
        {
            Home.SyncManagedFiles(updated);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Connectors, updated));
        }
    }

    public void RemoveConnector(string botId, string connectorId)
    {
        EnsureLoaded();
        _ = ConnectorRuntime.DeleteTokenAsync(botId, connectorId);
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.Connectors.RemoveAll(c => c.Id == connectorId);
            }
        });
        if (FindBot(botId) is { } updated)
        {
            Home.SyncManagedFiles(updated);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Connectors, updated));
        }
    }

    public Task<IReadOnlyList<AcpMcpServerConfig>> BuildAcpMcpServersAsync(string botId, CancellationToken ct = default)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null) return Task.FromResult<IReadOnlyList<AcpMcpServerConfig>>([]);
        return ConnectorRuntime.BuildAcpMcpServersAsync(bot, ct);
    }

    public BotDefinition ImportBot(BotSharePayload payload, string hostDeviceKey = "local")
    {
        EnsureLoaded();
        var name = string.IsNullOrWhiteSpace(payload.Name)
            ? BotServiceStrings.DefaultBotName()
            : payload.Name.Trim();
        var agentId = ResolveAgentId(payload.AgentId);
        var color = string.IsNullOrWhiteSpace(payload.Color)
            ? BotCatalog.AvatarPalette[Bots.Count % BotCatalog.AvatarPalette.Count]
            : payload.Color.Trim();

        var botId = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        var homeChat = new BotChat
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = BotChatKind.Home,
            Title = "Home Chat",
            AgentId = agentId,
            Subtitle = BotServiceStrings.HomeChatSubtitle(name),
            Surface = ResolveSurface(agentId),
            Status = BotChatStatus.Idle,
            IsOpen = true,
            CreatedAt = now,
            LastActivityAt = now,
        };

        var connectors = new List<BotConnectorBinding>();
        foreach (var dto in payload.Connectors)
        {
            var app = BotCatalog.FindConnectorApp(dto.AppId);
            var resolvedUrl = !string.IsNullOrWhiteSpace(dto.Url)
                ? dto.Url.Trim()
                : (app is not null ? BotCatalog.ResolveMcpUrl(app, dto.VariableValue) : null);
            connectors.Add(new BotConnectorBinding
            {
                Id = Guid.NewGuid().ToString("N"),
                AppId = string.IsNullOrWhiteSpace(dto.AppId) ? "custom-url" : dto.AppId.Trim(),
                DisplayName = string.IsNullOrWhiteSpace(dto.DisplayName) ? (app?.Name ?? resolvedUrl ?? "MCP") : dto.DisplayName.Trim(),
                Category = app?.CategoryId ?? "custom",
                Description = app?.DescriptionZh ?? resolvedUrl,
                Url = resolvedUrl,
                Transport = string.Equals(dto.Transport, "sse", StringComparison.OrdinalIgnoreCase) ? "sse" : "http",
                AuthMode = string.IsNullOrWhiteSpace(dto.AuthMode) ? (app?.AuthMode ?? "none") : dto.AuthMode.Trim(),
                HasSecret = false,
                VariableValue = string.IsNullOrWhiteSpace(dto.VariableValue) ? app?.UrlVariable?.DefaultValue : dto.VariableValue.Trim(),
                Enabled = true,
                StatusText = BotServiceStrings.ConnectorConnected(),
                ConnectedAt = now,
            });
        }

        var bot = new BotDefinition
        {
            Id = botId,
            Name = name,
            Slug = JsonBotStore.SanitizeSlug(null, name),
            AgentId = agentId,
            Model = string.IsNullOrWhiteSpace(payload.Model) ? null : payload.Model.Trim(),
            HostDeviceKey = string.IsNullOrWhiteSpace(hostDeviceKey) ? "local" : hostDeviceKey.Trim(),
            Color = color,
            Icon = string.IsNullOrWhiteSpace(payload.Icon) ? null : payload.Icon.Trim(),
            TemplateId = payload.TemplateId,
            Soul = string.IsNullOrWhiteSpace(payload.SoulMarkdown) ? null : payload.SoulMarkdown.Trim(),
            PermissionMode = string.IsNullOrWhiteSpace(payload.PermissionMode) ? "same_as_chat" : payload.PermissionMode.Trim(),
            LookAroundEnabled = payload.LookAroundEnabled,
            LookAroundIntervalHours = Math.Clamp(payload.LookAroundIntervalHours, 1, 24),
            TidyUpMemoryEnabled = payload.TidyUpMemoryEnabled,
            StaleAfterDays = Math.Clamp(payload.StaleAfterDays, 1, 90),
            SetupNotes = string.IsNullOrWhiteSpace(payload.SetupNotes) ? null : payload.SetupNotes.Trim(),
            IsPaused = false,
            IsExpanded = true,
            HomeChatId = homeChat.Id,
            ActiveChatId = homeChat.Id,
            Chats = [homeChat],
            Connectors = connectors,
            CreatedAt = now,
        };

        _store.Update(d =>
        {
            bot.Slug = JsonBotStore.AllocateUniqueSlug(
                null,
                name,
                d.Bots.Select(b => b.Slug).Concat(Home.GetOccupiedSlugsOnDisk(botId)));
            d.Bots.Insert(0, bot);
            d.ActiveBotId = bot.Id;
            d.ActiveChatId = homeChat.Id;
            d.ActiveGroupId = null;
            d.ActiveGroupThreadId = null;
            d.IsBotMode = true;
        });

        var persisted = FindBot(botId)!;
        Home.EnsureHome(persisted);
        try
        {
            if (!string.IsNullOrWhiteSpace(payload.SoulMarkdown))
            {
                File.WriteAllText(Home.GetSoulPath(persisted), payload.SoulMarkdown.Trim() + "\n", Encoding.UTF8);
            }
            if (!string.IsNullOrWhiteSpace(payload.MemoryMarkdown))
            {
                File.WriteAllText(Home.GetMemoryPath(persisted), payload.MemoryMarkdown.Trim() + "\n", Encoding.UTF8);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        Home.SyncManagedFiles(persisted);
        EnsureBackingProject(persisted);

        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Bots, persisted, homeChat));
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Mode, persisted, homeChat));
        return persisted;
    }

    public BotWorkItem? AddWorkItem(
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
        IReadOnlyList<string>? dependsOn = null)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(title)) return null;
        if (FindBot(botId) is null) return null;

        if (startAt is { } s && dueAt is { } d && s > d)
        {
            (startAt, dueAt) = (dueAt, startAt);
        }

        var now = DateTimeOffset.UtcNow;
        var item = new BotWorkItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = title.Trim(),
            Status = status,
            Question = NormalizeOptionalText(question),
            Options = NormalizeWorkItemOptions(options),
            ChatId = NormalizeOptionalText(chatId),
            Meta = NormalizeOptionalText(meta),
            StartAt = startAt,
            DueAt = dueAt,
            CompletedAt = status is BotWorkItemStatus.Done or BotWorkItemStatus.Canceled ? now : null,
            IsAllDay = isAllDay,
            Priority = priority,
            Progress = progress is { } p ? Math.Clamp(p, 0, 100) : null,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var added = _store.TryUpdate(doc =>
        {
            if (doc.Bots.FirstOrDefault(b => b.Id == botId) is not { } target) return false;
            item.Number = target.Items.Count > 0 ? target.Items.Max(i => i.Number) + 1 : 1;
            if (dependsOn is { Count: > 0 })
            {
                item.DependsOn = NormalizeWorkItemDependencies(target, item.Id, dependsOn);
            }
            target.Items.Insert(0, item);
            return true;
        });
        if (!added) return null;

        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Items, FindBot(botId)));
        return item;
    }

    public BotWorkItem? UpdateWorkItem(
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
        bool updateDependsOn = false)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(itemId)) return null;
        string? normalizedTitle = null;
        if (title is not null)
        {
            normalizedTitle = title.Trim();
            if (normalizedTitle.Length == 0) return null;
        }

        var normalizedQuestion = updateQuestion ? NormalizeOptionalText(question) : null;
        var normalizedOptions = updateOptions ? NormalizeWorkItemOptions(options) : null;
        var normalizedMeta = updateMeta ? NormalizeOptionalText(meta) : null;
        int? normalizedProgress = updateProgress && progress is { } p ? Math.Clamp(p, 0, 100) : null;
        BotWorkItem? updatedItem = null;
        var found = false;
        var schedulesChanged = false;

        var changed = _store.TryUpdate(doc =>
        {
            if (doc.Bots.FirstOrDefault(b => b.Id == botId) is not { } bot
                || bot.Items.FirstOrDefault(i => i.Id == itemId) is not { } item)
            {
                return false;
            }
            found = true;
            updatedItem = item;
            var modified = false;
            var wasClosed = item.IsClosed;
            var now = DateTimeOffset.UtcNow;

            if (normalizedTitle is not null && !string.Equals(item.Title, normalizedTitle, StringComparison.Ordinal))
            {
                item.Title = normalizedTitle;
                modified = true;
            }
            if (status is { } nextStatus && item.Status != nextStatus)
            {
                item.Status = nextStatus;
                modified = true;
                if (item.IsClosed && !wasClosed)
                {
                    item.CompletedAt = now;
                    if (nextStatus == BotWorkItemStatus.Done && item.Progress is < 100)
                    {
                        item.Progress = 100;
                    }
                    schedulesChanged |= StopLinkedSchedules(bot, item.Id);
                }
                else if (!item.IsClosed && wasClosed)
                {
                    item.CompletedAt = null;
                }
            }
            if (updateQuestion && !string.Equals(item.Question, normalizedQuestion, StringComparison.Ordinal))
            {
                item.Question = normalizedQuestion;
                modified = true;
            }
            if (updateOptions && !item.Options.SequenceEqual(normalizedOptions!, StringComparer.Ordinal))
            {
                item.Options = [.. normalizedOptions!];
                modified = true;
            }
            if (updateMeta && !string.Equals(item.Meta, normalizedMeta, StringComparison.Ordinal))
            {
                item.Meta = normalizedMeta;
                modified = true;
            }
            if (updateStartAt && item.StartAt != startAt)
            {
                item.StartAt = startAt;
                modified = true;
            }
            if (updateDueAt && item.DueAt != dueAt)
            {
                item.DueAt = dueAt;
                modified = true;
            }
            if (item.StartAt is { } s && item.DueAt is { } d && s > d)
            {
                (item.StartAt, item.DueAt) = (item.DueAt, item.StartAt);
                modified = true;
            }
            if (isAllDay is { } allDay && item.IsAllDay != allDay)
            {
                item.IsAllDay = allDay;
                modified = true;
            }
            if (priority is { } nextPriority && item.Priority != nextPriority)
            {
                item.Priority = nextPriority;
                modified = true;
            }
            if (updateProgress && item.Progress != normalizedProgress)
            {
                item.Progress = normalizedProgress;
                modified = true;
            }
            if (updateDependsOn)
            {
                var nextDeps = NormalizeWorkItemDependencies(bot, item.Id, dependsOn);
                if (!item.DependsOn.SequenceEqual(nextDeps, StringComparer.Ordinal))
                {
                    item.DependsOn = nextDeps;
                    modified = true;
                }
            }

            if (!modified) return false;
            item.UpdatedAt = now;
            return true;
        });

        if (!found) return null;
        if (changed)
        {
            var bot = FindBot(botId);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Items, bot));
            if (schedulesChanged)
            {
                Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Schedules, bot));
            }
        }
        return FindBot(botId)?.Items.FirstOrDefault(i => i.Id == itemId) ?? updatedItem;
    }

    public BotWorkItem? SetWorkItemStatus(string botId, string itemId, BotWorkItemStatus status, string? meta = null, bool updateMeta = false) =>
        UpdateWorkItem(botId, itemId, status: status, meta: meta, updateMeta: updateMeta);

    public bool DeleteWorkItem(string botId, string itemId)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(itemId)) return false;

        var schedulesRemoved = false;
        var removed = _store.TryUpdate(doc =>
        {
            if (doc.Bots.FirstOrDefault(b => b.Id == botId) is not { } bot) return false;
            if (bot.Items.RemoveAll(i => i.Id == itemId) == 0) return false;
            foreach (var other in bot.Items)
            {
                other.DependsOn.RemoveAll(depId => string.Equals(depId, itemId, StringComparison.Ordinal));
            }
            schedulesRemoved = bot.Schedules.RemoveAll(s => !s.IsBuiltIn && string.Equals(s.WorkItemId, itemId, StringComparison.Ordinal)) > 0;
            return true;
        });
        if (!removed) return false;

        var updatedBot = FindBot(botId);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Items, updatedBot));
        if (schedulesRemoved)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Schedules, updatedBot));
        }
        return true;
    }

    /// <summary>
    /// Normalizes a work item's prerequisite list: trims/deduplicates, removes self/unknown ids, and drops any
    /// dependency that would introduce a cycle in the bot's work item dependency graph.
    /// </summary>
    private static List<string> NormalizeWorkItemDependencies(BotDefinition bot, string itemId, IReadOnlyList<string>? raw)
    {
        if (raw is null || raw.Count == 0) return [];
        var byId = bot.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var result = new List<string>(raw.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in raw)
        {
            var depId = entry?.Trim();
            if (string.IsNullOrWhiteSpace(depId)
                || string.Equals(depId, itemId, StringComparison.Ordinal)
                || !byId.ContainsKey(depId)
                || !seen.Add(depId))
            {
                continue;
            }
            if (CreatesDependencyCycle(byId, itemId, depId))
            {
                continue;
            }
            result.Add(depId);
        }
        return result;
    }

    private static bool CreatesDependencyCycle(Dictionary<string, BotWorkItem> byId, string sourceId, string candidateDepId)
    {
        // Adding edge sourceId -> candidateDepId creates a cycle iff sourceId is reachable from candidateDepId.
        var stack = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        stack.Push(candidateDepId);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (string.Equals(current, sourceId, StringComparison.Ordinal)) return true;
            if (!visited.Add(current)) continue;
            if (byId.TryGetValue(current, out var node))
            {
                foreach (var next in node.DependsOn)
                {
                    if (!visited.Contains(next))
                    {
                        stack.Push(next);
                    }
                }
            }
        }
        return false;
    }

    public void ResolveWorkItem(string botId, string itemId, string? chosenOption = null)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(botId) || string.IsNullOrWhiteSpace(itemId)) return;
        var chosen = NormalizeOptionalText(chosenOption);
        var schedulesChanged = false;
        var updated = _store.TryUpdate(doc =>
        {
            if (doc.Bots.FirstOrDefault(b => b.Id == botId) is not { } bot
                || bot.Items.FirstOrDefault(i => i.Id == itemId) is not { } item)
            {
                return false;
            }
            var now = DateTimeOffset.UtcNow;
            item.Status = BotWorkItemStatus.Done;
            item.CompletedAt = now;
            if (item.Progress is < 100) item.Progress = 100;
            if (chosen is not null) item.Meta = chosen;
            item.UpdatedAt = now;
            schedulesChanged = StopLinkedSchedules(bot, item.Id);
            return true;
        });
        if (updated)
        {
            var bot = FindBot(botId);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Items, bot));
            if (schedulesChanged)
            {
                Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Schedules, bot));
            }
        }
    }

    private static bool StopLinkedSchedules(BotDefinition bot, string workItemId)
    {
        var changed = false;
        foreach (var s in bot.Schedules)
        {
            if (!s.IsBuiltIn
                && s.StopWhenWorkItemClosed
                && string.Equals(s.WorkItemId, workItemId, StringComparison.Ordinal)
                && (s.Enabled || !s.IsCompleted || s.NextRunAt is not null))
            {
                s.Enabled = false;
                s.IsCompleted = true;
                s.NextRunAt = null;
                changed = true;
            }
        }
        return changed;
    }

    private static string? NormalizeOptionalText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string> NormalizeWorkItemOptions(IReadOnlyList<string>? options)
    {
        if (options is null || options.Count == 0) return [];
        List<string> list = [with(capacity: options.Count)];
        foreach (var opt in options)
        {
            var trimmed = opt?.Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                list.Add(trimmed);
            }
        }
        return list;
    }

    public ProjectItem? OpenFile(string botId, string filePath) => OpenFile(botId, filePath, null, null, null);

    public ProjectItem? OpenFile(string botId, string filePath, int? line, int? column = null) => OpenFile(botId, filePath, line, column, null);

    public ProjectItem? OpenFile(string botId, string filePath, int? line, int? column, int? length)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null || string.IsNullOrWhiteSpace(filePath)) return null;

        var backing = EnsureBackingProject(bot);
        var existing = backing.Items.FirstOrDefault(i => i.Kind == ProjectItemKind.File && _paths.Equals(i.FilePath, filePath));
        if (existing is not null)
        {
            backing.ActiveItemId = existing.Id;
            if (!IsBotMode || _store.Current.ActiveBotId != botId || _isCalendarActive)
            {
                SelectBot(botId);
            }
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, bot, Item: existing));
            if (line is >= 1) BotServiceStrings.FileLineNavigationHandler?.Invoke(existing.Id, line.Value, column, length);
            return existing;
        }

        var item = new ProjectItem
        {
            Kind = ProjectItemKind.File,
            FilePath = filePath,
            Title = Path.GetFileName(filePath),
        };
        if (line is >= 1) BotServiceStrings.FileLineNavigationHandler?.Invoke(item.Id, line.Value, column, length);
        backing.Items.Add(item);
        backing.ActiveItemId = item.Id;

        if (!IsBotMode || _store.Current.ActiveBotId != botId || _isCalendarActive)
        {
            SelectBot(botId);
        }
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Files, bot, Item: item));
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, bot, Item: item));
        return item;
    }

    public ProjectItem? OpenWebPreview(string botId, string urlOrHtmlPath)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var trimmed = (urlOrHtmlPath ?? string.Empty).Trim();
        if (bot is null || trimmed.Length == 0) return null;

        var backing = EnsureBackingProject(bot);
        if (!trimmed.Contains("://", StringComparison.Ordinal) && PreviewUrlPolicy.IsHtmlFilePath(trimmed))
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(trimmed);
            }
            catch (Exception)
            {
                return null;
            }

            var existingHtml = backing.Items.FirstOrDefault(i =>
                i.Kind == ProjectItemKind.WebPreview && _paths.Equals(i.PreviewFilePath, fullPath));
            if (existingHtml is not null)
            {
                backing.ActiveItemId = existingHtml.Id;
                if (!IsBotMode || _store.Current.ActiveBotId != botId) SelectBot(botId);
                Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, bot, Item: existingHtml));
                return existingHtml;
            }

            var htmlItem = new ProjectItem
            {
                Kind = ProjectItemKind.WebPreview,
                PreviewFilePath = fullPath,
                Title = Path.GetFileName(fullPath),
            };
            backing.Items.Add(htmlItem);
            backing.ActiveItemId = htmlItem.Id;
            if (!IsBotMode || _store.Current.ActiveBotId != botId) SelectBot(botId);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Files, bot, Item: htmlItem));
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, bot, Item: htmlItem));
            return htmlItem;
        }

        var decision = PreviewUrlPolicy.Evaluate(PreviewUrlPolicy.NormalizeUserInput(trimmed));
        if (decision.Kind != PreviewUrlDecisionKind.Allow || decision.NormalizedUri is not { } allowedUri)
        {
            return null;
        }

        var canonicalUrl = PreviewUrlPolicy.NormalizeForDeduplication(allowedUri);
        var existingUrl = backing.Items.FirstOrDefault(i =>
            i.Kind == ProjectItemKind.WebPreview
            && string.IsNullOrWhiteSpace(i.PreviewFilePath)
            && string.Equals(PreviewUrlPolicy.NormalizeForDeduplication(i.PreviewUrl), canonicalUrl, StringComparison.Ordinal));
        if (existingUrl is not null)
        {
            backing.ActiveItemId = existingUrl.Id;
            if (!IsBotMode || _store.Current.ActiveBotId != botId) SelectBot(botId);
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, bot, Item: existingUrl));
            return existingUrl;
        }

        var urlItem = new ProjectItem
        {
            Kind = ProjectItemKind.WebPreview,
            PreviewUrl = allowedUri.AbsoluteUri,
            Title = PreviewUrlPolicy.FormatTabTitle(allowedUri),
        };
        backing.Items.Add(urlItem);
        backing.ActiveItemId = urlItem.Id;
        if (!IsBotMode || _store.Current.ActiveBotId != botId) SelectBot(botId);
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Files, bot, Item: urlItem));
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, bot, Item: urlItem));
        return urlItem;
    }

    public Project GetBackingProject(BotDefinition bot)
    {
        EnsureLoaded();
        return EnsureBackingProject(bot);
    }

    public BotDefinition? FindBotByBackingProjectId(string projectId)
    {
        if (!projectId.StartsWith(BackingProjectPrefix, StringComparison.Ordinal)) return null;
        var botId = projectId[BackingProjectPrefix.Length..];
        return FindBot(botId);
    }

    public ProjectItem? FindItem(string itemId)
    {
        EnsureLoaded();
        if (_groupMemberItems.TryGetValue(itemId, out var groupItem)) return groupItem;
        foreach (var project in _backingProjects.Values)
        {
            var found = project.Items.FirstOrDefault(i => i.Id == itemId);
            if (found is not null) return found;
        }
        return null;
    }

    public BotDefinition? FindItemOwner(string itemId)
    {
        EnsureLoaded();
        foreach (var (botId, project) in _backingProjects)
        {
            if (project.Items.Any(i => i.Id == itemId))
            {
                return FindBot(botId);
            }
        }
        return _store.Current.Bots.FirstOrDefault(b => b.Chats.Any(c => c.Id == itemId && c.IsOpen));
    }

    public void ActivateBackingItem(string botId, string itemId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null) return;
        var backing = EnsureBackingProject(bot);
        if (backing.Items.All(i => i.Id != itemId)) return;
        backing.ActiveItemId = itemId;

        var chat = bot.Chats.FirstOrDefault(c => c.Id == itemId);
        if (chat is not null && bot.ActiveChatId != chat.Id)
        {
            _store.Update(d =>
            {
                if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
                {
                    target.ActiveChatId = chat.Id;
                }
                if (d.ActiveBotId == botId) d.ActiveChatId = chat.Id;
            });
        }
        Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.ActiveChat, FindBot(botId), chat, backing.Items.FirstOrDefault(i => i.Id == itemId)));
    }

    public void CloseBackingItem(string botId, string itemId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        if (bot is null) return;
        if (bot.Chats.Any(c => c.Id == itemId))
        {
            CloseChat(botId, itemId);
            return;
        }
        if (_backingProjects.TryGetValue(botId, out var backing)
            && backing.Items.FirstOrDefault(i => i.Id == itemId) is { } fileItem)
        {
            RetireAndMutate([itemId], () =>
            {
                backing.Items.Remove(fileItem);
                if (backing.ActiveItemId == itemId)
                {
                    backing.ActiveItemId = backing.Items.FirstOrDefault()?.Id;
                }
                Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Files, bot, Item: fileItem));
            });
        }
    }

    public void SetDockLayout(string botId, string? layout)
    {
        EnsureLoaded();
        var current = _store.Current.Bots.FirstOrDefault(b => b.Id == botId)?.DockLayout;
        if (string.Equals(current, layout, StringComparison.Ordinal))
        {
            if (_backingProjects.TryGetValue(botId, out var existing))
            {
                existing.DockLayout = layout;
            }
            return;
        }
        if (_backingProjects.TryGetValue(botId, out var backing))
        {
            backing.DockLayout = layout;
        }
        _store.Update(d =>
        {
            if (d.Bots.FirstOrDefault(b => b.Id == botId) is { } target)
            {
                target.DockLayout = layout;
            }
        });
    }

    public string GetHomePath(BotDefinition bot) => Home.GetHomePath(bot);

    public int TotalNeedsAttentionCount()
    {
        EnsureLoaded();
        var count = 0;
        foreach (var bot in _store.Current.Bots)
        {
            var botCount = bot.Items.Count(i => i.Status == BotWorkItemStatus.NeedsYou);
            var now = DateTimeOffset.UtcNow;
            foreach (var ch in bot.Channels)
            {
                if (!ch.Enabled) continue;
                botCount += ch.Access.PendingRequests.Count(r => r.ExpiresAt > now);
            }
            foreach (var chat in bot.Chats)
            {
                if (chat.Status == BotChatStatus.NeedsYou
                    || (_activity is not null && _activity.Of(chat.Id) == ItemActivity.Waiting))
                {
                    botCount++;
                }
            }
            if (botCount == 0 && bot.IsUnread)
            {
                botCount = 1;
            }
            count += botCount;
        }
        return count;
    }

    public bool HasWorkingBots()
    {
        EnsureLoaded();
        foreach (var bot in _store.Current.Bots)
        {
            if (bot.Items.Any(i => i.Status == BotWorkItemStatus.Working)) return true;
            foreach (var chat in bot.Chats)
            {
                if (chat.Status == BotChatStatus.Working
                    || (_activity is not null && _activity.Of(chat.Id) == ItemActivity.Working))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public bool MutateSchedules(string botId, Func<List<BotSchedule>, bool> mutate)
    {
        EnsureLoaded();
        if (FindBot(botId) is null) return false;
        var changed = _store.TryUpdate(d =>
            d.Bots.FirstOrDefault(b => b.Id == botId) is { } target && mutate(target.Schedules));
        if (changed)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Schedules, FindBot(botId)));
        }
        return changed;
    }

    public BotDefinition? FindBotByChatId(string chatId)
    {
        EnsureLoaded();
        return _store.Current.Bots.FirstOrDefault(b => b.Chats.Any(c => c.Id == chatId));
    }

    public ProjectItem? EnsureChatOpenInBackground(string botId, string chatId)
    {
        EnsureLoaded();
        var bot = FindBot(botId);
        var chat = bot?.Chats.FirstOrDefault(c => c.Id == chatId);
        if (bot is null || chat is null) return null;

        var wasClosed = !chat.IsOpen || chat.Status == BotChatStatus.Closed;
        if (wasClosed)
        {
            _store.Update(d =>
            {
                if (d.Bots.FirstOrDefault(b => b.Id == botId)?.Chats.FirstOrDefault(c => c.Id == chatId) is not { } target) return;
                target.IsOpen = true;
                if (target.Status == BotChatStatus.Closed) target.Status = BotChatStatus.Idle;
                target.ClosedAt = null;
            });
        }

        if (!TryGetOpenChat(botId, chatId, out var updated, out var updatedChat))
        {
            return null;
        }
        var backing = EnsureBackingProject(updated);
        var item = backing.Items.FirstOrDefault(i => i.Id == chatId);
        if (item is null)
        {
            item = ToProjectItem(updated, updatedChat);
            backing.Items.Add(item);
        }
        if (wasClosed)
        {
            Changed?.Invoke(this, new BotChangedEventArgs(BotChangeKind.Chats, updated, updatedChat, item));
        }
        return item;
    }

    private List<string> CollectBotItemIds(BotDefinition bot)
    {
        HashSet<string> ids = [with(StringComparer.Ordinal)];
        foreach (var chat in bot.Chats)
        {
            ids.Add(chat.Id);
        }
        if (_backingProjects.TryGetValue(bot.Id, out var backing))
        {
            foreach (var item in backing.Items)
            {
                ids.Add(item.Id);
            }
        }
        return [.. ids];
    }

    /// <summary>
    /// Single owner-specific retirement path: captures active tab/session owners before mutating bot state, always
    /// starts release of the captured owners even when an observer throws, and never touches a reopened successor.
    /// </summary>
    private void RetireAndMutate(
        IReadOnlyList<string> itemIds,
        Action mutate,
        Func<string, bool>? isPermanentlyDeleted = null)
    {
        var tabs = _tabs?.Invoke();
        if (tabs is null)
        {
            mutate();
            return;
        }

        List<(string ItemId, Func<Task>? Handle)> captured = [with(capacity: itemIds.Count)];

        ExceptionDispatchInfo? primaryError = null;
        try
        {
            foreach (var itemId in itemIds)
            {
                captured.Add((itemId, tabs.CaptureForRelease(itemId)));
            }
            mutate();
        }
        catch (Exception ex)
        {
            primaryError = ExceptionDispatchInfo.Capture(ex);
        }

        // Single post-delete check (never for close) if an observer attached while a permanent delete was committing.
        if (isPermanentlyDeleted is not null)
        {
            foreach (var itemId in itemIds)
            {
                if (!isPermanentlyDeleted(itemId)) continue;
                try
                {
                    if (tabs.CaptureForRelease(itemId) is { } residual)
                    {
                        captured.Add((itemId, residual));
                    }
                }
                catch when (primaryError is not null)
                {
                }
            }
        }

        var swallowSync = primaryError is not null;
        HashSet<string> handled = [with(StringComparer.Ordinal)];
        foreach (var (itemId, handle) in captured)
        {
            handled.Add(itemId);
            if (handle is not null)
            {
                StartRelease(handle, swallowSync);
            }
        }
        if (primaryError is not null)
        {
            foreach (var itemId in itemIds)
            {
                if (!handled.Contains(itemId))
                {
                    var id = itemId;
                    StartRelease(() => tabs.WaitForReleaseAsync(id), swallowSyncError: true);
                }
            }
        }

        primaryError?.Throw();
    }

    private static void StartRelease(Func<Task> release, bool swallowSyncError)
    {
        try
        {
            var task = release();
            if (swallowSyncError)
            {
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            }
        }
        catch when (swallowSyncError)
        {
        }
    }

    private BotDefinition? FindBot(string botId) => _store.Current.Bots.FirstOrDefault(b => b.Id == botId);

    private Project EnsureBackingProject(BotDefinition bot)
    {
        var homePath = Home.GetHomePath(bot);
        if (!_backingProjects.TryGetValue(bot.Id, out var project))
        {
            project = new Project
            {
                Id = BackingProjectPrefix + bot.Id,
                Name = bot.Name,
                Path = homePath,
                Color = bot.Color,
                DockLayout = bot.DockLayout,
                ActiveItemId = bot.ActiveChatId,
                CreatedAt = bot.CreatedAt,
            };
            _backingProjects[bot.Id] = project;
        }
        else
        {
            project.Name = bot.Name;
            project.Path = homePath;
            project.Color = bot.Color;
        }

        foreach (var chat in bot.Chats.Where(c => c.IsOpen && c.Kind != BotChatKind.GroupMember))
        {
            if (project.Items.All(i => i.Id != chat.Id))
            {
                project.Items.Add(ToProjectItem(bot, chat));
            }
        }
        if (project.ActiveItemId is null || project.Items.All(i => i.Id != project.ActiveItemId))
        {
            project.ActiveItemId = bot.ActiveChatId is { } active && project.Items.Any(i => i.Id == active)
                ? active
                : project.Items.FirstOrDefault()?.Id;
        }
        return project;
    }

    private ProjectItem ToProjectItem(BotDefinition bot, BotChat chat)
    {
        var agentId = ResolveAgentId(chat.AgentId ?? bot.AgentId);
        var item = new ProjectItem
        {
            Id = chat.Id,
            Kind = ProjectItemKind.Agent,
            AgentId = agentId,
            Title = chat.Title,
            CustomTitle = chat.CustomTitle,
            WorkingDirectory = EffectiveWorkingDirectory(bot, chat),
            Surface = chat.Surface ?? ResolveSurface(agentId),
            AcpSessionId = chat.AcpSessionId,
            CreatedAt = chat.CreatedAt,
        };
        SyncBackingItemLaunch(bot, chat, item);
        return item;
    }

    private void SyncBackingItemLaunch(BotDefinition bot, BotChat chat, ProjectItem item)
    {
        var agentId = ResolveAgentId(item.AgentId ?? chat.AgentId ?? bot.AgentId);
        var effectiveModel = ResolveEffectiveModel(bot, chat, agentId);
        var effectivePermission = !string.IsNullOrWhiteSpace(chat.Permission)
            ? chat.Permission.Trim()
            : BotGroupPermissionModes.ToAgentPermissionMode(bot.PermissionMode);
        var sessionId = string.IsNullOrWhiteSpace(chat.SessionId) ? null : chat.SessionId;
        var effort = string.IsNullOrWhiteSpace(chat.Effort) ? null : chat.Effort.Trim();
        var accountId = string.IsNullOrWhiteSpace(chat.AccountId) ? null : chat.AccountId.Trim();
        var backendRef = ResolveEffectiveBackendRef(bot, chat, agentId);
        var env = chat.Env is { Count: > 0 } ? new Dictionary<string, string>(chat.Env, StringComparer.Ordinal) : null;

        var hasPersistedFields = effectiveModel is not null
            || effort is not null
            || chat.Fast is not null
            || effectivePermission is not null
            || accountId is not null
            || backendRef is not null
            || sessionId is not null
            || env is not null
            || chat.McpServers is not null;

        if (!hasPersistedFields && item.Launch is null)
        {
            return;
        }

        item.Launch ??= new AgentLaunchOptions();
        item.Launch.Model = effectiveModel;
        item.Launch.Effort = effort;
        item.Launch.Fast = chat.Fast;
        item.Launch.Permission = effectivePermission;
        item.Launch.AccountId = accountId;
        item.Launch.BackendRef = backendRef;
        item.Launch.McpServers = chat.McpServers is { } mcps ? [.. mcps] : null;
        if (sessionId is not null)
        {
            item.Launch.SessionId = sessionId;
        }
        if (env is not null)
        {
            item.Launch.Env = env;
        }
        if (!hasPersistedFields
            && item.Launch.Surface is null
            && item.Launch.Env is null
            && item.Launch.TunnelProvider is null
            && string.IsNullOrWhiteSpace(item.Launch.TunnelLoopbackBaseUrl)
            && !item.Launch.ModelPinned
            && !item.Launch.EffortPinned
            && !item.Launch.BackendPinned)
        {
            item.Launch = null;
        }
    }

    private string EffectiveWorkingDirectory(BotDefinition bot, BotChat? chat = null) =>
        !string.IsNullOrWhiteSpace(chat?.WorkingDirectory) ? chat.WorkingDirectory.Trim()
        : string.IsNullOrWhiteSpace(bot.WorkingDirectory) ? Home.GetHomePath(bot) : bot.WorkingDirectory.Trim();

    private static string? NormalizeWorkingDirectory(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : path.Trim();

    private static string? NormalizeGroup(string? group) =>
        string.IsNullOrWhiteSpace(group) ? null : group.Trim();

    private void SyncBackingItemWorkingDirectories(BotDefinition bot)
    {
        if (_backingProjects.TryGetValue(bot.Id, out var backing))
        {
            foreach (var item in backing.Items.Where(i => i.Kind == ProjectItemKind.Agent))
            {
                item.WorkingDirectory = EffectiveWorkingDirectory(bot, bot.Chats.FirstOrDefault(c => c.Id == item.Id));
            }
        }
        foreach (var chat in bot.Chats)
        {
            if (_groupMemberItems.TryGetValue(chat.Id, out var groupItem))
            {
                groupItem.WorkingDirectory = EffectiveWorkingDirectory(bot, chat);
            }
        }
    }

    private static string? ResolveEffectiveModel(BotDefinition bot, BotChat chat, string resolvedAgentId)
    {
        if (!string.IsNullOrWhiteSpace(chat.Model))
        {
            return chat.Model.Trim();
        }
        if (!string.IsNullOrWhiteSpace(bot.Model)
            && (string.IsNullOrWhiteSpace(chat.AgentId)
                || string.Equals(resolvedAgentId, bot.AgentId, StringComparison.OrdinalIgnoreCase)))
        {
            return bot.Model.Trim();
        }
        return null;
    }

    private static string? ResolveEffectiveBackendRef(BotDefinition bot, BotChat chat, string resolvedAgentId)
    {
        if (chat.BackendRef is not null)
        {
            return chat.BackendRef;
        }
        if (!string.IsNullOrWhiteSpace(bot.BackendRef)
            && (string.IsNullOrWhiteSpace(chat.AgentId)
                || string.Equals(resolvedAgentId, bot.AgentId, StringComparison.OrdinalIgnoreCase)))
        {
            return bot.BackendRef.Trim();
        }
        return null;
    }

    private void SyncBackingItemModels(BotDefinition bot)
    {
        if (_backingProjects.TryGetValue(bot.Id, out var backing))
        {
            foreach (var item in backing.Items)
            {
                if (item.Kind != ProjectItemKind.Agent) continue;
                SyncItemModel(bot, item);
            }
        }
        foreach (var chat in bot.Chats)
        {
            if (_groupMemberItems.TryGetValue(chat.Id, out var groupItem))
            {
                SyncItemModel(bot, groupItem, chat);
            }
        }
    }

    private static void SyncItemModel(BotDefinition bot, ProjectItem item, BotChat? knownChat = null)
    {
        var chat = knownChat ?? bot.Chats.FirstOrDefault(c => c.Id == item.Id);
        if (chat is null) return;
        var resolvedAgentId = item.AgentId ?? chat.AgentId ?? bot.AgentId;
        if (string.IsNullOrWhiteSpace(chat.Model))
        {
            var effectiveModel = ResolveEffectiveModel(bot, chat, resolvedAgentId);
            if (effectiveModel is not null)
            {
                item.Launch ??= new AgentLaunchOptions();
                item.Launch.Model = effectiveModel;
            }
            else
            {
                item.Launch?.Model = null;
            }
        }
        if (chat.BackendRef is null)
        {
            var effectiveBackend = ResolveEffectiveBackendRef(bot, chat, resolvedAgentId);
            if (effectiveBackend is not null)
            {
                item.Launch ??= new AgentLaunchOptions();
                item.Launch.BackendRef = effectiveBackend;
            }
            else
            {
                item.Launch?.BackendRef = null;
            }
        }
        if (item.Launch is not null
            && item.Launch.Model is null
            && item.Launch.SessionId is null
            && item.Launch.Effort is null
            && item.Launch.Fast is null
            && item.Launch.Permission is null
            && item.Launch.AccountId is null
            && item.Launch.BackendRef is null
            && item.Launch.Surface is null
            && item.Launch.Env is null
            && item.Launch.TunnelProvider is null)
        {
            item.Launch = null;
        }
    }

    private string ResolveAgentId(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested) && _catalog.Find(requested) is not null)
        {
            return requested;
        }
        var def = _settings.Current.Agents.DefaultAgentId;
        if (!string.IsNullOrWhiteSpace(def) && _catalog.Find(def) is not null)
        {
            return def;
        }
        var installed = _scanner.Current.Installations
            .Select(i => i.AgentId)
            .FirstOrDefault(id => _catalog.Find(id) is not null);
        return installed ?? _catalog.Definitions.FirstOrDefault()?.Id ?? "claude";
    }

    private AgentSurface ResolveRequestedSurface(string? requestedSurface, string agentId)
    {
        if (string.Equals(requestedSurface?.Trim(), "gui", StringComparison.OrdinalIgnoreCase))
            return AgentSurface.Gui;
        if (string.Equals(requestedSurface?.Trim(), "terminal", StringComparison.OrdinalIgnoreCase))
            return AgentSurface.Terminal;
        return ResolveSurface(agentId);
    }

    private AgentSurface ResolveSurface(string agentId)
    {
        var definition = _catalog.Find(agentId);
        if (definition is null) return AgentSurface.Terminal;
        return AgentSurfaceResolver.Resolve(definition, _settings.Current.Agents, null, acpAvailable: true);
    }
}
