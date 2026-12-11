using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Usage;

namespace Octopus.Storage;

/// <summary>Reads and writes projects.json. See design/04-数据模型与持久化.md.</summary>
public interface IProjectStore
{
    /// <summary>The saved projects; an empty document when there is no file. A damaged file is set aside, not deleted.</summary>
    Task<ProjectsDocument> LoadAsync(CancellationToken cancellationToken = default);
    Task SaveAsync(ProjectsDocument document, CancellationToken cancellationToken = default);
}

/// <summary>
/// Reads and writes plugins.json: installed plugins, whether they are enabled, what they were granted
/// (design/plugins/03-清单与生命周期.md §6). A damaged file gives an empty document, so nothing stays granted by accident.
/// </summary>
public interface IPluginStateStore
{
    PluginsDocument Current { get; }
    /// <summary>Raised after <see cref="Update"/> or <see cref="Load"/> changed <see cref="Current"/>.</summary>
    event EventHandler? Changed;

    void Load();

    /// <summary>Changes <see cref="Current"/> and writes the file.</summary>
    void Update(Action<PluginsDocument> mutate);
}

/// <summary>
/// Reads and writes <c>accounts.json</c>: non-secret metadata for configured agent subscription accounts
/// (design/13-多账户切换.md §4.2).
/// </summary>
public interface IAccountStore
{
    AccountsDocument Current { get; }
    event EventHandler? Changed;

    void Load();

    /// <summary>Changes <see cref="Current"/>, normalizes it, and writes the file.</summary>
    void Update(Action<AccountsDocument> mutate);
}

/// <summary>
/// Reads and writes <c>providers.json</c>: non-secret metadata for managed model providers, model catalogs, and
/// pinned quick-launch presets (design/20-模型提供商与模型托管.md §3.1). API keys live in <c>ISecretStore</c>.
/// </summary>
public interface IProviderStore
{
    ProvidersDocument Current { get; }
    event EventHandler? Changed;

    void Load();

    /// <summary>Changes <see cref="Current"/>, normalizes it, and writes the file.</summary>
    void Update(Action<ProvidersDocument> mutate);
}

/// <summary>Reads and writes <c>bots.json</c>: persisted Bots, their chats, connectors, and work items.</summary>
public interface IBotStore
{
    BotsDocument Current { get; }
    event EventHandler? Changed;

    void Load();

    /// <summary>Changes <see cref="Current"/>, normalizes it, and schedules writing the file.</summary>
    void Update(Action<BotsDocument> mutate);

    /// <summary>
    /// Runs <paramref name="mutate"/> against <see cref="Current"/> and persists only when it returns <c>true</c>,
    /// avoiding redundant normalization and disk writes on no-op startup syncs.
    /// </summary>
    bool TryUpdate(Func<BotsDocument, bool> mutate)
    {
        var changed = false;
        Update(doc => changed = mutate(doc));
        return changed;
    }

    /// <summary>Writes a change that is still waiting to be written, before returning (the end of the app).</summary>
    void Flush();
}

/// <summary>
/// Reads and writes <c>bot-groups.json</c> (group definitions) and <c>bot-groups/&lt;groupId&gt;.json</c>
/// (per-group message transcript and pending deliveries).
/// </summary>
public interface IBotGroupStore
{
    BotGroupsDocument Current { get; }
    event EventHandler? Changed;

    void Load();

    /// <summary>Changes <see cref="Current"/>, normalizes it, and writes <c>bot-groups.json</c>.</summary>
    void Update(Action<BotGroupsDocument> mutate);

    /// <summary>Reads a group's persisted transcript and pending delivery document (creating an empty one when missing).</summary>
    BotGroupRoomDocument ReadRoom(string groupId);

    /// <summary>Atomically updates and persists one group's room document.</summary>
    BotGroupRoomDocument UpdateRoom(string groupId, Action<BotGroupRoomDocument> mutate);

    /// <summary>Removes a group's persisted transcript file when the group is deleted.</summary>
    void DeleteRoom(string groupId);

    /// <summary>Writes any pending debounced index or room changes to disk immediately (e.g. on shutdown).</summary>
    void Flush() { }
}

/// <summary>
/// Persists per-channel runtime state (conversation mappings, 24h/5000-item dedup window,
/// pending final outbound deliveries, plugin <c>conn.state</c>, and audit log) in
/// <c>&lt;DataDirectory&gt;/bot-channels/&lt;bindingId&gt;.json</c>.
/// </summary>
public interface IBotChannelStore
{
    BotChannelStateDocument Read(string bindingId);

    /// <summary>
    /// Updates a channel's runtime state. Pass <paramref name="immediate"/> = <c>true</c> for
    /// pending final outbound messages that must be durably written to disk before returning.
    /// </summary>
    BotChannelStateDocument Update(string bindingId, Action<BotChannelStateDocument> mutate, bool immediate = false);

    /// <summary>Records an inbound message id in the 24h / 5000-entry dedup window; returns false if already seen.</summary>
    bool TryMarkSeen(string bindingId, string messageId, DateTimeOffset? now = null);

    /// <summary>Removes persisted state when a channel binding is deleted.</summary>
    void Delete(string bindingId);

    void Flush() { }
}

/// <summary>
/// Reads and writes <c>sandboxes.json</c>: non-secret metadata for user-configured sandbox profiles
/// (design/22-沙盒与Worktree隔离执行环境.md §2.2). API keys live in <c>ISecretStore</c>.
/// </summary>
public interface ISandboxStore
{
    SandboxesDocument Current { get; }
    event EventHandler? Changed;

    void Load();

    /// <summary>Changes <see cref="Current"/>, normalizes it, and writes the file.</summary>
    void Update(Action<SandboxesDocument> mutate);
}

/// <summary>
/// Persists cumulative per-session execution statistics (tokens, duration, cost, tool calls, failures, exit reason)
/// in <c>&lt;DataDirectory&gt;/stats/sessions.db</c>.
/// </summary>
public interface ISessionStatsStore
{
    /// <summary>Inserts or replaces the full cumulative statistics record for a session.</summary>
    void Upsert(SessionStatsRecord record);

    /// <summary>Atomically increments a session's persisted statistics with a completed or failed turn's delta.</summary>
    void RecordTurn(SessionTurnStatsUpdate update);

    /// <summary>Records the terminal timestamp and exit reason for a session.</summary>
    void FinalizeSession(string sessionId, DateTimeOffset endedAt, string exitReason, long? durationMs = null);

    /// <summary>Gets persisted stats for one session, or <c>null</c> when none were recorded.</summary>
    SessionStatsRecord? GetBySessionId(string sessionId);

    /// <summary>Batch-loads persisted stats keyed by <c>SessionId</c>.</summary>
    IReadOnlyDictionary<string, SessionStatsRecord> GetBySessionIds(IEnumerable<string> sessionIds);

    /// <summary>Queries most recently updated sessions belonging to <paramref name="projectId"/>.</summary>
    IReadOnlyList<SessionStatsRecord> QueryByProject(string projectId, int limit = 200);

    /// <summary>Queries most recently updated sessions across all projects.</summary>
    IReadOnlyList<SessionStatsRecord> QueryRecent(int limit = 200);

    /// <summary>Applies age-based retention and bounded LRU entry pruning, returning the number of deleted rows.</summary>
    int Prune(DateTimeOffset? now = null);

    /// <summary>Deletes statistics for a single session.</summary>
    void DeleteBySessionId(string sessionId);
}
