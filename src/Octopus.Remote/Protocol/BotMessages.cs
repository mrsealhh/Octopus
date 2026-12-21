namespace Octopus.Remote.Protocol;

/// <summary>Snapshot of one Bot on a host, including its chats (active &amp; closed), connectors, and work items.</summary>
public sealed class BotMessage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "bot";
    public string AgentId { get; set; } = "claude";
    public string? Model { get; set; }
    /// <summary>Optional default backend ref (e.g. <c>provider:&lt;id&gt;</c>) configured on the host for this bot.</summary>
    public string? BackendRef { get; set; }
    /// <summary>Version 1 hosts support editing the extended bot settings.</summary>
    public int SettingsVersion { get; set; }
    public string PermissionMode { get; set; } = "same_as_chat";
    public string WhoCanAsk { get; set; } = "only_you";
    public bool NotifyNeedsPermission { get; set; } = true;
    public bool NotifyTaskCompleted { get; set; } = true;
    public bool NotifyUnableToComplete { get; set; } = true;
    public string? DefaultModelId { get; set; }
    public bool CanEditDefaultModel { get; set; }
    public string Color { get; set; } = "#5b5bd6";
    public string? Icon { get; set; }
    public string? Image { get; set; }
    public string? SoulSummary { get; set; }
    public int? MemoryFileCount { get; set; }
    public int? SkillCount { get; set; }
    public string HomePath { get; set; } = "";
    public bool IsPaused { get; set; }
    public bool LookAroundEnabled { get; set; } = true;
    public int LookAroundIntervalHours { get; set; } = 4;
    public bool TidyUpMemoryEnabled { get; set; } = true;
    public int StaleAfterDays { get; set; } = 5;
    public string? HomeChatId { get; set; }
    public string? ShareLink { get; set; }
    public List<BotChatMessage> Chats { get; set; } = [];
    public List<BotConnectorMessage> Connectors { get; set; } = [];
    public List<BotWorkItemMessage> Items { get; set; } = [];
    public List<BotChannelMessage> Channels { get; set; } = [];
}

public sealed class BotListMessage
{
    public List<BotMessage> Bots { get; set; } = [];
}

public sealed class BotChatMessage
{
    public string Id { get; set; } = "";
    public string BotId { get; set; } = "";
    /// <summary><c>home</c>, <c>chat</c>, <c>automation</c>, or <c>connector</c>.</summary>
    public string Kind { get; set; } = "chat";
    public string Title { get; set; } = "";
    public string? AgentId { get; set; }
    public string? Subtitle { get; set; }
    /// <summary><c>idle</c>, <c>working</c>, <c>waiting</c>, or <c>error</c>.</summary>
    public string Activity { get; set; } = ItemActivities.Idle;
    /// <summary><c>gui</c> or <c>terminal</c>.</summary>
    public string Surface { get; set; } = ItemSurfaces.Gui;
    public bool IsOpen { get; set; } = true;
    public DateTimeOffset LastActivityAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ClosedAt { get; set; }
}

