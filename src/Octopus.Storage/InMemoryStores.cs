using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Settings;
using Octopus.Core.Usage;

namespace Octopus.Storage;

/// <summary>A settings store that never touches the disk (headless tests, designer).</summary>
public sealed class InMemorySettingsStore : ISettingsStore
{
    public AppSettingsModel Current { get; private set; } = new();
    public event EventHandler? Changed;

    public void Load() => Changed?.Invoke(this, EventArgs.Empty);

    public void Update(Action<AppSettingsModel> mutate)
    {
        mutate(Current);
        Current = SettingsNormalizer.Normalize(Current);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateQuiet(Action<AppSettingsModel> mutate)
    {
        mutate(Current);
        Current = SettingsNormalizer.Normalize(Current);
    }

    public void Flush()
    {
    }
}

/// <summary>A project store that keeps the document in memory.</summary>
public sealed class InMemoryProjectStore(ProjectsDocument? initial = null) : IProjectStore
{
    private ProjectsDocument _document = initial ?? new ProjectsDocument();

    public Task<ProjectsDocument> LoadAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(_document);

    public Task SaveAsync(ProjectsDocument document, CancellationToken cancellationToken = default)
    {
        _document = document;
        return Task.CompletedTask;
    }
}

/// <summary>An account store that keeps <c>accounts.json</c> in memory (headless tests).</summary>
public sealed class InMemoryAccountStore(AccountsDocument? initial = null) : IAccountStore
{
    public AccountsDocument Current { get; private set; } = JsonAccountStore.Normalize(initial);
    public event EventHandler? Changed;

    public void Load() => Changed?.Invoke(this, EventArgs.Empty);

