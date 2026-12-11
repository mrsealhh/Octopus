using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Storage;

namespace Octopus.App.Bots.Channels;

/// <summary>
/// Bridges agent turn lifecycle events (<c>TurnStarted</c>, <c>TurnStreaming</c>, <c>TurnActivity</c>, <c>TurnFinished</c>)
/// back to the originating external IM channel using the platform's optimal delivery strategy
/// (<c>native</c>, <c>draft</c>, <c>edit</c>, <c>blocks</c>, or <c>final</c>), with stream lifetime rotation,
/// progress rendering, long-reply-as-file conversion, secret redaction, durable final persistence, and retries.
/// </summary>
public sealed class ChannelTurnBridge : IDisposable
{
    private const int MaxFinalRetries = 5;

    private readonly IBotService _bots;
    private readonly IBotChannelStore _store;
    private readonly MediaModule? _media;
    private readonly ChannelSendDelegate _send;
    private readonly Func<string, ChannelCapabilities> _resolveCaps;
    private readonly Func<string, string?> _resolvePluginId;
    private readonly TimeProvider _time;

    private readonly ConcurrentDictionary<string, ChannelTurnOrigin> _originsByOpId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ChannelTurnOrigin> _activeOriginByChatId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveStreamSession> _streamsByOpId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ChannelOutboundReceipt> _receiptsByOpId = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IChannelTurnTarget> _wiredTargets = new(StringComparer.Ordinal);
    private readonly object _wireGate = new();

    public event Action<ChannelOutboundReceipt>? ReceiptUpdated;
    public event Action<string, string, string>? DeliveryFailedPermanently;

    public ChannelTurnBridge(
        IBotService bots,
        IBotChannelStore store,
        ChannelSendDelegate send,
        Func<string, ChannelCapabilities> resolveCaps,
        Func<string, string?> resolvePluginId,
        MediaModule? media = null,
        TimeProvider? time = null)
    {
        _bots = bots;
        _store = store;
        _send = send;
        _resolveCaps = resolveCaps;
        _resolvePluginId = resolvePluginId;
        _media = media;
        _time = time ?? TimeProvider.System;
    }

    public void RegisterOrigin(ChannelTurnOrigin origin)
    {
        _originsByOpId[origin.OperationId] = origin;
    }

    public bool TryGetActiveOriginForChat(string chatId, out ChannelTurnOrigin? origin) =>
        _activeOriginByChatId.TryGetValue(chatId, out origin);

    public ChannelOutboundReceipt? GetReceipt(string opId) =>
        _receiptsByOpId.TryGetValue(opId, out var r) ? r : null;

    public IReadOnlyList<ChannelOutboundReceipt> GetReceiptsForChat(string chatId) =>
        _receiptsByOpId.Values
            .Where(r => string.Equals(r.ChatId, chatId, StringComparison.Ordinal))
            .OrderByDescending(r => r.UpdatedAt)
            .ToList();

    public void WireTarget(IChannelTurnTarget target)
    {
        lock (_wireGate)
        {
            if (_wiredTargets.TryGetValue(target.ItemId, out var existing))
            {
                if (ReferenceEquals(existing, target)) return;
                existing.TurnStarted -= OnTurnStarted;
                existing.TurnStreaming -= OnTurnStreaming;
                existing.TurnActivity -= OnTurnActivity;
                existing.TurnFinished -= OnTurnFinished;
            }
            _wiredTargets[target.ItemId] = target;
            target.TurnStarted += OnTurnStarted;
            target.TurnStreaming += OnTurnStreaming;
            target.TurnActivity += OnTurnActivity;
            target.TurnFinished += OnTurnFinished;
        }
    }

    /// <summary>Notifies an active stream that the turn paused waiting for approval so short-lived streams finalize cleanly.</summary>
    public Task NotifyApprovalPauseAsync(string chatId, CancellationToken ct = default)
    {
        if (!_activeOriginByChatId.TryGetValue(chatId, out var origin)) return Task.CompletedTask;
        if (!_streamsByOpId.TryGetValue(origin.OperationId, out var session)) return Task.CompletedTask;
        return FinalizeStreamForPauseAsync(session, "⏸ 等待确认", ct);
    }

