using System.Globalization;
using System.Text.Json.Nodes;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Remote.Protocol;
using Octopus.Storage;

namespace Octopus.App.Bots.Channels;

/// <summary>
/// Shared implementation of remote Bot channel RPC handlers used by both <c>HeadlessHostWorkspace</c> and desktop <c>HostWorkspace</c>.
/// Keeps validation, credential persistence, capability projection, and state redaction consistent across hosts.
/// </summary>
public static class BotChannelHostOperations
{
    public static List<BotChannelMessage> BuildBotChannelMessages(BotDefinition bot, BotChannelRuntime? runtime)
    {
        if (bot.Channels.Count == 0) return [];
        var list = new List<BotChannelMessage>(bot.Channels.Count);
        foreach (var binding in bot.Channels)
        {
            list.Add(ToChannelMessage(binding, runtime));
        }
        return list;
    }

    public static BotChannelMessage ToChannelMessage(BotChannelBinding binding, BotChannelRuntime? runtime)
    {
        var provider = runtime?.FindProvider(binding.ProviderId);
        var status = runtime?.GetStatus(binding.Id);
        var caps = binding.RefinedCapabilities ?? provider?.Capabilities ?? new ChannelCapabilities();
        return new BotChannelMessage
        {
            Id = binding.Id,
            ProviderId = binding.ProviderId,
            PluginName = provider?.PluginName ?? binding.ProviderId,
            Icon = provider?.Icon,
            DisplayName = string.IsNullOrWhiteSpace(binding.DisplayName) ? (provider?.Title ?? binding.ProviderId) : binding.DisplayName,
            AccountId = binding.AccountId,
            Enabled = binding.Enabled,
            State = status?.State ?? (binding.Enabled ? ChannelConnectionStates.Offline : ChannelConnectionStates.Paused),
            LastError = status?.LastError is { Length: > 0 } err ? ChannelSecretRedactor.Redact(err) : null,
            LowActivityHint = status?.LowActivityHint ?? false,
            TodayTurns = status?.TodayTurns ?? 0,
            ActiveConversations = status?.ActiveConversations ?? 0,
            Permission = ChannelPermissions.Normalize(binding.Permission),
            GroupPolicy = ChannelGroupPolicies.Normalize(binding.Access.GroupPolicy),
            StreamMode = ChannelStreamModes.Normalize(binding.Delivery.StreamMode),
            GroupStreamMode = ChannelStreamModes.Normalize(binding.Delivery.GroupStreamMode),
            Progress = ChannelProgressModes.Normalize(binding.Delivery.Progress),
            LongReplyAsFile = binding.Delivery.LongReplyAsFile,
            SyncDesktopReplies = binding.Delivery.SyncDesktopReplies,
            DailyTurnLimit = binding.DailyTurnLimit,
            Owners = [.. binding.Access.Owners.Select(ToIdentityMessage)],
            Allowed = [.. binding.Access.Allowed.Select(ToIdentityMessage)],
            PendingRequests = [.. binding.Access.PendingRequests.Select(ToPendingRequestMessage)],
            Capabilities = ToCapabilitiesMessage(caps),
        };
    }

    public static BotChannelProviderListMessage ListProviders(BotChannelRuntime runtime)
    {
        var providers = runtime.DiscoverProviders();
        var list = new List<BotChannelProviderMessage>(providers.Count);
        foreach (var p in providers)
        {
            list.Add(new BotChannelProviderMessage
            {
                PluginId = p.PluginId,
                ChannelId = p.ChannelId,
                ProviderId = p.ProviderId,
                Title = p.Title,
                Icon = p.Icon,
                Description = p.Description,
                PluginName = p.PluginName,
                IsBuiltin = p.IsBuiltin,
                AuthKind = string.IsNullOrWhiteSpace(p.Auth.Kind) ? "form" : p.Auth.Kind,
                AuthFields = [.. p.Auth.Fields.Select(f => new BotChannelAuthFieldMessage
                {
                    Key = f.Key,
                    Type = f.Type,
                    Label = f.Label,
                    Placeholder = f.Placeholder,
                    Help = f.Help,
                    HelpUrl = f.HelpUrl,
                })],
                Capabilities = ToCapabilitiesMessage(p.Capabilities),
            });
        }
        return new BotChannelProviderListMessage { Providers = list };
    }

