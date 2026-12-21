using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>Orders a host timeline and merges older pages without overwriting newer live changes.</summary>
internal sealed class RemoteBotTimeline
{
    private readonly List<AcpUpdateMessage> _early = [];
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AcpEntryMessage> _unplaced = new(StringComparer.Ordinal);

    public List<AcpEntryMessage> Entries { get; } = [];
    public long Sequence { get; private set; }
    public bool HasSnapshot { get; private set; }
    public bool HasEarlier { get; private set; }
    public string State { get; private set; } = AcpStates.Connecting;
    public string? Detail { get; private set; }
    public string? Error { get; private set; }
    public AcpComposerMessage Composer { get; private set; } = new();
    public int QueuedCount { get; private set; }
    public AcpTelemetryMessage? Telemetry { get; private set; }
    public bool CanFork { get; private set; }
    public bool CanListSessions { get; private set; }

    public void Reset()
    {
        HasSnapshot = false;
        _early.Clear();
        _removed.Clear();
        _unplaced.Clear();
    }

    public bool ApplySnapshot(AcpSnapshotMessage snapshot)
    {
        Entries.Clear();
        Entries.AddRange(snapshot.Entries.DistinctBy(e => e.Id));
        _removed.Clear();
        _unplaced.Clear();
        Sequence = snapshot.Sequence;
        HasSnapshot = true;
        HasEarlier = snapshot.HasEarlier;
        State = snapshot.State;
        Detail = snapshot.StatusDetail;
        Error = snapshot.ErrorText;
        Composer = snapshot.Composer;
        QueuedCount = snapshot.QueuedCount;
        Telemetry = snapshot.Telemetry;
        CanFork = snapshot.CanFork;
        CanListSessions = snapshot.CanListSessions;
        var pending = _early.OrderBy(u => u.Sequence).ToList();
        _early.Clear();
        foreach (var update in pending)
        {
            if (!Apply(update)) return false;
        }
        return true;
    }

    /// <summary>False means a fresh snapshot is needed; duplicate updates are harmless.</summary>
    public bool Apply(AcpUpdateMessage update)
    {
        if (!HasSnapshot)
        {
            if (_early.Count >= 512) _early.Clear();
            _early.Add(update);
            return true;
        }
        if (update.Sequence <= Sequence) return true;
        if (update.Sequence != Sequence + 1)
        {
            Reset();
            return false;
        }
        Sequence = update.Sequence;
        foreach (var id in update.Removed)
        {
            _removed.Add(id);
            _unplaced.Remove(id);
            Entries.RemoveAll(e => e.Id == id);
        }
        foreach (var entry in update.Upserts)
        {
            _removed.Remove(entry.Id);
            var index = FindEntryIndex(entry.Id);
            if (index >= 0)
            {
                Entries[index] = entry;
            }
            else
            {
                var after = entry.AfterId is null ? -1 : FindEntryIndex(entry.AfterId);
                // A dirty entry before the loaded window is not a new turn at the bottom. Keep its newest
                // content until its history page supplies the ordering context.
                if (HasEarlier && after < 0)
                {
                    _unplaced[entry.Id] = entry;
                    continue;
                }
                _unplaced.Remove(entry.Id);
                Entries.Insert(after >= 0 ? after + 1 : Entries.Count, entry);
            }
        }
        foreach (var delta in update.BlockDeltas ?? [])
        {
            if (_removed.Contains(delta.EntryId)) continue;
            var index = FindEntryIndex(delta.EntryId);
            var entry = index >= 0 ? Entries[index] : _unplaced.GetValueOrDefault(delta.EntryId);
            if (ApplyBlockDelta(entry, delta) is not { } next)
            {
                Reset();
                return false;
            }
            if (index >= 0) Entries[index] = next;
            else _unplaced[delta.EntryId] = next;
        }
        if (update.State is { } state)
        {
            State = state;
            Detail = update.StatusDetail;
            if (state != AcpStates.Error) Error = null;
        }
        if (update.StatusDetail is not null) Detail = update.StatusDetail;
        if (update.ErrorText is not null) Error = update.ErrorText;
        if (update.Composer is not null) Composer = update.Composer;
        if (update.QueuedCount is { } queued) QueuedCount = queued;
        if (update.Telemetry is not null) Telemetry = update.Telemetry;
        return true;
    }

    private static AcpEntryMessage? ApplyBlockDelta(AcpEntryMessage? entry, AcpBlockDeltaMessage delta)
    {
        if (entry?.Blocks is not { } original || string.IsNullOrEmpty(delta.BlockId)
            || delta.Kind is not (AcpBlockKinds.Markdown or AcpBlockKinds.Thought))
        {
            return null;
        }

        var blocks = new List<AcpBlockMessage>(original);
        var index = blocks.FindIndex(b => b.Id == delta.BlockId);
        var previous = index >= 0 ? blocks[index] : null;
        if (previous is not null && previous.Kind != delta.Kind) return null;
        var updated = new AcpBlockMessage
        {
            Id = delta.BlockId,
            Kind = delta.Kind,
            Text = string.Concat(previous?.Text, delta.AppendText),
            IsStreaming = delta.IsStreaming ?? previous?.IsStreaming ?? entry.IsStreaming,
        };
        if (index >= 0)
        {
            blocks[index] = updated;
        }
        else if (delta.AfterBlockId is { } after)
        {
            var anchor = blocks.FindIndex(b => b.Id == after);
            if (anchor < 0) return null;
            blocks.Insert(anchor + 1, updated);
        }
        else
        {
            blocks.Add(updated);
        }

        // Snapshots are shared by multiple subscribers. Replace only the changed entry and block.
        var next = entry.WithBlocks(blocks);
        if (delta.Kind == AcpBlockKinds.Markdown)
        {
            // The host projects the last nonempty Markdown block as the group conversation's reply.
            next.Text = blocks.LastOrDefault(b => b.Kind == AcpBlockKinds.Markdown && !string.IsNullOrWhiteSpace(b.Text))?.Text;
        }
        return next;
    }

    public AcpEntryMessage? FindEntry(string entryId)
    {
        var index = FindEntryIndex(entryId);
        return index >= 0 ? Entries[index] : null;
    }

    private int FindEntryIndex(string entryId)
    {
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (string.Equals(Entries[i].Id, entryId, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    public void Prepend(AcpHistoryMessage page)
    {
        var known = Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var older = page.Entries.Where(e => !_removed.Contains(e.Id)).DistinctBy(e => e.Id)
            .Select(e => known.GetValueOrDefault(e.Id) ?? _unplaced.GetValueOrDefault(e.Id) ?? e).ToList();
        var pageIds = older.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in pageIds) _unplaced.Remove(id);
        Entries.RemoveAll(e => pageIds.Contains(e.Id));
        Entries.InsertRange(0, older);
        HasEarlier = page.HasEarlier;
    }
}