    public void Update(Action<AccountsDocument> mutate)
    {
        mutate(Current);
        Current = JsonAccountStore.Normalize(Current);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>A model provider store that keeps <c>providers.json</c> in memory (headless tests).</summary>
public sealed class InMemoryProviderStore(ProvidersDocument? initial = null) : IProviderStore
{
    public ProvidersDocument Current { get; private set; } = JsonProviderStore.Normalize(initial);
    public event EventHandler? Changed;

    public void Load() => Changed?.Invoke(this, EventArgs.Empty);

    public void Update(Action<ProvidersDocument> mutate)
    {
        mutate(Current);
        Current = JsonProviderStore.Normalize(Current);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>A bot store that keeps <c>bots.json</c> in memory (headless tests).</summary>
public sealed class InMemoryBotStore(BotsDocument? initial = null) : IBotStore
{
    public BotsDocument Current { get; private set; } = JsonBotStore.Normalize(initial);
    public event EventHandler? Changed;

    public void Load() => Changed?.Invoke(this, EventArgs.Empty);

    public void Update(Action<BotsDocument> mutate)
    {
        mutate(Current);
        Current = JsonBotStore.Normalize(Current);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Flush()
    {
    }
}

/// <summary>A bot group store that keeps group metadata and room transcripts in memory (headless tests).</summary>
public sealed class InMemoryBotGroupStore(BotGroupsDocument? initial = null) : IBotGroupStore
{
    private readonly Dictionary<string, BotGroupRoomDocument> _rooms = new(StringComparer.Ordinal);

    public BotGroupsDocument Current { get; private set; } = JsonBotGroupStore.Normalize(initial);
    public event EventHandler? Changed;

    public void Load() => Changed?.Invoke(this, EventArgs.Empty);

    public void Update(Action<BotGroupsDocument> mutate)
    {
        mutate(Current);
        Current = JsonBotGroupStore.Normalize(Current);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public BotGroupRoomDocument ReadRoom(string groupId)
    {
        if (!_rooms.TryGetValue(groupId, out var room))
        {
            room = JsonBotGroupStore.NormalizeRoom(null, groupId);
            _rooms[groupId] = room;
        }
        return room;
    }

    public BotGroupRoomDocument UpdateRoom(string groupId, Action<BotGroupRoomDocument> mutate)
    {
        var room = ReadRoom(groupId);
        mutate(room);
        room = JsonBotGroupStore.NormalizeRoom(room, groupId);
        _rooms[groupId] = room;
        return room;
    }

    public void DeleteRoom(string groupId) => _rooms.Remove(groupId);
}

/// <summary>An in-memory <see cref="IBotChannelStore"/> for unit and headless tests.</summary>
public sealed class InMemoryBotChannelStore : IBotChannelStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, BotChannelStateDocument> _docs = new(StringComparer.Ordinal);

    public BotChannelStateDocument Read(string bindingId)
    {
        if (string.IsNullOrWhiteSpace(bindingId)) return new BotChannelStateDocument();
        lock (_gate)
        {
            if (!_docs.TryGetValue(bindingId, out var doc))
            {
                doc = JsonBotChannelStore.Normalize(null, bindingId);
                _docs[bindingId] = doc;
            }
            return doc.Copy();
        }
    }

    public BotChannelStateDocument Update(string bindingId, Action<BotChannelStateDocument> mutate, bool immediate = false)
    {
        if (string.IsNullOrWhiteSpace(bindingId)) return new BotChannelStateDocument();
        lock (_gate)
        {
            if (!_docs.TryGetValue(bindingId, out var doc))
            {
                doc = JsonBotChannelStore.Normalize(null, bindingId);
            }
            mutate(doc);
            doc = JsonBotChannelStore.Normalize(doc, bindingId);
            _docs[bindingId] = doc;
            return doc.Copy();
        }
    }

    public bool TryMarkSeen(string bindingId, string messageId, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(bindingId) || string.IsNullOrWhiteSpace(messageId)) return false;
        var ts = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            if (!_docs.TryGetValue(bindingId, out var doc))
            {
                doc = JsonBotChannelStore.Normalize(null, bindingId, ts);
                _docs[bindingId] = doc;
            }
            var cutoff = ts - JsonBotChannelStore.DedupWindow;
            doc.DedupEntries.RemoveAll(d => d.SeenAt < cutoff);
            if (doc.DedupEntries.Any(d => string.Equals(d.Id, messageId.Trim(), StringComparison.Ordinal)))
            {
                return false;
            }
            doc.DedupEntries.Add(new ChannelDedupEntry { Id = messageId.Trim(), SeenAt = ts });
            if (doc.DedupEntries.Count > JsonBotChannelStore.MaxDedupEntries)
            {
                doc.DedupEntries.RemoveRange(0, doc.DedupEntries.Count - JsonBotChannelStore.MaxDedupEntries);
            }
            return true;
        }
    }

    public void Delete(string bindingId)
    {
        lock (_gate)
        {
            _docs.Remove(bindingId);
        }
    }
}

/// <summary>A sandbox store that keeps <c>sandboxes.json</c> in memory (headless tests).</summary>
public sealed class InMemorySandboxStore(SandboxesDocument? initial = null) : ISandboxStore
{
    public SandboxesDocument Current { get; private set; } = JsonSandboxStore.Normalize(initial);
    public event EventHandler? Changed;

    public void Load() => Changed?.Invoke(this, EventArgs.Empty);

    public void Update(Action<SandboxesDocument> mutate)
    {
        mutate(Current);
        Current = JsonSandboxStore.Normalize(Current);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>An in-memory <see cref="IProjectScheduleStore"/> for headless tests.</summary>
public sealed class InMemoryProjectScheduleStore(ProjectSchedulesDocument? initial = null) : IProjectScheduleStore
{
    private readonly Lock _gate = new();
    private ProjectSchedulesDocument _current = JsonProjectScheduleStore.Normalize(initial);

    public ProjectSchedulesDocument Current
    {
        get { lock (_gate) return _current; }
    }

    public event EventHandler? Changed;

    public void Load() => Changed?.Invoke(this, EventArgs.Empty);

    public void Update(Action<ProjectSchedulesDocument> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        TryUpdate(doc =>
        {
            mutate(doc);
            return true;
        });
    }

    public bool TryUpdate(Func<ProjectSchedulesDocument, bool> mutate)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        bool changed;
        lock (_gate)
        {
            changed = mutate(_current);
            if (changed) _current = JsonProjectScheduleStore.Normalize(_current);
        }
        if (changed) Changed?.Invoke(this, EventArgs.Empty);
        return changed;
    }

    public void Flush() { }
}

/// <summary>An in-memory <see cref="ISessionStatsStore"/> for unit tests.</summary>
public sealed class InMemorySessionStatsStore(
    int retentionDays = 92,
    int maxEntries = 5000,
    TimeProvider? timeProvider = null) : ISessionStatsStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionStatsRecord> _records = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public void Upsert(SessionStatsRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.SessionId)) return;
        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            _records[record.SessionId] = record with
            {
                StartedAt = record.StartedAt == default ? now : record.StartedAt,
                UpdatedAt = record.UpdatedAt ?? now,
                ExitReason = SessionExitReasons.Normalize(record.ExitReason),
            };
        }
    }

