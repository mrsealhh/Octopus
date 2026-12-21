using System.Security.Cryptography;
using System.Text;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.Storage;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;

namespace Octopus.Runtime.Headless;

public sealed partial class HeadlessHostWorkspace
{
    // ------------------------------------------------------------------ Bots & Bot Groups RPC

    public Task<IReadOnlyList<BotMessage>> ListBotsAsync()
    {
        if (_bots is null) return Task.FromResult<IReadOnlyList<BotMessage>>([]);
        IReadOnlyList<BotMessage> list = [.. _bots.Bots.Select(ToBotMessage)];
        return Task.FromResult(list);
    }

    public async Task<ProjectIconMessage> GetBotAvatarAsync(string botId)
    {
        var imageName = FindBot(RequireBots(), botId).Image;
        if (string.IsNullOrWhiteSpace(imageName) || _icons is null) return new ProjectIconMessage();
        var bytes = await Task.Run(() => _icons.ReadBytes(imageName)).ConfigureAwait(false);
        return bytes is { Length: > 0 } && bytes.Length <= RemoteMethods.ProjectIconMaxBytes
            ? new ProjectIconMessage { Image = imageName, Data = Convert.ToBase64String(bytes) }
            : new ProjectIconMessage();
    }

    public Task<BotMessage> CreateBotAsync(CreateBotMessage request)
    {
        var bots = RequireBots();
        var bot = bots.CreateBot(new NewBotRequest(
            request.Name,
            request.AgentId ?? "",
            request.Color ?? "",
            request.TemplateId,
            request.Soul,
            HostDeviceKey: "local",
            Model: request.Model,
            Surface: request.Surface,
            BackendRef: HostProviderSettingsHelper.NormalizeHostBackendRef(request.BackendRef)));
        return Task.FromResult(ToBotMessage(bot));
    }

