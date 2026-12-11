using System.Text.Json.Nodes;
using Octopus.App.AgentGui;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;

namespace Octopus.App.Bots.Channels;

/// <summary>Live runtime snapshot of one bound channel.</summary>
public sealed record ChannelRuntimeStatus(
    string BindingId,
    string BotId,
    string State,
    string? Detail,
    string? LastError,
    int TodayTurns,
    int ActiveConversations,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset UpdatedAt,
    bool LowActivityHint = false);

/// <summary>Discovered channel provider from an installed or built-in plugin.</summary>
public sealed record ChannelProviderDescriptor(
    string PluginId,
    string ChannelId,
    string ProviderId,
    string Title,
    string? Icon,
    string? Description,
    string PluginName,
    bool IsBuiltin,
    ChannelAuthContribution Auth,
    IReadOnlyList<ChannelSettingContribution> Settings,
    ChannelCapabilities Capabilities,
    PluginLocalized Localized);

/// <summary>Identifies the external IM origin of an agent turn.</summary>
public sealed record ChannelTurnOrigin(
    string OperationId,
    string BotId,
    string BindingId,
    string ProviderId,
    string PlatformName,
    string ConversationKey,
    string ConversationTitle,
    bool IsGroup,
    string SenderId,
    string SenderName,
    bool IsOwner,
    string? ReplyToMessageId,
    string ChatId,
    DateTimeOffset CreatedAt);

/// <summary>Result returned by a channel plugin's <c>channel.send</c> handler.</summary>
public sealed record ChannelSendResult(
    bool Ok,
    string? MessageId = null,
    string? StreamId = null,
    int? StatusCode = null,
    long? RetryAfterMs = null,
    string? ErrorCode = null,
    string? Error = null);

/// <summary>Outbound receipt tracked for UI display on channel replies.</summary>
public sealed record ChannelOutboundReceipt(
    string OperationId,
    string BindingId,
    string ConversationKey,
    string ChatId,
    string PlatformName,
    bool Delivered,
    bool BestEffort,
    bool Failed,
    string? Error,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Abstraction over delivering prompts to an ACP conversation (desktop <c>AgentGuiTabViewModel</c> or headless
/// <c>HeadlessAcpConversation</c>) and observing its turn/approval lifecycle events.
/// </summary>
public interface IChannelTurnTarget
{
    string ItemId { get; }
    event Action<string, string?>? TurnStarted;
    event Action<string, string?, string>? TurnStreaming;
    event Action<string, string?, string, string>? TurnActivity;
    event Action<string, string?, string?, bool, string?>? TurnFinished;
    event Action<AgentGuiPendingApproval>? PermissionApprovalAdded;
    event Action<string>? PermissionApprovalCleared;

    Task<bool> DeliverPromptAsync(
        string text,
        IEnumerable<string>? attachments,
        string? opId,
        string? permissionOverride,
        CancellationToken cancellationToken);

    void CancelActiveTurn();
}

/// <summary>Delegate used by bridges to invoke channel plugin send operations.</summary>
public delegate Task<ChannelSendResult> ChannelSendDelegate(
    string bindingId,
    JsonObject command,
    CancellationToken cancellationToken);

/// <summary>
/// Optional speech-to-text transcriber used by <c>BotChannelRuntime</c> when an inbound audio attachment
/// does not carry a platform-provided transcript.
/// </summary>
public interface IChannelVoiceTranscriber
{
    Task<string?> TranscribeAsync(string audioFilePath, string? mimeType, CancellationToken cancellationToken);
}
