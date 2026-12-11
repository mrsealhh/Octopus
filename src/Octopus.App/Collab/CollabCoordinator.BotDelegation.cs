using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.App.Bots;
using Octopus.App.Collab.Tools;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;

namespace Octopus.App.Collab;

public sealed partial class CollabCoordinator
{
    private const string BotTargetPrefix = "bot:";
    private readonly Func<IBotService?>? _botsFactory;
    private readonly ConcurrentDictionary<string, string> _botDelegationCallers = new(StringComparer.Ordinal);
    private IBotService? _subscribedDelegationBots;
    private readonly object _botSubscriptionGate = new();
    private readonly KeyedAsyncGate _botDispatchGate = new();
    private const string BotLaunchOptionsError =
        "Bot tasks use the target Bot's configured GUI agent and permissions. Overrides, attached files, remote targets and snapshots are not supported. Pass explicit shared isolation if the global default is not Shared.";

    private static bool IsBotProject(Octopus.Core.Projects.Project? project) =>
        project?.Id.StartsWith(BotService.BackingProjectPrefix, StringComparison.Ordinal) == true;

    // Unindexed sessions (including a Bot's home chat before its first delegation)
    // have no project authority; never substitute the selected desktop project.
    public bool CanUseProjectTools(string callerItemId) =>
        _index.FindProjectOf(callerItemId) is { } project && !IsBotProject(project);

    private bool IsDirectBotTask(string callerItemId, string targetItemId) =>
        IsBotProject(_index.FindProjectOf(callerItemId)) && IsBotProject(_index.FindProjectOf(targetItemId))
        && _botDelegationCallers.TryGetValue(targetItemId, out var owner)
        && string.Equals(owner, callerItemId, StringComparison.Ordinal);

    private bool AllowsBotChatRequest(CollabDelegateRequest request) =>
        !request.SourceSnapshotSpecified && !request.ExpectIndependentJudge && !request.StrictIsolation
        && request.Device is null && request.RemoteGuarantees is not { Count: > 0 }
        && NormalizeDelegationSelector(request.Model) is null && NormalizeDelegationSelector(request.Effort) is null && request.Account is null && request.Permission is null
        && request.ContextFiles.Count == 0
        && (request.Surface is null || string.Equals(request.Surface, "gui", StringComparison.OrdinalIgnoreCase))
        && (request.Isolation is null ? DefaultIsolation == CollabIsolationMode.Shared
            : string.Equals(request.Isolation, "shared", StringComparison.OrdinalIgnoreCase));

    private JsonObject? FindPriorBotDispatch(string callerItemId, CollabDelegateRequest request, string key)
    {
        lock (_ledger.Gate)
        {
            var prior = _ledger.Tasks.Values.FirstOrDefault(task => task.CallerItemId == callerItemId && task.DedupKey == key);
            if (prior is null) return null;
            if (prior.TargetItemId is not { } sessionId || !IsDirectBotTask(callerItemId, sessionId)
                || _index.FindProjectOf(sessionId)?.Id != request.Target || prior.Goal != request.Goal
                || !string.Equals(_ledger.FindBatchForTask(prior.TaskId)?.BatchId, request.BatchId, StringComparison.Ordinal))
            {
                return ToolError("This Bot task dedup_key is already in use. Inspect its task status before submitting new work.");
            }
            return ToolOk(new JsonObject
            {
                ["task_id"] = prior.TaskId,
                ["session_id"] = sessionId,
                ["thread_id"] = prior.ThreadId,
                ["delivery_id"] = prior.DeliveryId,
                ["bot_id"] = request.Target[BotTargetPrefix.Length..],
                ["status"] = prior.Status.ToString().ToLowerInvariant(),
                ["reused_existing_session"] = true,
                ["isolation_enforced"] = false,
            });
        }
    }

    // Own only the chat created for this invocation, never a reused or home chat.
    private sealed class BotChatRollback(CollabCoordinator owner) : IAsyncDisposable
    {
        private string? _botId;
        private string? _itemId;

        public void Own(string botId, string itemId) => (_botId, _itemId) = (botId, itemId);
        public void Commit() => _itemId = null;

        public async ValueTask DisposeAsync()
        {
            if (_botId is { } botId && _itemId is { } itemId)
            {
                await InvokeOnUiAsync(() => owner._subscribedDelegationBots?.DeleteChat(botId, itemId)).ConfigureAwait(false);
            }
        }
    }

