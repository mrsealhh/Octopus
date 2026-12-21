using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Octopus.Mobile.Workspace;

public enum HostLink
{
    Offline,
    Lan,
    Relay,
}

public enum SessionKind
{
    Terminal,
    Agent,
}

public enum SessionActivity
{
    Idle,
    Working,
    Waiting,
    Error,
}

public enum SessionOutcome
{
    None,
    Completed,
    Error,
}

public enum BotDetailTab
{
    Sessions = 0,
    Home = 1,
    Channels = 2,
    Settings = 3,
}

public enum RemoteFileKind
{
    Text,
    Markdown,
    Image,
    Video,
    Binary,
}

public enum AccessOutcome
{
    Succeeded,
    WrongPassword,
    NotAPassword,
    HostOffline,
    Failed,
}

public sealed record AgentOption(
    string Id,
    string Name,
    string Initial,
    string Color,
    IReadOnlyList<string> Models,
    IReadOnlyList<string> Efforts,
    bool SupportsAcp = false,
    bool DefaultGui = false);

public sealed record NewSessionRequest(
    SessionKind Kind,
    string? AgentId = null,
    string? Model = null,
    string? Effort = null,
    string? Prompt = null,
    bool UseGui = true);

public sealed record AccountDevice(
    string Id,
    string Name,
    bool IsCurrent,
    bool IsOnline,
    DateTimeOffset? LastSeen,
    string? Platform);

public sealed record RemoteBranchWorkspace(
    string Id,
    string Name,
    string Branch,
    string Path,
    bool IsDirty,
    int ChangedFiles);

public sealed record RemoteFileEntry(
    string Name,
    string Path,
    bool IsDirectory,
    long SizeBytes = 0,
    RemoteFileKind Kind = RemoteFileKind.Text);

public sealed record RemoteFileContent(
    string Path,
    string Name,
    RemoteFileKind Kind,
    string? Text = null,
    byte[]? Bytes = null,
    Uri? MediaUri = null,
    string? MimeType = null);

public sealed record RemoteChange(
    string Path,
    string Status,
    int AddedLines,
    int RemovedLines,
    string DiffPreview);

public sealed record PairingAttempt(
    string HostName,
    string Code,
    string PairingUri,
    Task<bool> Completion,
    Action? CancelAction = null,
    string? TargetKey = null,
    string? HostId = null,
    Task<string>? CodeTask = null,
    Func<string?>? ErrorProvider = null)
{
    public void Cancel() => CancelAction?.Invoke();

    public string? ErrorMessage => ErrorProvider?.Invoke();
}

public sealed record PendingApproval(
    string Id,
    RemoteHost Host,
    RemoteProject Project,
    RemoteSession Session,
    string Title,
    string CommandSummary,
    string RiskLevel,
    bool IsResolved = false,
    string? Resolution = null);

public sealed record ConversationStep(
    string Verb,
    string Target,
    bool Failed = false);

public sealed record ConversationQuestionChoice(
    string Id,
    string Label,
    string? Detail = null);

public sealed record ConversationQuestionField(
    string Id,
    string Prompt,
    bool MultiSelect,
    bool AllowFreeText,
    IReadOnlyList<ConversationQuestionChoice> Choices);

public sealed record ConversationQuestion(
    string EntryId,
    string Title,
    IReadOnlyList<ConversationQuestionField> Fields,
    bool IsResolved = false,
    string? ResolvedSummary = null);

public sealed record ConversationEntry(
    string Id,
    bool IsUser,
    string Markdown,
    DateTimeOffset Timestamp,
    IReadOnlyList<ConversationStep>? Steps = null,
    PendingApproval? Approval = null,
    ConversationQuestion? Question = null);

public sealed record BotCalendarEntry(
    string Id,
    string BotId,
    string BotName,
    string Title,
    string CronSummary,
    DateTimeOffset NextRunAt,
    bool IsEnabled);

public sealed record BotChannelBinding(
    string Id,
    string AppId,
    string ChannelName,
    string Status,
    bool Connected);

public sealed record BotDocumentContent(
    string FileName,
    string Text,
    byte[] RawBytes,
    bool CanSave);

public sealed record MobileCloudMachine(
    string Id,
    string Name,
    string? DeviceId,
    string State,
    string Stage,
    bool Online,
    bool Throttled,
    int CpuMilli,
    int MemoryMb,
    int DiskGb,
    int TrafficGb,
    long TotalTrafficBytes,
    long TrafficLimitBytes,
    long DiskPeakBytes,
    long DiskLimitBytes,
    string? LastError)
{
    public bool IsRunning => string.Equals(State, "running", StringComparison.OrdinalIgnoreCase);
    public bool IsHibernated => string.Equals(State, "hibernated", StringComparison.OrdinalIgnoreCase);
    public bool IsTransitioning => State is "provisioning" or "starting" or "stopping";
}

public sealed partial class RemoteBotWorkItem : ObservableObject
{
    public RemoteBotWorkItem(RemoteBot bot, string id, int number, string title, string status = "planned")
    {
        Bot = bot;
        Id = id;
        Number = number;
        Title = title;
        Status = status;
    }