    public void RecordTurn(SessionTurnStatsUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (string.IsNullOrWhiteSpace(update.SessionId)) return;
        var now = update.Timestamp ?? _timeProvider.GetUtcNow();
        lock (_gate)
        {
            _records.TryGetValue(update.SessionId, out var existing);
            var counts = existing is not null
                ? new Dictionary<string, int>(existing.GetToolCountsByCategory(), StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var addedTools = 0;
            if (update.ToolCallsDeltaByCategory is not null)
            {
                foreach (var (cat, delta) in update.ToolCallsDeltaByCategory)
                {
                    if (string.IsNullOrWhiteSpace(cat) || delta <= 0) continue;
                    counts[cat] = counts.GetValueOrDefault(cat) + delta;
                    addedTools += delta;
                }
            }
            var totalTokensDelta = update.TotalTokensDelta > 0
                ? update.TotalTokensDelta
                : Math.Max(0, update.InputTokensDelta) + Math.Max(0, update.OutputTokensDelta)
                    + Math.Max(0, update.CachedTokensDelta) + Math.Max(0, update.ThoughtTokensDelta);
            var cost = existing?.EstimatedCostUsd;
            if (update.EstimatedCostUsdTotal.HasValue) cost = Math.Max(0, update.EstimatedCostUsdTotal.Value);
            else if (update.EstimatedCostUsdDelta.HasValue) cost = (cost ?? 0.0) + Math.Max(0, update.EstimatedCostUsdDelta.Value);

            var exitReason = SessionExitReasons.IsValid(update.ExitReason)
                ? update.ExitReason!
                : (existing?.ExitReason ?? SessionExitReasons.Active);
            var endedAt = exitReason == SessionExitReasons.Active ? existing?.EndedAt : (existing?.EndedAt ?? now);

            _records[update.SessionId] = new SessionStatsRecord
            {
                SessionId = update.SessionId,
                ProjectId = update.ProjectId ?? existing?.ProjectId,
                AgentId = !string.IsNullOrWhiteSpace(update.AgentId) ? update.AgentId : (existing?.AgentId ?? ""),
                AccountId = update.AccountId ?? existing?.AccountId,
                Model = update.Model ?? existing?.Model,
                StartedAt = existing?.StartedAt ?? now,
                EndedAt = endedAt,
                UpdatedAt = now,
                DurationMs = (existing?.DurationMs ?? 0) + Math.Max(0, update.DurationMsDelta),
                InputTokens = (existing?.InputTokens ?? 0) + Math.Max(0, update.InputTokensDelta),
                OutputTokens = (existing?.OutputTokens ?? 0) + Math.Max(0, update.OutputTokensDelta),
                CachedTokens = (existing?.CachedTokens ?? 0) + Math.Max(0, update.CachedTokensDelta),
                ThoughtTokens = (existing?.ThoughtTokens ?? 0) + Math.Max(0, update.ThoughtTokensDelta),
                TotalTokens = (existing?.TotalTokens ?? 0) + totalTokensDelta,
                EstimatedCostUsd = cost,
                TotalToolCalls = (existing?.TotalToolCalls ?? 0) + addedTools,
                ToolCountsByCategoryJson = SessionStatsRecord.SerializeToolCounts(counts),
                FailedToolCalls = (existing?.FailedToolCalls ?? 0) + Math.Max(0, update.FailedToolCallsDelta),
                TurnCount = (existing?.TurnCount ?? 0) + Math.Max(0, update.TurnCountDelta),
                RetryCount = (existing?.RetryCount ?? 0) + Math.Max(0, update.RetryCountDelta),
                ExitReason = exitReason,
            };
        }
    }

    public void FinalizeSession(string sessionId, DateTimeOffset endedAt, string exitReason, long? durationMs = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        lock (_gate)
        {
            if (!_records.TryGetValue(sessionId, out var existing)) return;
            _records[sessionId] = existing with
            {
                EndedAt = endedAt,
                UpdatedAt = endedAt > (existing.UpdatedAt ?? DateTimeOffset.MinValue) ? endedAt : existing.UpdatedAt,
                ExitReason = SessionExitReasons.Normalize(exitReason),
                DurationMs = durationMs.HasValue ? Math.Max(existing.DurationMs, durationMs.Value) : existing.DurationMs,
            };
        }
    }

    public SessionStatsRecord? GetBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        lock (_gate) return _records.GetValueOrDefault(sessionId);
    }

