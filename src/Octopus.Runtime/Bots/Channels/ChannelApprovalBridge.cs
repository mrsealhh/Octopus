using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.App.AgentGui;
using Octopus.Core.Bots.Channels;

namespace Octopus.App.Bots.Channels;

/// <summary>
/// Bridges ACP permission approvals (<see cref="AgentGuiPendingApproval"/>) between Desktop/Mobile and external
/// messaging channels. Routes owner-initiated approvals to the originating conversation and guest-initiated approvals
/// to the owner via DM (posting "⏸ 等待主人确认" in the group). Only owners may approve/deny.
/// First response on any surface wins; unanswered requests default-deny after 30 minutes.
/// </summary>
public sealed class ChannelApprovalBridge : IDisposable
{
    public static readonly TimeSpan DefaultApprovalTimeout = TimeSpan.FromMinutes(30);

    private readonly IBotService _bots;
    private readonly ChannelTurnBridge _turns;
    private readonly ChannelSendDelegate _send;
    private readonly Func<string, ChannelCapabilities> _resolveCaps;
    private readonly Func<string, string, string?> _resolveOwnerDmKey;
    private readonly TimeSpan _timeout;

    private readonly ConcurrentDictionary<string, IChannelTurnTarget> _wiredTargets = new(StringComparer.Ordinal);
    private readonly object _wireGate = new();
    private readonly ConcurrentDictionary<string, TrackedApproval> _byApprovalId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string BindingId, int Number), TrackedApproval> _byNumber = new();
    private int _nextNumber;

    private sealed class TrackedApproval(
        int number,
        AgentGuiPendingApproval approval,
        ChannelTurnOrigin origin,
        BotChannelBinding binding,
        string targetConversationKey,
        CancellationTokenSource timeoutCts)
    {
        public int Number { get; } = number;
        public AgentGuiPendingApproval Approval { get; } = approval;
        public ChannelTurnOrigin Origin { get; } = origin;
        public BotChannelBinding Binding { get; } = binding;
        public string TargetConversationKey { get; } = targetConversationKey;
        public CancellationTokenSource TimeoutCts { get; } = timeoutCts;
        public string? SentMessageId { get; set; }
        public string? GroupWaitMessageId { get; set; }
        public int Resolved;
    }

    public ChannelApprovalBridge(
        IBotService bots,
        ChannelTurnBridge turns,
        ChannelSendDelegate send,
        Func<string, ChannelCapabilities> resolveCaps,
        Func<string, string, string?> resolveOwnerDmKey,
        TimeSpan? timeout = null)
    {
        _bots = bots;
        _turns = turns;
        _send = send;
        _resolveCaps = resolveCaps;
        _resolveOwnerDmKey = resolveOwnerDmKey;
        _timeout = timeout ?? DefaultApprovalTimeout;
    }

    public void WireTarget(IChannelTurnTarget target)
    {
        lock (_wireGate)
        {
            if (_wiredTargets.TryGetValue(target.ItemId, out var existing))
            {
                if (ReferenceEquals(existing, target)) return;
                existing.PermissionApprovalAdded -= OnApprovalAdded;
                existing.PermissionApprovalCleared -= OnApprovalCleared;
            }
            _wiredTargets[target.ItemId] = target;
            target.PermissionApprovalAdded += OnApprovalAdded;
            target.PermissionApprovalCleared += OnApprovalCleared;
        }
    }

    /// <summary>Returns a short notice like <c>"Telegram"</c> when <paramref name="approvalId"/> was also forwarded to a channel.</summary>
    public string? GetForwardedPlatformName(string approvalId) =>
        _byApprovalId.TryGetValue(approvalId, out var tracked) ? tracked.Origin.PlatformName : null;

    /// <summary>Handles an owner's <c>/y &lt;n&gt;</c> or <c>/n &lt;n&gt;</c> text reply or button callback.</summary>
    public async Task<(bool Handled, string ReplyText)> HandleResponseAsync(
        string bindingId,
        string senderId,
        int approvalNumber,
        bool approve,
        int? optionIndex = null,
        CancellationToken cancellationToken = default)
    {
        if (!_byNumber.TryGetValue((bindingId, approvalNumber), out var tracked))
        {
            return (true, $"未找到编号为 #{approvalNumber} 的待处理审批（可能已处理或已过期）。");
        }

        // Strict security rule: only owners can respond to approvals!
        if (!tracked.Binding.Access.IsOwner(senderId))
        {
            return (true, "仅 Bot 主人可以确认或拒绝审批请求。");
        }

        if (Interlocked.CompareExchange(ref tracked.Resolved, 1, 0) != 0)
        {
            return (true, $"审批 #{approvalNumber} 已在其他端处理。");
        }

        var optionId = PickOptionId(tracked.Approval, approve, optionIndex);
        var accepted = tracked.Approval.TryRespond(optionId);
        Cleanup(tracked);

        var label = approve ? "已允许" : "已拒绝";
        await UpdateChannelCardAsync(tracked, $"#{approvalNumber} {label}", cancellationToken).ConfigureAwait(false);
        return (true, accepted ? $"审批 #{approvalNumber}：{label}。" : $"审批 #{approvalNumber} 已被其他端处理。");
    }

    /// <summary>Parses a compact callback payload <c>ap:&lt;num&gt;:&lt;optIdx&gt;</c> or <c>ap:&lt;num&gt;:deny</c>.</summary>
    public async Task<(bool Handled, string ReplyText)> HandleCallbackAsync(
        string bindingId,
        string senderId,
        string callbackData,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(callbackData) || !callbackData.StartsWith("ap:", StringComparison.Ordinal))
        {
            return (false, "");
        }
        var parts = callbackData.Split(':');
        if (parts.Length < 3 || !int.TryParse(parts[1], out var num))
        {
            return (false, "");
        }
        if (string.Equals(parts[2], "deny", StringComparison.OrdinalIgnoreCase))
        {
            return await HandleResponseAsync(bindingId, senderId, num, approve: false, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        if (int.TryParse(parts[2], out var optIdx))
        {
            var isDeny = _byNumber.TryGetValue((bindingId, num), out var tracked)
                && optIdx >= 0
                && optIdx < tracked.Approval.Options.Count
                && IsRejectKind(tracked.Approval.Options[optIdx].Kind);
            return await HandleResponseAsync(bindingId, senderId, num, approve: !isDeny, optionIndex: optIdx, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        return (false, "");
    }

    private void OnApprovalAdded(AgentGuiPendingApproval approval)
    {
        if (!_turns.TryGetActiveOriginForChat(approval.ItemId, out var origin) || origin is null)
        {
            return;
        }
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, origin.BotId, StringComparison.Ordinal));
        var binding = bot?.Channels.FirstOrDefault(c => string.Equals(c.Id, origin.BindingId, StringComparison.Ordinal));
        if (bot is null || binding is null) return;

        var caps = _resolveCaps(binding.Id);
        var number = Interlocked.Increment(ref _nextNumber);

        // Owner initiated -> send to original conversation.
        // Non-owner initiated -> DM owner if proactive allows, and post wait notice in group.
        var targetConv = origin.ConversationKey;
        var postGroupWaitNotice = false;
        if (!origin.IsOwner)
        {
            postGroupWaitNotice = true;
            var ownerDm = CanProactivelyMessage(caps) ? _resolveOwnerDmKey(binding.Id, binding.Access.Owners.FirstOrDefault()?.Id ?? "") : null;
            if (!string.IsNullOrWhiteSpace(ownerDm))
            {
                targetConv = ownerDm!;
            }
            else
            {
                // Cannot DM owner on reply-only platform; still post group waiting notice and let desktop/mobile approve.
                targetConv = "";
            }
        }

        var timeoutCts = new CancellationTokenSource();
        var tracked = new TrackedApproval(number, approval, origin, binding, targetConv, timeoutCts);
        _byApprovalId[approval.ApprovalId] = tracked;
        _byNumber[(binding.Id, number)] = tracked;

        // Pause any short-lived stream while waiting for approval.
        _ = _turns.NotifyApprovalPauseAsync(approval.ItemId);

        // Schedule 30-minute default reject timeout.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_timeout, timeoutCts.Token).ConfigureAwait(false);
                if (Interlocked.CompareExchange(ref tracked.Resolved, 1, 0) == 0)
                {
                    var rejectId = PickOptionId(approval, approve: false, optionIndex: null);
                    approval.TryRespond(rejectId);
                    Cleanup(tracked);
                    await UpdateChannelCardAsync(tracked, $"#{number} 已超时自动拒绝", CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });

        _ = Task.Run(() => DispatchApprovalMessagesAsync(tracked, caps, postGroupWaitNotice));
    }

    private void OnApprovalCleared(string approvalId)
    {
        if (!_byApprovalId.TryGetValue(approvalId, out var tracked)) return;
        if (Interlocked.CompareExchange(ref tracked.Resolved, 1, 0) != 0)
        {
            Cleanup(tracked);
            return;
        }
        Cleanup(tracked);
        _ = UpdateChannelCardAsync(tracked, $"#{tracked.Number} 已在桌面/手机端处理", CancellationToken.None);
    }

    private async Task DispatchApprovalMessagesAsync(TrackedApproval tracked, ChannelCapabilities caps, bool postGroupWaitNotice)
    {
        if (postGroupWaitNotice)
        {
            var waitRes = await _send(tracked.Binding.Id, new JsonObject
            {
                ["op"] = "send",
                ["conversationKey"] = tracked.Origin.ConversationKey,
                ["replyTo"] = tracked.Origin.ReplyToMessageId,
                ["text"] = "⏸ 等待主人确认",
            }, CancellationToken.None).ConfigureAwait(false);
            tracked.GroupWaitMessageId = waitRes.MessageId;
        }

        if (string.IsNullOrWhiteSpace(tracked.TargetConversationKey))
        {
            return;
        }

        var toolTitle = ChannelSecretRedactor.Redact(tracked.Approval.Title);
        var header = tracked.Origin.IsOwner
            ? $"🔐 需要确认 #{tracked.Number}\n工具：{toolTitle}"
            : $"🔐 访客「{tracked.Origin.SenderName}」在「{tracked.Origin.ConversationTitle}」触发了需要确认的操作 #{tracked.Number}\n工具：{toolTitle}";

        if (caps.Buttons.Callback && tracked.Approval.Options.Count > 0)
        {
            var buttons = new JsonArray();
            var options = tracked.Approval.Options;
            for (var i = 0; i < options.Count && i < 6; i++)
            {
                var opt = options[i];
                var label = FriendlyOptionLabel(opt.Kind, opt.Name);
                // Keep callback_data <= 64 bytes (e.g. "ap:7:0")
                buttons.Add((JsonNode)new JsonObject
                {
                    ["label"] = label,
                    ["data"] = $"ap:{tracked.Number}:{i}",
                    ["style"] = IsRejectKind(opt.Kind) ? "danger" : "primary",
                });
            }
            var res = await _send(tracked.Binding.Id, new JsonObject
            {
                ["op"] = "send",
                ["conversationKey"] = tracked.TargetConversationKey,
                ["text"] = header,
                ["buttons"] = buttons,
                ["maxPerRow"] = Math.Clamp(caps.Buttons.MaxPerRow, 1, 4),
            }, CancellationToken.None).ConfigureAwait(false);
            tracked.SentMessageId = res.MessageId;
        }
        else
        {
            var textPrompt = $"{header}\n回复 `/y {tracked.Number}` 允许，或 `/n {tracked.Number}` 拒绝（30 分钟未回复自动拒绝）。";
            var res = await _send(tracked.Binding.Id, new JsonObject
            {
                ["op"] = "send",
                ["conversationKey"] = tracked.TargetConversationKey,
                ["text"] = ChannelMarkdownConverter.Convert(textPrompt, caps.Text.Format),
            }, CancellationToken.None).ConfigureAwait(false);
            tracked.SentMessageId = res.MessageId;
        }
    }

    private async Task UpdateChannelCardAsync(TrackedApproval tracked, string statusText, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tracked.TargetConversationKey) || string.IsNullOrWhiteSpace(tracked.SentMessageId))
        {
            return;
        }
        var caps = _resolveCaps(tracked.Binding.Id);
        if (!caps.Edit) return;
        await _send(tracked.Binding.Id, new JsonObject
        {
            ["op"] = "edit",
            ["conversationKey"] = tracked.TargetConversationKey,
            ["messageId"] = tracked.SentMessageId,
            ["text"] = $"🔐 {statusText}（{ChannelSecretRedactor.Redact(tracked.Approval.Title)}）",
            ["clearButtons"] = true,
        }, ct).ConfigureAwait(false);
    }

    private void Cleanup(TrackedApproval tracked)
    {
        _byApprovalId.TryRemove(tracked.Approval.ApprovalId, out _);
        _byNumber.TryRemove((tracked.Binding.Id, tracked.Number), out _);
        try { tracked.TimeoutCts.Cancel(); } catch { }
        tracked.TimeoutCts.Dispose();
    }

    private static string? PickOptionId(AgentGuiPendingApproval approval, bool approve, int? optionIndex)
    {
        var opts = approval.Options;
        if (opts.Count == 0) return null;
        if (optionIndex is >= 0 and var idx && idx < opts.Count)
        {
            return opts[idx].OptionId;
        }
        if (approve)
        {
            return opts.FirstOrDefault(o => o.Kind.Contains("allow_once", StringComparison.OrdinalIgnoreCase))?.OptionId
                ?? opts.FirstOrDefault(o => o.Kind.Contains("allow", StringComparison.OrdinalIgnoreCase))?.OptionId
                ?? opts[0].OptionId;
        }
        return opts.FirstOrDefault(o => IsRejectKind(o.Kind))?.OptionId;
    }

    private static bool IsRejectKind(string? kind) =>
        kind is not null
        && (kind.Contains("reject", StringComparison.OrdinalIgnoreCase)
            || kind.Contains("deny", StringComparison.OrdinalIgnoreCase));

    private static string FriendlyOptionLabel(string kind, string? fallbackName) =>
        kind.ToLowerInvariant() switch
        {
            var k when k.Contains("allow_once") => "允许一次",
            var k when k.Contains("allow_always") => "总是允许",
            var k when k.Contains("reject") || k.Contains("deny") => "拒绝",
            _ => string.IsNullOrWhiteSpace(fallbackName) ? kind : fallbackName!,
        };

    private static bool CanProactivelyMessage(ChannelCapabilities caps) =>
        !string.Equals(caps.Proactive, ChannelProactiveModes.ReplyOnly, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        foreach (var (_, target) in _wiredTargets)
        {
            target.PermissionApprovalAdded -= OnApprovalAdded;
            target.PermissionApprovalCleared -= OnApprovalCleared;
        }
        _wiredTargets.Clear();
        foreach (var (_, tracked) in _byApprovalId)
        {
            try { tracked.TimeoutCts.Cancel(); } catch { }
            tracked.TimeoutCts.Dispose();
        }
        _byApprovalId.Clear();
        _byNumber.Clear();
    }
}
