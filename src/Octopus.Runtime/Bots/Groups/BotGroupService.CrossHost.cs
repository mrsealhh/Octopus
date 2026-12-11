using Octopus.Core.Bots;
using Octopus.Core.Projects;

namespace Octopus.App.Bots.Groups;

public sealed partial class BotGroupService
{
    private static Dictionary<string, BotGroupMemberReference> BuildReferences(
        IReadOnlyList<BotGroupMemberReference>? references, IReadOnlyList<BotGroupMember>? existing = null)
    {
        var result = new Dictionary<string, BotGroupMemberReference>(StringComparer.Ordinal);
        foreach (var member in existing ?? [])
        {
            if (member.Source is { } source) result[member.BotId] = source.Clone();
        }
        foreach (var source in references ?? [])
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(source.BotId);
            var copy = source.Clone();
            copy.HostId = string.IsNullOrWhiteSpace(copy.HostId) ? null : copy.HostId.Trim();
            copy.BotId = copy.BotId.Trim();
            result[copy.MemberId] = copy;
        }
        return result;
    }

    private BotDefinition? ResolveRequestedBot(string memberId, IReadOnlyDictionary<string, BotGroupMemberReference> references)
    {
        if (!BotGroupMemberIdentity.TryParse(memberId, out _, out _)) return _bots.Bots.FirstOrDefault(b => b.Id == memberId);
        if (!references.TryGetValue(memberId, out var source) || source.MemberId != memberId)
        {
            throw new InvalidOperationException("The remote Bot is unavailable; refresh the member list before changing this group.");
        }
        return SnapshotBot(memberId, source);
    }

    private BotDefinition? ResolveMemberBot(BotGroupMember member) => member.Source is { HostId.Length: > 0 } source
        ? source.MemberId == member.BotId ? SnapshotBot(member.BotId, source) : null
        : _bots.Bots.FirstOrDefault(b => b.Id == member.BotId);

    internal static BotDefinition SnapshotBot(string memberId, BotGroupMemberReference source) => new()
    {
        Id = memberId,
        Name = string.IsNullOrWhiteSpace(source.BotName) ? source.BotId : source.BotName,
        Color = source.BotColor,
        Icon = source.BotIcon,
        // A remote image filename must never resolve against the owner's local image directory.
        Image = null,
        AgentId = source.AgentId,
        HostDeviceKey = source.HostId is { Length: > 0 } hostId ? DeviceKeys.Remote(hostId) : DeviceKeys.Local,
    };

    private BotGroupMember CreateMember(string memberId, BotGroupMemberReference? source, string groupId, string? threadId, string title)
    {
        if (source is { HostId.Length: > 0 })
        {
            if (source.MemberId != memberId) throw new InvalidOperationException("Remote Bot identity does not match its member key.");
            return new BotGroupMember { BotId = memberId, Source = source.Clone(), ChatId = Guid.NewGuid().ToString("N") };
        }
        if (BotGroupMemberIdentity.TryParse(memberId, out _, out _)) throw new InvalidOperationException("Remote Bot source is missing.");
        var chat = _bots.CreateGroupMemberChat(memberId, groupId, threadId, title)
            ?? throw new InvalidOperationException("Could not create group room session for the selected Bot.");
        return new BotGroupMember { BotId = memberId, ChatId = chat.Id };
    }

    private BotGroupRemoteCallbacks RemoteCallbacks(string groupId, string? threadId, BotDefinition bot, string chatId, string operationId) => new(
        markdown =>
        {
            if (_disposed || !_activeOperations.ContainsKey(operationId)) return;
            _streamingPreviews[operationId] = markdown;
            StreamingUpdated?.Invoke(this, new BotGroupStreamingEventArgs(groupId, threadId, operationId, markdown));
        },
        async (markdown, cancelled, error) =>
        {
            if (_disposed) return;
            ClearRemoteApprovals(groupId, bot.Id, chatId, operationId);
            await HandleTurnSettledAsync(chatId, operationId, markdown, cancelled, error).ConfigureAwait(false);
        },
        approval =>
        {
            if (_disposed || !_activeOperations.ContainsKey(operationId)) return;
            if (approval is null)
            {
                ClearRemoteApprovals(groupId, bot.Id, chatId, operationId);
                return;
            }
            var key = "remote:" + operationId + ":" + approval.ApprovalId;
            _approvals[key] = new BotGroupPendingApproval(key, groupId, threadId, bot.Id, bot.Name, bot.Color, chatId,
                approval.Title, approval.Detail, approval.WarningMessage, approval.Options, approval.Respond);
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, groupId, threadId));
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId, threadId));
        });

    private async Task<bool> DeliverRemoteTurnAsync(BotGroupDefinition group, BotGroupMessage message, BotGroupTurn turn,
        BotDefinition bot, BotGroupMemberReference source, string prompt, CancellationToken cancellationToken)
    {
        if (_remote is null) return false;
        var gate = GateFor(group.Id);
        Task<bool> delivery;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var currentGroup = FindGroup(group.Id);
            if (currentGroup is null || turn.Status == BotGroupTurnStatus.Stopped
                || !IsTurnActive(currentGroup.GetRoomMembers(message.ThreadId), message, turn, out _))
            {
                return false;
            }
            // Register the adapter operation before releasing the same gate used by Stop, without holding it during network I/O.
            delivery = _remote.DeliverAsync(new BotGroupRemoteTurn(source.HostId!, source.BotId, turn.ChatId, group.Id,
                message.ThreadId, turn.OperationId, prompt, group.Name, bot.Name),
                RemoteCallbacks(group.Id, message.ThreadId, bot, turn.ChatId, turn.OperationId), cancellationToken);
        }
        finally { gate.Release(); }
        return await delivery.ConfigureAwait(false);
    }

    private void ClearRemoteApprovals(string groupId, string botId, string chatId, string? operationId = null)
    {
        var changed = false;
        foreach (var (id, approval) in _approvals)
        {
            if (approval.GroupId == groupId && approval.BotId == botId && approval.ChatId == chatId
                && id.StartsWith(operationId is null ? "remote:" : "remote:" + operationId + ":", StringComparison.Ordinal))
            {
                changed |= _approvals.TryRemove(id, out _);
            }
        }
        if (changed)
        {
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, groupId));
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId));
        }
    }
}