    public RemoteBot Bot { get; }
    public string Id { get; }
    public int Number { get; }
    [ObservableProperty] public partial string Title { get; set; }
    [ObservableProperty] public partial string Status { get; set; }
    [ObservableProperty] public partial string? Question { get; set; }
    [ObservableProperty] public partial IReadOnlyList<string> Options { get; set; } = [];
    [ObservableProperty] public partial string? ChatId { get; set; }
    [ObservableProperty] public partial string? Meta { get; set; }
    [ObservableProperty] public partial DateTimeOffset? StartAt { get; set; }
    [ObservableProperty] public partial DateTimeOffset? DueAt { get; set; }
    [ObservableProperty] public partial int? Progress { get; set; }

    public bool IsClosed => string.Equals(Status, "done", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "canceled", StringComparison.OrdinalIgnoreCase);

    public bool IsNeedsYou => string.Equals(Status, "needsYou", StringComparison.OrdinalIgnoreCase);
}

public sealed partial class RemoteHost : ObservableObject
{
    public RemoteHost(string id, string name, HostLink link, bool isPaired)
    {
        Id = id;
        Name = name;
        Link = link;
        IsPaired = isPaired;
    }

    public string Id { get; }
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial HostLink Link { get; set; }
    [ObservableProperty] public partial bool IsPaired { get; set; }
    [ObservableProperty] public partial bool IsConnecting { get; set; }
    [ObservableProperty] public partial bool AcceptsPassword { get; set; }
    [ObservableProperty] public partial bool IsCloud { get; set; }
    [ObservableProperty] public partial string? CloudMachineId { get; set; }
    [ObservableProperty] public partial string? CloudState { get; set; }
    [ObservableProperty] public partial string? CloudStage { get; set; }
    public DateTimeOffset? LastSeen { get; set; }
    public string? Platform { get; set; }
    public ObservableCollection<RemoteProject> Projects { get; } = [];
    public ObservableCollection<RemoteBot> Bots { get; } = [];
    public ObservableCollection<RemoteBotGroup> BotGroups { get; } = [];
    [ObservableProperty] public partial IReadOnlyList<AgentOption> Agents { get; set; } = [];

    public bool IsOnline => Link != HostLink.Offline;

    public bool IsCloudHibernated => IsCloud && string.Equals(CloudState, "hibernated", StringComparison.OrdinalIgnoreCase);
}

public sealed partial class RemoteProject : ObservableObject
{
    public RemoteProject(RemoteHost host, string id, string name, string path, string color)
    {
        Host = host;
        Id = id;
        Name = name;
        Path = path;
        Color = color;
    }

    public RemoteHost Host { get; }
    public string Id { get; }
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string Path { get; set; }
    [ObservableProperty] public partial string Color { get; set; }
    public string? GroupId { get; set; }
    public ObservableCollection<RemoteSession> Sessions { get; } = [];
    public ObservableCollection<RemoteBranchWorkspace> Workspaces { get; } = [];
}

public sealed partial class RemoteSession : ObservableObject
{
    public RemoteSession(
        RemoteProject project,
        string id,
        string title,
        SessionKind kind,
        string? agentId,
        string? subtitle,
        SessionActivity activity,
        bool isGuiConversation = false)
    {
        Project = project;
        Id = id;
        Title = title;
        Kind = kind;
        AgentId = agentId;
        Subtitle = subtitle;
        Activity = activity;
        IsGuiConversation = isGuiConversation;
    }

    public RemoteProject Project { get; }
    public string Id { get; }
    [ObservableProperty] public partial string Title { get; set; }
    public SessionKind Kind { get; }
    public string? AgentId { get; }
    [ObservableProperty] public partial string? Subtitle { get; set; }
    [ObservableProperty] public partial SessionActivity Activity { get; set; }
    [ObservableProperty] public partial string? Summary { get; set; }
    public bool IsGuiConversation { get; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastActivityAt { get; set; } = DateTimeOffset.UtcNow;
    public SessionOutcome LastOutcome { get; set; }
    public string? OriginDevice { get; set; }
    public string? OriginSession { get; set; }
}

public sealed partial class RemoteBot : ObservableObject
{
    public RemoteBot(RemoteHost host, string id, string name, string agentId, string roleSummary, string color)
    {
        Host = host;
        Id = id;
        Name = name;
        AgentId = agentId;
        RoleSummary = roleSummary;
        Color = color;
    }

    public RemoteHost Host { get; }
    public string Id { get; }
    [ObservableProperty] public partial string Name { get; set; }
    public string AgentId { get; }
    [ObservableProperty] public partial string RoleSummary { get; set; }
    public string Color { get; }
    [ObservableProperty] public partial string SoulMarkdown { get; set; } = string.Empty;
    [ObservableProperty] public partial string MemoryMarkdown { get; set; } = string.Empty;
    [ObservableProperty] public partial string HomePath { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial bool IsOnline { get; set; } = true;
    public ObservableCollection<BotChannelBinding> Channels { get; } = [];
    public ObservableCollection<BotCalendarEntry> Schedules { get; } = [];
    public ObservableCollection<RemoteBotWorkItem> Items { get; } = [];
    public ObservableCollection<RemoteSession> Sessions { get; } = [];
}

public sealed partial class RemoteBotGroup : ObservableObject
{
    public RemoteBotGroup(RemoteHost host, string id, string name, IReadOnlyList<string> memberNames)
    {
        Host = host;
        Id = id;
        Name = name;
        MemberNames = memberNames;
    }

    public RemoteHost Host { get; }
    public string Id { get; }
    [ObservableProperty] public partial string Name { get; set; }
    public IReadOnlyList<string> MemberNames { get; }
    [ObservableProperty] public partial string LastMessagePreview { get; set; } = string.Empty;
}