    private void OnTurnStarted(string itemId, string? opId)
    {
        var origin = ResolveOrigin(itemId, opId);
        if (origin is null) return;

        var key = origin.OperationId;
        _activeOriginByChatId[itemId] = origin;

        var (bot, binding) = FindBinding(origin.BotId, origin.BindingId);
        if (bot is null || binding is null) return;
        var caps = _resolveCaps(binding.Id);
        var mode = ChannelDeliveryPlanner.Resolve(caps, binding.Delivery, origin.IsGroup);

        var session = new ActiveStreamSession(origin, binding, caps, mode, _time.GetUtcNow());
        _streamsByOpId[key] = session;

        // Kick off typing indicator / ack reaction when supported.
        _ = Task.Run(async () =>
        {
            if (caps.Typing)
            {
                await _send(binding.Id, new JsonObject
                {
                    ["op"] = "typing",
                    ["conversationKey"] = origin.ConversationKey,
                    ["opId"] = key,
                }, CancellationToken.None).ConfigureAwait(false);
            }
            if (caps.Reactions && binding.Delivery.AckReaction && !string.IsNullOrWhiteSpace(origin.ReplyToMessageId))
            {
                await _send(binding.Id, new JsonObject
                {
                    ["op"] = "react",
                    ["conversationKey"] = origin.ConversationKey,
                    ["messageId"] = origin.ReplyToMessageId,
                    ["emoji"] = "👀",
                    ["opId"] = key,
                }, CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    private void OnTurnActivity(string itemId, string? opId, string kind, string title)
    {
        var origin = ResolveOrigin(itemId, opId);
        if (origin is null) return;
        if (!_streamsByOpId.TryGetValue(origin.OperationId, out var session)) return;

        var progress = ChannelProgressModes.Normalize(session.Binding.Delivery.Progress);
        if (progress == ChannelProgressModes.Quiet)
        {
            if (session.Capabilities.Typing)
            {
                _ = _send(session.Binding.Id, new JsonObject
                {
                    ["op"] = "typing",
                    ["conversationKey"] = origin.ConversationKey,
                    ["opId"] = origin.OperationId,
                }, CancellationToken.None);
            }
            return;
        }

        var safeTitle = ChannelSecretRedactor.Redact(title);
        if (safeTitle.Length > 120) safeTitle = safeTitle[..120] + "…";
        if (progress == ChannelProgressModes.Verbose)
        {
            session.ActivityLines.Add($"• {safeTitle}");
            session.CurrentStatusLine = string.Join("\n", session.ActivityLines.TakeLast(8));
        }
        else
        {
            session.CurrentStatusLine = $"⏳ {safeTitle}";
        }

        _ = Task.Run(() => PumpStreamingUpdateAsync(session, session.LastMarkdown, isActivityUpdate: true));
    }

    private void OnTurnStreaming(string itemId, string? opId, string markdown)
    {
        var origin = ResolveOrigin(itemId, opId);
        if (origin is null) return;
        if (!_streamsByOpId.TryGetValue(origin.OperationId, out var session)) return;

        session.LastMarkdown = markdown;
        _ = Task.Run(() => PumpStreamingUpdateAsync(session, markdown, isActivityUpdate: false));
    }

    private void OnTurnFinished(string itemId, string? opId, string? finalMarkdown, bool cancelled, string? error)
    {
        var origin = ResolveOrigin(itemId, opId);
        if (origin is null) return;

        _activeOriginByChatId.TryRemove(itemId, out _);
        _originsByOpId.TryRemove(origin.OperationId, out _);
        _streamsByOpId.TryRemove(origin.OperationId, out var session);

        _ = Task.Run(() => DeliverFinalAsync(origin, session, finalMarkdown, cancelled, error));
    }

    private async Task PumpStreamingUpdateAsync(ActiveStreamSession session, string markdown, bool isActivityUpdate)
    {
        if (session.Mode == ChannelStreamModes.Final) return;
        if (!await session.Gate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            if (session.Finalized) return;
            var now = _time.GetUtcNow();
            var caps = session.Capabilities;
            var minIntervalMs = session.Origin.IsGroup
                ? Math.Max(200, caps.Streaming.GroupMinIntervalMs)
                : Math.Max(150, caps.Streaming.MinIntervalMs);

            if (session.LastSentAt != default && (now - session.LastSentAt).TotalMilliseconds < minIntervalMs)
            {
                return;
            }

            // Stream lifetime guard: maxDurationSec rotation (e.g. Feishu 540s)
            if (session.StreamStartedAt != default
                && caps.Streaming.MaxDurationSec > 0
                && (now - session.StreamStartedAt).TotalSeconds >= caps.Streaming.MaxDurationSec)
            {
                await RotateStreamAsync(session, "（接下条）", CancellationToken.None).ConfigureAwait(false);
            }

            // Idle expire guard (e.g. Telegram draft 25s)
            if (session.LastSentAt != default
                && caps.Streaming.IdleExpireSec > 0
                && (now - session.LastSentAt).TotalSeconds >= caps.Streaming.IdleExpireSec)
            {
                await RotateStreamAsync(session, "⏸ 等待确认", CancellationToken.None).ConfigureAwait(false);
            }

            var displayRaw = BuildDisplayMarkdown(markdown, session.CurrentStatusLine);
            if (string.IsNullOrWhiteSpace(displayRaw)) return;

            var redacted = ChannelSecretRedactor.Redact(displayRaw);
            var converted = ChannelMarkdownConverter.Convert(redacted, caps.Text.Format);
            if (string.Equals(converted, session.LastSentText, StringComparison.Ordinal)) return;

            switch (session.Mode)
            {
                case ChannelStreamModes.Native:
                    await SendNativeStreamUpdateAsync(session, converted, now).ConfigureAwait(false);
                    break;
                case ChannelStreamModes.Draft:
                    await SendDraftUpdateAsync(session, converted, now).ConfigureAwait(false);
                    break;
                case ChannelStreamModes.Edit:
                    await SendEditUpdateAsync(session, converted, now).ConfigureAwait(false);
                    break;
                case ChannelStreamModes.Blocks:
                    if (!isActivityUpdate)
                    {
                        await SendBlockChunksAsync(session, redacted, now).ConfigureAwait(false);
                    }
                    break;
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private async Task SendNativeStreamUpdateAsync(ActiveStreamSession session, string text, DateTimeOffset now)
    {
        if (session.StreamId is null)
        {
            var begin = await _send(session.Binding.Id, new JsonObject
            {
                ["op"] = "stream",
                ["phase"] = "begin",
                ["conversationKey"] = session.Origin.ConversationKey,
                ["replyTo"] = session.Origin.ReplyToMessageId,
                ["opId"] = session.Origin.OperationId,
                ["text"] = text,
                ["seq"] = ++session.Seq,
            }, CancellationToken.None).ConfigureAwait(false);
            if (begin.Ok)
            {
                session.StreamId = begin.StreamId ?? begin.MessageId ?? $"s_{session.Origin.OperationId}";
                session.CurrentMessageId = begin.MessageId;
                session.StreamStartedAt = now;
                session.LastSentAt = now;
                session.LastSentText = text;
                session.UpdateCount++;
            }
            return;
        }

        if (session.Capabilities.Streaming.MaxUpdates > 0 && session.UpdateCount >= session.Capabilities.Streaming.MaxUpdates)
        {
            return;
        }

        var delta = text.StartsWith(session.LastSentText, StringComparison.Ordinal)
            ? text[session.LastSentText.Length..]
            : text;

        var upd = await _send(session.Binding.Id, new JsonObject
        {
            ["op"] = "stream",
            ["phase"] = "update",
            ["conversationKey"] = session.Origin.ConversationKey,
            ["streamId"] = session.StreamId,
            ["messageId"] = session.CurrentMessageId,
            ["opId"] = session.Origin.OperationId,
            ["text"] = text,
            ["delta"] = delta,
            ["seq"] = ++session.Seq,
        }, CancellationToken.None).ConfigureAwait(false);

        if (upd.Ok)
        {
            session.LastSentAt = now;
            session.LastSentText = text;
            session.UpdateCount++;
        }
        else if (upd.ErrorCode is "200850" or "300309" or "stream_expired")
        {
            // CardKit / platform stream timed out: rotate cleanly to a new stream.
            session.StreamId = null;
            session.CurrentMessageId = null;
            session.Seq = 0;
        }
    }

    private async Task SendDraftUpdateAsync(ActiveStreamSession session, string text, DateTimeOffset now)
    {
        var maxLen = Math.Max(256, session.Capabilities.Text.MaxLength);
        var clipped = text.Length > maxLen ? text[..(maxLen - 1)] + "…" : text;
        var res = await _send(session.Binding.Id, new JsonObject
        {
            ["op"] = "draft",
            ["conversationKey"] = session.Origin.ConversationKey,
            ["draftId"] = session.DraftId,
            ["opId"] = session.Origin.OperationId,
            ["text"] = clipped,
            ["canStop"] = true,
        }, CancellationToken.None).ConfigureAwait(false);
        if (res.Ok)
        {
            if (session.StreamStartedAt == default) session.StreamStartedAt = now;
            session.LastSentAt = now;
            session.LastSentText = clipped;
            session.UpdateCount++;
        }
    }

    private async Task SendEditUpdateAsync(ActiveStreamSession session, string text, DateTimeOffset now)
    {
        var maxLen = Math.Max(256, (int)(session.Capabilities.Text.MaxLength * 0.95));
        if (session.Capabilities.Streaming.MaxUpdates > 0 && session.UpdateCount >= session.Capabilities.Streaming.MaxUpdates)
        {
            return;
        }

        // If accumulated text exceeds single message limit, finalize current message and roll to a new segment.
        var segmentText = session.CommittedPrefixLength > 0 && text.Length > session.CommittedPrefixLength
            ? text[session.CommittedPrefixLength..]
            : text;

        if (segmentText.Length > maxLen && session.CurrentMessageId is not null)
        {
            var split = segmentText.LastIndexOf('\n', Math.Min(maxLen - 1, segmentText.Length - 1));
            if (split <= 0) split = maxLen;
            var frozen = segmentText[..split];
            await _send(session.Binding.Id, new JsonObject
            {
                ["op"] = "edit",
                ["conversationKey"] = session.Origin.ConversationKey,
                ["messageId"] = session.CurrentMessageId,
                ["opId"] = session.Origin.OperationId,
                ["text"] = frozen,
            }, CancellationToken.None).ConfigureAwait(false);
            session.CommittedPrefixLength += split;
            session.CurrentMessageId = null;
            segmentText = segmentText[split..].TrimStart('\n');
            if (segmentText.Length == 0) return;
        }

        if (session.CurrentMessageId is null)
        {
            var sent = await _send(session.Binding.Id, new JsonObject
            {
                ["op"] = "send",
                ["conversationKey"] = session.Origin.ConversationKey,
                ["replyTo"] = session.Origin.ReplyToMessageId,
                ["opId"] = session.Origin.OperationId,
                ["text"] = segmentText,
            }, CancellationToken.None).ConfigureAwait(false);
            if (sent.Ok)
            {
                session.CurrentMessageId = sent.MessageId;
                if (session.StreamStartedAt == default) session.StreamStartedAt = now;
                session.LastSentAt = now;
                session.LastSentText = text;
                session.UpdateCount++;
            }
            return;
        }

        var edited = await _send(session.Binding.Id, new JsonObject
        {
            ["op"] = "edit",
            ["conversationKey"] = session.Origin.ConversationKey,
            ["messageId"] = session.CurrentMessageId,
            ["opId"] = session.Origin.OperationId,
            ["text"] = segmentText,
        }, CancellationToken.None).ConfigureAwait(false);
        if (edited.Ok)
        {
            session.LastSentAt = now;
            session.LastSentText = text;
            session.UpdateCount++;
        }
    }

    private async Task SendBlockChunksAsync(ActiveStreamSession session, string rawMarkdown, DateTimeOffset now)
    {
        if (rawMarkdown.Length <= session.BlocksSentOffset) return;
        var unsent = rawMarkdown[session.BlocksSentOffset..];
        var paraEnd = unsent.LastIndexOf("\n\n", StringComparison.Ordinal);
        if (paraEnd < 80) return; // coalesce short adjacent paragraphs

        var ready = unsent[..paraEnd].Trim();
        if (string.IsNullOrEmpty(ready)) return;

        var converted = ChannelMarkdownConverter.Convert(ready, session.Capabilities.Text.Format);
        var chunks = ChannelMessageChunker.Chunk(converted, session.Capabilities.Text.MaxLength, session.Capabilities.Text.Format);
        foreach (var chunk in chunks)
        {
            var res = await _send(session.Binding.Id, new JsonObject
            {
                ["op"] = "send",
                ["conversationKey"] = session.Origin.ConversationKey,
                ["replyTo"] = session.BlocksSentOffset == 0 ? session.Origin.ReplyToMessageId : null,
                ["opId"] = session.Origin.OperationId,
                ["text"] = chunk,
            }, CancellationToken.None).ConfigureAwait(false);
            if (!res.Ok) return;
        }
        session.BlocksSentOffset += paraEnd + 2;
        session.LastSentAt = now;
        session.LastSentText = rawMarkdown[..session.BlocksSentOffset];
    }

    private async Task FinalizeStreamForPauseAsync(ActiveStreamSession session, string note, CancellationToken ct)
    {
        await session.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (session.Finalized) return;
            await RotateStreamAsync(session, note, ct).ConfigureAwait(false);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private async Task RotateStreamAsync(ActiveStreamSession session, string suffix, CancellationToken ct)
    {
        var current = string.IsNullOrEmpty(session.LastSentText) ? suffix : $"{session.LastSentText}\n\n{suffix}";
        if (session.Mode == ChannelStreamModes.Native && session.StreamId is not null)
        {
            await _send(session.Binding.Id, new JsonObject
            {
                ["op"] = "stream",
                ["phase"] = "end",
                ["conversationKey"] = session.Origin.ConversationKey,
                ["streamId"] = session.StreamId,
                ["messageId"] = session.CurrentMessageId,
                ["opId"] = session.Origin.OperationId,
                ["text"] = current,
                ["seq"] = ++session.Seq,
            }, ct).ConfigureAwait(false);
            session.StreamId = null;
            session.CurrentMessageId = null;
            session.Seq = 0;
            session.StreamStartedAt = default;
        }
        else if (session.Mode == ChannelStreamModes.Edit && session.CurrentMessageId is not null)
        {
            await _send(session.Binding.Id, new JsonObject
            {
                ["op"] = "edit",
                ["conversationKey"] = session.Origin.ConversationKey,
                ["messageId"] = session.CurrentMessageId,
                ["opId"] = session.Origin.OperationId,
                ["text"] = current,
            }, ct).ConfigureAwait(false);
            session.CurrentMessageId = null;
            session.StreamStartedAt = default;
        }
        else if (session.Mode == ChannelStreamModes.Draft)
        {
            // Draft streams rotate by bumping draftId so the next update creates a fresh draft.
            session.DraftId++;
            session.StreamStartedAt = default;
        }
    }

    private async Task DeliverFinalAsync(
        ChannelTurnOrigin origin,
        ActiveStreamSession? session,
        string? finalMarkdown,
        bool cancelled,
        string? error)
    {
        if (session is not null)
        {
            await session.Gate.WaitAsync().ConfigureAwait(false);
            session.Finalized = true;
            session.Gate.Release();
        }

        var (bot, binding) = FindBinding(origin.BotId, origin.BindingId);
        if (bot is null || binding is null) return;
        var caps = _resolveCaps(binding.Id);

        string body;
        if (!string.IsNullOrWhiteSpace(error))
        {
            body = $"⚠️ 执行失败：{error}";
        }
        else if (cancelled && string.IsNullOrWhiteSpace(finalMarkdown))
        {
            body = "已停止当前任务。";
        }
        else
        {
            body = finalMarkdown ?? session?.LastMarkdown ?? "";
            if (cancelled && !string.IsNullOrWhiteSpace(body))
            {
                body += "\n\n（已停止）";
            }
        }
        if (string.IsNullOrWhiteSpace(body)) return;

        var redacted = ChannelSecretRedactor.Redact(body);

        // Long reply as .md file when exceeding maxLength * 4 and platform supports outbound files.
        string? attachedFilePath = null;
        string? summaryText = null;
        var maxLen = Math.Max(256, caps.Text.MaxLength);
        if (binding.Delivery.LongReplyAsFile
            && caps.Media.SupportsOutboundFiles
            && redacted.Length > maxLen * 4)
        {
            var outDir = Path.Combine(_bots.GetHomePath(bot), "outbox");
            Directory.CreateDirectory(outDir);
            attachedFilePath = Path.Combine(outDir, $"reply-{origin.OperationId[..Math.Min(8, origin.OperationId.Length)]}.md");
            await File.WriteAllTextAsync(attachedFilePath, redacted, Encoding.UTF8).ConfigureAwait(false);
            var previewLen = Math.Min(600, maxLen / 2);
            summaryText = $"{redacted[..previewLen].TrimEnd()}…\n\n完整回复（{redacted.Length} 字）已作为附件发送。";
        }

        var finalTextForSend = summaryText ?? redacted;

        // If Blocks mode already sent earlier paragraphs, send only the remaining tail.
        if (session is { Mode: ChannelStreamModes.Blocks, BlocksSentOffset: > 0 } && summaryText is null)
        {
            var tail = redacted.Length > session.BlocksSentOffset ? redacted[session.BlocksSentOffset..].Trim() : "";
            if (string.IsNullOrEmpty(tail))
            {
                RecordReceipt(origin, caps, delivered: true, failed: false, error: null);
                return;
            }
            finalTextForSend = tail;
        }

        // Persist immediately before sending so crashes/restarts can replay!
        var pendingEntry = new ChannelPendingOutbound
        {
            OperationId = origin.OperationId,
            ConversationKey = origin.ConversationKey,
            ReplyToMessageId = origin.ReplyToMessageId,
            Text = finalTextForSend,
            FilePath = attachedFilePath,
            FileCaption = attachedFilePath is not null ? "完整回复" : null,
            CreatedAt = _time.GetUtcNow(),
        };
        _store.Update(binding.Id, doc =>
        {
            doc.PendingOutbound.RemoveAll(p => string.Equals(p.OperationId, origin.OperationId, StringComparison.Ordinal));
            doc.PendingOutbound.Add(pendingEntry);
        }, immediate: true);

        var ok = await DeliverPendingOutboundAsync(bot, binding, caps, pendingEntry, session, CancellationToken.None).ConfigureAwait(false);
        RecordReceipt(origin, caps, delivered: ok, failed: !ok, error: pendingEntry.LastError);
    }

    /// <summary>Delivers (or retries on startup/manual retry) a persisted <see cref="ChannelPendingOutbound"/> entry.</summary>
    public async Task<bool> DeliverPendingOutboundAsync(
        BotDefinition bot,
        BotChannelBinding binding,
        ChannelCapabilities caps,
        ChannelPendingOutbound pending,
        ActiveStreamSession? session = null,
        CancellationToken cancellationToken = default)
    {
        var converted = ChannelMarkdownConverter.Convert(pending.Text, caps.Text.Format);
        var chunks = ChannelMessageChunker.Chunk(converted, caps.Text.MaxLength, caps.Text.Format);
        if (chunks.Count == 0) chunks = [converted];

        for (var attempt = 1; attempt <= MaxFinalRetries; attempt++)
        {
            pending.Attempts = attempt;
            ChannelSendResult? lastResult = null;
            var allOk = true;

            var startChunkIndex = 0;
            if (session is { Mode: ChannelStreamModes.Native, StreamId: not null })
            {
                // Always finalize an open native stream (e.g. Feishu CardKit streaming_mode=false)
                // even when the final reply spans multiple chunks or transitions to a .md file attachment.
                lastResult = await _send(binding.Id, new JsonObject
                {
                    ["op"] = "stream",
                    ["phase"] = "end",
                    ["conversationKey"] = pending.ConversationKey,
                    ["streamId"] = session.StreamId,
                    ["messageId"] = session.CurrentMessageId,
                    ["opId"] = pending.OperationId,
                    ["text"] = chunks[0],
                    ["seq"] = ++session.Seq,
                }, cancellationToken).ConfigureAwait(false);
                session.StreamId = null;
                if (lastResult.Ok)
                {
                    startChunkIndex = 1;
                }
                else
                {
                    // Fall back to regular send from chunk 0 if stream end failed (e.g. 200850 / 300309 timeout).
                    allOk = false;
                }
            }

            if (!allOk || startChunkIndex < chunks.Count)
            {
                allOk = true;
                for (var i = startChunkIndex; i < chunks.Count; i++)
                {
                    // Edit the last streamed message in place for Edit mode on chunk 0.
                    if (i == 0 && session is { Mode: ChannelStreamModes.Edit, CurrentMessageId: not null } && chunks.Count == 1)
                    {
                        lastResult = await _send(binding.Id, new JsonObject
                        {
                            ["op"] = "edit",
                            ["conversationKey"] = pending.ConversationKey,
                            ["messageId"] = session.CurrentMessageId,
                            ["opId"] = pending.OperationId,
                            ["text"] = chunks[0],
                        }, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        lastResult = await _send(binding.Id, new JsonObject
                        {
                            ["op"] = "send",
                            ["conversationKey"] = pending.ConversationKey,
                            ["replyTo"] = i == 0 ? pending.ReplyToMessageId : null,
                            ["opId"] = chunks.Count == 1 ? pending.OperationId : $"{pending.OperationId}:{i + 1}",
                            ["text"] = chunks[i],
                        }, cancellationToken).ConfigureAwait(false);
                    }

                    if (!lastResult.Ok)
                    {
                        allOk = false;
                        break;
                    }
                }
            }

            // Send .md attachment when present
            if (allOk && !string.IsNullOrWhiteSpace(pending.FilePath) && File.Exists(pending.FilePath))
            {
                var pluginId = _resolvePluginId(binding.Id);
                var fileRef = _media is not null && pluginId is not null
                    ? _media.RegisterHostFile(pluginId, pending.FilePath, "text/markdown")
                    : pending.FilePath;
                lastResult = await _send(binding.Id, new JsonObject
                {
                    ["op"] = "sendFile",
                    ["conversationKey"] = pending.ConversationKey,
                    ["fileRef"] = fileRef,
                    ["fileName"] = Path.GetFileName(pending.FilePath),
                    ["caption"] = pending.FileCaption ?? "",
                    ["opId"] = $"{pending.OperationId}:file",
                }, cancellationToken).ConfigureAwait(false);
                allOk = lastResult.Ok;
            }

            if (allOk)
            {
                _store.Update(binding.Id, doc =>
                {
                    doc.PendingOutbound.RemoveAll(p => string.Equals(p.OperationId, pending.OperationId, StringComparison.Ordinal));
                }, immediate: true);
                return true;
            }

            pending.LastError = lastResult?.Error ?? "Delivery failed";
            if (attempt < MaxFinalRetries)
            {
                var delayMs = lastResult?.RetryAfterMs is > 0 and var ra
                    ? Math.Min(ra, 60_000)
                    : Math.Min(1000L * (1 << (attempt - 1)), 15_000L);
                pending.NextRetryAt = _time.GetUtcNow().AddMilliseconds(delayMs);
                _store.Update(binding.Id, doc =>
                {
                    var item = doc.PendingOutbound.FirstOrDefault(p => string.Equals(p.OperationId, pending.OperationId, StringComparison.Ordinal));
                    if (item is not null)
                    {
                        item.Attempts = pending.Attempts;
                        item.LastError = pending.LastError;
                        item.NextRetryAt = pending.NextRetryAt;
                    }
                });
                try { await Task.Delay(TimeSpan.FromMilliseconds(delayMs), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
        }

        // Retries exhausted: mark permanently failed and notify owner.
        pending.FailedPermanently = true;
        _store.Update(binding.Id, doc =>
        {
            var item = doc.PendingOutbound.FirstOrDefault(p => string.Equals(p.OperationId, pending.OperationId, StringComparison.Ordinal));
            if (item is not null)
            {
                item.FailedPermanently = true;
                item.LastError = pending.LastError;
            }
            doc.AuditLog.Add(new ChannelAuditEntry
            {
                Timestamp = _time.GetUtcNow(),
                Kind = "outbound_failed",
                Summary = $"Failed op {pending.OperationId}: {pending.LastError}",
                ConversationKey = pending.ConversationKey,
                IsError = true,
            });
        }, immediate: true);
        DeliveryFailedPermanently?.Invoke(binding.Id, pending.OperationId, pending.LastError ?? "Delivery failed");
        return false;
    }

    private void RecordReceipt(ChannelTurnOrigin origin, ChannelCapabilities caps, bool delivered, bool failed, string? error)
    {
        var receipt = new ChannelOutboundReceipt(
            origin.OperationId,
            origin.BindingId,
            origin.ConversationKey,
            origin.ChatId,
            origin.PlatformName,
            Delivered: delivered,
            BestEffort: string.Equals(caps.DeliveryReceipts, ChannelDeliveryReceipts.BestEffort, StringComparison.OrdinalIgnoreCase),
            Failed: failed,
            Error: error,
            UpdatedAt: _time.GetUtcNow());
        _receiptsByOpId[origin.OperationId] = receipt;
        ReceiptUpdated?.Invoke(receipt);
    }

    private ChannelTurnOrigin? ResolveOrigin(string itemId, string? opId)
    {
        if (!string.IsNullOrWhiteSpace(opId) && _originsByOpId.TryGetValue(opId, out var tracked))
        {
            return tracked;
        }
        if (_activeOriginByChatId.TryGetValue(itemId, out var active) && string.IsNullOrWhiteSpace(opId))
        {
            return active;
        }

        // Desktop-initiated reply sync (SyncDesktopReplies == true, default false).
        var bot = _bots.FindBotByChatId(itemId);
        var chat = bot?.Chats.FirstOrDefault(c => string.Equals(c.Id, itemId, StringComparison.Ordinal));
        if (bot is null || chat is null || chat.Kind != BotChatKind.Channel || string.IsNullOrWhiteSpace(chat.ChannelBindingId))
        {
            return null;
        }
        var binding = bot.Channels.FirstOrDefault(c => string.Equals(c.Id, chat.ChannelBindingId, StringComparison.Ordinal));
        if (binding is null || !binding.Enabled || !binding.Delivery.SyncDesktopReplies || string.IsNullOrWhiteSpace(chat.ChannelConversationKey))
        {
            return null;
        }
        var synthOp = string.IsNullOrWhiteSpace(opId) ? $"desk_{Guid.NewGuid():N}"[..13] : opId;
        var origin = new ChannelTurnOrigin(
            synthOp,
            bot.Id,
            binding.Id,
            binding.ProviderId,
            binding.DisplayName,
            chat.ChannelConversationKey,
            chat.DisplayTitle,
            IsGroup: chat.ChannelConversationKey.Contains("group", StringComparison.OrdinalIgnoreCase),
            SenderId: "desktop",
            SenderName: "Desktop",
            IsOwner: true,
            ReplyToMessageId: null,
            ChatId: chat.Id,
            CreatedAt: _time.GetUtcNow());
        _originsByOpId[synthOp] = origin;
        return origin;
    }

    private (BotDefinition? Bot, BotChannelBinding? Binding) FindBinding(string botId, string bindingId)
    {
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        var binding = bot?.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
        return (bot, binding);
    }

    private static string BuildDisplayMarkdown(string markdown, string? statusLine)
    {
        if (string.IsNullOrWhiteSpace(statusLine)) return markdown;
        if (string.IsNullOrWhiteSpace(markdown)) return statusLine;
        return $"{markdown}\n\n{statusLine}";
    }

    public void Dispose()
    {
        foreach (var (_, target) in _wiredTargets)
        {
            target.TurnStarted -= OnTurnStarted;
            target.TurnStreaming -= OnTurnStreaming;
            target.TurnActivity -= OnTurnActivity;
            target.TurnFinished -= OnTurnFinished;
        }
        _wiredTargets.Clear();
    }

    public sealed class ActiveStreamSession(
        ChannelTurnOrigin origin,
        BotChannelBinding binding,
        ChannelCapabilities capabilities,
        string mode,
        DateTimeOffset startedAt)
    {
        public ChannelTurnOrigin Origin { get; } = origin;
        public BotChannelBinding Binding { get; } = binding;
        public ChannelCapabilities Capabilities { get; } = capabilities;
        public string Mode { get; } = mode;
        public DateTimeOffset CreatedAt { get; } = startedAt;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string? StreamId { get; set; }
        public string? CurrentMessageId { get; set; }
        public int DraftId { get; set; } = Math.Abs(origin.OperationId.GetHashCode()) % 1_000_000 + 1;
        public int Seq { get; set; }
        public int UpdateCount { get; set; }
        public int CommittedPrefixLength { get; set; }
        public int BlocksSentOffset { get; set; }
        public DateTimeOffset StreamStartedAt { get; set; }
        public DateTimeOffset LastSentAt { get; set; }
        public string LastMarkdown { get; set; } = "";
        public string LastSentText { get; set; } = "";
        public string? CurrentStatusLine { get; set; }
        public List<string> ActivityLines { get; } = [];
        public bool Finalized { get; set; }
    }
}