public sealed class BotConnectorMessage
{
    public string Id { get; set; } = "";
    public string AppId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Url { get; set; }
    public string? VariableValue { get; set; }
    public string? Description { get; set; }
    public string Transport { get; set; } = "http";
    public string AuthMode { get; set; } = "none";
    public bool HasSecret { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed class BotWorkItemMessage
{
    public string Id { get; set; } = "";
    public int Number { get; set; }
    public string Title { get; set; } = "";
    /// <summary><c>planned</c>, <c>working</c>, <c>needsYou</c>, <c>done</c>, or <c>canceled</c>.</summary>
    public string Status { get; set; } = "planned";
    public string? Question { get; set; }
    public List<string> Options { get; set; } = [];
    public string? ChatId { get; set; }
    public string? Meta { get; set; }
    public DateTimeOffset? StartAt { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public int? Progress { get; set; }
}

public sealed class CreateBotMessage
{
    public string Name { get; set; } = "";
    public string? AgentId { get; set; }
    /// <summary>Optional default model, supported when the host advertises <c>bot.create-model</c>.</summary>
    public string? Model { get; set; }
    /// <summary>Optional default backend ref (e.g. <c>provider:&lt;id&gt;</c>) configured on the host.</summary>
    public string? BackendRef { get; set; }
    /// <summary>Optional preferred chat surface (<c>gui</c> or <c>terminal</c>); defaults to <c>gui</c>.</summary>
    public string? Surface { get; set; }
    public string? Color { get; set; }
    public string? TemplateId { get; set; }
    public string? Soul { get; set; }
}

public sealed class ImportBotMessage
{
    public string ShareLink { get; set; } = "";
}

public sealed class BotRefMessage
{
    public string BotId { get; set; } = "";
}

public sealed class BotDefaultModelsRequest
{
    public string BotId { get; set; } = "";
    public string AgentId { get; set; } = "";
}

public sealed class BotDefaultModelsMessage
{
    public List<AgentChoiceMessage> Models { get; set; } = [];
}

public sealed class UpdateBotMessage
{
    public string BotId { get; set; } = "";
    public string? Name { get; set; }
    public string? AgentId { get; set; }
    /// <summary>Null leaves the model unchanged; an empty string clears the override.</summary>
    public string? Model { get; set; }
    /// <summary>Null leaves the backend unchanged; an empty string clears the override.</summary>
    public string? BackendRef { get; set; }
    public string? PermissionMode { get; set; }
    public string? WhoCanAsk { get; set; }
    public int? LookAroundIntervalHours { get; set; }
    public int? StaleAfterDays { get; set; }
    public bool? NotifyNeedsPermission { get; set; }
    public bool? NotifyTaskCompleted { get; set; }
    public bool? NotifyUnableToComplete { get; set; }
    /// <summary>Null leaves the model unchanged; an empty string follows the harness default.</summary>
    public string? DefaultModelId { get; set; }
    public bool? IsPaused { get; set; }
    public bool? LookAroundEnabled { get; set; }
    public bool? TidyUpMemoryEnabled { get; set; }
}

public sealed class CreateBotChatMessage
{
    public string BotId { get; set; } = "";
    public string? AgentId { get; set; }
    public string? Title { get; set; }
}

public sealed class BotChatRefMessage
{
    public string BotId { get; set; } = "";
    public string ChatId { get; set; } = "";
}

public sealed class RenameBotChatMessage
{
    public string BotId { get; set; } = "";
    public string ChatId { get; set; } = "";
    public string? Title { get; set; }
}

public sealed class ResolveBotItemMessage
{
    public string BotId { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string? ChosenOption { get; set; }
}

public sealed class CreateBotItemMessage
{
    public string BotId { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary><c>planned</c>, <c>working</c>, <c>needsYou</c>, <c>done</c>, or <c>canceled</c>.</summary>
    public string Status { get; set; } = "planned";
    public string? Question { get; set; }
    public List<string> Options { get; set; } = [];
    public string? ChatId { get; set; }
    public string? Meta { get; set; }
    public DateTimeOffset? StartAt { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public int? Progress { get; set; }
}

public sealed class UpdateBotItemMessage
{
    public string BotId { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string? Title { get; set; }
    public string? Status { get; set; }
    public string? Question { get; set; }
    public bool UpdateQuestion { get; set; }
    public List<string>? Options { get; set; }
    public bool UpdateOptions { get; set; }
    public string? Meta { get; set; }
    public bool UpdateMeta { get; set; }
}

public sealed class DeleteBotItemMessage
{
    public string BotId { get; set; } = "";
    public string ItemId { get; set; } = "";
}

/// <summary>
/// Adds a catalog connector to a Bot, or re-configures it when the Bot already has it (the new token replaces the old
/// one). Only connectors that need no browser sign-in can be set up this way. The token is sent once, kept by the host
/// in its secret store, and never returned in a <see cref="BotConnectorMessage"/> (only <c>HasSecret</c> is).
/// </summary>
public sealed class ConfigureBotConnectorMessage
{
    public string BotId { get; set; } = "";
    /// <summary>Optional existing connector id when editing an existing binding (including custom URLs).</summary>
    public string? ConnectorId { get; set; }
    /// <summary>The catalog id (for example <c>luckin</c> or <c>custom-url</c>).</summary>
    public string AppId { get; set; } = "";
    /// <summary>Optional display name (used for custom MCP URL connectors).</summary>
    public string? DisplayName { get; set; }
    /// <summary>Optional endpoint URL (used for custom MCP URL connectors).</summary>
    public string? Url { get; set; }
    /// <summary>Optional transport (<c>http</c> or <c>sse</c>).</summary>
    public string? Transport { get; set; }
    /// <summary>The value of the connector's URL variable, when the catalog entry has one.</summary>
    public string? VariableValue { get; set; }
    /// <summary>The bearer token or API key; null or empty keeps the stored one unless <see cref="ClearToken"/> is true.</summary>
    public string? BearerToken { get; set; }
    /// <summary>When true, removes the stored bearer token/API key for this connector.</summary>
    public bool ClearToken { get; set; }
}

public sealed class ToggleBotConnectorMessage
{
    public string BotId { get; set; } = "";
    public string ConnectorId { get; set; } = "";
    public bool Enabled { get; set; }
}

public sealed class RemoveBotConnectorMessage
{
    public string BotId { get; set; } = "";
    public string ConnectorId { get; set; } = "";
}

public sealed class ProbeBotConnectorMessage
{
    public string BotId { get; set; } = "";
    public string ConnectorId { get; set; } = "";
    public string? UrlOverride { get; set; }
    public string? TransportOverride { get; set; }
    public string? BearerTokenOverride { get; set; }
}

public sealed class ProbeBotConnectorResultMessage
{
    public bool Ok { get; set; }
    public string Status { get; set; } = "";
    public int? HttpStatusCode { get; set; }
    public string Message { get; set; } = "";
    public bool SupportsOAuth { get; set; }
}

public sealed class BotContinueInTerminalMessage
{
    public string BotId { get; set; } = "";
    public string ChatId { get; set; } = "";
}

public sealed class BotChannelIdentityMessage
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class BotChannelPendingRequestMessage
{
    public string Code { get; set; } = "";
    public BotChannelIdentityMessage Sender { get; set; } = new();
    public string? ConversationKey { get; set; }
    public string? SampleMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow.AddHours(1);
}

public sealed class BotChannelCapabilitiesMessage
{
    public List<string> Conversations { get; set; } = ["dm", "group"];
    public string Ingress { get; set; } = "poll";
    public string TextFormat { get; set; } = "markdown";
    public int TextMaxLength { get; set; } = 4096;
    public string StreamingMode { get; set; } = "none";
    public int StreamingMinIntervalMs { get; set; } = 1000;
    public int StreamingGroupMinIntervalMs { get; set; } = 3000;
    public bool Edit { get; set; }
    public bool ReplyTo { get; set; }
    public bool Reactions { get; set; }
    public bool ButtonsCallback { get; set; }
    public int ButtonsMaxPerRow { get; set; } = 3;
    public bool SupportsOutboundFiles { get; set; }
    public string Proactive { get; set; } = "any";
    public string DeliveryReceipts { get; set; } = "confirmed";
}

public sealed class BotChannelMessage
{
    public string Id { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string PluginName { get; set; } = "";
    public string? Icon { get; set; }
    public string DisplayName { get; set; } = "";
    public string? AccountId { get; set; }
    public bool Enabled { get; set; } = true;
    public string State { get; set; } = "offline";
    public string? LastError { get; set; }
    public bool LowActivityHint { get; set; }
    public int TodayTurns { get; set; }
    public int ActiveConversations { get; set; }
    public string Permission { get; set; } = "ask";
    public string GroupPolicy { get; set; } = "mention";
    public string StreamMode { get; set; } = "auto";
    public string GroupStreamMode { get; set; } = "auto";
    public string Progress { get; set; } = "status";
    public bool LongReplyAsFile { get; set; } = true;
    public bool SyncDesktopReplies { get; set; }
    public int DailyTurnLimit { get; set; } = 200;
    public List<BotChannelIdentityMessage> Owners { get; set; } = [];
    public List<BotChannelIdentityMessage> Allowed { get; set; } = [];
    public List<BotChannelPendingRequestMessage> PendingRequests { get; set; } = [];
    public BotChannelCapabilitiesMessage Capabilities { get; set; } = new();
}

public sealed class BotChannelAuthFieldMessage
{
    public string Key { get; set; } = "";
    public string Type { get; set; } = "text";
    public string Label { get; set; } = "";
    public string? Placeholder { get; set; }
    public string? Help { get; set; }
    public string? HelpUrl { get; set; }
}

public sealed class BotChannelProviderMessage
{
    public string PluginId { get; set; } = "";
    public string ChannelId { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Icon { get; set; }
    public string? Description { get; set; }
    public string PluginName { get; set; } = "";
    public bool IsBuiltin { get; set; }
    public string AuthKind { get; set; } = "form";
    public List<BotChannelAuthFieldMessage> AuthFields { get; set; } = [];
    public BotChannelCapabilitiesMessage Capabilities { get; set; } = new();
}

public sealed class BotChannelProviderListMessage
{
    public List<BotChannelProviderMessage> Providers { get; set; } = [];
}

public sealed class VerifyBotChannelMessage
{
    public string ProviderId { get; set; } = "";
    public Dictionary<string, string> Credentials { get; set; } = new(StringComparer.Ordinal);
}

public sealed class VerifyBotChannelResultMessage
{
    public bool Ok { get; set; }
    public string? AccountId { get; set; }
    public string? DisplayName { get; set; }
    public string? Error { get; set; }
}

public sealed class StartBotChannelQrMessage
{
    public string ProviderId { get; set; } = "";
}

public sealed class BotChannelQrStartResultMessage
{
    public string SessionId { get; set; } = "";
    public string? QrUrl { get; set; }
    public int ExpiresInSec { get; set; } = 180;
}

public sealed class PollBotChannelQrMessage
{
    public string ProviderId { get; set; } = "";
    public string SessionId { get; set; } = "";
}

public sealed class BotChannelQrPollResultMessage
{
    public string State { get; set; } = "waiting";
    public string? Message { get; set; }
    public string? AccountId { get; set; }
    public string? DisplayName { get; set; }
    public BotChannelIdentityMessage? Owner { get; set; }
    public Dictionary<string, string> Credentials { get; set; } = new(StringComparer.Ordinal);
}

public sealed class CreateBotChannelMessage
{
    public string BotId { get; set; } = "";
    public string ProviderId { get; set; } = "";
    public string? DisplayName { get; set; }
    public string? AccountId { get; set; }
    public string? Permission { get; set; }
    public string? GroupPolicy { get; set; }
    public string? StreamMode { get; set; }
    public BotChannelIdentityMessage? Owner { get; set; }
    public Dictionary<string, string> Credentials { get; set; } = new(StringComparer.Ordinal);
}

public sealed class CreateBotChannelResultMessage
{
    public BotMessage Bot { get; set; } = new();
    public string BindingId { get; set; } = "";
    public string PairingCode { get; set; } = "";
}

public sealed class UpdateBotChannelMessage
{
    public string BotId { get; set; } = "";
    public string BindingId { get; set; } = "";
    public bool? Enabled { get; set; }
    public string? GroupPolicy { get; set; }
    public string? StreamMode { get; set; }
    public string? GroupStreamMode { get; set; }
    public string? Progress { get; set; }
    public string? Permission { get; set; }
    public bool? LongReplyAsFile { get; set; }
    public bool? SyncDesktopReplies { get; set; }
    public int? DailyTurnLimit { get; set; }
}

public sealed class BotChannelRefMessage
{
    public string BotId { get; set; } = "";
    public string BindingId { get; set; } = "";
}

public sealed class DecideBotChannelPairingMessage
{
    public string BotId { get; set; } = "";
    public string BindingId { get; set; } = "";
    public string Code { get; set; } = "";
    public bool Approve { get; set; }
    public bool AsOwner { get; set; }
}

public sealed class BotChannelConversationMessage
{
    public string Key { get; set; } = "";
    public string Type { get; set; } = "dm";
    public string Title { get; set; } = "";
    public string ChatId { get; set; } = "";
    public DateTimeOffset LastInboundAt { get; set; }
}

public sealed class BotChannelAuditEntryMessage
{
    public DateTimeOffset Timestamp { get; set; }
    public string Kind { get; set; } = "";
    public string Summary { get; set; } = "";
    public bool IsError { get; set; }
}

public sealed class BotChannelDetailMessage
{
    public BotChannelMessage Channel { get; set; } = new();
    public List<BotChannelConversationMessage> Conversations { get; set; } = [];
    public List<BotChannelAuditEntryMessage> AuditLog { get; set; } = [];
    public string Diagnostics { get; set; } = "";
}