    public IReadOnlyList<CollabLocalProjectInfo> ListLocalProjects(string callerItemId)
    {
        // Only a Bot chat lacks project authority yet may still run in a folder of this computer. An ordinary session
        // already has its own project, and an unindexed one must not borrow the desktop's selected project.
        if (!_settings.Current.Agents.Collab.Enabled || !IsBotCaller(callerItemId)) return [];
        return _index.Projects
            .Where(p => !IsBotProject(p) && ProjectLocation.IsOnThisComputer(p) && !string.IsNullOrWhiteSpace(p.Path))
            .Select(p => new CollabLocalProjectInfo(p.Id, p.Name, p.Path))
            .ToArray();
    }

    // A Bot's home chat stays out of the index until its first delegation, so the index alone would withhold the
    // project list exactly when the Bot needs it to choose where that first task runs.
    private bool IsBotCaller(string callerItemId) =>
        IsBotProject(_index.FindProjectOf(callerItemId))
        || _botsFactory?.Invoke()?.FindBotByChatId(callerItemId) is not null;

    public async Task<IReadOnlyList<(string Id, string Name)>> ListDelegatableBotsAsync(string callerItemId, CancellationToken ct)
    {
        if (!_settings.Current.Agents.Collab.Enabled || CanUseProjectTools(callerItemId)) return [];
        IReadOnlyList<(string Id, string Name)> result = [];
        await InvokeOnUiAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            var bots = _botsFactory?.Invoke();
            if (bots is null || LocalPrivateCaller(bots, callerItemId) is not { } caller) return;
            result = bots.Bots.Where(b => CanReceiveBotDelegation(caller, b) && !IsAncestorBot(bots, callerItemId, b.Id) && ResolveBotDelegationAgent(b) is not null)
                .Select(b => (b.Id, b.Name)).ToArray();
        }).ConfigureAwait(false);
        return result;
    }

    private async Task<string?> ValidateBotFollowUpAsync(string callerItemId, string targetItemId, CancellationToken ct)
    {
        string? error = null;
        await InvokeOnUiAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            var bots = _botsFactory?.Invoke();
            if (bots is null) return;
            var caller = LocalPrivateCaller(bots, callerItemId);
            if (caller is null)
            {
                error = "The delegating Bot is paused or unavailable and cannot send new follow-ups.";
                return;
            }
            var target = bots.FindBotByChatId(targetItemId);
            if (target is null || !CanReceiveBotDelegation(caller, target))
            {
                error = "The target Bot is paused or no longer allows local Bot delegation.";
            }
        }).ConfigureAwait(false);
        return error;
    }

    // A Bot's approval is distinct from channel audience settings and doesn't authorize cross-host routing.
    internal static bool CanReceiveBotDelegation(BotDefinition caller, BotDefinition target) =>
        HasLocalBotHost(caller) && HasLocalBotHost(target) && caller.Id != target.Id
        && !caller.IsPaused && !target.IsPaused && target.AllowLocalBotDelegation;

    private bool IsAncestorBot(IBotService bots, string itemId, string botId)
    {
        for (var depth = 0; depth < 16 && _botDelegationCallers.TryGetValue(itemId, out var parent); depth++)
        {
            if (bots.FindBotByChatId(parent)?.Id == botId) return true;
            itemId = parent;
        }
        return false;
    }

    private static bool HasLocalBotHost(BotDefinition bot) =>
        string.Equals(bot.HostDeviceKey, "local", StringComparison.OrdinalIgnoreCase);

    private static BotDefinition? LocalPrivateCaller(IBotService bots, string itemId, bool allowPaused = false)
    {
        var bot = bots.FindBotByChatId(itemId);
        if (bot is null || (!allowPaused && bot.IsPaused) || !HasLocalBotHost(bot)) return null;
        return bot.Chats.Any(chat => chat.Id == itemId && chat.IsOpen
            && chat.Status != BotChatStatus.Closed && chat.Kind is BotChatKind.Home or BotChatKind.Chat)
            && bots.FindItem(itemId) is { Surface: AgentSurface.Gui } ? bot : null;
    }

    private Octopus.Core.Agents.AgentDefinition? ResolveBotDelegationAgent(BotDefinition bot)
    {
        var definition = _catalog.Find(bot.AgentId);
        return definition is { SupportsAcp: true }
            && AgentSurfaceResolver.Resolve(definition, _settings.Current.Agents, null, acpAvailable: true) == AgentSurface.Gui
            ? definition : null;
    }

    private void OnDelegationBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (_disposed || sender is not IBotService bots || e.Kind is not (BotChangeKind.Bots or BotChangeKind.Chats)) return;
        foreach (var (itemId, callerId) in _botDelegationCallers)
        {
            var targetOpen = LocalPrivateCaller(bots, itemId, allowPaused: true) is not null;
            var callerOpen = LocalPrivateCaller(bots, callerId, allowPaused: true) is not null;
            if (targetOpen && callerOpen) continue;
            if (!_botDelegationCallers.TryRemove(itemId, out _)) continue;
            if (!targetOpen) RetireClosedBotItem(itemId);
            if (!callerOpen) RetireClosedBotItem(callerId);

            // Cancel work whose owner is gone; keep the target chat's history intact.
            if (!callerOpen)
            {
                string[] owned;
                lock (_ledger.Gate)
                {
                    owned = _ledger.Tasks.Values.Where(t => t.CallerItemId == callerId && t.TargetItemId == itemId && !t.IsFinished)
                        .Select(t => t.TaskId).ToArray();
                }
                _ = CancelOrphanedBotTasksAsync(owned);
            }
            foreach (var possibleOrphan in new[] { itemId, callerId })
            {
                if (!_botDelegationCallers.ContainsKey(possibleOrphan) && !_botDelegationCallers.Values.Contains(possibleOrphan))
                {
                    _index.UntrackBotItem(possibleOrphan);
                }
            }
        }
    }

    private void RetireClosedBotItem(string itemId)
    {
        if (_index.FindItem(itemId) is { } item)
        {
            CleanupRemovedItem(item, notifyParent: true);
            _index.UntrackBotItem(itemId);
        }
    }

    private async Task CancelOrphanedBotTasksAsync(string[] taskIds)
    {
        try
        {
            foreach (var taskId in taskIds)
            {
                if (_disposed) return;
                await CancelTaskTreeCoreAsync(taskId, "The delegating Bot chat was closed.", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    // A Bot's chat runs on this computer, so only a local project can choose its workspace: agents cannot start inside
    // an SSH project, and a project of another computer runs its agents there instead.
    private Octopus.Core.Projects.Project? ResolveBotDelegationProject(string? projectId, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(projectId)) return null;
        var id = projectId.Trim();
        var project = _projects.Projects.FirstOrDefault(p => p.Id == id);
        if (project is null || !Octopus.Core.Projects.ProjectLocation.IsOnThisComputer(project))
        {
            error = $"project_id '{id}' is not a local project on this computer. A Bot task can only run in a folder from list_peers.projects.";
            return null;
        }
        return project;
    }

    private async Task<(string? BotId, string? SessionId, string? Error)> PrepareBotDelegationAsync(
        string callerItemId, CollabDelegateRequest request, CancellationToken ct)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return (null, null, "Local Bot delegation requires collaboration to be enabled.");
        }
        var botId = request.Target[BotTargetPrefix.Length..];
        (string? BotId, string? SessionId, string? Error) prepared = (null, null,
            "Target Bot is not eligible; choose an opted-in local Bot from list_peers.available_bots.");
        await InvokeOnUiAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            var bots = _botsFactory?.Invoke();
            if (bots is null || LocalPrivateCaller(bots, callerItemId) is not { } caller) return;
            if (bots.Bots.FirstOrDefault(b => b.Id == botId) is not { } target
                || !CanReceiveBotDelegation(caller, target) || IsAncestorBot(bots, callerItemId, target.Id) || ResolveBotDelegationAgent(target) is not { } definition
                || bots.FindItem(callerItemId) is not { } callerItem)
            {
                return;
            }
            lock (_botSubscriptionGate)
            {
                if (_disposed) return;
                if (_subscribedDelegationBots is null)
                {
                    _subscribedDelegationBots = bots;
                    bots.Changed += OnDelegationBotsChanged;
                }
            }

            var targetProject = bots.GetBackingProject(target);
            var project = ResolveBotDelegationProject(request.ProjectId, out var projectError);
            if (projectError is not null)
            {
                prepared = (null, null, projectError);
                return;
            }
            var workingDirectory = project?.Path;
            var path = workingDirectory ?? (string.IsNullOrWhiteSpace(target.WorkingDirectory) ? targetProject.Path : target.WorkingDirectory);
            if (_budgetGuard is not null
                && !_budgetGuard.CheckLaunch(definition.Id, path, isBackground: true, consumeOneTimeBypass: false).Allowed)
            {
                prepared = (null, null, "The target Bot's usage budget does not allow this launch.");
                return;
            }

            var chat = bots.CreateDelegatedChat(target.Id, request.Title ?? TruncateTitle(request.Goal), callerItem.Id, project?.Id, workingDirectory);
            if (chat is null || bots.FindItem(chat.Id) is not { Surface: AgentSurface.Gui } item)
            {
                if (chat is not null) bots.DeleteChat(target.Id, chat.Id);
                prepared = (null, null, "Could not create the target Bot's background GUI chat.");
                return;
            }
            item.ParentItemId = callerItem.Id;
            _index.TrackBotItem(bots.GetBackingProject(caller), callerItem);
            _index.TrackBotItem(targetProject, item);
            _botDelegationCallers[item.Id] = callerItemId;
            prepared = (target.Id, item.Id, null);
        }).ConfigureAwait(false);
        return prepared;
    }
}
