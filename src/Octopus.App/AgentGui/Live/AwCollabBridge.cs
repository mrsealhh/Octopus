using System.Globalization;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Multi-agent collaboration and cross-project <c>@</c> mention bridge for <c>Octopus.App</c>.
/// Integrates <see cref="IProjectService"/>, <see cref="IAgentCatalog"/>, <see cref="CollabMentionContext"/>,
/// and live <see cref="ICollabSessionBridge"/> handles to provide cross-project <c>@</c> session search (#370/#372),
/// bidirectional mention visibility linking, <c>&lt;octopus-mentions&gt;</c> context assembly, and ActivityTray projection.
/// </summary>
public sealed class AwCollabBridge
{
    private readonly IProjectService _projects;
    private readonly IAgentCatalog _catalog;
    private readonly ISettingsStore? _settings;
    private readonly Func<string, string?>? _resolveDeviceName;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly Dictionary<string, ICollabSessionBridge> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _mentionLinks = new(StringComparer.Ordinal);

    public AwCollabBridge(
        IProjectService projects,
        IAgentCatalog catalog,
        ISettingsStore? settings = null,
        Func<string, string?>? resolveDeviceName = null,
        AwCollabPolicy? policy = null,
        AwCollabDeliveryTracker? deliveryTracker = null,
        AwCollabLedger? ledger = null,
        TimeProvider? timeProvider = null)
    {
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _settings = settings;
        _resolveDeviceName = resolveDeviceName;
        _timeProvider = timeProvider ?? TimeProvider.System;
        Policy = policy ?? new AwCollabPolicy(settings);
        DeliveryTracker = deliveryTracker ?? new AwCollabDeliveryTracker(timeProvider: _timeProvider);
        Ledger = ledger ?? new AwCollabLedger(timeProvider: _timeProvider);
    }

    /// <summary>Collaboration guardrail and auto-approval policy evaluator.</summary>
    public AwCollabPolicy Policy { get; }

    /// <summary>Thread-safe tracker for inter-agent messages, fan-out dispatches, and bot delegations.</summary>
    public AwCollabDeliveryTracker DeliveryTracker { get; }

    /// <summary>Bounded append-only collaboration event ledger with Markdown diagnostic export.</summary>
    public AwCollabLedger Ledger { get; }

    /// <summary>Raised when <see cref="FocusCollabTask"/> asks the workbench host to activate a task's session tab.</summary>
    public event EventHandler<string>? FocusTaskRequested;

    /// <summary>Registers a live session bridge so its running/idle status is reflected in mentions and ActivityTray.</summary>
    public void RegisterSession(ICollabSessionBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        if (string.IsNullOrWhiteSpace(bridge.ItemId))
        {
            return;
        }

        lock (_gate)
        {
            _sessions[bridge.ItemId] = bridge;
        }
    }

    /// <summary>Unregisters a closed session bridge and clears its bidirectional cross-project mention links (#372).</summary>
    public bool UnregisterSession(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return false;
        }

