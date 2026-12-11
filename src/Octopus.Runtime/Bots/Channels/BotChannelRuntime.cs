using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Platform;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Octopus.Runtime;
using Octopus.Storage;

namespace Octopus.App.Bots.Channels;

/// <summary>
/// Central host runtime for all Bot messaging channels (singleton alongside <see cref="BotScheduler"/>).
/// Owns plugin lifecycle, backoff restarts, 8-step inbound pipeline, per-conversation serialization,
/// offline catch-up, rate limits, pairing, audit logging, and bridges to <see cref="ChannelTurnBridge"/>
/// and <see cref="ChannelApprovalBridge"/>.
/// </summary>
public sealed class BotChannelRuntime : IChannelPluginBridge, IAsyncDisposable, IDisposable
{
    public const int MaxMessagesPerSenderPer10Min = 20;
    private static readonly TimeSpan SenderRateWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan[] BackoffDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(120),
    ];

    private readonly IBotService _bots;
    private readonly IBotChannelStore _store;
    private readonly ISecretStore _secrets;
    private readonly PluginManager _plugins;
    private readonly IPluginCatalog _catalog;
    private readonly ChannelsModule _channelsModule;
    private readonly MediaModule _media;
    private readonly Func<IRuntimeSessionHost?> _tabs;
    private readonly TimeProvider _time;
    private readonly IChannelVoiceTranscriber? _voiceTranscriber;
    private readonly Func<Groups.IBotGroupService?>? _groups;
    private readonly ChannelBridgeServer _bridgeServer;

    private readonly ChannelPairingManager _pairing = new();
    private readonly ConcurrentDictionary<string, ChannelRuntimeStatus> _statuses = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RunningConnection> _connections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<DateTimeOffset>> _senderRates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConversationPipeline> _pipelines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _restartTimers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _restartAttempts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);

    private bool _started;
    private bool _disposed;

    /// <summary>Test hook to override target resolution without Avalonia UI tabs.</summary>
    public Func<BotDefinition, string, IChannelTurnTarget?>? TargetResolverOverride { get; set; }

    public ChannelTurnBridge TurnBridge { get; }
    public ChannelApprovalBridge ApprovalBridge { get; }

    public event Action<ChannelRuntimeStatus>? StatusChanged;
    public event Action<string, string>? PairingSucceeded;

    private sealed class RunningConnection(string botId, string bindingId, string pluginId, string channelId, PluginHost host)
    {
        public string BotId { get; } = botId;
        public string BindingId { get; } = bindingId;
        public string PluginId { get; } = pluginId;
        public string ChannelId { get; } = channelId;
        public PluginHost Host { get; } = host;
        public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    }

    private sealed class BurstBucket
    {
        public List<InboundEnvelopeItem> Items { get; } = [];
        public CancellationTokenSource? Timer { get; set; }
    }

    private sealed class ConversationPipeline
    {
        public SemaphoreSlim SerialGate { get; } = new(1, 1);
        public Lock BurstLock { get; } = new();
        // Bucketed by senderId so guest and owner messages are never coalesced into the same prompt!
        public Dictionary<string, BurstBucket> BurstBuckets { get; } = new(StringComparer.Ordinal);
        public int ActiveCount;
        public string? ActiveChatId { get; set; }
    }

    private sealed record InboundEnvelopeItem(
        string MessageId,
        string ConversationKey,
        string ConversationTitle,
        string ConversationType,
        ChannelIdentity Sender,
        bool IsOwner,
        string Text,
        List<InboundAttachment> Attachments,
        DateTimeOffset Timestamp);

    private sealed record InboundAttachment(string? FileRef, string? RelativePath, string? FullPath, string Kind, string? Transcript = null);

    public BotChannelRuntime(
        IBotService bots,
        IBotChannelStore store,
        ISecretStore secrets,
        PluginManager plugins,
        IPluginCatalog catalog,
        ChannelsModule channelsModule,
        MediaModule media,
        Func<IRuntimeSessionHost?> tabs,
        TimeProvider? time = null,
        IChannelVoiceTranscriber? voiceTranscriber = null,
        Func<Groups.IBotGroupService?>? groups = null)
    {
        _bots = bots;
        _store = store;
        _secrets = secrets;
        _plugins = plugins;
        _catalog = catalog;
        _channelsModule = channelsModule;
        _media = media;
        _tabs = tabs;
        _time = time ?? TimeProvider.System;
        _voiceTranscriber = voiceTranscriber;
        _groups = groups;
        _bridgeServer = new ChannelBridgeServer(
            HandleBridgeInboundAsync,
            HandleBridgeStatus,
            HandleBridgeLog);

        _channelsModule.Bridge = this;

        TurnBridge = new ChannelTurnBridge(
            _bots,
            _store,
            SendRawCommandAsync,
            ResolveCapabilities,
            ResolvePluginId,
            _media,
            _time);

        ApprovalBridge = new ChannelApprovalBridge(
            _bots,
            TurnBridge,
            SendRawCommandAsync,
            ResolveCapabilities,
            ResolveOwnerDmConversationKey);

        _bots.Changed += OnBotsChanged;
        _plugins.HostChanged += OnPluginHostChanged;
    }

    // ---------------------------------------------------------------- discovery & status

    /// <summary>Lists all channel providers contributed by enabled (or built-in) plugins.</summary>
    public IReadOnlyList<ChannelProviderDescriptor> DiscoverProviders()
    {
        var list = new List<ChannelProviderDescriptor>();
        foreach (var pkg in _catalog.Packages)
        {
            if (pkg.Manifest is not { } m || pkg.Status == PluginStatus.Invalid) continue;
            foreach (var ch in m.Contributes.Channels)
            {
                var providerId = $"{m.Id}/{ch.Id}";
                list.Add(new ChannelProviderDescriptor(
                    PluginId: m.Id,
                    ChannelId: ch.Id,
                    ProviderId: providerId,
                    Title: ch.Title,
                    Icon: ch.Icon ?? m.Icon,
                    Description: ch.Description ?? m.Description,
                    PluginName: m.Name,
                    IsBuiltin: pkg.Source == PluginSource.Builtin,
                    Auth: ch.Auth,
                    Settings: ch.Settings,
                    Capabilities: ch.Capabilities.Clone(),
                    Localized: ch.Localized));
            }
        }
        return list;
    }

    public ChannelProviderDescriptor? FindProvider(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId)) return null;
        var providers = DiscoverProviders();
        return providers.FirstOrDefault(p => string.Equals(p.ProviderId, providerId, StringComparison.Ordinal))
            ?? providers.FirstOrDefault(p => string.Equals(p.ChannelId, providerId, StringComparison.Ordinal));
    }

    public ChannelCapabilities ResolveCapabilities(string bindingId)
    {
        var (_, binding) = FindBotAndBinding(bindingId);
        if (binding?.RefinedCapabilities is { } refined) return refined;
        var provider = FindProvider(binding?.ProviderId);
        return provider?.Capabilities.Clone() ?? new ChannelCapabilities();
    }

    private string? ResolvePluginId(string bindingId)
    {
        _bridgeServer.RevokeToken(bindingId);
        if (_connections.TryGetValue(bindingId, out var conn)) return conn.PluginId;
        var (_, binding) = FindBotAndBinding(bindingId);
        return FindProvider(binding?.ProviderId)?.PluginId;
    }

    public ChannelRuntimeStatus GetStatus(string bindingId)
    {
        if (_statuses.TryGetValue(bindingId, out var status)) return status;
        var (bot, binding) = FindBotAndBinding(bindingId);
        var state = _store.Read(bindingId);
        var today = GetTodayTurnCount(state);
        var initial = binding is null ? ChannelConnectionStates.Offline
            : !binding.Enabled || bot?.IsPaused == true ? ChannelConnectionStates.Paused
            : !IsLocalHost(bot) ? ChannelConnectionStates.DeviceOffline
            : ChannelConnectionStates.Offline;
        return new ChannelRuntimeStatus(bindingId, bot?.Id ?? "", initial, null, null, today, state.Conversations.Count, null, _time.GetUtcNow());
    }

    public bool HasAnyChannelError(string botId)
    {
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null) return false;
        foreach (var ch in bot.Channels)
        {
            if (!ch.Enabled) continue;
            var st = GetStatus(ch.Id).State;
            if (st is ChannelConnectionStates.Error or ChannelConnectionStates.NeedsLogin or ChannelConnectionStates.Conflict)
            {
                return true;
            }
        }
        return false;
    }

    public bool HasAnyBotChannelError() => _bots.Bots.Any(b => HasAnyChannelError(b.Id));

    // ---------------------------------------------------------------- lifecycle

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        _started = true;
        await ReconcileAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed || !_started) return;
        await _reconcileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var desired = new Dictionary<string, (BotDefinition Bot, BotChannelBinding Binding)>(StringComparer.Ordinal);
            foreach (var bot in _bots.Bots)
            {
                foreach (var binding in bot.Channels)
                {
                    if (!binding.Enabled || bot.IsPaused)
                    {
                        UpdateStatus(bot.Id, binding.Id, ChannelConnectionStates.Paused, null, null);
                        continue;
                    }
                    if (!IsLocalHost(bot))
                    {
                        UpdateStatus(bot.Id, binding.Id, ChannelConnectionStates.DeviceOffline, bot.HostDeviceKey, null);
                        continue;
                    }
                    desired[binding.Id] = (bot, binding);
                }
            }

            // Stop removed or disabled connections
            foreach (var (bindingId, conn) in _connections.ToArray())
            {
                if (!desired.ContainsKey(bindingId))
                {
                    await StopConnectionInternalAsync(conn).ConfigureAwait(false);
                }
            }

            // Start missing enabled local connections
            foreach (var (bindingId, (bot, binding)) in desired)
            {
                if (_connections.ContainsKey(bindingId)) continue;
                var curState = _statuses.TryGetValue(bindingId, out var st) ? st.State : null;
                if (curState is ChannelConnectionStates.NeedsLogin or ChannelConnectionStates.Conflict)
                {
                    continue;
                }
                await StartConnectionInternalAsync(bot, binding, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _reconcileGate.Release();
        }
    }

    public async Task RestartChannelAsync(string bindingId, CancellationToken cancellationToken = default)
    {
        CancelPendingRestart(bindingId);
        _restartAttempts.TryRemove(bindingId, out _);
        if (_connections.TryGetValue(bindingId, out var existing))
        {
            await StopConnectionInternalAsync(existing).ConfigureAwait(false);
        }
        var (bot, binding) = FindBotAndBinding(bindingId);
        if (bot is not null && binding is not null && binding.Enabled && !bot.IsPaused && IsLocalHost(bot))
        {
            await StartConnectionInternalAsync(bot, binding, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StartConnectionInternalAsync(BotDefinition bot, BotChannelBinding binding, CancellationToken ct)
    {
        var provider = FindProvider(binding.ProviderId);
        if (provider is null)
        {
            UpdateStatus(bot.Id, binding.Id, ChannelConnectionStates.Error, null, $"Channel provider \"{binding.ProviderId}\" is not installed.");
            return;
        }

        UpdateStatus(bot.Id, binding.Id, ChannelConnectionStates.Connecting, null, null);
        try
        {
            await _plugins.FireAsync($"onChannel:{provider.ChannelId}").ConfigureAwait(false);
            var host = _plugins.Find(provider.PluginId);
            if (host is null || host.State != PluginHostState.Running)
            {
                UpdateStatus(bot.Id, binding.Id, ChannelConnectionStates.Error, null, $"Plugin \"{provider.PluginId}\" is not running.");
                ScheduleBackoffRestart(bot.Id, binding.Id);
                return;
            }

            var creds = await LoadCredentialsAsync(binding.Id, provider, ct).ConfigureAwait(false);
            var settingsObj = new JsonObject();
            foreach (var (k, v) in binding.Settings)
            {
                settingsObj[k] = JsonNode.Parse(v.GetRawText());
            }

            var startArgs = new JsonObject
            {
                ["connId"] = binding.Id,
                ["bindingId"] = binding.Id,
                ["botId"] = bot.Id,
                ["botName"] = bot.Name,
                ["credentials"] = creds,
                ["settings"] = settingsObj,
            };

            var conn = new RunningConnection(bot.Id, binding.Id, provider.PluginId, provider.ChannelId, host);
            _connections[binding.Id] = conn;
            await host.InvokeAsync($"channel.start:{provider.ChannelId}", new JsonArray((JsonNode)startArgs), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            _restartAttempts.TryRemove(binding.Id, out _);

            // Replay any persisted pending outbound final replies after startup/reconnect.
            _ = Task.Run(() => ReplayPendingOutboundAsync(bot, binding));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _connections.TryRemove(binding.Id, out _);
            UpdateStatus(bot.Id, binding.Id, ChannelConnectionStates.Error, null, ex.Message);
            AppendAudit(binding.Id, "start_error", ex.Message, null, null, isError: true);
            ScheduleBackoffRestart(bot.Id, binding.Id);
        }
    }

    private async Task StopConnectionInternalAsync(RunningConnection conn)
    {
        CancelPendingRestart(conn.BindingId);
        _connections.TryRemove(conn.BindingId, out _);
        try
        {
            if (conn.Host.State == PluginHostState.Running)
            {
                await conn.Host.InvokeAsync(
                    $"channel.stop:{conn.ChannelId}",
                    new JsonArray(new JsonObject { ["connId"] = conn.BindingId, ["bindingId"] = conn.BindingId }),
                    TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }
        catch { }
    }

    private void ScheduleBackoffRestart(string botId, string bindingId)
    {
        if (_disposed || !_started) return;
        var st = _statuses.TryGetValue(bindingId, out var cur) ? cur.State : null;
        if (st is ChannelConnectionStates.NeedsLogin or ChannelConnectionStates.Conflict or ChannelConnectionStates.Paused)
        {
            return;
        }

        var attempt = _restartAttempts.AddOrUpdate(bindingId, 0, (_, prev) => Math.Min(prev + 1, BackoffDelays.Length - 1));
        var delay = BackoffDelays[attempt];

        CancelPendingRestart(bindingId);
        var cts = new CancellationTokenSource();
        _restartTimers[bindingId] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                var (bot, binding) = FindBotAndBinding(bindingId);
                if (bot is not null && binding is not null && binding.Enabled && !bot.IsPaused && IsLocalHost(bot))
                {
                    await StartConnectionInternalAsync(bot, binding, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private void CancelPendingRestart(string bindingId)
    {
        if (_restartTimers.TryRemove(bindingId, out var cts))
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private async Task ReplayPendingOutboundAsync(BotDefinition bot, BotChannelBinding binding)
    {
        var state = _store.Read(binding.Id);
        var pendingList = state.PendingOutbound.Where(p => !p.FailedPermanently).ToList();
        if (pendingList.Count == 0) return;
        var caps = ResolveCapabilities(binding.Id);
        foreach (var pending in pendingList)
        {
            await TurnBridge.DeliverPendingOutboundAsync(bot, binding, caps, pending).ConfigureAwait(false);
        }
    }

    public async Task<bool> RetryFailedOutboundAsync(string bindingId, string operationId, CancellationToken ct = default)
    {
        var (bot, binding) = FindBotAndBinding(bindingId);
        if (bot is null || binding is null) return false;
        var state = _store.Read(bindingId);
        var pending = state.PendingOutbound.FirstOrDefault(p => string.Equals(p.OperationId, operationId, StringComparison.Ordinal));
        if (pending is null) return false;
        pending.FailedPermanently = false;
        pending.Attempts = 0;
        var caps = ResolveCapabilities(bindingId);
        return await TurnBridge.DeliverPendingOutboundAsync(bot, binding, caps, pending, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <summary>Localhost-only WebSocket bridge server for external Node/Python/Go channel processes (P3).</summary>
    public ChannelBridgeServer BridgeServer => _bridgeServer;

    /// <summary>Starts the loopback bridge server (if needed) and issues a high-entropy token for <paramref name="bindingId"/>.</summary>
    public (string EndpointUrl, string Token) IssueBridgeToken(string bindingId) => _bridgeServer.IssueToken(bindingId);

    /// <summary>
    /// Handles an incoming forwarded webhook request for <paramref name="bindingId"/> (P3).
    /// Disabled by default (<see cref="BotChannelBinding.WebhookEnabled"/> must be explicitly opted in).
    /// </summary>
    public async Task<(int StatusCode, string Body)> HandleWebhookAsync(
        string bindingId,
        string method,
        IReadOnlyDictionary<string, string>? headers,
        string body,
        CancellationToken ct = default)
    {
        const int maxWebhookBytes = 2 * 1024 * 1024;
        var (_, binding) = FindBotAndBinding(bindingId);
        if (binding is null || !binding.Enabled)
        {
            return (404, "{\"error\":\"Channel binding not found or disabled.\"}");
        }
        if (!binding.WebhookEnabled)
        {
            return (403, "{\"error\":\"Webhook ingress is disabled for this channel.\"}");
        }
        if (Encoding.UTF8.GetByteCount(body ?? "") > maxWebhookBytes)
        {
            return (413, "{\"error\":\"Webhook payload exceeds 2 MB limit.\"}");
        }
        if (!_connections.TryGetValue(bindingId, out var conn) || conn.Host.State != PluginHostState.Running)
        {
            return (503, "{\"error\":\"Channel plugin is not running.\"}");
        }

        var hdrObj = new JsonObject();
        if (headers is not null)
        {
            foreach (var (k, v) in headers)
            {
                if (!string.IsNullOrWhiteSpace(k)) hdrObj[k.ToLowerInvariant()] = v;
            }
        }
        var payload = new JsonObject
        {
            ["connId"] = bindingId,
            ["bindingId"] = bindingId,
            ["method"] = method.ToUpperInvariant(),
            ["headers"] = hdrObj,
            ["body"] = body ?? "",
        };

        try
        {
            var json = await conn.Host.InvokeAsync(
                $"channel.webhook:{conn.ChannelId}",
                new JsonArray((JsonNode)payload),
                TimeSpan.FromSeconds(15),
                ct).ConfigureAwait(false);
            var obj = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;
            var status = obj?["status"]?.GetValue<int>() ?? 200;
            var respBody = obj?["body"]?.GetValue<string>() ?? "{\"ok\":true}";
            return (status, respBody);
        }
        catch (PluginInvokeException ex) when (ex.Code == "NotFound")
        {
            return (501, "{\"error\":\"This channel plugin does not implement webhook handling.\"}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppendAudit(bindingId, "webhook_error", ChannelSecretRedactor.Redact(ex.Message), null, null, isError: true);
            return (500, "{\"error\":\"Webhook handler failed.\"}");
        }
    }

    private async Task<JsonObject> HandleBridgeInboundAsync(string bindingId, JsonObject eventPayload, CancellationToken ct)
    {
        var (bot, binding) = FindBotAndBinding(bindingId);
        if (bot is null || binding is null)
        {
            return new JsonObject { ["ok"] = false, ["reason"] = "unknown_binding" };
        }
        var res = await ProcessInboundEventCoreAsync(bot, binding, eventPayload, ct).ConfigureAwait(false);
        return res as JsonObject ?? new JsonObject { ["ok"] = true };
    }

    private void HandleBridgeStatus(string bindingId, string state, string? detail)
    {
        var (bot, binding) = FindBotAndBinding(bindingId);
        if (bot is null || binding is null) return;
        var normalized = state.Trim().ToLowerInvariant();
        var isErr = normalized is ChannelConnectionStates.Error or ChannelConnectionStates.NeedsLogin or ChannelConnectionStates.Conflict;
        UpdateStatus(bot.Id, binding.Id, normalized, isErr ? null : detail, isErr ? detail : null);
        AppendAudit(binding.Id, "bridge_status", $"{normalized}{(string.IsNullOrWhiteSpace(detail) ? "" : ": " + detail)}", null, null, isErr);
    }

    private void HandleBridgeLog(string bindingId, string level, string message)
    {
        var (_, binding) = FindBotAndBinding(bindingId);
        if (binding is null) return;
        var isErr = level.Equals("error", StringComparison.OrdinalIgnoreCase);
        AppendAudit(bindingId, "bridge_log", ChannelSecretRedactor.Redact(message), null, null, isErr);
    }

    // ---------------------------------------------------------------- IChannelPluginBridge (plugin -> host)

    public async Task<JsonNode?> OnReceiveAsync(PluginHost plugin, string connId, JsonObject eventPayload, CancellationToken cancellationToken)
    {
        var (bot, binding) = FindBotAndBinding(connId);
        if (bot is null || binding is null)
        {
            return new JsonObject { ["ok"] = false, ["reason"] = "unknown_binding" };
        }
        if (!IsPluginOwnerOfBinding(plugin, binding))
        {
            return new JsonObject { ["ok"] = false, ["reason"] = "unauthorized_plugin" };
        }

        return await ProcessInboundEventCoreAsync(bot, binding, eventPayload, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonNode?> ProcessInboundEventCoreAsync(BotDefinition bot, BotChannelBinding binding, JsonObject eventPayload, CancellationToken cancellationToken)
    {

        var kind = (eventPayload["kind"]?.GetValue<string>() ?? "message").Trim().ToLowerInvariant();
        var convKey = eventPayload["conversationKey"]?.GetValue<string>() ?? eventPayload["chatId"]?.GetValue<string>() ?? "";
        var convType = (eventPayload["conversationType"]?.GetValue<string>() ?? "dm").Trim().ToLowerInvariant();
        var convTitle = eventPayload["conversationTitle"]?.GetValue<string>() ?? convKey;
        var senderObj = eventPayload["sender"] as JsonObject;
        var sender = new ChannelIdentity
        {
            Id = senderObj?["id"]?.GetValue<string>() ?? eventPayload["senderId"]?.GetValue<string>() ?? "",
            Name = senderObj?["name"]?.GetValue<string>() ?? eventPayload["senderName"]?.GetValue<string>(),
            Handle = senderObj?["handle"]?.GetValue<string>() ?? senderObj?["username"]?.GetValue<string>(),
        };

        // 0. Special inbound control events: stop button (Telegram stopped_message_generation) & button callback
        if (kind == "stop")
        {
            await HandleStopCommandAsync(bot, binding, convKey).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["action"] = "stopped" };
        }

        if (kind == "callback")
        {
            var data = eventPayload["data"]?.GetValue<string>() ?? "";
            var (handled, reply) = await ApprovalBridge.HandleCallbackAsync(binding.Id, sender.Id, data, cancellationToken).ConfigureAwait(false);
            if (handled && !string.IsNullOrWhiteSpace(reply))
            {
                await SendSimpleReplyAsync(binding.Id, convKey, reply, replyTo: null, cancellationToken).ConfigureAwait(false);
            }
            return new JsonObject { ["ok"] = true, ["handled"] = handled, ["toast"] = reply };
        }

        var messageId = eventPayload["messageId"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N")[..12];
        var text = eventPayload["text"]?.GetValue<string>() ?? "";
        var mentioned = eventPayload["mentioned"]?.GetValue<bool>() ?? false;
        var isGroup = convType is "group" or "thread";
        var timestamp = ParseEventTimestamp(eventPayload["timestamp"]);

        // Step 1: Deduplication (24h / 5000 cap)
        if (!_store.TryMarkSeen(binding.Id, messageId, _time.GetUtcNow()))
        {
            return new JsonObject { ["ok"] = true, ["deduplicated"] = true };
        }

        AppendAudit(binding.Id, "inbound", $"{sender.DisplayLabel}: {text}", convKey, sender.Id, isError: false);

        // Remember owner DM key when owner sends a DM
        if (!isGroup && binding.Access.IsOwner(sender.Id))
        {
            _store.Update(binding.Id, doc =>
            {
                doc.PluginState[$"ownerDm:{sender.Id}"] = ParseJsonElement(JsonValue.Create(convKey)!.ToJsonString());
            });
        }

        // Parse slash commands early so `/pair <code>` works for strangers before access denial!
        var parsedCmd = ChannelCommandParser.Parse(text, binding.AccountId);
        if (parsedCmd.Kind == ChannelCommandKind.Pair)
        {
            await HandlePairCommandAsync(bot, binding, convKey, sender, parsedCmd.Argument, messageId, cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["action"] = "pair" };
        }

        // Step 2: Access Control & Rate Limits
        if (!CheckSenderRateLimit(binding.Id, sender.Id))
        {
            await SendSimpleReplyAsync(binding.Id, convKey, "发送过于频繁，请稍后再试（每 10 分钟最多 20 条）。", messageId, cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["action"] = "rate_limited" };
        }

        var isOwner = binding.Access.IsOwner(sender.Id);
        var accessResult = EvaluateAccess(bot, binding, sender, convKey, isGroup, mentioned);
        if (accessResult == AccessDecision.Ignore)
        {
            return new JsonObject { ["ok"] = true, ["action"] = "ignored" };
        }
        if (accessResult == AccessDecision.NeedsPairing)
        {
            await HandleStrangerDmAsync(bot, binding, convKey, sender, text, messageId, cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["action"] = "pairing_requested" };
        }

        // Step 3: Built-in commands
        if (parsedCmd.IsCommand)
        {
            await HandleBuiltInCommandAsync(bot, binding, convKey, convType, convTitle, sender, isOwner, parsedCmd, messageId, cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["action"] = "command" };
        }

        // Offline catch-up check (messages older than OfflineCatchUpHours are summarized, not executed)
        var maxAgeHours = Math.Max(0, binding.Routing.OfflineCatchUpHours);
        if (maxAgeHours > 0 && (_time.GetUtcNow() - timestamp) > TimeSpan.FromHours(maxAgeHours))
        {
            await SendSimpleReplyAsync(
                binding.Id,
                convKey,
                $"收到离线期间的历史消息（超过 {maxAgeHours} 小时），未自动执行。如需处理请重新发送。",
                messageId,
                cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["action"] = "offline_skipped" };
        }

        // Daily turn limit check
        if (!TryReserveDailyTurn(binding))
        {
            await SendSimpleReplyAsync(
                binding.Id,
                convKey,
                $"该频道今日已达到回合上限（{binding.DailyTurnLimit} 次），请明天再试或在桌面端调高额度。",
                messageId,
                cancellationToken).ConfigureAwait(false);
            return new JsonObject { ["ok"] = true, ["action"] = "daily_limit" };
        }

        // Parse inbound attachments
        var attachments = ExtractAttachments(eventPayload["attachments"] as JsonArray);
        var item = new InboundEnvelopeItem(messageId, convKey, convTitle, convType, sender, isOwner, text, attachments, timestamp);

        // Step 4: Burst coalescing (MergeWindowMs)
        var mergeMs = Math.Clamp(binding.Delivery.MergeWindowMs, 0, 10_000);
        var pipeline = _pipelines.GetOrAdd($"{binding.Id}:{convKey}", _ => new ConversationPipeline());
        if (mergeMs <= 0)
        {
            _ = Task.Run(() => ProcessCoalescedBatchAsync(bot.Id, binding.Id, pipeline, [item]));
        }
        else
        {
            ScheduleBurstFlush(bot.Id, binding.Id, pipeline, item, mergeMs);
        }

        return new JsonObject { ["ok"] = true, ["action"] = "accepted" };
    }

    public void OnStatus(PluginHost plugin, string connId, string state, string? detail)
    {
        var (bot, binding) = FindBotAndBinding(connId);
        if (bot is null || binding is null || !IsPluginOwnerOfBinding(plugin, binding)) return;
        var normalized = state.Trim().ToLowerInvariant();
        var isErr = normalized is ChannelConnectionStates.Error or ChannelConnectionStates.NeedsLogin or ChannelConnectionStates.Conflict;
        UpdateStatus(bot.Id, binding.Id, normalized, isErr ? null : detail, isErr ? detail : null);
        AppendAudit(binding.Id, "status", $"{normalized}{(string.IsNullOrWhiteSpace(detail) ? "" : ": " + detail)}", null, null, isErr);

        if (normalized is ChannelConnectionStates.NeedsLogin or ChannelConnectionStates.Conflict)
        {
            // Explicitly stop automatic retries on needs_login or conflict.
            CancelPendingRestart(binding.Id);
        }
        else if (normalized == ChannelConnectionStates.Error)
        {
            ScheduleBackoffRestart(bot.Id, binding.Id);
        }
        else if (normalized == ChannelConnectionStates.Online)
        {
            _restartAttempts.TryRemove(binding.Id, out _);
        }
    }

    public void OnLog(PluginHost plugin, string connId, string level, string message)
    {
        var (_, binding) = FindBotAndBinding(connId);
        if (binding is null || !IsPluginOwnerOfBinding(plugin, binding)) return;
        var isErr = level.Equals("error", StringComparison.OrdinalIgnoreCase);
        AppendAudit(connId, "log", ChannelSecretRedactor.Redact(message), null, null, isErr);
    }

    public Task<JsonNode?> GetStateAsync(PluginHost plugin, string connId, string key, CancellationToken cancellationToken)
    {
        var (_, binding) = FindBotAndBinding(connId);
        if (binding is null || !IsPluginOwnerOfBinding(plugin, binding))
        {
            return Task.FromResult<JsonNode?>(null);
        }
        var doc = _store.Read(connId);
        if (doc.PluginState.TryGetValue(key, out var val))
        {
            return Task.FromResult(JsonNode.Parse(val.GetRawText()));
        }
        return Task.FromResult<JsonNode?>(null);
    }

    public Task SetStateAsync(PluginHost plugin, string connId, string key, JsonNode? value, CancellationToken cancellationToken)
    {
        var (_, binding) = FindBotAndBinding(connId);
        if (binding is null || !IsPluginOwnerOfBinding(plugin, binding))
        {
            return Task.CompletedTask;
        }
        _store.Update(connId, doc =>
        {
            if (value is null) doc.PluginState.Remove(key);
            else doc.PluginState[key] = ParseJsonElement(value.ToJsonString());
        });
        return Task.CompletedTask;
    }

    public (string InboxRoot, string ChannelSlug)? ResolveInbox(PluginHost plugin, string connId)
    {
        var (bot, binding) = FindBotAndBinding(connId);
        if (bot is null || binding is null || !IsPluginOwnerOfBinding(plugin, binding)) return null;
        var provider = FindProvider(binding.ProviderId);
        var slug = provider?.ChannelId ?? binding.Id;
        return (_bots.GetHomePath(bot), slug);
    }

    // ---------------------------------------------------------------- inbound processing stages 4-8

    private void ScheduleBurstFlush(string botId, string bindingId, ConversationPipeline pipeline, InboundEnvelopeItem item, int mergeMs)
    {
        var senderBucketKey = string.IsNullOrWhiteSpace(item.Sender.Id) ? "__anon__" : item.Sender.Id;
        lock (pipeline.BurstLock)
        {
            if (!pipeline.BurstBuckets.TryGetValue(senderBucketKey, out var bucket))
            {
                bucket = new BurstBucket();
                pipeline.BurstBuckets[senderBucketKey] = bucket;
            }
            bucket.Items.Add(item);
            bucket.Timer?.Cancel();
            bucket.Timer?.Dispose();
            var cts = new CancellationTokenSource();
            bucket.Timer = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(mergeMs, cts.Token).ConfigureAwait(false);
                    List<InboundEnvelopeItem> batch;
                    lock (pipeline.BurstLock)
                    {
                        if (!pipeline.BurstBuckets.TryGetValue(senderBucketKey, out var current) || current.Items.Count == 0) return;
                        batch = [.. current.Items];
                        current.Items.Clear();
                        current.Timer = null;
                    }
                    await ProcessCoalescedBatchAsync(botId, bindingId, pipeline, batch).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
            });
        }
    }

    private async Task ProcessCoalescedBatchAsync(string botId, string bindingId, ConversationPipeline pipeline, List<InboundEnvelopeItem> batch)
    {
        if (batch.Count == 0) return;
        var first = batch[0];
        var last = batch[^1];
        var (bot, binding) = FindBotAndBinding(bindingId);
        if (bot is null || binding is null) return;

        // If a turn is already executing for this conversation, acknowledge queueing immediately!
        var queuedPosition = Interlocked.Increment(ref pipeline.ActiveCount);
        if (queuedPosition > 1)
        {
            await SendSimpleReplyAsync(binding.Id, last.ConversationKey, "已收到，排在当前任务之后。", last.MessageId, CancellationToken.None).ConfigureAwait(false);
        }

        await pipeline.SerialGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // Step 5 (P3): When TargetGroupId is configured, route inbound channel messages into that Bot Group room
            // so @member mentions wake the corresponding member bots and group replies flow back to the channel.
            if (!string.IsNullOrWhiteSpace(binding.TargetGroupId) && _groups?.Invoke() is { } groupService)
            {
                var group = groupService.FindGroup(binding.TargetGroupId!);
                if (group is not null)
                {
                    await RouteInboundBatchToGroupAsync(binding, groupService, group, batch, last).ConfigureAwait(false);
                    return;
                }
            }

            // Step 5 (default): Single-Bot session mapping
            var isGroup = last.ConversationType is "group" or "thread";
            var chatId = await ResolveOrCreateChatIdAsync(bot, binding, last.ConversationKey, last.ConversationType, last.ConversationTitle, last.IsOwner).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(chatId)) return;
            pipeline.ActiveChatId = chatId;

            // Step 6: Resolve attachments & voice transcripts (only MediaModule-verified FileRefs may supply local paths)
            var envelopeAttachments = new List<ChannelPromptAttachment>();
            var fullPaths = new List<string>();
            var voiceTranscripts = new List<string>();
            var inboxRoot = Path.GetFullPath(Path.Combine(_bots.GetHomePath(bot), "inbox"));
            foreach (var msg in batch)
            {
                foreach (var att in msg.Attachments)
                {
                    string? full = null;
                    string? rel = null;
                    string? mimeType = null;
                    if (!string.IsNullOrWhiteSpace(att.FileRef)
                        && _media.TryResolveDownloadedFile(att.FileRef, out var resolvedFull, out var resolvedRel, out var resolvedMime))
                    {
                        if (IsUnderDirectory(resolvedFull, inboxRoot) && File.Exists(resolvedFull))
                        {
                            full = resolvedFull;
                            rel = SanitizeSafeRelativePath(resolvedRel);
                            mimeType = resolvedMime;
                        }
                    }
                    else if (!string.IsNullOrWhiteSpace(att.RelativePath))
                    {
                        var safeRel = SanitizeSafeRelativePath(att.RelativePath);
                        if (safeRel is not null)
                        {
                            rel = safeRel;
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(full))
                    {
                        fullPaths.Add(full);
                    }
                    if (!string.IsNullOrWhiteSpace(rel))
                    {
                        envelopeAttachments.Add(new ChannelPromptAttachment(rel, att.Kind));
                    }
                    if (string.Equals(att.Kind, "audio", StringComparison.OrdinalIgnoreCase))
                    {
                        var transcript = att.Transcript?.Trim();
                        if (string.IsNullOrWhiteSpace(transcript) && _voiceTranscriber is not null && !string.IsNullOrWhiteSpace(full))
                        {
                            try
                            {
                                transcript = (await _voiceTranscriber.TranscribeAsync(full, mimeType, CancellationToken.None).ConfigureAwait(false))?.Trim();
                            }
                            catch { }
                        }
                        if (!string.IsNullOrWhiteSpace(transcript))
                        {
                            voiceTranscripts.Add(transcript);
                        }
                    }
                }
            }

            // Step 7: Build prompt envelope
            var bodyParts = new List<string>();
            foreach (var t in voiceTranscripts)
            {
                bodyParts.Add($"[语音转写] {t}");
            }
            foreach (var b in batch)
            {
                if (!string.IsNullOrWhiteSpace(b.Text)) bodyParts.Add(b.Text);
            }
            var combinedText = string.Join("\n\n", bodyParts);
            var provider = FindProvider(binding.ProviderId);
            var platformName = provider?.Title ?? binding.DisplayName;
            var envelope = ChannelPromptEnvelope.Build(
                platform: platformName,
                conversation: last.ConversationTitle,
                senderName: last.Sender.DisplayLabel,
                isOwner: last.IsOwner,
                messageId: last.MessageId,
                body: combinedText,
                attachments: envelopeAttachments);

            // Step 8: Deliver to Bot chat session with effective permission override
            var effectivePermission = ResolveTurnPermission(bot, binding);
            var opId = $"chop_{Guid.NewGuid():N}"[..16];
            var origin = new ChannelTurnOrigin(
                OperationId: opId,
                BotId: bot.Id,
                BindingId: binding.Id,
                ProviderId: binding.ProviderId,
                PlatformName: platformName,
                ConversationKey: last.ConversationKey,
                ConversationTitle: last.ConversationTitle,
                IsGroup: isGroup,
                SenderId: last.Sender.Id,
                SenderName: last.Sender.DisplayLabel,
                IsOwner: last.IsOwner,
                ReplyToMessageId: first.MessageId,
                ChatId: chatId,
                CreatedAt: _time.GetUtcNow());

            var target = await ResolveTurnTargetAsync(bot, chatId).ConfigureAwait(false);
            if (target is null)
            {
                await SendSimpleReplyAsync(binding.Id, last.ConversationKey, "无法打开 Bot 会话（可能正在终端模式下运行）。", last.MessageId, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            TurnBridge.WireTarget(target);
            ApprovalBridge.WireTarget(target);
            TurnBridge.RegisterOrigin(origin);

            var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnDone(string itemId, string? finishedOpId, string? _, bool __, string? ___)
            {
                if (string.Equals(finishedOpId, opId, StringComparison.Ordinal))
                {
                    turnDone.TrySetResult();
                }
            }

            target.TurnFinished += OnDone;
            try
            {
                var accepted = await target.DeliverPromptAsync(envelope, fullPaths, opId, effectivePermission, CancellationToken.None).ConfigureAwait(false);
                if (!accepted)
                {
                    await SendSimpleReplyAsync(binding.Id, last.ConversationKey, "Bot 会话未能接收此消息。", last.MessageId, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
                // Wait for turn settlement (capped at 30 min so pipeline never deadlocks permanently)
                try { await turnDone.Task.WaitAsync(TimeSpan.FromMinutes(30)).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
            finally
            {
                target.TurnFinished -= OnDone;
            }
        }
        finally
        {
            pipeline.ActiveChatId = null;
            Interlocked.Decrement(ref pipeline.ActiveCount);
            pipeline.SerialGate.Release();
        }
    }

    private async Task<string?> ResolveOrCreateChatIdAsync(
        BotDefinition bot,
        BotChannelBinding binding,
        string conversationKey,
        string conversationType,
        string conversationTitle,
        bool isOwner)
    {
        // Always check existing conversation mapping FIRST so Owner DM `/new` overrides stick instead of snapping back to Home.
        var state = _store.Read(binding.Id);
        var existing = state.Conversations.FirstOrDefault(c => string.Equals(c.Key, conversationKey, StringComparison.Ordinal));
        if (existing is { ChatId.Length: > 0 } && bot.Chats.Any(c => string.Equals(c.Id, existing.ChatId, StringComparison.Ordinal)))
        {
            UpsertConversationRecord(binding.Id, conversationKey, conversationType, conversationTitle, existing.ChatId);
            return existing.ChatId;
        }

        var isGroup = conversationType is "group" or "thread";
        if (!isGroup && isOwner && binding.Routing.OwnerDmToHome && !string.IsNullOrWhiteSpace(bot.HomeChatId))
        {
            UpsertConversationRecord(binding.Id, conversationKey, conversationType, conversationTitle, bot.HomeChatId!);
            return bot.HomeChatId;
        }

        var providerTitle = FindProvider(binding.ProviderId)?.Title ?? binding.DisplayName;
        var title = string.IsNullOrWhiteSpace(conversationTitle) ? providerTitle : $"{providerTitle} · {conversationTitle}";
        var created = await RunOnUiAsync(() => _bots.CreateChannelChat(bot.Id, binding.Id, conversationKey, title, activate: false)).ConfigureAwait(false);
        if (created is null) return null;

        UpsertConversationRecord(binding.Id, conversationKey, conversationType, conversationTitle, created.Id);
        return created.Id;
    }

    private void UpsertConversationRecord(string bindingId, string key, string type, string title, string chatId)
    {
        var now = _time.GetUtcNow();
        _store.Update(bindingId, doc =>
        {
            var entry = doc.Conversations.FirstOrDefault(c => string.Equals(c.Key, key, StringComparison.Ordinal));
            if (entry is null)
            {
                doc.Conversations.Add(new ChannelConversation
                {
                    Key = key,
                    Type = type,
                    Title = string.IsNullOrWhiteSpace(title) ? key : title,
                    ChatId = chatId,
                    LastInboundAt = now,
                });
            }
            else
            {
                entry.Type = type;
                if (!string.IsNullOrWhiteSpace(title)) entry.Title = title;
                entry.ChatId = chatId;
                entry.LastInboundAt = now;
            }
        });
    }

    private async Task<IChannelTurnTarget?> ResolveTurnTargetAsync(BotDefinition bot, string chatId)
    {
        if (TargetResolverOverride is { } over)
        {
            return over(bot, chatId);
        }
        return await RunOnUiAsync<IChannelTurnTarget?>(() =>
        {
            var item = _bots.EnsureChatOpenInBackground(bot.Id, chatId);
            if (item is null) return null;
            var project = _bots.GetBackingProject(bot);
            return _tabs()?.GetOrCreateConversationTarget(project, item);
        }).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- access control & commands

    private enum AccessDecision { Allow, NeedsPairing, Ignore }

    private static AccessDecision EvaluateAccess(
        BotDefinition bot,
        BotChannelBinding binding,
        ChannelIdentity sender,
        string conversationKey,
        bool isGroup,
        bool mentioned)
    {
        if (isGroup)
        {
            var groupPolicy = ChannelGroupPolicies.Normalize(binding.Access.GroupPolicy);
            if (groupPolicy == ChannelGroupPolicies.Off) return AccessDecision.Ignore;
            if (!binding.Access.IsGroupAllowed(conversationKey)) return AccessDecision.Ignore;
            if (groupPolicy == ChannelGroupPolicies.Mention && !mentioned) return AccessDecision.Ignore;

            // WhoCanAsk in groups: only_you restricts to owners; members allows owners+allowed; anyone allows all
            var who = (bot.WhoCanAsk ?? "only_you").Trim().ToLowerInvariant();
            if (who == "only_you" && !binding.Access.IsOwner(sender.Id)) return AccessDecision.Ignore;
            if (who == "members" && !binding.Access.IsAllowed(sender.Id)) return AccessDecision.Ignore;
            return AccessDecision.Allow;
        }

        // Direct Message
        var dmScope = (bot.WhoCanAsk ?? "only_you").Trim().ToLowerInvariant();
        if (dmScope == "anyone") return AccessDecision.Allow;
        if (dmScope == "members" && binding.Access.IsAllowed(sender.Id)) return AccessDecision.Allow;
        if (binding.Access.IsOwner(sender.Id)) return AccessDecision.Allow;
        return AccessDecision.NeedsPairing;
    }

    private static string ResolveTurnPermission(BotDefinition bot, BotChannelBinding binding)
    {
        // Security invariant: "anyone" forces read_only on all channel turns.
        if (string.Equals(bot.WhoCanAsk, "anyone", StringComparison.OrdinalIgnoreCase))
        {
            return ChannelPermissions.ReadOnly;
        }
        return ChannelPermissions.Normalize(binding.Permission);
    }

    private async Task HandleStrangerDmAsync(
        BotDefinition bot,
        BotChannelBinding binding,
        string convKey,
        ChannelIdentity sender,
        string sampleMessage,
        string replyTo,
        CancellationToken ct)
    {
        ChannelPendingRequest? created = null;
        await RunOnUiAsync(() =>
        {
            _bots.MutateChannels(bot.Id, list =>
            {
                var target = list.FirstOrDefault(c => string.Equals(c.Id, binding.Id, StringComparison.Ordinal));
                if (target is null) return false;
                created = ChannelPairingManager.CreateOrReusePendingRequest(target.Access, sender, convKey, sampleMessage, _time.GetUtcNow());
                return created is not null;
            });
            return true;
        }).ConfigureAwait(false);

        var msg = created is not null
            ? $"这是私人 Bot。请把配对码 `{created.Code}` 发给主人批准，或发送 `/pair <主人提供的配对码>` 完成配对。"
            : "这是私人 Bot。当前待处理的配对请求已达上限，请稍后再试或联系主人。";
        await SendSimpleReplyAsync(binding.Id, convKey, msg, replyTo, ct).ConfigureAwait(false);
    }

    private async Task HandlePairCommandAsync(
        BotDefinition bot,
        BotChannelBinding binding,
        string convKey,
        ChannelIdentity sender,
        string? rawCode,
        string replyTo,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
        {
            await SendSimpleReplyAsync(binding.Id, convKey, "用法：`/pair XXXX-XXXX`", replyTo, ct).ConfigureAwait(false);
            return;
        }

        ChannelPairingVerifyResult? result = null;
        await RunOnUiAsync(() =>
        {
            _bots.MutateChannels(bot.Id, list =>
            {
                var target = list.FirstOrDefault(c => string.Equals(c.Id, binding.Id, StringComparison.Ordinal));
                if (target is null) return false;
                result = _pairing.TryVerify(binding.Id, target.Access, sender, rawCode, _time.GetUtcNow());
                return result.Outcome == ChannelPairingVerifyOutcome.Success;
            });
            return true;
        }).ConfigureAwait(false);

        var reply = result?.Outcome switch
        {
            ChannelPairingVerifyOutcome.Success => "配对成功！你现在可以和我对话了。",
            ChannelPairingVerifyOutcome.Expired => "配对码已过期（1 小时有效），请重新获取。",
            ChannelPairingVerifyOutcome.RateLimited => "尝试次数过多（每小时最多 5 次），请稍后再试。",
            _ => "配对码无效，请核对后重试。",
        };

        if (result?.Outcome == ChannelPairingVerifyOutcome.Success)
        {
            AppendAudit(binding.Id, "paired", $"Paired {sender.DisplayLabel} ({sender.Id})", convKey, sender.Id, isError: false);
            PairingSucceeded?.Invoke(binding.Id, sender.Id);
        }
        await SendSimpleReplyAsync(binding.Id, convKey, reply, replyTo, ct).ConfigureAwait(false);
    }

    private async Task HandleBuiltInCommandAsync(
        BotDefinition bot,
        BotChannelBinding binding,
        string convKey,
        string convType,
        string convTitle,
        ChannelIdentity sender,
        bool isOwner,
        ChannelParsedCommand cmd,
        string replyTo,
        CancellationToken ct)
    {
        switch (cmd.Kind)
        {
            case ChannelCommandKind.New:
            {
                var providerTitle = FindProvider(binding.ProviderId)?.Title ?? binding.DisplayName;
                var title = string.IsNullOrWhiteSpace(convTitle) ? providerTitle : $"{providerTitle} · {convTitle}";
                var fresh = await RunOnUiAsync(() => _bots.CreateChannelChat(bot.Id, binding.Id, convKey, title, activate: false)).ConfigureAwait(false);
                if (fresh is not null)
                {
                    UpsertConversationRecord(binding.Id, convKey, convType, convTitle, fresh.Id);
                    await SendSimpleReplyAsync(binding.Id, convKey, "已开始全新会话（之前的记录仍保留在桌面端）。", replyTo, ct).ConfigureAwait(false);
                }
                return;
            }
            case ChannelCommandKind.Stop:
            {
                await HandleStopCommandAsync(bot, binding, convKey).ConfigureAwait(false);
                await SendSimpleReplyAsync(binding.Id, convKey, "已请求停止当前任务。", replyTo, ct).ConfigureAwait(false);
                return;
            }
            case ChannelCommandKind.Status:
            {
                var st = GetStatus(binding.Id);
                var statusText = $"🤖 {bot.Name} · {binding.DisplayName}\n状态：{st.State}\n今日回合：{st.TodayTurns}/{binding.DailyTurnLimit}\n对话数：{st.ActiveConversations}\n权限模式：{binding.Permission}";
                await SendSimpleReplyAsync(binding.Id, convKey, statusText, replyTo, ct).ConfigureAwait(false);
                return;
            }
            case ChannelCommandKind.Help:
            {
                const string helpText = "可用命令：\n/new — 开启新会话\n/stop — 停止当前回复\n/status — 查看 Bot 状态\n/pair <码> — 配对授权\n/y <编号> — 允许审批\n/n <编号> — 拒绝审批\n/help — 显示帮助";
                await SendSimpleReplyAsync(binding.Id, convKey, helpText, replyTo, ct).ConfigureAwait(false);
                return;
            }
            case ChannelCommandKind.Approve:
            case ChannelCommandKind.Deny:
            {
                if (cmd.ApprovalNumber is not { } num)
                {
                    await SendSimpleReplyAsync(binding.Id, convKey, "请提供审批编号，例如 `/y 1` 或 `/n 1`。", replyTo, ct).ConfigureAwait(false);
                    return;
                }
                var (_, reply) = await ApprovalBridge.HandleResponseAsync(
                    binding.Id, sender.Id, num, approve: cmd.Kind == ChannelCommandKind.Approve, cancellationToken: ct).ConfigureAwait(false);
                await SendSimpleReplyAsync(binding.Id, convKey, reply, replyTo, ct).ConfigureAwait(false);
                return;
            }
        }
    }

    private async Task HandleStopCommandAsync(BotDefinition bot, BotChannelBinding binding, string convKey)
    {
        if (_pipelines.TryGetValue($"{binding.Id}:{convKey}", out var pipeline)
            && !string.IsNullOrWhiteSpace(pipeline.ActiveChatId))
        {
            var target = await ResolveTurnTargetAsync(bot, pipeline.ActiveChatId!).ConfigureAwait(false);
            if (target is not null)
            {
                await RunOnUiAsync(() => { target.CancelActiveTurn(); return true; }).ConfigureAwait(false);
            }
        }
    }

    // ---------------------------------------------------------------- owner management & wizard APIs

    public ChannelPendingRequest? CreateHostPairingCode(string botId, string bindingId)
    {
        ChannelPendingRequest? created = null;
        _bots.MutateChannels(botId, list =>
        {
            var binding = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (binding is null) return false;
            created = ChannelPairingManager.CreateHostIssuedCode(binding.Access, _time.GetUtcNow());
            return true;
        });
        return created;
    }

    public bool ApprovePendingRequest(string botId, string bindingId, string code, bool asOwner = false)
    {
        return _bots.MutateChannels(botId, list =>
        {
            var binding = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (binding is null) return false;
            var req = binding.Access.PendingRequests.FirstOrDefault(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase));
            if (req is null) return false;
            binding.Access.PendingRequests.Remove(req);
            if (!string.IsNullOrWhiteSpace(req.Sender.Id))
            {
                if (asOwner || binding.Access.Owners.Count == 0)
                {
                    if (!binding.Access.IsOwner(req.Sender.Id)) binding.Access.Owners.Add(req.Sender);
                }
                else if (!binding.Access.IsAllowed(req.Sender.Id))
                {
                    binding.Access.Allowed.Add(req.Sender);
                }
                if (!string.IsNullOrWhiteSpace(req.ConversationKey))
                {
                    _ = SendSimpleReplyAsync(binding.Id, req.ConversationKey!, "主人已批准你的配对请求，现在可以开始对话了。", null, CancellationToken.None);
                }
            }
            return true;
        });
    }

    public bool RejectPendingRequest(string botId, string bindingId, string code)
    {
        return _bots.MutateChannels(botId, list =>
        {
            var binding = list.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (binding is null) return false;
            return binding.Access.PendingRequests.RemoveAll(r => string.Equals(r.Code, code, StringComparison.OrdinalIgnoreCase)) > 0;
        });
    }

    public async Task<JsonObject> VerifyCredentialsAsync(string providerId, JsonObject credentials, CancellationToken ct = default)
    {
        var provider = FindProvider(providerId)
            ?? throw new InvalidOperationException($"Provider \"{providerId}\" not found.");
        await _plugins.FireAsync($"onChannel:{provider.ChannelId}").ConfigureAwait(false);
        var host = _plugins.Find(provider.PluginId)
            ?? throw new InvalidOperationException($"Plugin \"{provider.PluginId}\" is not running.");
        var json = await host.InvokeAsync($"channel.verify:{provider.ChannelId}", new JsonArray((JsonNode)credentials), TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return JsonNode.Parse(json)?.AsObject() ?? new JsonObject { ["ok"] = false };
    }

    public async Task<JsonObject> StartQrLoginAsync(string providerId, CancellationToken ct = default, JsonObject? options = null)
    {
        var provider = FindProvider(providerId)
            ?? throw new InvalidOperationException($"Provider \"{providerId}\" not found.");
        await _plugins.FireAsync($"onChannel:{provider.ChannelId}").ConfigureAwait(false);
        var host = _plugins.Find(provider.PluginId)
            ?? throw new InvalidOperationException($"Plugin \"{provider.PluginId}\" is not running.");
        var json = await host.InvokeAsync($"channel.login.start:{provider.ChannelId}", new JsonArray((JsonNode)(options ?? new JsonObject())), TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return JsonNode.Parse(json)?.AsObject() ?? new JsonObject();
    }

    public async Task<JsonObject> PollQrLoginAsync(string providerId, string sessionId, CancellationToken ct = default, JsonObject? options = null)
    {
        var provider = FindProvider(providerId)
            ?? throw new InvalidOperationException($"Provider \"{providerId}\" not found.");
        var host = _plugins.Find(provider.PluginId)
            ?? throw new InvalidOperationException($"Plugin \"{provider.PluginId}\" is not running.");
        var payload = options is not null ? options.DeepClone().AsObject() : new JsonObject();
        payload["sessionId"] = sessionId;
        var json = await host.InvokeAsync($"channel.login.poll:{provider.ChannelId}", new JsonArray((JsonNode)payload), TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
        return JsonNode.Parse(json)?.AsObject() ?? new JsonObject();
    }

    public Task SaveCredentialsAsync(string bindingId, IReadOnlyDictionary<string, string> secrets, CancellationToken ct = default) =>
        JsonBotChannelStore.SaveCredentialsBundleAsync(_secrets, bindingId, secrets, ct);

    public Task DeleteCredentialsAsync(string bindingId, string? providerId = null, CancellationToken ct = default)
    {
        var legacyKeys = FindProvider(providerId)?.Auth.Fields.Select(f => f.Key).Concat(["token", "appId", "appSecret"]);
        return JsonBotChannelStore.DeleteCredentialsBundleAsync(_secrets, bindingId, ct, legacyKeys);
    }

    /// <summary>
    /// Stops any live connection, deletes stored credentials, clears runtime status, and deletes the channel state file.
    /// Safe to invoke when removing a single channel binding or deleting an entire Bot.
    /// </summary>
    public async Task CleanupBindingAsync(string bindingId, string? providerId = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bindingId)) return;
        CancelPendingRestart(bindingId);
        _restartAttempts.TryRemove(bindingId, out _);
        _bridgeServer.RevokeToken(bindingId);
        if (_connections.TryGetValue(bindingId, out var conn))
        {
            await StopConnectionInternalAsync(conn).ConfigureAwait(false);
        }
        _statuses.TryRemove(bindingId, out _);
        try
        {
            await DeleteCredentialsAsync(bindingId, providerId, ct).ConfigureAwait(false);
        }
        catch { }
        _store.Delete(bindingId);
    }

    public string BuildSanitizedDiagnostics(string bindingId)
    {
        var (bot, binding) = FindBotAndBinding(bindingId);
        var status = GetStatus(bindingId);
        var state = _store.Read(bindingId);
        var sb = new StringBuilder();
        sb.AppendLine($"Channel: {binding?.DisplayName ?? bindingId} ({binding?.ProviderId})");
        sb.AppendLine($"Bot: {bot?.Name ?? "unknown"} ({bot?.HostDeviceKey})");
        sb.AppendLine($"State: {status.State} | Today: {status.TodayTurns}/{binding?.DailyTurnLimit} | Conversations: {status.ActiveConversations}");
        if (!string.IsNullOrWhiteSpace(status.LastError))
        {
            sb.AppendLine($"LastError: {ChannelSecretRedactor.Redact(status.LastError)}");
        }
        sb.AppendLine("Recent Audit Log:");
        foreach (var entry in state.AuditLog.TakeLast(50))
        {
            sb.AppendLine($"  {entry.Timestamp:O} [{entry.Kind}]{(entry.IsError ? " [ERR]" : "")} {ChannelSecretRedactor.Redact(entry.Summary)}");
        }
        return sb.ToString();
    }

    // ---------------------------------------------------------------- MCP tools support

    public async Task<(bool Ok, string Message)> SendFileFromAgentAsync(string chatId, string filePath, string? caption, CancellationToken ct = default)
    {
        if (!TurnBridge.TryGetActiveOriginForChat(chatId, out var origin) || origin is null)
        {
            return (false, "channel_send_file can only be called during a turn initiated by a messaging channel.");
        }
        var (bot, binding) = FindBotAndBinding(origin.BindingId);
        if (bot is null || binding is null) return (false, "Channel binding not found.");
        if (!origin.IsOwner)
        {
            return (false, "channel_send_file is restricted to owner-initiated turns.");
        }
        if (string.Equals(ResolveTurnPermission(bot, binding), ChannelPermissions.ReadOnly, StringComparison.OrdinalIgnoreCase))
        {
            return (false, "channel_send_file is disabled when this channel is in read_only mode.");
        }

        // Validate path is inside Bot home directory OR Bot working directory (resolving symlinks to prevent escape).
        var homeRoot = Path.GetFullPath(_bots.GetHomePath(bot));
        var workRoot = string.IsNullOrWhiteSpace(bot.WorkingDirectory) ? homeRoot : Path.GetFullPath(bot.WorkingDirectory);
        var resolved = Path.IsPathRooted(filePath) ? Path.GetFullPath(filePath) : Path.GetFullPath(Path.Combine(workRoot, filePath));

        if (!File.Exists(resolved))
        {
            return (false, $"File not found: {filePath}");
        }
        if (!IsUnderDirectory(resolved, homeRoot) && !IsUnderDirectory(resolved, workRoot))
        {
            return (false, "File path must stay inside the Bot's home directory or working directory.");
        }

        var caps = ResolveCapabilities(binding.Id);
        if (!caps.Media.SupportsOutboundFiles && !caps.Media.SupportsOutboundImages)
        {
            return (false, "This channel does not support sending files.");
        }
        var size = new FileInfo(resolved).Length;
        if (caps.Media.MaxUploadBytes > 0 && size > caps.Media.MaxUploadBytes)
        {
            return (false, $"File size ({size} bytes) exceeds platform upload limit ({caps.Media.MaxUploadBytes} bytes).");
        }

        var pluginId = ResolvePluginId(binding.Id);
        var fileRef = pluginId is not null ? _media.RegisterHostFile(pluginId, resolved) : resolved;
        var res = await SendRawCommandAsync(binding.Id, new JsonObject
        {
            ["op"] = "sendFile",
            ["conversationKey"] = origin.ConversationKey,
            ["fileRef"] = fileRef,
            ["fileName"] = Path.GetFileName(resolved),
            ["caption"] = ChannelSecretRedactor.Redact(caption ?? ""),
            ["opId"] = $"mcpfile_{Guid.NewGuid():N}"[..16],
        }, ct).ConfigureAwait(false);

        return res.Ok ? (true, $"Sent {Path.GetFileName(resolved)} to {origin.PlatformName}.") : (false, res.Error ?? "Failed to send file.");
    }

    public async Task<(bool Ok, string Message)> SendProactiveMessageAsync(string botId, string text, string? conversationKey, string? callerChatId = null, CancellationToken ct = default)
    {
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null) return (false, "Bot not found.");

        if (!string.IsNullOrWhiteSpace(callerChatId)
            && TurnBridge.TryGetActiveOriginForChat(callerChatId, out var activeOrigin)
            && activeOrigin is not null)
        {
            if (!activeOrigin.IsOwner)
            {
                return (false, "channel_send_message is restricted to owner-initiated or local turns.");
            }
            var (_, activeBinding) = FindBotAndBinding(activeOrigin.BindingId);
            if (activeBinding is not null
                && string.Equals(ResolveTurnPermission(bot, activeBinding), ChannelPermissions.ReadOnly, StringComparison.OrdinalIgnoreCase))
            {
                return (false, "channel_send_message is disabled when this channel is in read_only mode.");
            }
        }
        else if (string.Equals(bot.WhoCanAsk, "anyone", StringComparison.OrdinalIgnoreCase))
        {
            return (false, "channel_send_message is disabled while this Bot allows anyone (read_only mode).");
        }

        BotChannelBinding? targetBinding = null;
        string? targetConv = null;

        foreach (var ch in bot.Channels.Where(c => c.Enabled))
        {
            var state = _store.Read(ch.Id);
            if (!string.IsNullOrWhiteSpace(conversationKey))
            {
                var matched = state.Conversations.FirstOrDefault(c =>
                    string.Equals(c.Key, conversationKey, StringComparison.Ordinal)
                    || string.Equals(c.Title, conversationKey, StringComparison.OrdinalIgnoreCase));
                if (matched is not null)
                {
                    targetBinding = ch;
                    targetConv = matched.Key;
                    break;
                }
            }
            else if (state.Conversations.Count > 0)
            {
                targetBinding = ch;
                targetConv = state.Conversations.OrderByDescending(c => c.LastInboundAt).First().Key;
                break;
            }
        }

        if (targetBinding is null || string.IsNullOrWhiteSpace(targetConv))
        {
            return (false, "No matching channel conversation found.");
        }

        var caps = ResolveCapabilities(targetBinding.Id);
        if (string.Equals(caps.Proactive, ChannelProactiveModes.ReplyOnly, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Channel \"{targetBinding.DisplayName}\" only allows replies (proactive messaging is unsupported).");
        }
        if (string.Equals(caps.Proactive, ChannelProactiveModes.Window, StringComparison.OrdinalIgnoreCase) && caps.ReplyWindowSec > 0)
        {
            var conv = _store.Read(targetBinding.Id).Conversations.FirstOrDefault(c => c.Key == targetConv);
            if (conv is not null && (_time.GetUtcNow() - conv.LastInboundAt).TotalSeconds > caps.ReplyWindowSec)
            {
                return (false, $"Proactive reply window ({caps.ReplyWindowSec}s) has expired for this conversation.");
            }
        }

        var redacted = ChannelSecretRedactor.Redact(text);
        var converted = ChannelMarkdownConverter.Convert(redacted, caps.Text.Format);
        var chunks = ChannelMessageChunker.Chunk(converted, caps.Text.MaxLength, caps.Text.Format);
        foreach (var chunk in chunks)
        {
            var res = await SendRawCommandAsync(targetBinding.Id, new JsonObject
            {
                ["op"] = "send",
                ["conversationKey"] = targetConv,
                ["text"] = chunk,
                ["opId"] = $"mcpmsg_{Guid.NewGuid():N}"[..16],
            }, ct).ConfigureAwait(false);
            if (!res.Ok) return (false, res.Error ?? "Failed to send message.");
        }
        return (true, $"Sent message to {targetBinding.DisplayName} ({targetConv}).");
    }

    public IReadOnlyList<(string BindingName, string ProviderId, ChannelConversation Conversation)> ListConversationsForBot(string botId)
    {
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        if (bot is null) return [];
        var list = new List<(string, string, ChannelConversation)>();
        foreach (var ch in bot.Channels)
        {
            var state = _store.Read(ch.Id);
            foreach (var conv in state.Conversations.OrderByDescending(c => c.LastInboundAt))
            {
                list.Add((ch.DisplayName, ch.ProviderId, conv));
            }
        }
        return list;
    }

    // ---------------------------------------------------------------- low-level plugin send & helpers

    public async Task<ChannelSendResult> SendRawCommandAsync(string bindingId, JsonObject command, CancellationToken cancellationToken)
    {
        if (_bridgeServer.IsConnected(bindingId))
        {
            command["connId"] = bindingId;
            command["bindingId"] = bindingId;
            return await _bridgeServer.SendCommandAsync(bindingId, command, cancellationToken).ConfigureAwait(false);
        }

        if (!_connections.TryGetValue(bindingId, out var conn) || conn.Host.State != PluginHostState.Running)
        {
            return new ChannelSendResult(false, Error: "Channel is not connected.");
        }

        command["connId"] = bindingId;
        command["bindingId"] = bindingId;

        try
        {
            var json = await conn.Host.InvokeAsync(
                $"channel.send:{conn.ChannelId}",
                new JsonArray((JsonNode)command),
                TimeSpan.FromSeconds(30),
                cancellationToken).ConfigureAwait(false);
            var obj = string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;
            var ok = obj?["ok"]?.GetValue<bool>() ?? true;
            return new ChannelSendResult(
                Ok: ok,
                MessageId: obj?["messageId"]?.GetValue<string>(),
                StreamId: obj?["streamId"]?.GetValue<string>(),
                StatusCode: obj?["status"]?.GetValue<int>(),
                RetryAfterMs: obj?["retryAfterMs"]?.GetValue<long>(),
                ErrorCode: obj?["errorCode"]?.GetValue<string>(),
                Error: obj?["error"]?.GetValue<string>());
        }
        catch (PluginInvokeException ex)
        {
            return new ChannelSendResult(false, ErrorCode: ex.Code, Error: ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new ChannelSendResult(false, Error: ex.Message);
        }
    }

    private async Task RouteInboundBatchToGroupAsync(
        BotChannelBinding binding,
        Groups.IBotGroupService groupService,
        BotGroupDefinition group,
        List<InboundEnvelopeItem> batch,
        InboundEnvelopeItem last)
    {
        var combinedText = string.Join("\n\n", batch.Select(b => b.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (string.IsNullOrWhiteSpace(combinedText)) return;

        HashSet<string> forwardedOps = [with(StringComparer.Ordinal)];
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? rootMsgId = null;

        async Task ForwardCompletedTurnsAsync()
        {
            if (string.IsNullOrWhiteSpace(rootMsgId)) return;
            var page = groupService.ReadRoom(group.Id, threadId: null, beforeSequence: null, limit: 40);
            var related = page.Messages
                .Where(m => string.Equals(m.Id, rootMsgId, StringComparison.Ordinal)
                         || string.Equals(m.EffectiveRootRequestId, rootMsgId, StringComparison.Ordinal))
                .ToList();
            if (related.Count == 0) return;

            var anyActive = false;
            var caps = ResolveCapabilities(binding.Id);
            foreach (var msg in related)
            {
                foreach (var turn in msg.Turns)
                {
                    if (turn.Status is BotGroupTurnStatus.Queued or BotGroupTurnStatus.Running)
                    {
                        anyActive = true;
                        continue;
                    }
                    bool shouldSend;
                    lock (forwardedOps)
                    {
                        shouldSend = forwardedOps.Add(turn.OperationId);
                    }
                    if (!shouldSend || string.IsNullOrWhiteSpace(turn.Reply)) continue;
                    var formatted = $"**{turn.BotName}**：\n{turn.Reply}";
                    var redacted = ChannelSecretRedactor.Redact(formatted);
                    var converted = ChannelMarkdownConverter.Convert(redacted, caps.Text.Format);
                    foreach (var chunk in ChannelMessageChunker.Chunk(converted, caps.Text.MaxLength, caps.Text.Format))
                    {
                        await SendRawCommandAsync(binding.Id, new JsonObject
                        {
                            ["op"] = "send",
                            ["conversationKey"] = last.ConversationKey,
                            ["replyTo"] = last.MessageId,
                            ["text"] = chunk,
                            ["opId"] = $"grp_{turn.OperationId}"[..Math.Min(16, 4 + turn.OperationId.Length)],
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }

            if (!anyActive && related.Any(m => m.Turns.Count > 0))
            {
                settled.TrySetResult();
            }
        }

        void OnGroupChanged(object? sender, Groups.BotGroupChangedEventArgs e)
        {
            if (e.Kind == Groups.BotGroupChangeKind.Messages
                && string.Equals(e.GroupId, group.Id, StringComparison.Ordinal))
            {
                _ = ForwardCompletedTurnsAsync();
            }
        }

        groupService.Changed += OnGroupChanged;
        try
        {
            var posted = await groupService.SendMessageAsync(group.Id, group.Revision, combinedText).ConfigureAwait(false);
            rootMsgId = posted.Id;
            await ForwardCompletedTurnsAsync().ConfigureAwait(false);
            try
            {
                await settled.Task.WaitAsync(TimeSpan.FromMinutes(10)).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
        }
        finally
        {
            groupService.Changed -= OnGroupChanged;
        }
    }

    private Task<ChannelSendResult> SendSimpleReplyAsync(string bindingId, string convKey, string text, string? replyTo, CancellationToken ct)
    {
        var caps = ResolveCapabilities(bindingId);
        var converted = ChannelMarkdownConverter.Convert(ChannelSecretRedactor.Redact(text), caps.Text.Format);
        return SendRawCommandAsync(bindingId, new JsonObject
        {
            ["op"] = "send",
            ["conversationKey"] = convKey,
            ["replyTo"] = replyTo,
            ["text"] = converted,
            ["opId"] = $"sys_{Guid.NewGuid():N}"[..12],
        }, ct);
    }

    private string? ResolveOwnerDmConversationKey(string bindingId, string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) return null;
        var doc = _store.Read(bindingId);
        if (doc.PluginState.TryGetValue($"ownerDm:{ownerId}", out var elem) && elem.ValueKind == JsonValueKind.String)
        {
            return elem.GetString();
        }
        // Fallback: find any DM conversation matching ownerId
        return doc.Conversations.FirstOrDefault(c => c.Type == "dm" && c.Key.Contains(ownerId, StringComparison.Ordinal))?.Key;
    }

    private bool CheckSenderRateLimit(string bindingId, string senderId)
    {
        var key = $"{bindingId}:{senderId}";
        var now = _time.GetUtcNow();
        var list = _senderRates.GetOrAdd(key, _ => []);
        lock (list)
        {
            var cutoff = now - SenderRateWindow;
            list.RemoveAll(t => t <= cutoff);
            if (list.Count >= MaxMessagesPerSenderPer10Min) return false;
            list.Add(now);
            return true;
        }
    }

    private bool TryReserveDailyTurn(BotChannelBinding binding)
    {
        var todayKey = _time.GetUtcNow().ToString("yyyy-MM-dd");
        var allowed = false;
        _store.Update(binding.Id, doc =>
        {
            if (!string.Equals(doc.DailyTurnDate, todayKey, StringComparison.Ordinal))
            {
                doc.DailyTurnDate = todayKey;
                doc.DailyTurnCount = 0;
            }
            if (doc.DailyTurnCount >= binding.DailyTurnLimit)
            {
                allowed = false;
                return;
            }
            doc.DailyTurnCount++;
            allowed = true;
        });
        return allowed;
    }

    private int GetTodayTurnCount(BotChannelStateDocument state)
    {
        var todayKey = _time.GetUtcNow().ToString("yyyy-MM-dd");
        return string.Equals(state.DailyTurnDate, todayKey, StringComparison.Ordinal) ? state.DailyTurnCount : 0;
    }

    private async Task<JsonObject> LoadCredentialsAsync(string bindingId, ChannelProviderDescriptor provider, CancellationToken ct)
    {
        var creds = new JsonObject();
        var bundle = await JsonBotChannelStore.LoadCredentialsBundleAsync(_secrets, bindingId, ct).ConfigureAwait(false);
        foreach (var (k, v) in bundle)
        {
            creds[k] = v;
        }
        // Backwards-compatible fallback for legacy per-field secrets stored prior to bundle format.
        foreach (var field in provider.Auth.Fields)
        {
            if (creds.ContainsKey(field.Key)) continue;
            try
            {
                var val = await JsonBotChannelStore.GetSecretAsync(_secrets, bindingId, field.Key, ct).ConfigureAwait(false);
                if (val is not null) creds[field.Key] = val;
            }
            catch (NotSupportedException) { }
        }
        if (provider.Auth.Kind == "qr" && !creds.ContainsKey("token"))
        {
            try
            {
                var token = await JsonBotChannelStore.GetSecretAsync(_secrets, bindingId, "token", ct).ConfigureAwait(false);
                if (token is not null) creds["token"] = token;
            }
            catch (NotSupportedException) { }
        }
        return creds;
    }

    private void UpdateStatus(string botId, string bindingId, string state, string? detail, string? lastError)
    {
        var doc = _store.Read(bindingId);
        var now = _time.GetUtcNow();
        var connectedAt = state == ChannelConnectionStates.Online
            ? (_statuses.TryGetValue(bindingId, out var prev) && prev.ConnectedAt is not null ? prev.ConnectedAt : now)
            : null;
        var lowActivity = state == ChannelConnectionStates.Online
            && connectedAt is { } cAt
            && (now - cAt) > TimeSpan.FromHours(1)
            && GetTodayTurnCount(doc) == 0
            && doc.Conversations.Count > 0;
        var next = new ChannelRuntimeStatus(
            bindingId,
            botId,
            state,
            detail,
            lastError,
            GetTodayTurnCount(doc),
            doc.Conversations.Count,
            connectedAt,
            now,
            lowActivity);
        _statuses[bindingId] = next;
        StatusChanged?.Invoke(next);
    }

    private void AppendAudit(string bindingId, string kind, string summary, string? convKey, string? senderId, bool isError)
    {
        var redacted = ChannelSecretRedactor.Redact(summary);
        if (redacted.Length > JsonBotChannelStore.MaxAuditSummaryChars)
        {
            redacted = redacted[..JsonBotChannelStore.MaxAuditSummaryChars];
        }
        _store.Update(bindingId, doc =>
        {
            doc.AuditLog.Add(new ChannelAuditEntry
            {
                Timestamp = _time.GetUtcNow(),
                Kind = kind,
                Summary = redacted,
                ConversationKey = convKey,
                SenderId = senderId,
                IsError = isError,
            });
        });
    }

    private (BotDefinition? Bot, BotChannelBinding? Binding) FindBotAndBinding(string bindingId)
    {
        foreach (var bot in _bots.Bots)
        {
            var binding = bot.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal));
            if (binding is not null) return (bot, binding);
        }
        return (null, null);
    }

    private static bool IsLocalHost(BotDefinition? bot) =>
        bot is not null
        && (string.IsNullOrWhiteSpace(bot.HostDeviceKey)
            || string.Equals(bot.HostDeviceKey, "local", StringComparison.OrdinalIgnoreCase));

    private static bool IsUnderDirectory(string candidateFullPath, string rootFullPath)
    {
        var resolvedCandidate = ResolveRealPath(candidateFullPath);
        var resolvedRoot = ResolveRealPath(rootFullPath);
        var rootWithSep = resolvedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? resolvedRoot
            : resolvedRoot + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(resolvedCandidate, resolvedRoot, cmp)
            || resolvedCandidate.StartsWith(rootWithSep, cmp);
    }

    private static string ResolveRealPath(string path)
    {
        var full = Path.GetFullPath(path);
        try
        {
            if (File.Exists(full))
            {
                var target = File.ResolveLinkTarget(full, returnFinalTarget: true);
                if (target is not null) full = Path.GetFullPath(target.FullName);
            }
            else if (Directory.Exists(full))
            {
                var target = Directory.ResolveLinkTarget(full, returnFinalTarget: true);
                if (target is not null) full = Path.GetFullPath(target.FullName);
            }
            // Also resolve symlinked ancestor directories for the remaining path tail.
            var parts = new Stack<string>();
            var cursor = full;
            while (!string.IsNullOrEmpty(cursor))
            {
                if (Directory.Exists(cursor))
                {
                    var dirTarget = Directory.ResolveLinkTarget(cursor, returnFinalTarget: true);
                    var baseDir = dirTarget is not null ? Path.GetFullPath(dirTarget.FullName) : cursor;
                    while (parts.Count > 0) baseDir = Path.Combine(baseDir, parts.Pop());
                    return Path.GetFullPath(baseDir);
                }
                var parent = Path.GetDirectoryName(cursor);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.Ordinal)) break;
                parts.Push(Path.GetFileName(cursor));
                cursor = parent;
            }
        }
        catch { }
        return full;
    }

    private static string? SanitizeSafeRelativePath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var normalized = relativePath.Replace('\\', '/').Trim();
        if (normalized.Length == 0 || normalized.StartsWith('/') || Path.IsPathRooted(normalized)) return null;
        foreach (var seg in normalized.Split('/'))
        {
            if (seg == ".." || seg == "." || seg.Contains(':', StringComparison.Ordinal)) return null;
        }
        return normalized;
    }

    private bool IsPluginOwnerOfBinding(PluginHost plugin, BotChannelBinding binding)
    {
        if (_connections.TryGetValue(binding.Id, out var conn))
        {
            return ReferenceEquals(conn.Host, plugin)
                || string.Equals(conn.PluginId, plugin.Id, StringComparison.Ordinal);
        }
        var slash = binding.ProviderId.IndexOf('/');
        var declaredPluginId = slash > 0 ? binding.ProviderId[..slash] : binding.ProviderId;
        return string.Equals(declaredPluginId, plugin.Id, StringComparison.Ordinal);
    }

    private static JsonElement ParseJsonElement(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static Task<T> RunOnUiAsync<T>(Func<T> action) => HostDispatcher.InvokeAsync(action);

    private DateTimeOffset ParseEventTimestamp(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var unix))
            {
                return unix > 1_000_000_000_000L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(unix)
                    : DateTimeOffset.FromUnixTimeSeconds(unix);
            }
            if (v.TryGetValue<string>(out var iso) && DateTimeOffset.TryParse(iso, out var dto))
            {
                return dto;
            }
        }
        return _time.GetUtcNow();
    }

    private static List<InboundAttachment> ExtractAttachments(JsonArray? arr)
    {
        var list = new List<InboundAttachment>();
        if (arr is null) return list;
        foreach (var node in arr)
        {
            if (node is not JsonObject obj) continue;
            // Never accept untrusted FullPath from a plugin; local paths must come from MediaModule-verified FileRefs.
            var safeRel = SanitizeSafeRelativePath(obj["relativePath"]?.GetValue<string>());
            list.Add(new InboundAttachment(
                FileRef: obj["ref"]?.GetValue<string>() ?? obj["fileRef"]?.GetValue<string>(),
                RelativePath: safeRel,
                FullPath: null,
                Kind: obj["kind"]?.GetValue<string>() ?? "file",
                Transcript: obj["transcript"]?.GetValue<string>()));
        }
        return list;
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind is BotChangeKind.Bots or BotChangeKind.Channels)
        {
            _ = ReconcileAsync();
        }
    }

    private void OnPluginHostChanged(object? sender, PluginHost host)
    {
        if (host.State is PluginHostState.Crashed or PluginHostState.Stopped or PluginHostState.Failed)
        {
            foreach (var (bindingId, conn) in _connections.ToArray())
            {
                if (string.Equals(conn.PluginId, host.Id, StringComparison.Ordinal))
                {
                    _connections.TryRemove(bindingId, out _);
                    UpdateStatus(conn.BotId, bindingId, ChannelConnectionStates.Error, null, host.LastError ?? "Plugin stopped.");
                    ScheduleBackoffRestart(conn.BotId, bindingId);
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _bots.Changed -= OnBotsChanged;
        _plugins.HostChanged -= OnPluginHostChanged;
        foreach (var (id, _) in _restartTimers.ToArray()) CancelPendingRestart(id);
        foreach (var (_, pipeline) in _pipelines.ToArray())
        {
            lock (pipeline.BurstLock)
            {
                foreach (var (_, bucket) in pipeline.BurstBuckets)
                {
                    try { bucket.Timer?.Cancel(); } catch { }
                    bucket.Timer?.Dispose();
                }
                pipeline.BurstBuckets.Clear();
            }
        }
        foreach (var (_, conn) in _connections.ToArray())
        {
            await StopConnectionInternalAsync(conn).ConfigureAwait(false);
        }
        await _bridgeServer.DisposeAsync().ConfigureAwait(false);
        ApprovalBridge.Dispose();
        TurnBridge.Dispose();
        if (ReferenceEquals(_channelsModule.Bridge, this))
        {
            _channelsModule.Bridge = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }
}