    public IReadOnlyDictionary<string, SessionStatsRecord> GetBySessionIds(IEnumerable<string> sessionIds)
    {
        Dictionary<string, SessionStatsRecord> result = [with(StringComparer.Ordinal)];
        lock (_gate)
        {
            foreach (var id in sessionIds)
            {
                if (!string.IsNullOrWhiteSpace(id) && _records.TryGetValue(id, out var rec))
                {
                    result[id] = rec;
                }
            }
        }
        return result;
    }

    public IReadOnlyList<SessionStatsRecord> QueryByProject(string projectId, int limit = 200)
    {
        lock (_gate)
        {
            return [.. _records.Values
                .Where(r => string.Equals(r.ProjectId, projectId, StringComparison.Ordinal))
                .OrderByDescending(r => r.UpdatedAt ?? r.StartedAt)
                .Take(limit)];
        }
    }

    public IReadOnlyList<SessionStatsRecord> QueryRecent(int limit = 200)
    {
        lock (_gate)
        {
            return [.. _records.Values
                .OrderByDescending(r => r.UpdatedAt ?? r.StartedAt)
                .Take(limit)];
        }
    }

    public int Prune(DateTimeOffset? now = null)
    {
        var effectiveNow = now ?? _timeProvider.GetUtcNow();
        var deleted = 0;
        lock (_gate)
        {
            if (retentionDays > 0)
            {
                var cutoff = effectiveNow - TimeSpan.FromDays(retentionDays);
                foreach (var key in _records.Where(kv => (kv.Value.UpdatedAt ?? kv.Value.StartedAt) < cutoff).Select(kv => kv.Key).ToList())
                {
                    _records.Remove(key);
                    deleted++;
                }
            }
            if (maxEntries > 0 && _records.Count > maxEntries)
            {
                foreach (var key in _records.Values
                    .OrderByDescending(r => r.UpdatedAt ?? r.StartedAt)
                    .Skip(maxEntries)
                    .Select(r => r.SessionId)
                    .ToList())
                {
                    _records.Remove(key);
                    deleted++;
                }
            }
        }
        return deleted;
    }

    public void DeleteBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        lock (_gate) _records.Remove(sessionId);
    }
}
