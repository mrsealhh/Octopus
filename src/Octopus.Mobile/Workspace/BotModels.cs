using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Octopus.Mobile.Workspace;

public sealed record BotModelChoice(string Id, string Label);

/// <summary>A Bot hosted on a paired <see cref="RemoteHost"/>, with its multi-chat sessions, connectors, and work items.</summary>
public sealed partial class RemoteBot : ObservableObject
{
    public RemoteBot(RemoteHost host, string id, string name, string homePath)
    {
        Host = host;
        Id = id;
        Name = name;
        HomePath = homePath;
        BackingProject = new RemoteProject(host, "bot:" + id, name, homePath);
    }

    /// <summary>Canonical identity for the default Octopus Bot created automatically on first sign-in.</summary>
    public const string DefaultOctopusName = "Octopus";
    public const string DefaultOctopusSlug = "octopus";
    public const string DefaultOctopusIcon = "app-logo";
    public const string DefaultOctopusColor = "#F97316";
    public const string DefaultOctopusTemplateId = "octopus-default";

    public RemoteHost Host { get; }
    public string Id { get; }
    /// <summary>Synthetic backing project pointing at the Bot's home directory so chats open in <c>ConversationPage</c>/<c>TerminalPage</c> and files open in <c>FilesPage</c>.</summary>
    public RemoteProject BackingProject { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesAppLogo))]
    public partial string Name { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesAppLogo))]
    public partial string Slug { get; set; } = "bot";
    [ObservableProperty] public partial string AgentId { get; set; } = "claude";
    [ObservableProperty] public partial string? DefaultModelId { get; set; }
    [ObservableProperty] public partial string? PermissionMode { get; set; }
    [ObservableProperty] public partial bool CanEditDefaultModel { get; set; }
    [ObservableProperty] public partial string Color { get; set; } = "#5b5bd6";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesAppLogo))]
    public partial string? Icon { get; set; }

    /// <summary>True when this Bot should render the built-in Octopus app logo as its avatar.</summary>
    public bool UsesAppLogo =>
        string.Equals(Icon, DefaultOctopusIcon, StringComparison.OrdinalIgnoreCase)
        || string.Equals(Slug, DefaultOctopusSlug, StringComparison.OrdinalIgnoreCase)
        || string.Equals(Name, DefaultOctopusName, StringComparison.OrdinalIgnoreCase);
    [ObservableProperty] public partial string? SoulSummary { get; set; }
    [ObservableProperty] public partial string HomePath { get; set; }
    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial bool LookAroundEnabled { get; set; } = true;
    [ObservableProperty] public partial int LookAroundIntervalHours { get; set; } = 4;
    [ObservableProperty] public partial bool TidyUpMemoryEnabled { get; set; } = true;
    [ObservableProperty] public partial int StaleAfterDays { get; set; } = 5;
    [ObservableProperty] public partial string WhoCanAsk { get; set; } = "only_you";
    [ObservableProperty] public partial bool NotifyNeedsPermission { get; set; } = true;
    [ObservableProperty] public partial bool NotifyTaskCompleted { get; set; } = true;
    [ObservableProperty] public partial bool NotifyUnableToComplete { get; set; } = true;
    [ObservableProperty] public partial int? MemoryFileCount { get; set; }
    [ObservableProperty] public partial int? SkillCount { get; set; }
    [ObservableProperty] public partial string? HomeChatId { get; set; }
    [ObservableProperty] public partial string? ShareLink { get; set; }

    public ObservableCollection<RemoteBotChat> Chats { get; } = [];
    public ObservableCollection<RemoteBotConnector> Connectors { get; } = [];
    public ObservableCollection<RemoteBotWorkItem> Items { get; } = [];

    public int NeedsAttentionCount =>
        Items.Count(i => string.Equals(i.Status, "needsYou", StringComparison.OrdinalIgnoreCase))
        + Chats.Count(c => c.IsOpen && c.Activity == SessionActivity.Waiting);

    public bool IsWorking =>
        Items.Any(i => string.Equals(i.Status, "working", StringComparison.OrdinalIgnoreCase))
        || Chats.Any(c => c.IsOpen && c.Activity == SessionActivity.Working);

    partial void OnColorChanged(string value) => BackingProject.Color = value;
}

/// <summary>One chat/session belonging to a <see cref="RemoteBot"/> (Home Chat or a parallel sub-chat, active or closed).</summary>
public sealed partial class RemoteBotChat : ObservableObject
{
    public RemoteBotChat(RemoteBot bot, string id, string kind, string title)
    {
        Bot = bot;
        Id = id;
        Kind = kind;
        Title = title;
    }

