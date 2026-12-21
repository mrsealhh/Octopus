using System.Text;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

// Bots, Bot Groups, Channels, Documents, Work Items, and Schedules synchronization for LiveRemoteWorkspace.
public sealed partial class LiveRemoteWorkspace
{
    public async Task<RemoteBot> CreateBotAsync(
        RemoteHost host,
        string name,
        string agentId,
        string soul,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        try
        {
            var client = await EnsureClientAsync(host.Id, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsBots)
            {
                throw new IOException("This host does not support Bots.");
            }

            var created = await client.CreateBotAsync(new CreateBotMessage
            {
                Name = name.Trim(),
                AgentId = string.IsNullOrWhiteSpace(agentId) ? "claude" : agentId.Trim(),
                Surface = ItemSurfaces.Gui,
                Soul = soul,
            }, cancellationToken).ConfigureAwait(false);

            var mapped = await UiAsync(() => UpsertBotLocked(host, created)).ConfigureAwait(false);
            RaiseChanged();
            return mapped;
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteSession> CreateBotChatAsync(
        RemoteBot bot,
        string? title = null,
        string? agentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        try
        {
            var client = await EnsureClientAsync(bot.Host.Id, cancellationToken).ConfigureAwait(false);
            var created = await client.CreateBotChatAsync(new CreateBotChatMessage
            {
                BotId = bot.Id,
                AgentId = string.IsNullOrWhiteSpace(agentId) ? bot.AgentId : agentId.Trim(),
                Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            }, cancellationToken).ConfigureAwait(false);

            var session = await UiAsync(() => UpsertBotChatLocked(bot, created, insertFirst: true)).ConfigureAwait(false);
            RaiseChanged();
            return session;
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<RemoteSession> OpenBotChatAsync(
        RemoteBot bot,
        RemoteSession chat,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        ArgumentNullException.ThrowIfNull(chat);
        try
        {
            var client = await EnsureClientAsync(bot.Host.Id, cancellationToken).ConfigureAwait(false);
            var opened = await client.OpenBotChatAsync(bot.Id, chat.Id, cancellationToken).ConfigureAwait(false);
            var session = await UiAsync(() => UpsertBotChatLocked(bot, opened, insertFirst: false)).ConfigureAwait(false);
            RaiseChanged();
            return session;
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task<BotDocumentContent> ReadBotDocumentAsync(
        RemoteBot bot,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        var path = string.IsNullOrWhiteSpace(bot.HomePath)
            ? fileName
            : bot.HomePath.TrimEnd('/', '\\') + "/" + fileName;

        try
        {
            var client = await EnsureClientAsync(bot.Host.Id, cancellationToken).ConfigureAwait(false);
            var bytes = await client.ReadFileAsync(path, BotFileLimits.MaxBytes, cancellationToken).ConfigureAwait(false);
            var text = bytes.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])
                ? Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
                : Encoding.UTF8.GetString(bytes);
            await UiAsync(() => ApplyBotDocumentLocalLocked(bot, fileName, text)).ConfigureAwait(false);
            return new BotDocumentContent(fileName, text, bytes, CanSave: true);
        }
        catch (Exception ex) when (ex is IOException or RemoteException)
        {
            var fallback = string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase)
                ? bot.MemoryMarkdown
                : bot.SoulMarkdown;
            return new BotDocumentContent(fileName, fallback, Encoding.UTF8.GetBytes(fallback), CanSave: true);
        }
    }

    public async Task WriteBotDocumentAsync(
        RemoteBot bot,
        string fileName,
        byte[] expectedBytes,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        try
        {
            var client = await EnsureClientAsync(bot.Host.Id, cancellationToken).ConfigureAwait(false);
            if (client.SupportsConditionalBotFileWrite)
            {
                await client.WriteBotFileAsync(bot.Id, fileName, expectedBytes ?? [], content, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var path = string.IsNullOrWhiteSpace(bot.HomePath)
                    ? fileName
                    : bot.HomePath.TrimEnd('/', '\\') + "/" + fileName;
                await client.WriteFileAsync(path, Utf8NoBom.GetBytes(content), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }

        await UiAsync(() => ApplyBotDocumentLocalLocked(bot, fileName, content)).ConfigureAwait(false);
        RaiseChanged();
    }

    public async Task SetBotPausedAsync(RemoteBot bot, bool isPaused, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        try
        {
            var client = await EnsureClientAsync(bot.Host.Id, cancellationToken).ConfigureAwait(false);
            var updated = await client.UpdateBotAsync(new UpdateBotMessage
            {
                BotId = bot.Id,
                IsPaused = isPaused,
            }, cancellationToken).ConfigureAwait(false);
            await UiAsync(() => UpsertBotLocked(bot.Host, updated)).ConfigureAwait(false);
            RaiseChanged();
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task ToggleBotChannelAsync(
        RemoteBot bot,
        BotChannelBinding channel,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        ArgumentNullException.ThrowIfNull(channel);
        try
        {
            var client = await EnsureClientAsync(bot.Host.Id, cancellationToken).ConfigureAwait(false);
            if (client.SupportsBotChannels)
            {
                var updated = await client.UpdateBotChannelAsync(new UpdateBotChannelMessage
                {
                    BotId = bot.Id,
                    BindingId = channel.Id,
                    Enabled = enabled,
                }, cancellationToken).ConfigureAwait(false);
                await UiAsync(() => UpsertBotLocked(bot.Host, updated)).ConfigureAwait(false);
            }
            else
            {
                await client.ToggleBotConnectorAsync(bot.Id, channel.Id, enabled, cancellationToken).ConfigureAwait(false);
                await UiAsync(() =>
                {
                    for (var i = 0; i < bot.Channels.Count; i++)
                    {
                        if (string.Equals(bot.Channels[i].Id, channel.Id, StringComparison.Ordinal))
                        {
                            bot.Channels[i] = bot.Channels[i] with
                            {
                                Connected = enabled,
                                Status = enabled ? "Connected" : "Disabled",
                            };
                            break;
                        }
                    }
                }).ConfigureAwait(false);
            }
            RaiseChanged();
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task ResolveBotWorkItemAsync(
        RemoteBot bot,
        RemoteBotWorkItem item,
        string? status = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bot);
        ArgumentNullException.ThrowIfNull(item);
        var nextStatus = string.IsNullOrWhiteSpace(status) ? "done" : status.Trim();
        try
        {
            var client = await EnsureClientAsync(bot.Host.Id, cancellationToken).ConfigureAwait(false);
            if (string.Equals(nextStatus, "done", StringComparison.OrdinalIgnoreCase))
            {
                await client.ResolveBotItemAsync(bot.Id, item.Id, chosenOption: null, cancellationToken).ConfigureAwait(false);
            }
            else if (client.SupportsBotWorkItems)
            {
                await client.UpdateBotItemAsync(new UpdateBotItemMessage
                {
                    BotId = bot.Id,
                    ItemId = item.Id,
                    Status = nextStatus,
                }, cancellationToken).ConfigureAwait(false);
            }

            await UiAsync(() => item.Status = nextStatus).ConfigureAwait(false);
            RaiseChanged();
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task ToggleScheduleAsync(BotCalendarEntry schedule, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        RemoteHost? ownerHost = null;
        RemoteBot? ownerBot = null;
        lock (_stateGate)
        {
            foreach (var host in Hosts)
            {
                foreach (var bot in host.Bots)
                {
                    if (string.Equals(bot.Id, schedule.BotId, StringComparison.Ordinal))
                    {
                        ownerHost = host;
                        ownerBot = bot;
                        break;
                    }
                }
                if (ownerBot is not null) break;
            }
        }

        if (ownerHost is not null)
        {
            try
            {
                var client = await EnsureClientAsync(ownerHost.Id, cancellationToken).ConfigureAwait(false);
                if (client.SupportsBotWorkItems)
                {
                    await client.UpdateBotItemAsync(new UpdateBotItemMessage
                    {
                        BotId = schedule.BotId,
                        ItemId = schedule.Id,
                        Status = enabled ? "planned" : "canceled",
                    }, cancellationToken).ConfigureAwait(false);
                }
                else if (client.SupportsBots)
                {
                    await client.UpdateBotAsync(new UpdateBotMessage
                    {
                        BotId = schedule.BotId,
                        IsPaused = !enabled,
                    }, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (RemoteException e)
            {
                throw new IOException(e.Message, e);
            }
        }

        await UiAsync(() =>
        {
            if (ownerBot is null) return;
            for (var i = 0; i < ownerBot.Schedules.Count; i++)
            {
                if (string.Equals(ownerBot.Schedules[i].Id, schedule.Id, StringComparison.Ordinal))
                {
                    ownerBot.Schedules[i] = ownerBot.Schedules[i] with { IsEnabled = enabled };
                    break;
                }
            }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    private async Task RefreshBotsForClientAsync(RemoteHost host, RemoteHostClient client, CancellationToken cancellationToken)
    {
        try
        {
            var bots = await client.ListBotsAsync(cancellationToken).ConfigureAwait(false);
            IReadOnlyList<BotGroupMessageDto> groups = [];
            if (client.SupportsBotGroups)
            {
                try
                {
                    groups = await client.ListBotGroupsAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException)
                {
                }
            }

            await UiAsync(() =>
            {
                ApplyBotsLocked(host, bots);
                ApplyBotGroupsLocked(host, groups);
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private static void ApplyBotDocumentLocalLocked(RemoteBot bot, string fileName, string content)
    {
        if (string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase))
        {
            bot.MemoryMarkdown = content;
        }
        else
        {
            bot.SoulMarkdown = content;
        }
    }

    private static void ApplyBotsLocked(RemoteHost host, IReadOnlyList<BotMessage> bots)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msg in bots)
        {
            seen.Add(msg.Id);
            UpsertBotLocked(host, msg);
        }

        for (var i = host.Bots.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(host.Bots[i].Id))
            {
                host.Bots.RemoveAt(i);
            }
        }
    }

    private static RemoteBot UpsertBotLocked(RemoteHost host, BotMessage msg)
    {
        var existing = host.Bots.FirstOrDefault(b => string.Equals(b.Id, msg.Id, StringComparison.Ordinal));
        var bot = existing ?? new RemoteBot(
            host,
            msg.Id,
            msg.Name,
            msg.AgentId,
            msg.SoulSummary ?? msg.Slug,
            string.IsNullOrWhiteSpace(msg.Color) ? "#5B5BD6" : msg.Color);

        bot.Name = msg.Name;
        bot.RoleSummary = msg.SoulSummary ?? msg.Slug;
        bot.SoulMarkdown = msg.SoulSummary ?? string.Empty;
        bot.HomePath = msg.HomePath;
        bot.IsPaused = msg.IsPaused;
        bot.IsOnline = !msg.IsPaused;

        var channels = msg.Channels
            .Select(static c => new BotChannelBinding(
                c.Id,
                c.ProviderId,
                string.IsNullOrWhiteSpace(c.DisplayName) ? c.PluginName : c.DisplayName,
                c.State,
                c.Enabled))
            .ToList();
        ReplaceCollection(bot.Channels, channels);

        var schedules = msg.Items
            .Select(item => new BotCalendarEntry(
                item.Id,
                msg.Id,
                msg.Name,
                item.Title,
                item.Meta ?? item.Status,
                item.StartAt ?? item.DueAt ?? DateTimeOffset.UtcNow,
                IsEnabled: !string.Equals(item.Status, "canceled", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        ReplaceCollection(bot.Schedules, schedules);

        var workItems = msg.Items
            .Select(item =>
            {
                var model = bot.Items.FirstOrDefault(existingItem => string.Equals(existingItem.Id, item.Id, StringComparison.Ordinal))
                    ?? new RemoteBotWorkItem(bot, item.Id, item.Number, item.Title, item.Status);
                model.Title = item.Title;
                model.Status = item.Status;
                model.Question = item.Question;
                model.Options = item.Options;
                model.ChatId = item.ChatId;
                model.Meta = item.Meta;
                model.StartAt = item.StartAt;
                model.DueAt = item.DueAt;
                model.Progress = item.Progress;
                return model;
            })
            .ToList();
        ReplaceCollection(bot.Items, workItems);

        var virtualProject = host.Projects.FirstOrDefault()
            ?? new RemoteProject(host, $"bot-home:{msg.Id}", msg.Name, msg.HomePath, bot.Color);
        var sessions = msg.Chats
            .Select(chat => MapBotChatSession(virtualProject, msg.Name, msg.AgentId, chat))
            .ToList();
        ReplaceCollection(bot.Sessions, sessions);

        if (existing is null)
        {
            host.Bots.Add(bot);
        }

        return bot;
    }

    private static RemoteSession UpsertBotChatLocked(RemoteBot bot, BotChatMessage chat, bool insertFirst)
    {
        var virtualProject = bot.Host.Projects.FirstOrDefault()
            ?? new RemoteProject(bot.Host, $"bot-home:{bot.Id}", bot.Name, bot.HomePath, bot.Color);
        var existing = bot.Sessions.FirstOrDefault(s => string.Equals(s.Id, chat.Id, StringComparison.Ordinal));
        if (existing is not null)
        {
            if (!string.IsNullOrWhiteSpace(chat.Title)) existing.Title = chat.Title;
            existing.Subtitle = chat.Subtitle ?? chat.Kind;
            existing.Activity = MapActivity(chat.Activity);
            existing.LastActivityAt = chat.LastActivityAt;
            return existing;
        }

        var mapped = MapBotChatSession(virtualProject, bot.Name, bot.AgentId, chat);
        if (insertFirst)
        {
            bot.Sessions.Insert(0, mapped);
        }
        else
        {
            bot.Sessions.Add(mapped);
        }
        return mapped;
    }

    private static RemoteSession MapBotChatSession(RemoteProject project, string botName, string botAgentId, BotChatMessage chat) =>
        new(
            project,
            chat.Id,
            string.IsNullOrWhiteSpace(chat.Title) ? botName : chat.Title,
            SessionKind.Agent,
            chat.AgentId ?? botAgentId,
            chat.Subtitle ?? chat.Kind,
            MapActivity(chat.Activity),
            isGuiConversation: string.Equals(chat.Surface, ItemSurfaces.Gui, StringComparison.OrdinalIgnoreCase))
        {
            LastActivityAt = chat.LastActivityAt,
        };

    private static void ApplyBotGroupsLocked(RemoteHost host, IReadOnlyList<BotGroupMessageDto> groups)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var msg in groups)
        {
            seen.Add(msg.Id);
            var existing = host.BotGroups.FirstOrDefault(g => string.Equals(g.Id, msg.Id, StringComparison.Ordinal));
            var memberNames = msg.Members.Select(static m => m.BotName).ToList();
            if (existing is null)
            {
                existing = new RemoteBotGroup(host, msg.Id, msg.Name, memberNames);
                host.BotGroups.Add(existing);
            }
            else
            {
                existing.Name = msg.Name;
            }

            existing.LastMessagePreview = msg.LatestText ?? string.Empty;
        }

        for (var i = host.BotGroups.Count - 1; i >= 0; i--)
        {
            if (!seen.Contains(host.BotGroups[i].Id))
            {
                host.BotGroups.RemoveAt(i);
            }
        }
    }
}