    public static async Task<VerifyBotChannelResultMessage> VerifyAsync(
        BotChannelRuntime runtime,
        VerifyBotChannelMessage request,
        CancellationToken cancellationToken)
    {
        ValidateProviderId(request.ProviderId);
        var creds = ToJsonObject(request.Credentials);
        try
        {
            var res = await runtime.VerifyCredentialsAsync(request.ProviderId.Trim(), creds, cancellationToken).ConfigureAwait(false);
            var ok = res["ok"]?.GetValue<bool>() ?? false;
            return new VerifyBotChannelResultMessage
            {
                Ok = ok,
                AccountId = res["accountId"]?.GetValue<string>() ?? res["username"]?.GetValue<string>(),
                DisplayName = res["displayName"]?.GetValue<string>(),
                Error = ok ? null : (res["error"]?.GetValue<string>() ?? "Verification failed."),
            };
        }
        catch (InvalidOperationException ex)
        {
            return new VerifyBotChannelResultMessage { Ok = false, Error = ex.Message };
        }
    }

    public static async Task<BotChannelQrStartResultMessage> StartQrAsync(
        BotChannelRuntime runtime,
        StartBotChannelQrMessage request,
        CancellationToken cancellationToken)
    {
        ValidateProviderId(request.ProviderId);
        try
        {
            var start = await runtime.StartQrLoginAsync(request.ProviderId.Trim(), cancellationToken).ConfigureAwait(false);
            var qrUrl = start["qr"]?.GetValue<string>()
                ?? start["qrUrl"]?.GetValue<string>()
                ?? start["qrcode"]?.GetValue<string>();
            var sessionId = start["sessionId"]?.GetValue<string>() ?? "";
            var ttl = start["expiresInSec"]?.GetValue<int>() ?? 180;
            if (start["expiresAt"]?.GetValue<string>() is { Length: > 0 } expIso
                && DateTimeOffset.TryParse(expIso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expAt))
            {
                ttl = Math.Max(10, (int)Math.Ceiling((expAt - DateTimeOffset.UtcNow).TotalSeconds));
            }
            return new BotChannelQrStartResultMessage
            {
                SessionId = sessionId,
                QrUrl = qrUrl,
                ExpiresInSec = ttl,
            };
        }
        catch (InvalidOperationException ex)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, ex.Message);
        }
    }

    public static async Task<BotChannelQrPollResultMessage> PollQrAsync(
        BotChannelRuntime runtime,
        PollBotChannelQrMessage request,
        CancellationToken cancellationToken)
    {
        ValidateProviderId(request.ProviderId);
        if (string.IsNullOrWhiteSpace(request.SessionId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "QR session id is required.");
        }
        try
        {
            var poll = await runtime.PollQrLoginAsync(request.ProviderId.Trim(), request.SessionId.Trim(), cancellationToken).ConfigureAwait(false);
            var result = new BotChannelQrPollResultMessage
            {
                State = (poll["state"]?.GetValue<string>() ?? "waiting").ToLowerInvariant(),
                Message = poll["message"]?.GetValue<string>(),
            };
            if (poll["credentials"] is JsonObject credsObj)
            {
                foreach (var (k, v) in credsObj)
                {
                    if (v is JsonValue jv && jv.TryGetValue<string>(out var val) && !string.IsNullOrWhiteSpace(val))
                    {
                        result.Credentials[k] = val;
                    }
                }
            }
            var token = poll["token"]?.GetValue<string>() ?? poll["botToken"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(token) && !result.Credentials.ContainsKey("token"))
            {
                result.Credentials["token"] = token;
            }
            if (poll["account"] is JsonObject accObj)
            {
                result.AccountId = accObj["handle"]?.GetValue<string>() ?? accObj["id"]?.GetValue<string>();
                result.DisplayName = accObj["name"]?.GetValue<string>();
            }
            else
            {
                result.AccountId = poll["accountId"]?.GetValue<string>();
            }
            if (poll["owner"] is JsonObject ownerObj && ownerObj["id"]?.GetValue<string>() is { Length: > 0 } ownerId)
            {
                result.Owner = new BotChannelIdentityMessage
                {
                    Id = ownerId,
                    Name = ownerObj["name"]?.GetValue<string>() ?? ownerId,
                };
            }
            return result;
        }
        catch (InvalidOperationException ex)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, ex.Message);
        }
    }

    public static async Task<CreateBotChannelResultMessage> CreateAsync(
        IBotService bots,
        BotChannelRuntime runtime,
        CreateBotChannelMessage request,
        Func<BotDefinition, BotMessage> toBotMessage,
        CancellationToken cancellationToken)
    {
        var bot = FindBot(bots, request.BotId);
        ValidateProviderId(request.ProviderId);
        var provider = runtime.FindProvider(request.ProviderId.Trim())
            ?? throw new RemoteException(RemoteProtocol.InvalidParams, $"Unknown channel provider '{request.ProviderId}'.");

        var binding = new BotChannelBinding
        {
            ProviderId = provider.ProviderId,
            DisplayName = string.IsNullOrWhiteSpace(request.DisplayName) ? provider.Title : request.DisplayName.Trim(),
            AccountId = string.IsNullOrWhiteSpace(request.AccountId) ? null : request.AccountId.Trim(),
            Enabled = true,
            Permission = ChannelPermissions.Normalize(request.Permission),
            Access = new ChannelAccess { GroupPolicy = ChannelGroupPolicies.Normalize(request.GroupPolicy) },
            Delivery = new ChannelDelivery { StreamMode = ChannelStreamModes.Normalize(request.StreamMode) },
        };

        if (request.Owner is { Id.Length: > 0 } owner)
        {
            binding.Access.Owners.Add(new ChannelIdentity
            {
                Id = owner.Id.Trim(),
                Name = string.IsNullOrWhiteSpace(owner.Name) ? owner.Id.Trim() : owner.Name.Trim(),
                Handle = owner.Handle,
            });
        }

        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in request.Credentials)
        {
            if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v))
            {
                secrets[k] = v.Trim();
            }
        }
        await runtime.SaveCredentialsAsync(binding.Id, secrets, cancellationToken).ConfigureAwait(false);
        bots.MutateChannels(bot.Id, list =>
        {
            list.Add(binding);
            return true;
        });
        _ = runtime.RestartChannelAsync(binding.Id, CancellationToken.None);

        var pairingCode = "";
        if (binding.Access.Owners.Count == 0)
        {
            var req = runtime.CreateHostPairingCode(bot.Id, binding.Id);
            pairingCode = req?.Code ?? "";
        }

        return new CreateBotChannelResultMessage
        {
            Bot = toBotMessage(FindBot(bots, bot.Id)),
            BindingId = binding.Id,
            PairingCode = pairingCode,
        };
    }

    public static BotMessage Update(
        IBotService bots,
        UpdateBotChannelMessage request,
        Func<BotDefinition, BotMessage> toBotMessage)
    {
        var bot = FindBot(bots, request.BotId);
        FindBinding(bot, request.BindingId);
        bots.MutateChannels(bot.Id, list =>
        {
            var binding = list.FirstOrDefault(c => string.Equals(c.Id, request.BindingId, StringComparison.Ordinal));
            if (binding is null) return false;
            if (request.Enabled is { } enabled) binding.Enabled = enabled;
            if (request.GroupPolicy is not null) binding.Access.GroupPolicy = ChannelGroupPolicies.Normalize(request.GroupPolicy);
            if (request.StreamMode is not null) binding.Delivery.StreamMode = ChannelStreamModes.Normalize(request.StreamMode);
            if (request.GroupStreamMode is not null) binding.Delivery.GroupStreamMode = ChannelStreamModes.Normalize(request.GroupStreamMode);
            if (request.Progress is not null) binding.Delivery.Progress = ChannelProgressModes.Normalize(request.Progress);
            if (request.Permission is not null) binding.Permission = ChannelPermissions.Normalize(request.Permission);
            if (request.LongReplyAsFile is { } longFile) binding.Delivery.LongReplyAsFile = longFile;
            if (request.SyncDesktopReplies is { } syncReplies) binding.Delivery.SyncDesktopReplies = syncReplies;
            if (request.DailyTurnLimit is { } limit) binding.DailyTurnLimit = Math.Clamp(limit, 1, 100_000);
            return true;
        });
        return toBotMessage(FindBot(bots, bot.Id));
    }

    public static Task ReconnectAsync(
        IBotService bots,
        BotChannelRuntime runtime,
        BotChannelRefMessage request,
        CancellationToken cancellationToken)
    {
        var bot = FindBot(bots, request.BotId);
        FindBinding(bot, request.BindingId);
        return runtime.RestartChannelAsync(request.BindingId, cancellationToken);
    }

    public static async Task<BotMessage> RemoveAsync(
        IBotService bots,
        BotChannelRuntime runtime,
        BotChannelRefMessage request,
        Func<BotDefinition, BotMessage> toBotMessage,
        CancellationToken cancellationToken)
    {
        var bot = FindBot(bots, request.BotId);
        var binding = FindBinding(bot, request.BindingId);
        bots.MutateChannels(bot.Id, list => list.RemoveAll(c => string.Equals(c.Id, request.BindingId, StringComparison.Ordinal)) > 0);
        await runtime.CleanupBindingAsync(request.BindingId, binding.ProviderId, cancellationToken).ConfigureAwait(false);
        return toBotMessage(FindBot(bots, bot.Id));
    }

    public static BotMessage DecidePairing(
        IBotService bots,
        BotChannelRuntime runtime,
        DecideBotChannelPairingMessage request,
        Func<BotDefinition, BotMessage> toBotMessage)
    {
        var bot = FindBot(bots, request.BotId);
        FindBinding(bot, request.BindingId);
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Pairing code is required.");
        }
        var ok = request.Approve
            ? runtime.ApprovePendingRequest(bot.Id, request.BindingId, request.Code.Trim(), request.AsOwner)
            : runtime.RejectPendingRequest(bot.Id, request.BindingId, request.Code.Trim());
        if (!ok)
        {
            throw new RemoteException(RemoteMethods.NotFound, "Pending pairing request was not found or expired.");
        }
        return toBotMessage(FindBot(bots, bot.Id));
    }

    public static BotChannelDetailMessage GetDetail(
        IBotService bots,
        BotChannelRuntime runtime,
        IBotChannelStore store,
        BotChannelRefMessage request)
    {
        var bot = FindBot(bots, request.BotId);
        var binding = FindBinding(bot, request.BindingId);
        var state = store.Read(binding.Id);
        return new BotChannelDetailMessage
        {
            Channel = ToChannelMessage(binding, runtime),
            Conversations = [.. state.Conversations
                .OrderByDescending(c => c.LastInboundAt)
                .Select(c => new BotChannelConversationMessage
                {
                    Key = c.Key,
                    Type = c.Type,
                    Title = c.Title,
                    ChatId = c.ChatId,
                    LastInboundAt = c.LastInboundAt,
                })],
            AuditLog = [.. state.AuditLog
                .TakeLast(100)
                .Select(a => new BotChannelAuditEntryMessage
                {
                    Timestamp = a.Timestamp,
                    Kind = a.Kind,
                    Summary = ChannelSecretRedactor.Redact(a.Summary),
                    IsError = a.IsError,
                })],
            Diagnostics = runtime.BuildSanitizedDiagnostics(binding.Id),
        };
    }

    private static BotDefinition FindBot(IBotService bots, string botId) =>
        bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal))
        ?? throw new RemoteException(RemoteMethods.NotFound, "The bot does not exist on the host.");

    private static BotChannelBinding FindBinding(BotDefinition bot, string bindingId) =>
        bot.Channels.FirstOrDefault(c => string.Equals(c.Id, bindingId, StringComparison.Ordinal))
        ?? throw new RemoteException(RemoteMethods.NotFound, "The channel binding does not exist on the host.");

    private static void ValidateProviderId(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId) || providerId.Length > 200)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Valid channel provider id is required.");
        }
    }

    private static JsonObject ToJsonObject(IReadOnlyDictionary<string, string>? values)
    {
        var obj = new JsonObject();
        if (values is null) return obj;
        foreach (var (k, v) in values)
        {
            if (!string.IsNullOrWhiteSpace(k))
            {
                obj[k] = v?.Trim() ?? "";
            }
        }
        return obj;
    }

    private static BotChannelIdentityMessage ToIdentityMessage(ChannelIdentity id) => new()
    {
        Id = id.Id,
        Name = id.Name,
        Handle = id.Handle,
        AddedAt = id.AddedAt,
    };

    private static BotChannelPendingRequestMessage ToPendingRequestMessage(ChannelPendingRequest req) => new()
    {
        Code = req.Code,
        Sender = ToIdentityMessage(req.Sender),
        ConversationKey = req.ConversationKey,
        SampleMessage = req.SampleMessage,
        CreatedAt = req.CreatedAt,
        ExpiresAt = req.ExpiresAt,
    };

    private static BotChannelCapabilitiesMessage ToCapabilitiesMessage(ChannelCapabilities caps) => new()
    {
        Conversations = [.. caps.Conversations],
        Ingress = caps.Ingress,
        TextFormat = caps.Text.Format,
        TextMaxLength = caps.Text.MaxLength,
        StreamingMode = caps.Streaming.Mode,
        StreamingMinIntervalMs = caps.Streaming.MinIntervalMs,
        StreamingGroupMinIntervalMs = caps.Streaming.GroupMinIntervalMs,
        Edit = caps.Edit,
        ReplyTo = caps.ReplyTo,
        Reactions = caps.Reactions,
        ButtonsCallback = caps.Buttons.Callback,
        ButtonsMaxPerRow = caps.Buttons.MaxPerRow,
        SupportsOutboundFiles = caps.Media.SupportsOutboundFiles,
        Proactive = caps.Proactive,
        DeliveryReceipts = caps.DeliveryReceipts,
    };
}
