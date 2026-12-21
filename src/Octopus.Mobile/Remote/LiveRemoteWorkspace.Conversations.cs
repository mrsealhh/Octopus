using System.Text;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.Mobile.Remote;

// Real-time ACP GUI conversation sync and approval resolution for LiveRemoteWorkspace.
public sealed partial class LiveRemoteWorkspace
{
    private readonly Dictionary<string, ConversationTrack> _conversationTracks = new(StringComparer.Ordinal);
    private readonly Dictionary<RemoteHostClient, (string HostId, Action<AcpUpdateMessage> Listener)> _acpListeners =
        new(ReferenceEqualityComparer.Instance);

    private sealed class ConversationTrack(RemoteSession session)
    {
        public RemoteSession Session { get; } = session;
        public RemoteHostClient? Client { get; set; }
        public long Sequence { get; set; }
        public List<AcpEntryMessage> WireEntries { get; } = [];
        public List<ConversationEntry> RenderedEntries { get; } = [];
        public Dictionary<string, List<AcpOptionMessage>> PermissionOptions { get; } = new(StringComparer.Ordinal);
        public bool Attaching { get; set; }
    }

    public IReadOnlyList<ConversationEntry> GetConversationEntries(RemoteSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_stateGate)
        {
            if (_conversationTracks.TryGetValue(session.Id, out var track))
            {
                return [.. track.RenderedEntries];
            }
        }

