using Octopus.Acp.Protocol;

namespace Octopus.App.Bots.Groups;

/// <summary>Executes members on paired computers while the group owner retains its transcript and scheduling state.</summary>
public interface IBotGroupRemoteRuntime
{
    Task<bool> DeliverAsync(BotGroupRemoteTurn turn, BotGroupRemoteCallbacks callbacks, CancellationToken cancellationToken = default);
    Task StopAsync(string hostId, string botId, string chatId, string roomKey, CancellationToken cancellationToken = default);
    void OpenInspector(string hostId, string botId, string chatId);
    string? ResolveChatId(string hostId, string botId, string logicalChatId) => null;
}

public sealed record BotGroupRemoteTurn(
    string HostId,
    string BotId,
    string ChatId,
    string GroupId,
    string? ThreadId,
    string OperationId,
    string Prompt,
    string GroupName,
    string BotName);

public sealed record BotGroupRemoteCallbacks(
    Action<string> Streaming,
    Func<string?, bool, string?, Task> Settled,
    Action<BotGroupRemoteApproval?> ApprovalChanged);

/// <summary>A pending permission from the remote member session. A null approval callback clears that turn's approvals.</summary>
public sealed record BotGroupRemoteApproval(
    string ApprovalId,
    string Title,
    string? Detail,
    string? WarningMessage,
    IReadOnlyList<AcpPermissionOption> Options,
    Func<string?, bool> Respond);