    public Task<BotMessage> ImportBotAsync(ImportBotMessage request)
    {
        var bots = RequireBots();
        if (!BotShareCodec.TryDecodeString(request.ShareLink, out var payload, out var error) || payload is null)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, error ?? "Invalid octopus://bot/import link.");
        }
        var imported = bots.ImportBot(payload, hostDeviceKey: "local");
        return Task.FromResult(ToBotMessage(imported));
    }

    public async Task<BotDefaultModelsMessage> ListBotDefaultModelsAsync(BotDefaultModelsRequest request, CancellationToken cancellationToken)
    {
        var requestedAgentId = request.AgentId.Trim();
        if (requestedAgentId.Length > 0
            && _catalog.Find(requestedAgentId) is { } requestedDef
            && _settings.Current.Agents.ProfileOf(requestedDef.Id).Enabled
            && _scanner.Find(requestedDef.Id) is null)
        {
            try { await _scanner.ScanAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
        }

        var bot = FindBot(RequireBots(), request.BotId);
        var agentId = requestedAgentId;
        var definition = _catalog.Find(agentId);
        if (!IsLocalHostKey(bot.HostDeviceKey) || definition is null)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "The selected harness is not available on this host.");
        }

        var profile = _settings.Current.Agents.ProfileOf(definition.Id);
        var installation = _scanner.Find(definition.Id);
        if (!profile.Enabled || (installation is null
            && !string.Equals(bot.AgentId, definition.Id, StringComparison.OrdinalIgnoreCase)))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "The selected harness is not available on this host.");
        }

        IReadOnlyList<AgentOption>? discovered = null;
        if (_modelDiscovery is not null && installation is not null && definition.Capabilities.Model?.Discover is not null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                var env = AgentDiscoveryEnvironment.BuildOverrides(definition, profile);
                discovered = await _modelDiscovery.DiscoverAsync(definition, installation.Path, false, deadline.Token, env)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        var providers = _providers?.ListCompatibleProviders(definition);
        var currentModel = string.Equals(bot.AgentId, definition.Id, StringComparison.OrdinalIgnoreCase) ? bot.Model : null;
        var models = BuildBotModelChoices(definition, profile, discovered, currentModel, providers);
        return new BotDefaultModelsMessage { Models = models };
    }

    public async Task<BotMessage> UpdateBotAsync(UpdateBotMessage request)
    {
        var bots = RequireBots();
        var agent = request.AgentId?.Trim();
        var model = (request.DefaultModelId ?? request.Model)?.Trim();
        if (request.Model is not null && string.IsNullOrEmpty(agent))
        {
            agent = FindBot(bots, request.BotId).AgentId;
        }
        if (request.DefaultModelId is not null && model is not null)
        {
            if (string.IsNullOrEmpty(agent))
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "Choose a harness before updating its default model.");
            }
            var choices = await ListBotDefaultModelsAsync(
                new BotDefaultModelsRequest { BotId = request.BotId, AgentId = agent },
                CancellationToken.None).ConfigureAwait(false);
            if (model.Length > 0 && !choices.Models.Any(m => string.Equals(m.Id, model, StringComparison.Ordinal)))
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "The selected model is not available for this harness.");
            }
        }
        if (model is { Length: > 256 } || model?.Any(char.IsControl) == true)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Invalid model identifier.");
        }

        var bot = FindBot(bots, request.BotId);
        if (request.PermissionMode is { } permission && permission is not ("same_as_chat" or "ask" or "read_only" or "auto"))
            throw new RemoteException(RemoteProtocol.InvalidParams, "Unknown bot permission mode.");
        if (request.WhoCanAsk is { } scope && scope is not ("only_you" or "members" or "anyone"))
            throw new RemoteException(RemoteProtocol.InvalidParams, "Unknown bot access scope.");
        if (request.LookAroundIntervalHours is < 1 or > 168 || request.StaleAfterDays is < 1 or > 365)
            throw new RemoteException(RemoteProtocol.InvalidParams, "Bot intervals are outside the supported range.");
        if (model is not null && !IsLocalHostKey(bot.HostDeviceKey))
            throw new RemoteException(RemoteProtocol.InvalidParams, "The default model can only be edited on the Bot's running host.");

        if (!string.IsNullOrWhiteSpace(request.Name)) bots.RenameBot(bot.Id, request.Name);
        if (request.IsPaused.HasValue) bots.SetBotPaused(bot.Id, request.IsPaused.Value);

        if (request.LookAroundEnabled.HasValue || request.TidyUpMemoryEnabled.HasValue || !string.IsNullOrWhiteSpace(agent)
            || model is not null || request.BackendRef is not null || request.PermissionMode is not null || request.WhoCanAsk is not null
            || request.LookAroundIntervalHours.HasValue || request.StaleAfterDays.HasValue
            || request.NotifyNeedsPermission.HasValue || request.NotifyTaskCompleted.HasValue || request.NotifyUnableToComplete.HasValue)
        {
            bots.UpdateBotSettings(bot.Id, target =>
            {
                if (request.LookAroundEnabled.HasValue) target.LookAroundEnabled = request.LookAroundEnabled.Value;
                if (request.TidyUpMemoryEnabled.HasValue) target.TidyUpMemoryEnabled = request.TidyUpMemoryEnabled.Value;
                if (!string.IsNullOrWhiteSpace(agent)) target.AgentId = agent;
                if (model is not null) target.Model = model.Length == 0 ? null : model;
                if (request.BackendRef is not null) target.BackendRef = HostProviderSettingsHelper.NormalizeHostBackendRef(request.BackendRef);
                if (request.PermissionMode is not null) target.PermissionMode = request.PermissionMode;
                if (request.WhoCanAsk is not null) target.WhoCanAsk = request.WhoCanAsk;
                if (request.LookAroundIntervalHours is { } hours) target.LookAroundIntervalHours = hours;
                if (request.StaleAfterDays is { } days) target.StaleAfterDays = days;
                if (request.NotifyNeedsPermission is { } needs) target.NotifyNeedsPermission = needs;
                if (request.NotifyTaskCompleted is { } completed) target.NotifyTaskCompleted = completed;
                if (request.NotifyUnableToComplete is { } unable) target.NotifyUnableToComplete = unable;
            }, modelExplicit: model is not null);
        }
        return ToBotMessage(FindBot(bots, bot.Id));
    }

    public async Task DeleteBotAsync(string botId)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, botId);
        HashSet<string> ids = [with(StringComparer.Ordinal)];
        foreach (var chat in bot.Chats) ids.Add(chat.Id);
        foreach (var item in bots.GetBackingProject(bot).Items) ids.Add(item.Id);

        bots.DeleteBot(botId);
        foreach (var id in ids)
        {
            await _sessions.CloseAsync(id).ConfigureAwait(false);
            await _conversations.CloseAsync(id).ConfigureAwait(false);
        }
    }

    public Task WriteBotFileAsync(WriteBotFileMessage request)
    {
        if (request.FileName is not ("SOUL.md" or "MEMORY.md") || request.Content is null
            || Encoding.UTF8.GetByteCount(request.Content) > BotFileLimits.MaxBytes
            || request.ExpectedSha256 is not { Length: 64 } || !request.ExpectedSha256.All(Uri.IsHexDigit))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "A valid SOUL/MEMORY file, SHA-256 and content up to 128 KiB are required.");
        }

        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        var root = Path.GetFullPath(bots.GetHomePath(bot));
        var path = Path.Combine(root, request.FileName);
        if (!IsUnderDirectory(root, Path.GetFullPath(bots.Home.BotsRootDirectory))
            || !IsUnderDirectory(path, root))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The file is outside the Bot's home directory.");
        }

        string? temporary = null;
        try
        {
            if (!Directory.Exists(root)) throw new RemoteException(RemoteMethods.NotFound, "The Bot home directory does not exist.");
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0
                || (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "Linked Bot directories or files cannot be replaced remotely.");
            }
            var exists = File.Exists(path);
            byte[] current;
            using (var original = exists ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null)
            {
                if (original is not null && original.Length > BotFileLimits.MaxBytes)
                {
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The existing Bot file exceeds 128 KiB.");
                }
                current = original is null ? [] : new byte[(int)original.Length];
                original?.ReadExactly(current);
            }
            var currentHash = Convert.ToHexString(SHA256.HashData(current));
            if (!string.Equals(currentHash, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new RemoteException(RemoteMethods.Conflict, $"{request.FileName} changed on the host or another device. Reload it and merge your edits before saving.");
            }

            temporary = Path.Combine(root, $".octopus-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = exists ? File.GetUnixFileMode(path) : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(Encoding.UTF8.GetBytes(request.Content));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            Changed?.Invoke();
            return Task.CompletedTask;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, e.Message);
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public Task<BotChatMessage> CreateBotChatAsync(CreateBotChatMessage request)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        var chat = bots.CreateChat(bot.Id, request.AgentId, request.Title, activate: false)
            ?? throw new RemoteException(RemoteMethods.NotFound, "The bot does not exist on the host.");
        return Task.FromResult(ToBotChatMessage(bot, chat));
    }

    public Task<BotChatMessage> OpenBotChatAsync(string botId, string chatId)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, botId);
        if (bot.Chats.All(c => c.Id != chatId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The bot chat does not exist on the host.");
        }
        bots.OpenChat(bot.Id, chatId);
        var updated = FindBot(bots, botId);
        return Task.FromResult(ToBotChatMessage(updated, updated.Chats.First(c => c.Id == chatId)));
    }

    public async Task CloseBotChatAsync(string botId, string chatId)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, botId);
        if (bot.Chats.All(c => c.Id != chatId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The bot chat does not exist on the host.");
        }
        bots.CloseChat(botId, chatId);
        await _sessions.CloseAsync(chatId).ConfigureAwait(false);
        await _conversations.CloseAsync(chatId).ConfigureAwait(false);
    }

    public Task RenameBotChatAsync(string botId, string chatId, string? title)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, botId);
        if (bot.Chats.All(c => c.Id != chatId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The bot chat does not exist on the host.");
        }
        bots.RenameChat(bot.Id, chatId, title);
        return Task.CompletedTask;
    }

    public async Task DeleteBotChatAsync(string botId, string chatId)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, botId);
        var chat = bot.Chats.FirstOrDefault(c => c.Id == chatId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "The bot chat does not exist on the host.");
        if (chat.Kind == BotChatKind.Home)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Home Chat cannot be deleted.");
        }
        bots.DeleteChat(botId, chatId);
        await _sessions.CloseAsync(chatId).ConfigureAwait(false);
        await _conversations.CloseAsync(chatId).ConfigureAwait(false);
    }

    public Task<BotChatMessage> ContinueBotChatInTerminalAsync(string botId, string chatId)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, botId);
        var chat = bot.Chats.FirstOrDefault(c => c.Id == chatId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "The bot chat does not exist on the host.");
        var agentId = string.IsNullOrWhiteSpace(chat.AgentId) ? bot.AgentId : chat.AgentId;
        var definition = _catalog.Find(agentId);
        var resumeSupported = definition?.Capabilities.Resume?.ById is { Count: > 0 }
            || definition?.Capabilities.Resume?.ContinueLatest is { Count: > 0 };
        var sessionId = definition?.Capabilities.Resume?.ById is { Count: > 0 } ? chat.AcpSessionId : null;
        var launch = new AgentLaunchOptions
        {
            Surface = AgentSurface.Terminal,
            Model = chat.Model ?? bot.Model,
            Effort = chat.Effort,
            Permission = chat.Permission,
            Fast = chat.Fast,
            BackendRef = chat.BackendRef ?? bot.BackendRef,
            AccountId = chat.AccountId,
            SessionId = sessionId,
            Resume = resumeSupported && sessionId is null && definition?.Capabilities.Resume?.ContinueLatest is { Count: > 0 },
        };
        var created = bots.CreateChat(bot.Id, agentId, title: null, activate: false, launch: launch)
            ?? throw new RemoteException(RemoteMethods.NotFound, "The bot does not exist on the host.");
        return Task.FromResult(ToBotChatMessage(FindBot(bots, bot.Id), created));
    }

    public Task<BotWorkItemMessage> CreateBotItemAsync(CreateBotItemMessage request)
    {
        var bots = RequireBots();
        FindBot(bots, request.BotId);
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Work item title is required.");
        }
        var status = ParseWorkItemStatusOrThrow(request.Status, defaultStatus: BotWorkItemStatus.Planned);
        var created = bots.AddWorkItem(request.BotId, request.Title, status, request.Question, request.Options, request.ChatId, request.Meta)
            ?? throw new RemoteException(RemoteProtocol.InvalidParams, "The work item could not be created.");
        return Task.FromResult(ToBotWorkItemMessage(created));
    }

    public Task<BotWorkItemMessage> UpdateBotItemAsync(UpdateBotItemMessage request)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        if (bot.Items.All(i => i.Id != request.ItemId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The work item does not exist on the host.");
        }
        if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Work item title cannot be empty.");
        }
        BotWorkItemStatus? status = string.IsNullOrWhiteSpace(request.Status)
            ? null
            : ParseWorkItemStatusOrThrow(request.Status);
        var updated = bots.UpdateWorkItem(
            request.BotId,
            request.ItemId,
            title: request.Title,
            status: status,
            question: request.Question,
            updateQuestion: request.UpdateQuestion,
            options: request.Options,
            updateOptions: request.UpdateOptions,
            meta: request.Meta,
            updateMeta: request.UpdateMeta)
            ?? throw new RemoteException(RemoteMethods.NotFound, "The work item does not exist on the host.");
        return Task.FromResult(ToBotWorkItemMessage(updated));
    }

    public Task DeleteBotItemAsync(DeleteBotItemMessage request)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        if (bot.Items.All(i => i.Id != request.ItemId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The work item does not exist on the host.");
        }
        bots.DeleteWorkItem(request.BotId, request.ItemId);
        return Task.CompletedTask;
    }

    public Task ResolveBotItemAsync(ResolveBotItemMessage request)
    {
        var bots = RequireBots();
        FindBot(bots, request.BotId);
        bots.ResolveWorkItem(request.BotId, request.ItemId, request.ChosenOption);
        return Task.CompletedTask;
    }

    public Task ToggleBotConnectorAsync(ToggleBotConnectorMessage request)
    {
        var bots = RequireBots();
        FindBot(bots, request.BotId);
        bots.SetConnectorEnabled(request.BotId, request.ConnectorId, request.Enabled);
        return Task.CompletedTask;
    }

    public async Task<BotMessage> ConfigureBotConnectorAsync(ConfigureBotConnectorMessage request)
    {
        var bots = RequireBots();
        var token = request.BearerToken?.Trim();
        if (token is { Length: > 4096 })
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "The token is too long.");
        }
        var variable = request.VariableValue?.Trim();
        if (variable is { Length: > 2048 })
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "The value is too long.");
        }
        var url = request.Url?.Trim();
        if (url is { Length: > 2048 })
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "The URL is too long.");
        }
        var transport = string.IsNullOrWhiteSpace(request.Transport) ? "http" : request.Transport.Trim();
        FindBot(bots, request.BotId);

        if (!string.IsNullOrWhiteSpace(request.ConnectorId))
        {
            _ = await bots.ConfigureConnectorAsync(
                request.BotId,
                request.ConnectorId.Trim(),
                string.IsNullOrEmpty(url) ? null : url,
                transport,
                variable,
                string.IsNullOrEmpty(token) ? null : token,
                request.ClearToken).ConfigureAwait(false)
                ?? throw new RemoteException(RemoteMethods.NotFound, "The connector does not exist on the host.");
            return ToBotMessage(FindBot(bots, request.BotId));
        }

        if (string.Equals(request.AppId, "custom-url", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(request.AppId) && !string.IsNullOrWhiteSpace(url)))
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "A connector URL is required.");
            }
            var displayName = string.IsNullOrWhiteSpace(request.DisplayName) ? url : request.DisplayName.Trim();
            _ = await bots.AddCustomUrlConnectorAsync(
                request.BotId,
                displayName,
                url,
                transport,
                string.IsNullOrEmpty(token) ? null : token).ConfigureAwait(false)
                ?? throw new RemoteException(RemoteProtocol.InvalidParams, "The connector could not be set up.");
            return ToBotMessage(FindBot(bots, request.BotId));
        }

        var app = BotCatalog.FindConnectorApp(request.AppId)
            ?? throw new RemoteException(RemoteProtocol.InvalidParams, "Unknown connector.");
        if (string.Equals(app.AuthMode, "oauth", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(token))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "This connector needs a sign-in on the host or a manual Bearer token.");
        }
        _ = await bots.AddConnectorWithConfigAsync(
            request.BotId,
            app.Id,
            variable,
            string.IsNullOrEmpty(token) ? null : token,
            string.IsNullOrEmpty(url) ? null : url).ConfigureAwait(false)
            ?? throw new RemoteException(RemoteProtocol.InvalidParams, "The connector could not be set up.");
        return ToBotMessage(FindBot(bots, request.BotId));
    }

    public Task<BotMessage> RemoveBotConnectorAsync(RemoveBotConnectorMessage request)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        if (bot.Connectors.All(c => !string.Equals(c.Id, request.ConnectorId, StringComparison.Ordinal)))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The connector does not exist on the host.");
        }
        bots.RemoveConnector(request.BotId, request.ConnectorId);
        return Task.FromResult(ToBotMessage(FindBot(bots, request.BotId)));
    }

    public async Task<ProbeBotConnectorResultMessage> ProbeBotConnectorAsync(ProbeBotConnectorMessage request, CancellationToken cancellationToken = default)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        var connector = bot.Connectors.FirstOrDefault(c => string.Equals(c.Id, request.ConnectorId, StringComparison.Ordinal))
            ?? throw new RemoteException(RemoteMethods.NotFound, "The connector does not exist on the host.");
        var url = string.IsNullOrWhiteSpace(request.UrlOverride) ? connector.Url : request.UrlOverride.Trim();
        var transport = string.IsNullOrWhiteSpace(request.TransportOverride) ? connector.Transport : request.TransportOverride.Trim();
        var token = !string.IsNullOrWhiteSpace(request.BearerTokenOverride)
            ? request.BearerTokenOverride.Trim()
            : await bots.ConnectorRuntime.GetTokenAsync(request.BotId, connector.Id, cancellationToken).ConfigureAwait(false);
        var result = await bots.ConnectorRuntime.ProbeAsync(url, transport, token, cancellationToken).ConfigureAwait(false);
        return new ProbeBotConnectorResultMessage
        {
            Ok = result.Status == ConnectorProbeStatus.Reachable,
            Status = result.Status switch
            {
                ConnectorProbeStatus.Reachable => "reachable",
                ConnectorProbeStatus.AuthRequired => "authRequired",
                ConnectorProbeStatus.InvalidUrl => "invalidUrl",
                _ => "failed",
            },
            HttpStatusCode = result.HttpStatusCode,
            Message = result.Message,
            SupportsOAuth = result.SupportsOAuth,
        };
    }

    public Task<BotChannelProviderListMessage> ListBotChannelProvidersAsync(CancellationToken cancellationToken = default)
    {
        _ = RequireBots();
        return Task.FromResult(BotChannelHostOperations.ListProviders(RequireChannels()));
    }

    public Task<VerifyBotChannelResultMessage> VerifyBotChannelAsync(VerifyBotChannelMessage request, CancellationToken cancellationToken = default)
    {
        _ = RequireBots();
        return BotChannelHostOperations.VerifyAsync(RequireChannels(), request, cancellationToken);
    }

    public Task<BotChannelQrStartResultMessage> StartBotChannelQrAsync(StartBotChannelQrMessage request, CancellationToken cancellationToken = default)
    {
        _ = RequireBots();
        return BotChannelHostOperations.StartQrAsync(RequireChannels(), request, cancellationToken);
    }

    public Task<BotChannelQrPollResultMessage> PollBotChannelQrAsync(PollBotChannelQrMessage request, CancellationToken cancellationToken = default)
    {
        _ = RequireBots();
        return BotChannelHostOperations.PollQrAsync(RequireChannels(), request, cancellationToken);
    }

    public Task<CreateBotChannelResultMessage> CreateBotChannelAsync(CreateBotChannelMessage request, CancellationToken cancellationToken = default) =>
        BotChannelHostOperations.CreateAsync(RequireBots(), RequireChannels(), request, ToBotMessage, cancellationToken);

    public Task<BotMessage> UpdateBotChannelAsync(UpdateBotChannelMessage request, CancellationToken cancellationToken = default) =>
        Task.FromResult(BotChannelHostOperations.Update(RequireBots(), request, ToBotMessage));

    public Task ReconnectBotChannelAsync(BotChannelRefMessage request, CancellationToken cancellationToken = default) =>
        BotChannelHostOperations.ReconnectAsync(RequireBots(), RequireChannels(), request, cancellationToken);

    public Task<BotMessage> RemoveBotChannelAsync(BotChannelRefMessage request, CancellationToken cancellationToken = default) =>
        BotChannelHostOperations.RemoveAsync(RequireBots(), RequireChannels(), request, ToBotMessage, cancellationToken);

    public Task<BotMessage> DecideBotChannelPairingAsync(DecideBotChannelPairingMessage request, CancellationToken cancellationToken = default) =>
        Task.FromResult(BotChannelHostOperations.DecidePairing(RequireBots(), RequireChannels(), request, ToBotMessage));

    public Task<BotChannelDetailMessage> GetBotChannelDetailAsync(BotChannelRefMessage request, CancellationToken cancellationToken = default) =>
        Task.FromResult(BotChannelHostOperations.GetDetail(RequireBots(), RequireChannels(), RequireChannelStore(), request));

    private BotChannelRuntime RequireChannels() =>
        _channels ?? throw new RemoteException(RemoteProtocol.MethodNotFound, "Bot channels are not supported by this host.");

    private IBotChannelStore RequireChannelStore() =>
        _channelStore ?? throw new RemoteException(RemoteProtocol.MethodNotFound, "Bot channel state is not available on this host.");

    // ------------------------------------------------------------------ Bot Groups & Cross-Host Bot Groups

    public bool SupportsBotGroups => _botGroups is not null;

    public bool SupportsCrossHostBotGroups => _botGroups is not null && _groupPeers is not null && _groupMemberRuntime is not null;

    public async Task<IReadOnlyList<BotGroupMemberDto>> ListBotGroupCandidatesAsync(CancellationToken cancellationToken = default)
    {
        var local = _bots?.Bots.Where(b => IsLocalHostKey(b.HostDeviceKey)).Select(b => new BotGroupMemberDto
        {
            BotId = b.Id,
            BotName = b.Name,
            BotColor = b.Color,
            BotIcon = b.Icon,
            AgentId = b.AgentId,
            IsPaused = b.IsPaused,
            HostName = _groupPeers?.Description.Name ?? ResolveDeviceName(),
        }).ToList() ?? [];
        if (_groupPeers is null) return local;
        var peers = await Task.WhenAll(_groupPeers.Hosts.Peers.Select(p => ListPeerMembersAsync(p.Id, cancellationToken))).ConfigureAwait(false);
        return [.. local, .. peers.SelectMany(static p => p)];
    }

    public Task<IReadOnlyList<BotGroupMessageDto>> ListBotGroupsAsync()
    {
        if (_botGroups is null) return Task.FromResult<IReadOnlyList<BotGroupMessageDto>>([]);
        IReadOnlyList<BotGroupMessageDto> list = [.. _botGroups.Groups.Select(ToBotGroupDto)];
        return Task.FromResult(list);
    }

    public async Task<BotGroupMessageDto> CreateBotGroupAsync(CreateBotGroupMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var references = await ResolveGroupMembersAsync(request.BotIds, null).ConfigureAwait(false);
            var created = groups.CreateGroup(new CreateBotGroupRequest(
                request.Name,
                request.BotIds,
                ParseReplyMode(request.ReplyModeKind, request.ReplyModeBotId),
                WorkingDirectory: request.WorkingDirectory,
                Members: references));
            return ToBotGroupDto(created);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task<BotGroupMessageDto> UpdateBotGroupAsync(UpdateBotGroupMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var references = await ResolveGroupMembersAsync(request.BotIds, request.GroupId).ConfigureAwait(false);
            var updated = await groups.UpdateGroupAsync(new UpdateBotGroupRequest(
                request.GroupId,
                request.Revision,
                request.Name,
                request.BotIds,
                ParseReplyMode(request.ReplyModeKind, request.ReplyModeBotId),
                request.MaxHops,
                WorkingDirectory: request.WorkingDirectory,
                UpdateWorkingDirectory: request.UpdateWorkingDirectory,
                Members: references)).ConfigureAwait(false);
            return ToBotGroupDto(updated);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task DeleteBotGroupAsync(string groupId)
    {
        var groups = RequireBotGroups();
        try
        {
            await groups.DeleteGroupAsync(groupId).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public Task<BotGroupRoomSnapshotMessage> ReadBotGroupRoomAsync(BotGroupRoomReadRequestMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var limit = request.Limit <= 0 ? 60 : request.Limit;
            var page = groups.ReadRoom(request.GroupId, BlankString(request.ThreadId), request.BeforeSequence, limit);
            return Task.FromResult(new BotGroupRoomSnapshotMessage
            {
                Group = ToBotGroupDto(page.Group),
                ThreadId = page.ThreadId,
                Messages = [.. page.Messages.Select(ToBotGroupEntryDto)],
                Approvals = [.. page.Approvals.Select(ToBotGroupApprovalDto)],
                HasEarlier = page.HasEarlier,
            });
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task<BotGroupEntryDto> SendBotGroupMessageAsync(BotGroupSendMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var entry = await groups.SendMessageAsync(
                request.GroupId,
                request.Revision,
                request.Text,
                BlankString(request.ThreadId),
                BlankString(request.MessageId)).ConfigureAwait(false);
            return ToBotGroupEntryDto(entry);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task StopBotGroupAsync(BotGroupStopMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            await groups.StopAsync(request.GroupId, BlankString(request.ThreadId), BlankString(request.BotId)).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task ContinueBotGroupHandoffAsync(BotGroupContinueHandoffMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var extraHops = request.ExtraHops <= 0 ? 3 : request.ExtraHops;
            await groups.ContinueHandoffAsync(request.GroupId, request.MessageId, extraHops).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task<BotGroupThreadDto> CreateBotGroupThreadAsync(string groupId)
    {
        var groups = RequireBotGroups();
        try
        {
            var thread = await groups.CreateThreadAsync(groupId).ConfigureAwait(false);
            return ToBotGroupThreadDto(thread);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public Task RespondBotGroupApprovalAsync(BotGroupApprovalRespondMessage request)
    {
        var groups = RequireBotGroups();
        groups.RespondApproval(request.ApprovalId, BlankString(request.OptionId));
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ Bot Item & Path Resolution Helpers

    private bool TryFindBotItem(string itemId, out Project project, out ProjectItem item)
    {
        if (_bots is not null)
        {
            var bots = _bots.Bots;
            for (var i = 0; i < bots.Count; i++)
            {
                var bot = bots[i];
                var backing = _bots.GetBackingProject(bot);
                for (var j = 0; j < backing.Items.Count; j++)
                {
                    if (string.Equals(backing.Items[j].Id, itemId, StringComparison.Ordinal))
                    {
                        project = backing;
                        item = backing.Items[j];
                        return true;
                    }
                }

                for (var j = 0; j < bot.Chats.Count; j++)
                {
                    var chat = bot.Chats[j];
                    if (!string.Equals(chat.Id, itemId, StringComparison.Ordinal)) continue;

                    if (chat.Kind == BotChatKind.GroupMember)
                    {
                        var memberItem = _bots.GetGroupMemberBackingItem(bot.Id, chat.Id);
                        if (memberItem is not null)
                        {
                            project = backing;
                            item = memberItem;
                            return true;
                        }
                        continue;
                    }

                    // Passive lookups (attach, prompts, file or terminal operations still racing after a close)
                    // must never resurrect a chat the user deliberately closed: opening is an explicit RPC (#391).
                    if (!chat.IsOpen || chat.Status == BotChatStatus.Closed)
                    {
                        continue;
                    }
                    var ensured = _bots.EnsureChatOpenInBackground(bot.Id, chat.Id);
                    if (ensured is not null)
                    {
                        var updatedBot = _bots.Bots.FirstOrDefault(b => b.Id == bot.Id) ?? bot;
                        project = _bots.GetBackingProject(updatedBot);
                        item = ensured;
                        return true;
                    }
                }
            }
        }

        project = null!;
        item = null!;
        return false;
    }

    private void AppendBotAllowedRoots(List<string> roots)
    {
        if (_bots is null) return;
        var bots = _bots.Bots;
        for (var i = 0; i < bots.Count; i++)
        {
            var home = _bots.GetHomePath(bots[i]);
            if (!string.IsNullOrWhiteSpace(home))
            {
                roots.Add(home);
            }
        }
    }

    private IBotService RequireBots() =>
        _bots ?? throw new RemoteException(RemoteProtocol.MethodNotFound, "Bots are not supported by this host.");

    private IBotGroupService RequireBotGroups() =>
        _botGroups ?? throw new RemoteException(RemoteProtocol.MethodNotFound, "Bot Groups are not supported by this host.");

    private static BotDefinition FindBot(IBotService bots, string botId) =>
        bots.Bots.FirstOrDefault(b => b.Id == botId)
        ?? throw new RemoteException(RemoteMethods.NotFound, "The bot does not exist on the host.");

    private static bool IsLocalHostKey(string? key) =>
        string.IsNullOrWhiteSpace(key) || string.Equals(key.Trim(), "local", StringComparison.OrdinalIgnoreCase);

    private static string? BlankString(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static RemoteException ToBotGroupRemoteException(InvalidOperationException e) =>
        e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)
            ? new RemoteException(RemoteMethods.NotFound, e.Message)
            : new RemoteException(RemoteProtocol.InvalidParams, e.Message);

    private static BotGroupReplyMode? ParseReplyMode(string? kind, string? botId)
    {
        if (string.IsNullOrWhiteSpace(kind)) return null;
        var parsedKind = kind.Trim().ToLowerInvariant() switch
        {
            "bot" => BotGroupReplyModeKind.Bot,
            "all" => BotGroupReplyModeKind.All,
            _ => BotGroupReplyModeKind.Mentions,
        };
        return new BotGroupReplyMode
        {
            Kind = parsedKind,
            BotId = BlankString(botId),
        };
    }

    private static BotWorkItemStatus ParseWorkItemStatusOrThrow(string? value, BotWorkItemStatus? defaultStatus = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultStatus ?? throw new RemoteException(RemoteProtocol.InvalidParams, "Work item status is required.");
        }
        return value.Trim().ToLowerInvariant() switch
        {
            "planned" => BotWorkItemStatus.Planned,
            "working" => BotWorkItemStatus.Working,
            "needsyou" or "needs_you" or "needs-you" => BotWorkItemStatus.NeedsYou,
            "done" => BotWorkItemStatus.Done,
            "canceled" or "cancelled" => BotWorkItemStatus.Canceled,
            _ => throw new RemoteException(RemoteProtocol.InvalidParams, $"Unknown work item status '{value}'."),
        };
    }

    private static BotWorkItemMessage ToBotWorkItemMessage(BotWorkItem item) => new()
    {
        Id = item.Id,
        Number = item.Number,
        Title = item.Title,
        Status = item.Status switch
        {
            BotWorkItemStatus.Working => "working",
            BotWorkItemStatus.NeedsYou => "needsYou",
            BotWorkItemStatus.Done => "done",
            BotWorkItemStatus.Canceled => "canceled",
            _ => "planned",
        },
        Question = item.Question,
        Options = [.. item.Options],
        ChatId = item.ChatId,
        Meta = item.Meta,
        StartAt = item.StartAt,
        DueAt = item.DueAt,
        Progress = item.Progress,
    };

    private BotMessage ToBotMessage(BotDefinition bot)
    {
        var home = _bots!.Home;
        string? shareLink = null;
        try
        {
            shareLink = BotShareCodec.Encode(BotShareCodec.BuildPayload(bot, home, includeMemory: false));
        }
        catch (Exception)
        {
        }
        return new BotMessage
        {
            Id = bot.Id,
            Name = bot.Name,
            Slug = bot.Slug,
            AgentId = bot.AgentId,
            Model = bot.Model,
            BackendRef = bot.BackendRef,
            SettingsVersion = 1,
            PermissionMode = bot.PermissionMode,
            WhoCanAsk = bot.WhoCanAsk,
            NotifyNeedsPermission = bot.NotifyNeedsPermission,
            NotifyTaskCompleted = bot.NotifyTaskCompleted,
            NotifyUnableToComplete = bot.NotifyUnableToComplete,
            DefaultModelId = bot.Model,
            CanEditDefaultModel = IsLocalHostKey(bot.HostDeviceKey),
            Color = bot.Color,
            Icon = bot.Icon,
            Image = bot.Image,
            SoulSummary = home.ReadSoulSummary(bot),
            MemoryFileCount = home.CountMemoryFiles(bot),
            SkillCount = home.CountSkillEntries(bot),
            HomePath = home.GetHomePath(bot),
            IsPaused = bot.IsPaused,
            LookAroundEnabled = bot.LookAroundEnabled,
            LookAroundIntervalHours = bot.LookAroundIntervalHours,
            TidyUpMemoryEnabled = bot.TidyUpMemoryEnabled,
            StaleAfterDays = bot.StaleAfterDays,
            HomeChatId = bot.HomeChatId,
            ShareLink = shareLink,
            Chats = [.. bot.Chats.Select(c => ToBotChatMessage(bot, c))],
            Connectors = [.. bot.Connectors.Select(static c => new BotConnectorMessage
            {
                Id = c.Id,
                AppId = c.AppId,
                DisplayName = c.DisplayName,
                Url = c.Url,
                Transport = c.Transport,
                AuthMode = c.AuthMode,
                HasSecret = c.HasSecret,
                Enabled = c.Enabled,
                VariableValue = c.VariableValue,
                Description = c.Description,
            })],
            Items = [.. bot.Items.Select(ToBotWorkItemMessage)],
            Channels = BotChannelHostOperations.BuildBotChannelMessages(bot, _channels),
        };
    }

    private BotChatMessage ToBotChatMessage(BotDefinition bot, BotChat chat)
    {
        var activity = ResolveBotChatActivity(chat.Id);
        return new BotChatMessage
        {
            Id = chat.Id,
            BotId = bot.Id,
            Kind = chat.Kind switch
            {
                BotChatKind.Home => "home",
                BotChatKind.Automation => "automation",
                BotChatKind.Connector => "connector",
                BotChatKind.Channel => "channel",
                _ => "chat",
            },
            Title = chat.DisplayTitle,
            Subtitle = chat.Subtitle,
            IsOpen = chat.IsOpen,
            AgentId = string.IsNullOrWhiteSpace(chat.AgentId) ? bot.AgentId : chat.AgentId,
            Surface = chat.Surface == AgentSurface.Terminal ? ItemSurfaces.Terminal : ItemSurfaces.Gui,
            Activity = activity,
            LastActivityAt = chat.LastActivityAt,
            ClosedAt = chat.ClosedAt,
        };
    }

    private string ResolveBotChatActivity(string chatId)
    {
        if (_conversations.Find(chatId) is { } conv)
        {
            return conv.Activity;
        }
        if (_activity is not null)
        {
            return _activity.Of(chatId) switch
            {
                ItemActivity.Working => "working",
                ItemActivity.Waiting => "waiting",
                ItemActivity.Error => "error",
                ItemActivity.Done => "done",
                _ => "idle",
            };
        }
        return "idle";
    }

    private BotGroupMessageDto ToBotGroupDto(BotGroupDefinition group)
    {
        var groups = _botGroups!;
        return new BotGroupMessageDto
        {
            Id = group.Id,
            Name = group.Name,
            Revision = group.Revision,
            ReplyModeKind = group.ReplyMode.Kind switch
            {
                BotGroupReplyModeKind.Bot => "bot",
                BotGroupReplyModeKind.All => "all",
                _ => "mentions",
            },
            ReplyModeBotId = group.ReplyMode.BotId,
            MaxHops = group.MaxHops,
            WorkingDirectory = group.WorkingDirectory,
            IsUnread = group.IsUnread,
            LatestAuthorName = group.Latest?.AuthorName,
            LatestText = group.Latest?.Text,
            LatestAt = group.Latest?.At,
            PendingApprovalCount = groups.GetPendingApprovals(group.Id).Count,
            IsWorking = groups.IsGroupWorking(group.Id),
            Members = [.. group.Members.Select(ToBotGroupMemberDto)],
            Threads = [.. group.Threads.Select(ToBotGroupThreadDto)],
            CreatedAt = group.CreatedAt,
        };
    }

    private BotGroupMemberDto ToBotGroupMemberDto(BotGroupMember member)
    {
        var bot = _bots?.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
        return new BotGroupMemberDto
        {
            BotId = member.BotId,
            ChatId = member.ChatId,
            SourceHostId = member.Source?.HostId,
            SourceBotId = member.Source?.BotId,
            HostName = member.Source?.HostId is { } host ? _groupPeers?.HostName(host) ?? host : _groupPeers?.Description.Name ?? ResolveDeviceName(),
            SourceChatId = member.Source is { HostId: { } sourceHost } source
                ? _groupMemberRuntime?.ResolveChatId(sourceHost, source.BotId, member.ChatId) : member.ChatId,
            BotIcon = bot?.Icon ?? member.Source?.BotIcon,
            BotName = bot?.Name ?? member.Source?.BotName ?? member.BotId,
            BotColor = bot?.Color ?? member.Source?.BotColor ?? "#5b5bd6",
            AgentId = bot?.AgentId ?? member.Source?.AgentId ?? "claude",
            IsPaused = bot?.IsPaused ?? false,
        };
    }

    private BotGroupThreadDto ToBotGroupThreadDto(BotGroupThread thread) => new()
    {
        Id = thread.Id,
        Title = thread.Title,
        Members = [.. thread.Members.Select(ToBotGroupMemberDto)],
        CreatedAt = thread.CreatedAt,
    };

    private BotGroupEntryDto ToBotGroupEntryDto(BotGroupMessage entry) => new()
    {
        Id = entry.Id,
        GroupId = entry.GroupId,
        ThreadId = entry.ThreadId,
        Sequence = entry.Sequence,
        IsOwner = entry.IsOwner,
        AuthorBotId = entry.AuthorBotId,
        AuthorBotName = entry.AuthorBotName,
        Text = entry.Text,
        RequesterBotName = entry.RequesterBotName,
        IsMentionHandoff = entry.IsMentionHandoff,
        PausedByHopLimit = entry.PausedByHopLimit,
        HopDepth = entry.HopDepth,
        Turns = [.. entry.Turns.Select(ToBotGroupTurnDto)],
        CreatedAt = entry.CreatedAt,
    };

    private BotGroupTurnDto ToBotGroupTurnDto(BotGroupTurn turn) => new()
    {
        OperationId = turn.OperationId,
        BotId = turn.BotId,
        BotName = turn.BotName,
        BotColor = string.IsNullOrWhiteSpace(turn.BotColor) ? "#5b5bd6" : turn.BotColor,
        AgentId = string.IsNullOrWhiteSpace(turn.AgentId) ? "claude" : turn.AgentId,
        ChatId = turn.ChatId,
        Status = turn.Status switch
        {
            BotGroupTurnStatus.Running => "running",
            BotGroupTurnStatus.Completed => "completed",
            BotGroupTurnStatus.Stopped => "stopped",
            BotGroupTurnStatus.Failed => "failed",
            _ => "queued",
        },
        Reply = turn.Reply,
        StreamingPreview = _botGroups?.GetStreamingPreview(turn.OperationId),
        Error = turn.Error,
        CreatedAt = turn.CreatedAt,
        CompletedAt = turn.CompletedAt,
    };

    private static BotGroupApprovalDto ToBotGroupApprovalDto(BotGroupPendingApproval approval) => new()
    {
        ApprovalId = approval.ApprovalId,
        GroupId = approval.GroupId,
        ThreadId = approval.ThreadId,
        BotId = approval.BotId,
        BotName = approval.BotName,
        ChatId = approval.ChatId,
        Title = approval.Title,
        Detail = approval.Detail,
        WarningMessage = approval.WarningMessage,
        Options = [.. approval.Options.Select(static o => new AcpOptionMessage
        {
            Id = o.OptionId,
            Label = o.Name,
            Detail = o.Kind,
        })],
    };

    private async Task<IReadOnlyList<BotGroupMemberDto>> ListPeerMembersAsync(string hostId, CancellationToken ct)
    {
        var client = _groupPeers?.ClientOf(hostId);
        if (client is not { SupportsBots: true, SupportsAcpGui: true }) return [];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var agents = _groupPeers!.AgentsOf(hostId).Where(static a => a.SupportsAcp).Select(static a => a.Id).ToHashSet(StringComparer.Ordinal);
            var bots = await client.ListBotsAsync(timeout.Token).ConfigureAwait(false);
            return bots.Where(b => agents.Contains(b.AgentId)).Select(b => new BotGroupMemberDto
            {
                BotId = BotGroupMemberIdentity.Create(hostId, b.Id),
                SourceHostId = hostId,
                SourceBotId = b.Id,
                HostName = _groupPeers.HostName(hostId),
                BotName = b.Name,
                BotColor = b.Color,
                BotIcon = b.Icon,
                AgentId = b.AgentId,
                IsPaused = b.IsPaused,
            }).ToArray();
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<BotGroupMemberReference>?> ResolveGroupMembersAsync(IReadOnlyList<string>? ids, string? groupId)
    {
        if (ids is null) return null;
        var foreign = ids.Where(static id => !string.IsNullOrWhiteSpace(id) && BotGroupMemberIdentity.TryParse(id, out _, out _))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (foreign.Length == 0) return null;
        var existing = groupId is null
            ? new Dictionary<string, BotGroupMemberReference>(StringComparer.Ordinal)
            : _botGroups?.FindGroup(groupId)?.Members
                .Where(static m => m.Source?.HostId is not null)
                .ToDictionary(static m => m.BotId, static m => m.Source!.Clone(), StringComparer.Ordinal)
              ?? new Dictionary<string, BotGroupMemberReference>(StringComparer.Ordinal);
        var missing = foreign.Where(id => !existing.ContainsKey(id)).ToArray();
        if (missing.Length > 0)
        {
            if (!SupportsCrossHostBotGroups) throw new InvalidOperationException("群所在主机尚不支持跨主机成员。");
            var hostIds = missing.Select(id => BotGroupMemberIdentity.TryParse(id, out var host, out _) ? host : throw new InvalidOperationException("成员来源无效。"))
                .Distinct(StringComparer.Ordinal);
            var snapshots = await Task.WhenAll(hostIds.Select(host => ListPeerMembersAsync(host, CancellationToken.None))).ConfigureAwait(false);
            foreach (var dto in snapshots.SelectMany(static list => list))
            {
                existing[dto.BotId] = new BotGroupMemberReference
                {
                    HostId = dto.SourceHostId,
                    BotId = dto.SourceBotId!,
                    BotName = dto.BotName,
                    BotColor = dto.BotColor,
                    BotIcon = dto.BotIcon,
                    AgentId = dto.AgentId,
                };
            }
        }
        return foreign.Select(id => existing.TryGetValue(id, out var member) ? member
            : throw new InvalidOperationException("群所在主机无法使用所选 Bot。请检查成员主机的连接和 Harness，再重新选择。")).ToList();
    }

    private static List<AgentChoiceMessage> BuildBotModelChoices(
        AgentDefinition definition,
        AgentProfile profile,
        IReadOnlyList<AgentOption>? discovered,
        string? currentModel,
        IReadOnlyList<ModelProviderRecord>? providers)
    {
        var choices = new List<AgentChoiceMessage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? id, string? label)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            var trimmed = id.Trim();
            if (!seen.Add(trimmed)) return;
            choices.Add(new AgentChoiceMessage
            {
                Id = trimmed,
                Label = string.IsNullOrWhiteSpace(label) ? trimmed : label.Trim(),
            });
        }

        if (discovered is { Count: > 0 })
        {
            foreach (var opt in discovered) Add(opt.Id, opt.Label);
        }
        if (definition.Capabilities.Model?.Options is { Count: > 0 } staticModels)
        {
            foreach (var opt in staticModels) Add(opt.Id, opt.Label);
        }
        if (providers is { Count: > 0 })
        {
            foreach (var p in providers)
            {
                foreach (var m in p.Models.Where(static m => m.Enabled))
                {
                    Add(m.Id, string.IsNullOrWhiteSpace(m.DisplayName) ? m.Id : m.DisplayName);
                }
            }
        }
        if (!string.IsNullOrWhiteSpace(profile.Model)) Add(profile.Model, profile.Model);
        if (!string.IsNullOrWhiteSpace(currentModel)) Add(currentModel, currentModel);

        return choices;
    }
}