    public RemoteBot Bot { get; }
    public string Id { get; }
    /// <summary><c>home</c>, <c>chat</c>, <c>automation</c>, <c>connector</c>, or <c>channel</c>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHome), nameof(IsChannel))]
    public partial string Kind { get; set; }
    public bool IsHome => string.Equals(Kind, "home", StringComparison.OrdinalIgnoreCase);
    public bool IsChannel => string.Equals(Kind, "channel", StringComparison.OrdinalIgnoreCase);

    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial string? AgentId { get; set; }
    [ObservableProperty] public partial string? Subtitle { get; set; }
    [ObservableProperty] public partial SessionActivity Activity { get; set; }
    [ObservableProperty] public partial bool IsGui { get; set; } = true;
    [ObservableProperty] public partial bool IsOpen { get; set; } = true;
    [ObservableProperty] public partial DateTimeOffset LastActivityAt { get; set; } = DateTimeOffset.UtcNow;
    [ObservableProperty] public partial DateTimeOffset? ClosedAt { get; set; }

    /// <summary>Wraps this Bot chat as a <see cref="RemoteSession"/> so existing <c>ConversationPage</c> / <c>TerminalPage</c> / <c>SessionWorkspaceOverlay</c> work seamlessly.</summary>
    public RemoteSession ToRemoteSession()
    {
        var agentId = string.IsNullOrWhiteSpace(AgentId) ? Bot.AgentId : AgentId;
        var existing = Bot.BackingProject.Sessions.FirstOrDefault(s => s.Id == Id);
        if (existing is not null && existing.IsGui == IsGui && string.Equals(existing.AgentId, agentId, StringComparison.OrdinalIgnoreCase))
        {
            existing.Title = Title;
            existing.Activity = Activity;
            existing.Preview = Subtitle;
            return existing;
        }
        if (existing is not null) Bot.BackingProject.Sessions.Remove(existing);
        var session = new RemoteSession(Bot.BackingProject, Id, SessionKind.Agent, Title)
        {
            AgentId = agentId,
            Detail = Bot.Name,
            IsGui = IsGui,
            Activity = Activity,
            Preview = Subtitle,
        };
        Bot.BackingProject.Sessions.Add(session);
        return session;
    }
}

/// <summary>An external Remote MCP or custom URL connector on a <see cref="RemoteBot"/>.</summary>
public sealed partial class RemoteBotConnector : ObservableObject
{
    public RemoteBotConnector(RemoteBot bot, string id, string appId, string displayName)
    {
        Bot = bot;
        Id = id;
        AppId = appId;
        DisplayName = displayName;
    }

    public RemoteBot Bot { get; }
    public string Id { get; }
    public string AppId { get; }
    public string DisplayName { get; }
    [ObservableProperty] public partial string? Url { get; set; }
    [ObservableProperty] public partial string Transport { get; set; } = "http";
    [ObservableProperty] public partial string AuthMode { get; set; } = "none";
    [ObservableProperty] public partial bool HasSecret { get; set; }
    [ObservableProperty] public partial bool Enabled { get; set; } = true;
}

/// <summary>A tracked work item owned by a <see cref="RemoteBot"/>, supporting 1-tap approval from mobile.</summary>
public sealed partial class RemoteBotWorkItem : ObservableObject
{
    public RemoteBotWorkItem(RemoteBot bot, string id, int number, string title)
    {
        Bot = bot;
        Id = id;
        Number = number;
        Title = title;
    }

    public RemoteBot Bot { get; }
    public string Id { get; }
    public int Number { get; }
    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = "planned";
    [ObservableProperty] public partial string? Question { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> Options { get; set; } = [];
    [ObservableProperty] public partial string? ChatId { get; set; }
    [ObservableProperty] public partial string? Meta { get; set; }
    [ObservableProperty] public partial DateTimeOffset? StartAt { get; set; }
    [ObservableProperty] public partial DateTimeOffset? DueAt { get; set; }
    [ObservableProperty] public partial int? Progress { get; set; }

    public bool IsNeedsYou => string.Equals(Status, "needsYou", StringComparison.OrdinalIgnoreCase);
    public bool IsWorking => string.Equals(Status, "working", StringComparison.OrdinalIgnoreCase);
    public bool IsClosed => string.Equals(Status, "done", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "canceled", StringComparison.OrdinalIgnoreCase);
}

public sealed record CreateRemoteBotRequest(
    string Name,
    string? AgentId = null,
    string? Color = null,
    string? TemplateId = null,
    string? Soul = null,
    string? Model = null,
    string? Surface = null);

public sealed record CreateRemoteBotChatRequest(
    string? AgentId = null,
    string? Title = null);

/// <summary>Snapshot of a user-owned Bot Markdown document (<c>SOUL.md</c> or <c>MEMORY.md</c>) with its original raw bytes for safe conditional writes.</summary>
public sealed record BotDocumentContent(
    string FileName,
    string Content,
    byte[] RawBytes,
    bool CanSave);