        lock (_gate)
        {
            var removed = _sessions.Remove(itemId);
            ForgetMentionedPeersLocked(itemId);
            return removed;
        }
    }

    /// <summary>Finds a registered live session bridge by item id.</summary>
    public ICollabSessionBridge? FindSession(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return null;
        }

        lock (_gate)
        {
            return _sessions.GetValueOrDefault(itemId);
        }
    }

    /// <summary>
    /// Lists peer sessions visible from <paramref name="callerItemId"/>:
    /// <c>"project"</c> (caller project only), <c>"group"</c> (project + merged group + explicitly mentioned peers),
    /// or <c>"global"</c> (every local non-synthetic project, ordered with caller's project first, for the <c>@</c> picker).
    /// </summary>
    public IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group")
    {
        var callerProject = string.IsNullOrWhiteSpace(callerItemId) ? null : _projects.FindProjectOf(callerItemId);
        var visibleProjects = ResolveVisibleProjects(callerProject, scope);
        var linkedPeerIds = string.Equals(scope, "group", StringComparison.OrdinalIgnoreCase)
            ? GetLinkedPeerIds(callerItemId)
            : null;

        var results = new List<CollabPeerInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var project in visibleProjects)
        {
            foreach (var item in project.Items)
            {
                if (!IsCollabSessionItem(item)
                    || string.Equals(item.Id, callerItemId, StringComparison.Ordinal)
                    || !seen.Add(item.Id))
                {
                    continue;
                }

                results.Add(BuildPeerInfo(project, item));
            }
        }

        // In group scope, also include explicitly mentioned cross-project sessions (#372).
        if (linkedPeerIds is { Count: > 0 })
        {
            foreach (var linkedId in linkedPeerIds)
            {
                if (!seen.Add(linkedId))
                {
                    continue;
                }

                var linkedProject = _projects.FindProjectOf(linkedId);
                var linkedItem = _projects.FindItem(linkedId);
                if (linkedProject is not null
                    && linkedItem is not null
                    && IsMentionProject(linkedProject)
                    && IsCollabSessionItem(linkedItem))
                {
                    results.Add(BuildPeerInfo(linkedProject, linkedItem));
                }
            }
        }

        return results;
    }

    /// <summary>Lists peer sessions across all local projects for the user-driven <c>@</c> mention picker (#370/#372).</summary>
    public IReadOnlyList<CollabPeerInfo> ListMentionPeers(string callerItemId) =>
        ListPeers(callerItemId, "global");

    /// <summary>
    /// Searches peer sessions across all local projects matching <paramref name="query"/> against session title,
    /// agent id/name, search aliases (<see cref="CollabAgentAliases"/>), branch name, and project name (#370/#372).
    /// </summary>
    public IReadOnlyList<CollabPeerInfo> SearchMentionPeers(string callerItemId, string? query = null)
    {
        var peers = ListMentionPeers(callerItemId);
        var q = query?.Trim() ?? string.Empty;
        if (q.Length == 0)
        {
            return peers;
        }

        var matched = new List<CollabPeerInfo>();
        foreach (var peer in peers)
        {
            if (MatchesPeerQuery(peer, q))
            {
                matched.Add(peer);
            }
        }

        return matched;
    }

    /// <summary>Searches catalog agents eligible for <c>@</c> delegation, honoring <see cref="CollabAgentAliases"/>.</summary>
    public IReadOnlyList<CollabAvailableAgentInfo> SearchMentionAgents(string? query = null)
    {
        var q = query?.Trim().TrimStart('@') ?? string.Empty;
        var results = new List<CollabAvailableAgentInfo>();

        foreach (var def in _catalog.Definitions)
        {
            var aliases = CollabAgentAliases.For(def.Id);
            if (q.Length > 0 && !MatchesAgentQuery(def, aliases, q))
            {
                continue;
            }

            var supportsAcp = def.Acp is not null;
            results.Add(new CollabAvailableAgentInfo(
                AgentId: def.Id,
                Name: def.Name,
                SupportsAcp: supportsAcp,
                DefaultSurface: supportsAcp ? "gui" : "terminal",
                Aliases: aliases.Count > 0 ? aliases.ToArray() : [def.Id]));
        }

        return results;
    }

    /// <summary>
    /// Produces <see cref="AwMentionRow"/> suggestions for <see cref="AwMentionPickerState"/> across all local projects,
    /// labeling cross-project sessions with their project name while omitting the current project's name for same-project peers.
    /// </summary>
    public IReadOnlyList<AwMentionRow> BuildMentionSuggestions(string callerItemId, string? query = null)
    {
        var callerProject = string.IsNullOrWhiteSpace(callerItemId) ? null : _projects.FindProjectOf(callerItemId);
        var rows = new List<AwMentionRow>();

        foreach (var peer in SearchMentionPeers(callerItemId, query))
        {
            var isCrossProject = callerProject is not null
                && !string.IsNullOrWhiteSpace(peer.ProjectId)
                && !string.Equals(peer.ProjectId, callerProject.Id, StringComparison.Ordinal);

            var subtitleParts = new List<string>(3);
            if (isCrossProject && !string.IsNullOrWhiteSpace(peer.ProjectName))
            {
                subtitleParts.Add(peer.ProjectName);
            }

            if (!string.IsNullOrWhiteSpace(peer.Branch))
            {
                subtitleParts.Add(peer.Branch);
            }

            subtitleParts.Add(peer.Status);

            var insertLabel = "@" + peer.Title;
            rows.Add(new AwMentionRow(
                Id: peer.ItemId,
                Title: peer.Title,
                InsertText: insertLabel,
                Category: AwMentionCategory.Sessions,
                Subtitle: string.Join(" · ", subtitleParts),
                BadgeText: isCrossProject ? peer.ProjectName : peer.Surface,
                AgentId: peer.AgentId,
                IsRunning: string.Equals(peer.Status, "running", StringComparison.OrdinalIgnoreCase)));
        }

        foreach (var agent in SearchMentionAgents(query))
        {
            rows.Add(new AwMentionRow(
                Id: "agent:" + agent.AgentId,
                Title: agent.Name,
                InsertText: "@" + agent.AgentId,
                Category: AwMentionCategory.Agents,
                Subtitle: agent.SupportsAcp ? "ACP" : "CLI",
                BadgeText: agent.DefaultSurface,
                AgentId: agent.AgentId));
        }

        var collabSettings = _settings?.Current.Agents.Collab;
        if (collabSettings is not null)
        {
            var q = query?.Trim().TrimStart('@') ?? string.Empty;
            foreach (var (hostId, options) in collabSettings.Devices)
            {
                if (!options.Mentionable || string.IsNullOrWhiteSpace(hostId))
                {
                    continue;
                }

                var deviceName = _resolveDeviceName?.Invoke(hostId) ?? hostId;
                foreach (var def in _catalog.Definitions)
                {
                    var target = CollabMentionKinds.DeviceAgentTarget(hostId, def.Id);
                    var display = $"{deviceName}/{def.Name}";
                    if (q.Length > 0
                        && !display.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !hostId.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !def.Id.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    rows.Add(new AwMentionRow(
                        Id: target,
                        Title: display,
                        InsertText: "@" + target,
                        Category: AwMentionCategory.Devices,
                        Subtitle: deviceName,
                        BadgeText: "device",
                        AgentId: def.Id));
                }
            }
        }

        return rows;
    }

    /// <summary>Refreshes <see cref="AwMentionPickerState.AllItems"/> with live cross-project session and agent suggestions.</summary>
    public void PopulateMentionPicker(AwMentionPickerState picker, string callerItemId, string? query = null)
    {
        ArgumentNullException.ThrowIfNull(picker);

        for (var i = picker.AllItems.Count - 1; i >= 0; i--)
        {
            if (picker.AllItems[i].Category is AwMentionCategory.Sessions or AwMentionCategory.Agents or AwMentionCategory.Devices)
            {
                picker.AllItems.RemoveAt(i);
            }
        }

        foreach (var row in BuildMentionSuggestions(callerItemId, query))
        {
            picker.AllItems.Add(row);
        }
    }

    /// <summary>
    /// Opens bidirectional collaboration visibility between <paramref name="callerItemId"/> and each valid session
    /// referenced in <paramref name="mentions"/>, ignoring unknown or stale ids (#372).
    /// </summary>
    public void LinkMentionedSessions(string callerItemId, IReadOnlyList<CollabMentionReference> mentions)
    {
        if (string.IsNullOrWhiteSpace(callerItemId) || mentions.Count == 0)
        {
            return;
        }

        if (!IsValidMentionSession(callerItemId))
        {
            return;
        }

        lock (_gate)
        {
            foreach (var mention in mentions)
            {
                if (!string.Equals(mention.Kind, CollabMentionKinds.Session, StringComparison.Ordinal)
                    || string.IsNullOrWhiteSpace(mention.TargetId))
                {
                    continue;
                }

                var targetId = mention.TargetId.Trim();
                if (string.Equals(targetId, callerItemId, StringComparison.Ordinal) || !IsValidMentionSession(targetId))
                {
                    continue;
                }

                AddLinkLocked(callerItemId, targetId);
                AddLinkLocked(targetId, callerItemId);
            }
        }
    }

    /// <summary>Returns true when <paramref name="callerItemId"/> can reach <paramref name="targetItemId"/> via group scope or mention link.</summary>
    public bool CanReachPeer(string callerItemId, string targetItemId)
    {
        if (string.IsNullOrWhiteSpace(callerItemId) || string.IsNullOrWhiteSpace(targetItemId))
        {
            return false;
        }

        return ListPeers(callerItemId, "group").Any(p => string.Equals(p.ItemId, targetItemId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Resolves validated inline <c>@</c> mentions into the shared <c>&lt;octopus-mentions&gt;</c> XML block via
    /// <see cref="CollabMentionContext.Build"/>. Only mentions whose <c>@</c> token appears verbatim in
    /// <paramref name="promptText"/> and point at valid targets are included.
    /// </summary>
    public string BuildMentionContext(
        string callerItemId,
        string promptText,
        IReadOnlyList<CollabMentionReference> mentions)
    {
        if (mentions.Count == 0 || string.IsNullOrEmpty(promptText))
        {
            return string.Empty;
        }

        var entries = new List<CollabMentionContextEntry>(mentions.Count);
        foreach (var mention in mentions)
        {
            if (!CollabMentionKinds.IsCollab(mention.Kind)
                || string.IsNullOrWhiteSpace(mention.TargetId)
                || string.IsNullOrWhiteSpace(mention.DisplayLabel)
                || !mention.DisplayLabel.StartsWith('@')
                || !promptText.Contains(mention.DisplayLabel, StringComparison.Ordinal))
            {
                continue;
            }

            switch (mention.Kind)
            {
                case CollabMentionKinds.Session:
                {
                    var targetId = mention.TargetId.Trim();
                    if (string.Equals(targetId, callerItemId, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var project = _projects.FindProjectOf(targetId);
                    var item = _projects.FindItem(targetId);
                    if (project is null || item is null || !IsMentionProject(project) || !IsCollabSessionItem(item))
                    {
                        continue;
                    }

                    var branch = mention.Branch ?? ResolveBranch(project, item);
                    entries.Add(new CollabMentionContextEntry(
                        Kind: CollabMentionKinds.Session,
                        TargetId: targetId,
                        DisplayLabel: mention.DisplayLabel,
                        AgentId: mention.AgentId ?? item.AgentId ?? "terminal",
                        Surface: item.Surface == AgentSurface.Gui ? "gui" : "terminal",
                        Status: DescribeStatus(targetId),
                        Branch: branch));
                    break;
                }

                case CollabMentionKinds.DeviceAgent when CollabMentionKinds.TryParseDeviceAgent(mention.TargetId, out var hostId, out _):
                {
                    entries.Add(new CollabMentionContextEntry(
                        Kind: CollabMentionKinds.DeviceAgent,
                        TargetId: mention.TargetId,
                        DisplayLabel: mention.DisplayLabel,
                        DeviceName: _resolveDeviceName?.Invoke(hostId) ?? hostId));
                    break;
                }

                case CollabMentionKinds.Agent:
                {
                    entries.Add(new CollabMentionContextEntry(
                        Kind: CollabMentionKinds.Agent,
                        TargetId: mention.TargetId,
                        DisplayLabel: mention.DisplayLabel));
                    break;
                }
            }
        }

        return CollabMentionContext.Build(entries);
    }

    /// <summary>Appends the resolved <c>&lt;octopus-mentions&gt;</c> block to <paramref name="promptText"/> and links mentioned sessions.</summary>
    public string AppendMentionContext(
        string callerItemId,
        string promptText,
        IReadOnlyList<CollabMentionReference> mentions,
        bool linkSessions = true)
    {
        if (mentions.Count == 0 || string.IsNullOrEmpty(promptText))
        {
            return promptText;
        }

        var block = BuildMentionContext(callerItemId, promptText, mentions);
        if (string.IsNullOrEmpty(block))
        {
            return promptText;
        }

        if (linkSessions)
        {
            LinkMentionedSessions(callerItemId, mentions);
        }

        return promptText + block;
    }

    /// <summary>Projects live registered collaboration peers into <see cref="AwActivityTrayState.CollabSessions"/>.</summary>
    public void SyncActivityTray(AwActivityTrayState tray, string callerItemId)
    {
        ArgumentNullException.ThrowIfNull(tray);

        List<ICollabSessionBridge> bridges;
        lock (_gate)
        {
            bridges = _sessions.Values
                .Where(s => !string.Equals(s.ItemId, callerItemId, StringComparison.Ordinal))
                .ToList();
        }

        tray.CollabSessions.Clear();
        foreach (var bridge in bridges)
        {
            tray.CollabSessions.Add(new AwCollabActivityItem(
                Id: bridge.ItemId,
                Label: bridge.DisplayTitle,
                AgentId: bridge.AgentId,
                StatusText: bridge.CurrentStatusDetail ?? (bridge.IsBusy ? "running" : (bridge.IsConnected ? "idle" : "disconnected")),
                IsRunning: bridge.IsBusy,
                IsWaiting: false));
        }

        tray.NotifyDerivedChanged();
    }

    /// <summary>
    /// Routes a pending approval card decision from Explorer's Collab panel to the owning live session controller.
    /// Returns <see langword="true"/> when a matching unresolved approval card was found and resolved.
    /// </summary>
    public bool HandleCollabApprovalDecision(AwCollabApprovalRow row, bool approve)
    {
        if (row is null || string.IsNullOrWhiteSpace(row.Id))
        {
            return false;
        }

        List<ICollabSessionBridge> bridges;
        lock (_gate)
        {
            bridges = [.. _sessions.Values];
        }

        foreach (var bridge in bridges)
        {
            if (bridge is not AwAcpSessionController controller)
            {
                continue;
            }

            if (approve ? controller.Bridge.TryApprove(row.Id) : controller.Bridge.TryReject(row.Id))
            {
                RecordApproval("user", row.ChildTitle, row.Detail, approve, taskId: controller.ItemId);
                return true;
            }

            foreach (var msg in controller.State.Messages)
            {
                if (msg.Approval is not { IsResolved: false } approval
                    || !string.Equals(approval.Id, row.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                if (approve)
                {
                    if (approval.OnApprove is not null)
                    {
                        approval.OnApprove.Invoke(approval);
                    }
                    else
                    {
                        approval.IsResolved = true;
                        approval.ResolutionText = AppLangResources.Get(AppLangResourceKind.CollabBubbleAllow);
                    }
                }
                else
                {
                    if (approval.OnReject is not null)
                    {
                        approval.OnReject.Invoke(approval);
                    }
                    else
                    {
                        approval.IsResolved = true;
                        approval.ResolutionText = AppLangResources.Get(AppLangResourceKind.CollabBubbleDeny);
                    }
                }

                RecordApproval("user", row.ChildTitle, row.Detail, approve, taskId: controller.ItemId);
                return true;
            }
        }

        return false;
    }

    /// <summary>Requests focusing the workspace tab corresponding to <paramref name="task"/>.</summary>
    public bool FocusCollabTask(AwCollabTaskRow task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId))
        {
            return false;
        }

        var targetId = task.TaskId.Trim();
        var exists = FindSession(targetId) is not null || _projects.FindItem(targetId) is not null;
        if (!exists)
        {
            return false;
        }

        FocusTaskRequested?.Invoke(this, targetId);
        return true;
    }

    /// <summary>Cancels queued collaboration prompts and stops the active turn on the session owning <paramref name="task"/>.</summary>
    public bool CancelCollabTask(AwCollabTaskRow task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId))
        {
            return false;
        }

        var taskId = task.TaskId.Trim();
        var bridge = FindSession(taskId);
        if (bridge is null)
        {
            return false;
        }

        bridge.CancelQueuedCollabPrompts(taskId: taskId);
        _ = CancelBridgeTurnSafelyAsync(bridge);

        var latestDelivery = DeliveryTracker.GetLatestForTask(taskId);
        if (latestDelivery is { IsTerminal: false })
        {
            DeliveryTracker.MarkFailed(latestDelivery.DeliveryId, "Cancelled by user.");
        }

        Ledger.Append(
            AwCollabLedgerEventKind.Delegation,
            actor: "user",
            summary: $"Cancelled task {task.Title}",
            target: task.Title,
            status: "cancelled",
            taskId: taskId,
            deliveryId: latestDelivery?.DeliveryId);
        return true;
    }

    /// <summary>
    /// Evaluates fan-out policy and records queued deliveries plus a <see cref="AwCollabLedgerEventKind.FanOut"/> ledger entry.
    /// </summary>
    public (AwCollabPolicyDecision Decision, IReadOnlyList<AwCollabDeliveryRecord> Deliveries) RecordFanOut(
        string actor,
        IReadOnlyList<string> targetIds,
        string summary,
        string? batchId = null)
    {
        ArgumentNullException.ThrowIfNull(targetIds);

        var decision = Policy.EvaluateFanOut(targetIds.Count, CountActiveWorkers());
        if (!decision.Allowed)
        {
            Ledger.Append(
                AwCollabLedgerEventKind.Error,
                actor: actor,
                summary: decision.Reason,
                target: batchId,
                status: "policy_denied",
                taskId: batchId);
            return (decision, []);
        }

        var deliveries = new List<AwCollabDeliveryRecord>(targetIds.Count);
        foreach (var target in targetIds)
        {
            var delivery = DeliveryTracker.Enqueue(
                sourceId: actor,
                targetId: target,
                kind: AwCollabDeliveryKind.FanOut,
                taskId: batchId ?? target,
                summary: summary);
            deliveries.Add(delivery);
        }

        var targetSummary = targetIds.Count == 1
            ? targetIds[0]
            : string.Create(CultureInfo.InvariantCulture, $"{targetIds.Count} workers");
        Ledger.Append(
            AwCollabLedgerEventKind.FanOut,
            actor: actor,
            summary: summary,
            target: targetSummary,
            status: "queued",
            taskId: batchId,
            deliveryId: deliveries.Count > 0 ? deliveries[0].DeliveryId : null);

        return (decision, deliveries);
    }

    /// <summary>
    /// Evaluates delegation policy (including bot and remote guardrails) and records the tracked delivery and ledger entry.
    /// </summary>
    public (AwCollabPolicyDecision Decision, AwCollabDeliveryRecord? Delivery) RecordDelegation(
        string callerItemId,
        string targetId,
        string summary,
        int currentDepth = 0,
        bool isRemote = false,
        bool isBotDelegation = false,
        CollabIsolationMode? requestedIsolation = null,
        string? taskId = null)
    {
        var decision = Policy.EvaluateDelegation(
            currentDepth: currentDepth,
            isRemote: isRemote,
            requestedIsolation: requestedIsolation,
            isBotDelegation: isBotDelegation);
        if (!decision.Allowed)
        {
            Ledger.Append(
                AwCollabLedgerEventKind.Error,
                actor: callerItemId,
                summary: decision.Reason,
                target: targetId,
                status: "policy_denied",
                taskId: taskId);
            return (decision, null);
        }

        var kind = isBotDelegation ? AwCollabDeliveryKind.BotDelegation : AwCollabDeliveryKind.Delegation;
        var delivery = DeliveryTracker.Enqueue(
            sourceId: callerItemId,
            targetId: targetId,
            kind: kind,
            taskId: taskId ?? targetId,
            summary: summary);

        var status = decision.AutoApprove ? "auto_approved" : "queued";
        Ledger.Append(
            AwCollabLedgerEventKind.Delegation,
            actor: callerItemId,
            summary: summary,
            target: targetId,
            status: status,
            taskId: taskId ?? targetId,
            deliveryId: delivery.DeliveryId);

        return (decision, delivery);
    }

    /// <summary>Records an explicit or policy-resolved collaboration approval decision in the event ledger.</summary>
    public AwCollabLedgerEntry RecordApproval(
        string actor,
        string target,
        string detail,
        bool approved,
        string? taskId = null) =>
        Ledger.Append(
            AwCollabLedgerEventKind.Approval,
            actor: actor,
            summary: string.IsNullOrWhiteSpace(detail)
                ? (approved ? "Approved collaboration action" : "Denied collaboration action")
                : detail,
            target: target,
            status: approved ? "approved" : "denied",
            taskId: taskId);

    /// <summary>Records a batch or multi-worker convergence milestone in the ledger and delivery tracker.</summary>
    public AwCollabLedgerEntry RecordConvergence(
        string actor,
        string summary,
        string? target = null,
        string? batchId = null,
        string status = "settled")
    {
        AwCollabDeliveryRecord? delivery = null;
        if (!string.IsNullOrWhiteSpace(target))
        {
            delivery = DeliveryTracker.Enqueue(
                sourceId: actor,
                targetId: target,
                kind: AwCollabDeliveryKind.Convergence,
                taskId: batchId ?? target,
                summary: summary);
            delivery = DeliveryTracker.MarkDelivered(delivery.DeliveryId, summary) ?? delivery;
        }

        return Ledger.Append(
            AwCollabLedgerEventKind.Convergence,
            actor: actor,
            summary: summary,
            target: target ?? batchId,
            status: status,
            taskId: batchId,
            deliveryId: delivery?.DeliveryId);
    }

    /// <summary>Updates a tracked delivery's status and appends a matching ledger entry.</summary>
    public AwCollabDeliveryRecord? RecordDeliveryTransition(
        string deliveryId,
        AwCollabDeliveryStatus status,
        string? actor = null,
        string? detail = null)
    {
        var updated = status switch
        {
            AwCollabDeliveryStatus.Queued => DeliveryTracker.RecordRetry(deliveryId, detail),
            AwCollabDeliveryStatus.Delivered => DeliveryTracker.MarkDelivered(deliveryId, detail),
            AwCollabDeliveryStatus.Acknowledged => DeliveryTracker.MarkAcknowledged(deliveryId, detail),
            AwCollabDeliveryStatus.TimedOut => DeliveryTracker.MarkTimedOut(deliveryId, detail),
            AwCollabDeliveryStatus.Failed => DeliveryTracker.MarkFailed(deliveryId, detail),
            _ => null,
        };

        if (updated is null)
        {
            return null;
        }

        var isError = status is AwCollabDeliveryStatus.TimedOut or AwCollabDeliveryStatus.Failed;
        Ledger.Append(
            isError ? AwCollabLedgerEventKind.Error : AwCollabLedgerEventKind.Delivery,
            actor: string.IsNullOrWhiteSpace(actor) ? updated.SourceId : actor,
            summary: string.IsNullOrWhiteSpace(detail)
                ? (updated.ErrorMessage ?? updated.Summary ?? $"Delivery {updated.DeliveryId} -> {status}")
                : detail,
            target: updated.TargetId,
            status: status.ToString().ToLowerInvariant(),
            taskId: updated.TaskId,
            deliveryId: updated.DeliveryId);

        return updated;
    }

    /// <summary>Produces a lock-safe immutable diagnostic snapshot of collaboration sessions, deliveries, policy, and ledger.</summary>
    public AwCollabDiagnosticsSnapshot CaptureDiagnosticsSnapshot(int maxLedgerEntries = 20)
    {
        List<ICollabSessionBridge> bridges;
        lock (_gate)
        {
            bridges = [.. _sessions.Values];
        }

        var activeWorkers = 0;
        var pendingApprovals = 0;
        foreach (var bridge in bridges)
        {
            if (bridge.IsBusy)
            {
                activeWorkers++;
            }

            if (bridge is AwAcpSessionController controller)
            {
                foreach (var msg in controller.State.Messages)
                {
                    if (msg.Approval is { IsResolved: false })
                    {
                        pendingApprovals++;
                    }
                }
            }
        }

        var deliveryMetrics = DeliveryTracker.GetMetrics();
        var policySummary = Policy.BuildSummary();
        var recentLedger = Ledger.GetRecent(maxLedgerEntries);

        return new AwCollabDiagnosticsSnapshot(
            CapturedAt: _timeProvider.GetUtcNow(),
            TotalSessions: bridges.Count,
            ActiveWorkers: activeWorkers,
            PendingApprovals: pendingApprovals,
            PendingDeliveries: deliveryMetrics.PendingCount,
            FailedDeliveries: deliveryMetrics.TotalFailedOrTimedOut,
            BotDelegations: deliveryMetrics.BotDelegationCount,
            PolicySummary: policySummary,
            RecentLedgerEntries: recentLedger,
            DeliveryMetrics: deliveryMetrics);
    }

    /// <summary>Projects live policy, delivery metrics, and recent ledger rows onto <paramref name="panelState"/>.</summary>
    public AwCollabDiagnosticsSnapshot ProjectDiagnosticsTo(AwCollabPanelState panelState, int maxLedgerEntries = 20)
    {
        ArgumentNullException.ThrowIfNull(panelState);

        var snapshot = CaptureDiagnosticsSnapshot(maxLedgerEntries);
        panelState.PolicyBadgeText = snapshot.PolicySummary.PillLabel;
        panelState.PendingDeliveryCount = snapshot.PendingDeliveries;
        panelState.FailedDeliveryCount = snapshot.FailedDeliveries;
        panelState.BotDelegationCount = snapshot.BotDelegations;

        panelState.LedgerEntries.Clear();
        foreach (var entry in snapshot.RecentLedgerEntries)
        {
            panelState.LedgerEntries.Add(new AwCollabLedgerRow(
                Sequence: entry.Sequence,
                TimestampText: entry.Timestamp.ToUniversalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                KindLabel: entry.Kind.ToString(),
                Actor: entry.Actor,
                Summary: entry.Summary,
                Target: entry.Target,
                StatusLabel: entry.Status,
                IsError: entry.Kind == AwCollabLedgerEventKind.Error
                    || string.Equals(entry.Status, "failed", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.Status, "timedout", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.Status, "policy_denied", StringComparison.OrdinalIgnoreCase)));
        }

        return snapshot;
    }

    /// <summary>Exports current collaboration policy, delivery metrics, and event ledger as Markdown.</summary>
    public string ExportDiagnosticsMarkdown(string? title = null) =>
        Ledger.ExportMarkdown(
            title: title,
            policy: Policy.BuildSummary(),
            deliveryMetrics: DeliveryTracker.GetMetrics());

    private int CountActiveWorkers()
    {
        lock (_gate)
        {
            var count = 0;
            foreach (var bridge in _sessions.Values)
            {
                if (bridge.IsBusy)
                {
                    count++;
                }
            }

            return count;
        }
    }

    private static async Task CancelBridgeTurnSafelyAsync(ICollabSessionBridge bridge)
    {
        try
        {
            await bridge.CancelActiveTurnAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>Resolves a user-typed alias (e.g. <c>@反重力</c>, <c>cc</c>, <c>codex</c>) to a catalog agent id.</summary>
    public string? ResolveAgentAlias(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var needle = input.Trim().TrimStart('@');
        if (_catalog.Find(needle) is { } exact)
        {
            return exact.Id;
        }

        foreach (var (agentId, aliases) in CollabAgentAliases.All)
        {
            if (aliases.Any(a => string.Equals(a, needle, StringComparison.OrdinalIgnoreCase))
                && _catalog.Find(agentId) is not null)
            {
                return agentId;
            }
        }

        var byName = _catalog.Definitions.FirstOrDefault(d =>
            string.Equals(d.Name, needle, StringComparison.OrdinalIgnoreCase)
            || d.Name.Contains(needle, StringComparison.OrdinalIgnoreCase));
        return byName?.Id;
    }

    private IReadOnlyList<Project> ResolveVisibleProjects(Project? callerProject, string scope)
    {
        var allMentionable = _projects.Projects.Where(IsMentionProject).ToList();
        if (string.Equals(scope, "global", StringComparison.OrdinalIgnoreCase))
        {
            if (callerProject is null)
            {
                return allMentionable;
            }

            var mergedGroup = callerProject.GroupId is not null
                && _projects.Groups.Any(g => string.Equals(g.Id, callerProject.GroupId, StringComparison.Ordinal) && g.MergeWorkspaces);

            return allMentionable
                .OrderBy(p => string.Equals(p.Id, callerProject.Id, StringComparison.Ordinal)
                    ? 0
                    : (mergedGroup && string.Equals(p.GroupId, callerProject.GroupId, StringComparison.Ordinal) ? 1 : 2))
                .ToList();
        }

        if (callerProject is null || !IsMentionProject(callerProject))
        {
            return [];
        }

        if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase))
        {
            return [callerProject];
        }

        var hasMergedGroup = callerProject.GroupId is not null
            && _projects.Groups.Any(g => string.Equals(g.Id, callerProject.GroupId, StringComparison.Ordinal) && g.MergeWorkspaces);
        if (!hasMergedGroup)
        {
            return [callerProject];
        }

        return allMentionable
            .Where(p => string.Equals(p.Id, callerProject.Id, StringComparison.Ordinal)
                || string.Equals(p.GroupId, callerProject.GroupId, StringComparison.Ordinal))
            .OrderBy(p => string.Equals(p.Id, callerProject.Id, StringComparison.Ordinal) ? 0 : 1)
            .ToList();
    }

    private CollabPeerInfo BuildPeerInfo(Project project, ProjectItem item)
    {
        var agentId = item.AgentId ?? "terminal";
        var agentName = _catalog.Find(agentId)?.Name ?? agentId;
        var title = !string.IsNullOrWhiteSpace(item.CustomTitle)
            ? item.CustomTitle
            : (!string.IsNullOrWhiteSpace(item.Title) ? item.Title : agentName);
        var branch = ResolveBranch(project, item);
        var cwd = item.WorkingDirectory ?? project.Path;
        var surface = item.Surface == AgentSurface.Gui ? "gui" : "terminal";
        var status = DescribeStatus(item.Id);

        return new CollabPeerInfo(
            ItemId: item.Id,
            AgentId: agentId,
            AgentName: agentName,
            Title: title,
            Surface: surface,
            Status: status,
            WorkingDirectory: cwd,
            Branch: branch,
            ParentItemId: item.ParentItemId,
            Isolation: item.CollabIsolation,
            Summary: null,
            ProjectId: project.Id,
            ProjectName: project.Name);
    }

    private string DescribeStatus(string itemId)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(itemId, out var bridge))
            {
                if (bridge.IsBusy)
                {
                    return "running";
                }

                return bridge.IsConnected ? "idle" : "disconnected";
            }
        }

        return "idle";
    }

    private HashSet<string>? GetLinkedPeerIds(string callerItemId)
    {
        if (string.IsNullOrWhiteSpace(callerItemId))
        {
            return null;
        }

        lock (_gate)
        {
            return _mentionLinks.TryGetValue(callerItemId, out var set) && set.Count > 0
                ? new HashSet<string>(set, StringComparer.Ordinal)
                : null;
        }
    }

    private void AddLinkLocked(string fromItemId, string toItemId)
    {
        if (!_mentionLinks.TryGetValue(fromItemId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _mentionLinks[fromItemId] = set;
        }

        set.Add(toItemId);
    }

    private void ForgetMentionedPeersLocked(string itemId)
    {
        if (_mentionLinks.Remove(itemId, out var peers))
        {
            foreach (var peer in peers)
            {
                if (_mentionLinks.TryGetValue(peer, out var reverse))
                {
                    reverse.Remove(itemId);
                    if (reverse.Count == 0)
                    {
                        _mentionLinks.Remove(peer);
                    }
                }
            }
        }
    }

    private bool IsValidMentionSession(string itemId)
    {
        var project = _projects.FindProjectOf(itemId);
        var item = _projects.FindItem(itemId);
        return project is not null && item is not null && IsMentionProject(project) && IsCollabSessionItem(item);
    }

    private static bool IsMentionProject(Project project) =>
        ProjectLocation.IsOnThisComputer(project)
        && !project.Id.StartsWith(BotService.BackingProjectPrefix, StringComparison.Ordinal);

    private static bool IsCollabSessionItem(ProjectItem item) =>
        item.Kind is ProjectItemKind.Agent or ProjectItemKind.Terminal;

    private static string? ResolveBranch(Project project, ProjectItem item) =>
        item.WorkspaceId is { } workspaceId
            ? project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal))?.Branch
            : null;

    private static bool MatchesPeerQuery(CollabPeerInfo peer, string query)
    {
        if (peer.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || peer.AgentId.Contains(query, StringComparison.OrdinalIgnoreCase)
            || peer.AgentName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (peer.ProjectName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true)
            || (peer.Branch?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
        {
            return true;
        }

        foreach (var alias in CollabAgentAliases.For(peer.AgentId))
        {
            if (alias.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesAgentQuery(AgentDefinition def, IReadOnlyList<string> aliases, string query)
    {
        if (def.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
            || def.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var alias in aliases)
        {
            if (alias.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