        return [];
    }

    Task<IReadOnlyList<ConversationEntry>> IRemoteWorkspace.AttachConversationAsync(
        RemoteSession session,
        CancellationToken cancellationToken) =>
        AttachConversationAsync(session, reconnect: false, cancellationToken);

    /// <summary>
    /// Attaches to a host ACP GUI conversation, fetches the initial <see cref="AcpSnapshotMessage"/>,
    /// and subscribes to live <c>acp/update</c> deltas (both v1 and v2 block deltas).
    /// </summary>
    public async Task<IReadOnlyList<ConversationEntry>> AttachConversationAsync(
        RemoteSession session,
        bool reconnect = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);
        if (!client.SupportsAcpGui)
        {
            throw new IOException("The host does not support ACP GUI conversations.");
        }

        await AttachConversationCoreAsync(session, client, reconnect, cancellationToken).ConfigureAwait(false);
        return GetConversationEntries(session);
    }

    /// <summary>Detaches from a host ACP GUI conversation and stops receiving <c>acp/update</c> frames for it.</summary>
    public async Task DetachConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        RemoteHostClient? client;
        lock (_stateGate)
        {
            _conversationTracks.TryGetValue(session.Id, out var track);
            client = track?.Client ?? _connections.ClientOf(session.Project.Host.Id);
            _conversationTracks.Remove(session.Id);
        }

        if (client is not null)
        {
            try
            {
                await client.DetachConversationAsync(session.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    public async Task<ConversationEntry> SendConversationMessageAsync(
        RemoteSession session,
        string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var body = (text ?? string.Empty).Trim();
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);

        if (client.SupportsAcpGui)
        {
            bool needsAttach;
            lock (_stateGate)
            {
                needsAttach = !_conversationTracks.TryGetValue(session.Id, out var track) || !ReferenceEquals(track.Client, client);
            }

            if (needsAttach)
            {
                await AttachConversationCoreAsync(session, client, reconnect: false, cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            await client.SendPromptAsync(session.Id, body, attachments: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }

        var optimistic = new ConversationEntry(
            $"local-{Guid.NewGuid():N}",
            IsUser: true,
            body,
            DateTimeOffset.UtcNow);

        await UiAsync(() =>
        {
            session.LastActivityAt = DateTimeOffset.UtcNow;
            session.Summary = body;
            if (!_conversationTracks.TryGetValue(session.Id, out var track))
            {
                track = new ConversationTrack(session) { Client = client };
                _conversationTracks[session.Id] = track;
            }

            var hasAlready = track.RenderedEntries.Any(e => e.IsUser && string.Equals(e.Markdown, body, StringComparison.Ordinal));
            if (!hasAlready)
            {
                track.RenderedEntries.Add(optimistic);
            }
        }).ConfigureAwait(false);

        RaiseChanged();
        return optimistic;
    }

    public async Task CancelConversationAsync(RemoteSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);
        try
        {
            await client.CancelTurnAsync(session.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
    }

    public async Task AnswerQuestionAsync(
        RemoteSession session,
        string entryId,
        IReadOnlyDictionary<string, List<string>>? answers,
        IReadOnlyDictionary<string, string>? freeText = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(entryId);
        var client = await EnsureClientAsync(session.Project.Host.Id, cancellationToken).ConfigureAwait(false);

        var wireAnswers = answers is { Count: > 0 }
            ? answers.ToDictionary(static kv => kv.Key, static kv => new List<string>(kv.Value), StringComparer.Ordinal)
            : null;
        var wireFreeText = freeText is { Count: > 0 }
            ? freeText.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal)
            : null;

        try
        {
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = session.Id,
                EntryId = entryId,
                Answers = wireAnswers,
                FreeText = wireFreeText,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }

        await UiAsync(() =>
        {
            if (_conversationTracks.TryGetValue(session.Id, out var track))
            {
                for (var i = 0; i < track.RenderedEntries.Count; i++)
                {
                    if (track.RenderedEntries[i].Question is { } existing && string.Equals(existing.EntryId, entryId, StringComparison.Ordinal))
                    {
                        track.RenderedEntries[i] = track.RenderedEntries[i] with
                        {
                            Question = existing with { IsResolved = true, ResolvedSummary = "Submitted" },
                        };
                    }
                }
            }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    public async Task ResolveApprovalAsync(PendingApproval approval, bool allow, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(approval);
        var client = await EnsureClientAsync(approval.Host.Id, cancellationToken).ConfigureAwait(false);

        string optionId;
        lock (_stateGate)
        {
            optionId = PickPermissionOptionIdLocked(approval.Session.Id, approval.Id, allow);
        }

        try
        {
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = approval.Session.Id,
                EntryId = approval.Id,
                OptionId = optionId,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }

        await UiAsync(() =>
        {
            for (var i = PendingApprovals.Count - 1; i >= 0; i--)
            {
                if (string.Equals(PendingApprovals[i].Id, approval.Id, StringComparison.Ordinal)
                    && string.Equals(PendingApprovals[i].Session.Id, approval.Session.Id, StringComparison.Ordinal))
                {
                    PendingApprovals.RemoveAt(i);
                }
            }

            approval.Session.Activity = allow ? SessionActivity.Working : SessionActivity.Idle;
            approval.Session.Summary = allow ? "Approved" : "Rejected";

            if (_conversationTracks.TryGetValue(approval.Session.Id, out var track))
            {
                for (var i = 0; i < track.RenderedEntries.Count; i++)
                {
                    if (track.RenderedEntries[i].Approval is { } existing && string.Equals(existing.Id, approval.Id, StringComparison.Ordinal))
                    {
                        track.RenderedEntries[i] = track.RenderedEntries[i] with
                        {
                            Approval = existing with
                            {
                                IsResolved = true,
                                Resolution = allow ? "Approved" : "Rejected",
                            },
                        };
                    }
                }
            }
        }).ConfigureAwait(false);

        RaiseChanged();
    }

    private async Task AttachConversationCoreAsync(
        RemoteSession session,
        RemoteHostClient client,
        bool reconnect,
        CancellationToken cancellationToken)
    {
        ConversationTrack track;
        lock (_stateGate)
        {
            if (!_conversationTracks.TryGetValue(session.Id, out track!))
            {
                track = new ConversationTrack(session);
                _conversationTracks[session.Id] = track;
            }
            track.Client = client;
            track.Attaching = true;
            EnsureAcpListenerLocked(session.Project.Host.Id, client);
        }

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(CallTimeout);
            var snapshot = await client.AttachConversationAsync(session.Id, tunnelProvider: null, reconnect: reconnect, limit.Token)
                .ConfigureAwait(false);

            await UiAsync(() =>
            {
                if (_disposed || !ReferenceEquals(track.Client, client)) return;
                ApplySnapshotLocked(track, snapshot);
            }).ConfigureAwait(false);

            RaiseChanged();
        }
        catch (RemoteException e)
        {
            throw new IOException(e.Message, e);
        }
        finally
        {
            lock (_stateGate)
            {
                track.Attaching = false;
            }
        }
    }

    private async Task ReattachHostConversationsAsync(string hostId, RemoteHostClient client, CancellationToken cancellationToken)
    {
        if (!client.SupportsAcpGui) return;

        List<RemoteSession> sessions;
        lock (_stateGate)
        {
            EnsureAcpListenerLocked(hostId, client);
            sessions =
            [
                .. _conversationTracks.Values
                    .Where(t => string.Equals(t.Session.Project.Host.Id, hostId, StringComparison.Ordinal)
                                && !ReferenceEquals(t.Client, client)
                                && !t.Attaching)
                    .Select(static t => t.Session),
            ];
        }

        foreach (var session in sessions)
        {
            try
            {
                await AttachConversationCoreAsync(session, client, reconnect: true, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private void EnsureAcpListenerLocked(string hostId, RemoteHostClient client)
    {
        if (_acpListeners.ContainsKey(client)) return;

        void Listener(AcpUpdateMessage update) => OnAcpUpdate(hostId, client, update);
        _acpListeners[client] = (hostId, Listener);
        client.AcpUpdated += Listener;
        _ = client.Completion.ContinueWith(_ =>
        {
            lock (_stateGate)
            {
                if (_acpListeners.Remove(client, out var entry))
                {
                    client.AcpUpdated -= entry.Listener;
                }
            }
        }, TaskScheduler.Default);
    }

    private void OnAcpUpdate(string hostId, RemoteHostClient client, AcpUpdateMessage update)
    {
        if (_disposed || string.IsNullOrWhiteSpace(update.ItemId)) return;

        RemoteSession? resyncSession = null;
        var changed = false;

        Ui(() =>
        {
            if (!_conversationTracks.TryGetValue(update.ItemId, out var track)) return;
            if (!ReferenceEquals(track.Client, client)) return;

            if (update.Sequence > 0 && track.Sequence > 0 && update.Sequence <= track.Sequence)
            {
                return;
            }

            if (update.Sequence > 0 && track.Sequence > 0 && update.Sequence != track.Sequence + 1)
            {
                resyncSession = track.Session;
                return;
            }

            if (update.Sequence > 0)
            {
                track.Sequence = update.Sequence;
            }

            ApplyUpdateLocked(track, update);
            changed = true;
        });

        if (resyncSession is not null)
        {
            _ = AttachConversationCoreAsync(resyncSession, client, reconnect: false, CancellationToken.None);
            return;
        }

        if (changed)
        {
            RaiseChanged();
        }
    }

    private void ApplySnapshotLocked(ConversationTrack track, AcpSnapshotMessage snapshot)
    {
        track.Sequence = snapshot.Sequence;
        track.WireEntries.Clear();
        track.PermissionOptions.Clear();
        track.WireEntries.AddRange(snapshot.Entries);

        UpdateSessionStateFromAcpLocked(track.Session, snapshot.State, snapshot.StatusDetail, snapshot.ErrorText);
        RebuildRenderedEntriesLocked(track);
    }

    private void ApplyUpdateLocked(ConversationTrack track, AcpUpdateMessage update)
    {
        if (update.State is not null || update.StatusDetail is not null || update.ErrorText is not null)
        {
            UpdateSessionStateFromAcpLocked(track.Session, update.State, update.StatusDetail, update.ErrorText);
        }

        foreach (var removedId in update.Removed)
        {
            track.WireEntries.RemoveAll(e => string.Equals(e.Id, removedId, StringComparison.Ordinal));
            track.PermissionOptions.Remove(removedId);
        }

        foreach (var upsert in update.Upserts)
        {
            var existingIndex = track.WireEntries.FindIndex(e => string.Equals(e.Id, upsert.Id, StringComparison.Ordinal));
            if (existingIndex >= 0)
            {
                track.WireEntries[existingIndex] = upsert;
            }
            else if (!string.IsNullOrEmpty(upsert.AfterId))
            {
                var afterIndex = track.WireEntries.FindIndex(e => string.Equals(e.Id, upsert.AfterId, StringComparison.Ordinal));
                if (afterIndex >= 0 && afterIndex + 1 < track.WireEntries.Count)
                {
                    track.WireEntries.Insert(afterIndex + 1, upsert);
                }
                else
                {
                    track.WireEntries.Add(upsert);
                }
            }
            else
            {
                track.WireEntries.Add(upsert);
            }
        }

        if (update.BlockDeltas is { Count: > 0 } deltas)
        {
            ApplyBlockDeltasLocked(track, deltas);
        }

        track.Session.LastActivityAt = DateTimeOffset.UtcNow;
        RebuildRenderedEntriesLocked(track);
    }

    private static void ApplyBlockDeltasLocked(ConversationTrack track, List<AcpBlockDeltaMessage> deltas)
    {
        foreach (var delta in deltas)
        {
            var entry = track.WireEntries.FirstOrDefault(e => string.Equals(e.Id, delta.EntryId, StringComparison.Ordinal));
            if (entry is null)
            {
                entry = new AcpEntryMessage
                {
                    Id = delta.EntryId,
                    Kind = AcpEntryKinds.Assistant,
                    Blocks = [],
                };
                track.WireEntries.Add(entry);
            }

            entry.Blocks ??= [];
            var block = entry.Blocks.FirstOrDefault(b => string.Equals(b.Id, delta.BlockId, StringComparison.Ordinal));
            if (block is null)
            {
                block = new AcpBlockMessage
                {
                    Id = delta.BlockId,
                    Kind = delta.Kind,
                    Text = delta.AppendText ?? string.Empty,
                    IsStreaming = delta.IsStreaming ?? true,
                };

                if (!string.IsNullOrEmpty(delta.AfterBlockId))
                {
                    var afterIndex = entry.Blocks.FindIndex(b => string.Equals(b.Id, delta.AfterBlockId, StringComparison.Ordinal));
                    if (afterIndex >= 0 && afterIndex + 1 < entry.Blocks.Count)
                    {
                        entry.Blocks.Insert(afterIndex + 1, block);
                    }
                    else
                    {
                        entry.Blocks.Add(block);
                    }
                }
                else
                {
                    entry.Blocks.Add(block);
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(delta.AppendText))
                {
                    block.Text = (block.Text ?? string.Empty) + delta.AppendText;
                }

                if (delta.IsStreaming is { } streaming)
                {
                    block.IsStreaming = streaming;
                }
            }
        }
    }

    private void RebuildRenderedEntriesLocked(ConversationTrack track)
    {
        track.RenderedEntries.Clear();
        track.PermissionOptions.Clear();

        var session = track.Session;
        var activeApprovalIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var wire in track.WireEntries)
        {
            switch (wire.Kind)
            {
                case AcpEntryKinds.User:
                    track.RenderedEntries.Add(new ConversationEntry(
                        wire.Id,
                        IsUser: true,
                        wire.Text ?? string.Empty,
                        DateTimeOffset.UtcNow));
                    break;

                case AcpEntryKinds.Permission when wire.Permission is { } permission:
                    track.PermissionOptions[wire.Id] = permission.Options;
                    var risk = ApprovalProtocolMetadata.ClassifyRisk(permission.Title, permission.Detail, permission.Warning);
                    var approval = new PendingApproval(
                        wire.Id,
                        session.Project.Host,
                        session.Project,
                        session,
                        permission.Title,
                        permission.Detail ?? permission.Title,
                        FormatRisk(risk),
                        IsResolved: permission.IsResolved,
                        Resolution: permission.ResolvedSummary);

                    if (!permission.IsResolved)
                    {
                        activeApprovalIds.Add(wire.Id);
                        UpsertPendingApprovalLocked(approval);
                    }
                    else
                    {
                        RemovePendingApprovalLocked(session.Id, wire.Id);
                    }

                    track.RenderedEntries.Add(new ConversationEntry(
                        wire.Id,
                        IsUser: false,
                        permission.Detail ?? permission.Title,
                        DateTimeOffset.UtcNow,
                        Approval: approval));
                    break;

                case AcpEntryKinds.Question when wire.Question is { } question:
                    var mappedFields = question.Fields
                        .Select(static f => new ConversationQuestionField(
                            f.Id,
                            f.Prompt,
                            f.MultiSelect,
                            f.AllowFreeText,
                            [.. f.Choices.Select(static c => new ConversationQuestionChoice(c.Id, c.Label, c.Detail))]))
                        .ToList();
                    var mappedQuestion = new ConversationQuestion(
                        wire.Id,
                        question.Title,
                        mappedFields,
                        question.IsResolved,
                        question.ResolvedSummary);
                    track.RenderedEntries.Add(new ConversationEntry(
                        wire.Id,
                        IsUser: false,
                        question.Title,
                        DateTimeOffset.UtcNow,
                        Question: mappedQuestion));
                    break;

                default:
                    var markdown = ExtractAssistantMarkdown(wire);
                    var steps = ExtractToolSteps(wire);
                    track.RenderedEntries.Add(new ConversationEntry(
                        wire.Id,
                        IsUser: false,
                        markdown,
                        DateTimeOffset.UtcNow,
                        Steps: steps.Count > 0 ? steps : null));
                    if (!string.IsNullOrWhiteSpace(markdown))
                    {
                        session.Summary = TruncateSummary(markdown);
                    }
                    break;
            }
        }

        // Prune resolved approvals belonging to this session that disappeared from the timeline.
        for (var i = PendingApprovals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingApprovals[i].Session.Id, session.Id, StringComparison.Ordinal)
                && !activeApprovalIds.Contains(PendingApprovals[i].Id))
            {
                PendingApprovals.RemoveAt(i);
            }
        }
    }

    private async Task RefreshPendingApprovalsForClientAsync(RemoteHost host, RemoteHostClient client, CancellationToken cancellationToken)
    {
        try
        {
            var inbox = await client.ListPendingApprovalsAsync(cancellationToken).ConfigureAwait(false);
            await UiAsync(() =>
            {
                RemoveHostApprovalsLocked(host.Id);
                foreach (var item in inbox)
                {
                    var project = host.Projects.FirstOrDefault(p => string.Equals(p.Id, item.ProjectId, StringComparison.Ordinal))
                        ?? host.Projects.FirstOrDefault();
                    if (project is null) continue;

                    var session = project.Sessions.FirstOrDefault(s => string.Equals(s.Id, item.ItemId, StringComparison.Ordinal));
                    if (session is null) continue;

                    if (!_conversationTracks.TryGetValue(session.Id, out var track))
                    {
                        track = new ConversationTrack(session) { Client = client };
                        _conversationTracks[session.Id] = track;
                    }
                    track.PermissionOptions[item.EntryId] = item.Options;

                    var risk = string.IsNullOrWhiteSpace(item.Risk)
                        ? ApprovalProtocolMetadata.ClassifyRisk(item.Title, item.Detail, item.Warning, item.Kind)
                        : item.Risk;
                    UpsertPendingApprovalLocked(new PendingApproval(
                        item.EntryId,
                        host,
                        project,
                        session,
                        item.Title,
                        item.Detail ?? item.Summary ?? item.Title,
                        FormatRisk(risk)));
                }
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private string PickPermissionOptionIdLocked(string sessionId, string entryId, bool allow)
    {
        if (_conversationTracks.TryGetValue(sessionId, out var track)
            && track.PermissionOptions.TryGetValue(entryId, out var options)
            && options.Count > 0)
        {
            var preferredKind = allow ? "allow_once" : "reject_once";
            var fallbackPrefix = allow ? "allow" : "reject";
            var exact = options.FirstOrDefault(o => string.Equals(o.Detail, preferredKind, StringComparison.OrdinalIgnoreCase));
            if (exact is not null) return exact.Id;

            var prefix = options.FirstOrDefault(o =>
                (o.Detail is not null && o.Detail.StartsWith(fallbackPrefix, StringComparison.OrdinalIgnoreCase))
                || o.Id.Contains(fallbackPrefix, StringComparison.OrdinalIgnoreCase));
            if (prefix is not null) return prefix.Id;

            return allow ? options[0].Id : options[^1].Id;
        }

        return allow ? "allow_once" : "reject_once";
    }

    private void UpsertPendingApprovalLocked(PendingApproval approval)
    {
        for (var i = 0; i < PendingApprovals.Count; i++)
        {
            if (string.Equals(PendingApprovals[i].Id, approval.Id, StringComparison.Ordinal)
                && string.Equals(PendingApprovals[i].Session.Id, approval.Session.Id, StringComparison.Ordinal))
            {
                PendingApprovals[i] = approval;
                return;
            }
        }
        PendingApprovals.Add(approval);
    }

    private void RemovePendingApprovalLocked(string sessionId, string approvalId)
    {
        for (var i = PendingApprovals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingApprovals[i].Session.Id, sessionId, StringComparison.Ordinal)
                && string.Equals(PendingApprovals[i].Id, approvalId, StringComparison.Ordinal))
            {
                PendingApprovals.RemoveAt(i);
            }
        }
    }

    private void RemoveHostApprovalsLocked(string hostId)
    {
        for (var i = PendingApprovals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingApprovals[i].Host.Id, hostId, StringComparison.Ordinal))
            {
                PendingApprovals.RemoveAt(i);
            }
        }
    }

    private void RemoveConversationStateLocked(string sessionId)
    {
        _conversationTracks.Remove(sessionId);
        for (var i = PendingApprovals.Count - 1; i >= 0; i--)
        {
            if (string.Equals(PendingApprovals[i].Session.Id, sessionId, StringComparison.Ordinal))
            {
                PendingApprovals.RemoveAt(i);
            }
        }
    }

    private void DisposeConversations()
    {
        lock (_stateGate)
        {
            foreach (var (client, (_, listener)) in _acpListeners)
            {
                client.AcpUpdated -= listener;
            }
            _acpListeners.Clear();
            _conversationTracks.Clear();
        }
    }

    private static void UpdateSessionStateFromAcpLocked(RemoteSession session, string? state, string? statusDetail, string? errorText)
    {
        if (state is not null)
        {
            session.Activity = state switch
            {
                AcpStates.Working => SessionActivity.Working,
                AcpStates.Waiting => SessionActivity.Waiting,
                AcpStates.Error => SessionActivity.Error,
                _ => SessionActivity.Idle,
            };
        }

        if (!string.IsNullOrWhiteSpace(errorText))
        {
            session.Summary = errorText;
        }
        else if (!string.IsNullOrWhiteSpace(statusDetail))
        {
            session.Summary = statusDetail;
        }
    }

    private static string ExtractAssistantMarkdown(AcpEntryMessage wire)
    {
        if (wire.Blocks is { Count: > 0 } blocks)
        {
            var sb = new StringBuilder();
            foreach (var block in blocks)
            {
                if (string.Equals(block.Kind, AcpBlockKinds.Markdown, StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(block.Text))
                {
                    if (sb.Length > 0) sb.Append("\n\n");
                    sb.Append(block.Text);
                }
            }
            if (sb.Length > 0) return sb.ToString();
        }

        if (!string.IsNullOrWhiteSpace(wire.Text)) return wire.Text;
        if (!string.IsNullOrWhiteSpace(wire.ErrorText)) return wire.ErrorText;
        return string.Empty;
    }

    private static List<ConversationStep> ExtractToolSteps(AcpEntryMessage wire)
    {
        if (wire.Tools is not { Count: > 0 } tools) return [];
        var steps = new List<ConversationStep>(tools.Count);
        foreach (var tool in tools)
        {
            var verb = string.IsNullOrWhiteSpace(tool.Kind) ? "Tool" : char.ToUpperInvariant(tool.Kind[0]) + tool.Kind[1..];
            var target = !string.IsNullOrWhiteSpace(tool.Path)
                ? tool.Path
                : !string.IsNullOrWhiteSpace(tool.Command)
                    ? tool.Command
                    : tool.Title;
            var failed = string.Equals(tool.Status, "failed", StringComparison.OrdinalIgnoreCase);
            steps.Add(new ConversationStep(verb, target, failed));
        }
        return steps;
    }

    private static string FormatRisk(string? risk) => (risk ?? "medium").ToLowerInvariant() switch
    {
        "high" => "High",
        "low" => "Low",
        _ => "Medium",
    };

    private static string TruncateSummary(string text)
    {
        var singleLine = text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        return singleLine.Length <= 120 ? singleLine : singleLine[..119] + "…";
    }
}
