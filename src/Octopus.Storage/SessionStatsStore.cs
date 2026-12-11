using System.Globalization;
using Microsoft.Data.Sqlite;
using Octopus.Core.Usage;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Storage;

/// <summary>
/// SQLite-backed store for per-session execution statistics (<c>&lt;DataDirectory&gt;/stats/sessions.db</c>).
/// Enforces <c>0700</c>/<c>0600</c> Unix permissions and bounded retention (92-day TTL + LRU max entries).
/// </summary>
public sealed class SessionStatsStore : ISessionStatsStore, IDisposable
{
    public const int DefaultRetentionDays = 92;
    public const int DefaultMaxEntries = 5000;
    private const int AutoPruneEveryWrites = 50;
    private const int QueryBatchSize = 500;

    private readonly Lock _gate = new();
    private readonly int _retentionDays;
    private readonly int _maxEntries;
    private readonly TimeProvider _timeProvider;
    private readonly string _connectionString;
    private SqliteConnection? _connection;
    private bool _schemaInitialized;
    private bool _walPermissionsEnforced;
    private int _writesSincePrune;
    private bool _disposed;

    public SessionStatsStore(
        IAppPaths paths,
        int retentionDays = DefaultRetentionDays,
        int maxEntries = DefaultMaxEntries,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _retentionDays = retentionDays;
        _maxEntries = maxEntries;
        _timeProvider = timeProvider ?? TimeProvider.System;

        var dataDir = UnixFile.EnsurePrivateDirectory(paths.DataDirectory);
        var statsDir = UnixFile.EnsurePrivateDirectory(Path.Combine(dataDir, "stats"));
        DatabasePath = Path.Combine(statsDir, "sessions.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString();
    }

    public string DatabasePath { get; }

    public void Upsert(SessionStatsRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.SessionId)) return;

        var now = _timeProvider.GetUtcNow();
        var updatedAt = record.UpdatedAt ?? now;
        var startedAt = record.StartedAt == default ? updatedAt : record.StartedAt;
        var exitReason = SessionExitReasons.Normalize(record.ExitReason);
        var countsJson = string.IsNullOrWhiteSpace(record.ToolCountsByCategoryJson)
            ? "{}"
            : SessionStatsRecord.SerializeToolCounts(SessionStatsRecord.ParseToolCounts(record.ToolCountsByCategoryJson));

        lock (_gate)
        {
            if (_disposed) return;
            var connection = GetConnectionLocked();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO session_stats (
                    session_id, project_id, agent_id, account_id, model,
                    started_at_ms, ended_at_ms, updated_at_ms, duration_ms,
                    input_tokens, output_tokens, cached_tokens, thought_tokens, total_tokens,
                    estimated_cost_usd, total_tool_calls, tool_counts_json, failed_tool_calls,
                    turn_count, retry_count, exit_reason
                ) VALUES (
                    @session_id, @project_id, @agent_id, @account_id, @model,
                    @started_at_ms, @ended_at_ms, @updated_at_ms, @duration_ms,
                    @input_tokens, @output_tokens, @cached_tokens, @thought_tokens, @total_tokens,
                    @estimated_cost_usd, @total_tool_calls, @tool_counts_json, @failed_tool_calls,
                    @turn_count, @retry_count, @exit_reason
                )
                ON CONFLICT(session_id) DO UPDATE SET
                    project_id = COALESCE(excluded.project_id, session_stats.project_id),
                    agent_id = CASE WHEN excluded.agent_id <> '' THEN excluded.agent_id ELSE session_stats.agent_id END,
                    account_id = COALESCE(excluded.account_id, session_stats.account_id),
                    model = COALESCE(excluded.model, session_stats.model),
                    started_at_ms = MIN(session_stats.started_at_ms, excluded.started_at_ms),
                    ended_at_ms = excluded.ended_at_ms,
                    updated_at_ms = MAX(session_stats.updated_at_ms, excluded.updated_at_ms),
                    duration_ms = excluded.duration_ms,
                    input_tokens = excluded.input_tokens,
                    output_tokens = excluded.output_tokens,
                    cached_tokens = excluded.cached_tokens,
                    thought_tokens = excluded.thought_tokens,
                    total_tokens = excluded.total_tokens,
                    estimated_cost_usd = COALESCE(excluded.estimated_cost_usd, session_stats.estimated_cost_usd),
                    total_tool_calls = excluded.total_tool_calls,
                    tool_counts_json = excluded.tool_counts_json,
                    failed_tool_calls = excluded.failed_tool_calls,
                    turn_count = excluded.turn_count,
                    retry_count = excluded.retry_count,
                    exit_reason = excluded.exit_reason;
                """;
            cmd.Parameters.AddWithValue("@session_id", record.SessionId);
            cmd.Parameters.AddWithValue("@project_id", (object?)record.ProjectId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@agent_id", record.AgentId ?? "");
            cmd.Parameters.AddWithValue("@account_id", (object?)record.AccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@model", (object?)record.Model ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@started_at_ms", startedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@ended_at_ms", record.EndedAt.HasValue ? record.EndedAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
            cmd.Parameters.AddWithValue("@updated_at_ms", updatedAt.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@duration_ms", Math.Max(0, record.DurationMs));
            cmd.Parameters.AddWithValue("@input_tokens", Math.Max(0, record.InputTokens));
            cmd.Parameters.AddWithValue("@output_tokens", Math.Max(0, record.OutputTokens));
            cmd.Parameters.AddWithValue("@cached_tokens", Math.Max(0, record.CachedTokens));
            cmd.Parameters.AddWithValue("@thought_tokens", Math.Max(0, record.ThoughtTokens));
            cmd.Parameters.AddWithValue("@total_tokens", Math.Max(0, record.TotalTokens));
            cmd.Parameters.AddWithValue("@estimated_cost_usd", record.EstimatedCostUsd.HasValue ? record.EstimatedCostUsd.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@total_tool_calls", Math.Max(0, record.TotalToolCalls));
            cmd.Parameters.AddWithValue("@tool_counts_json", countsJson);
            cmd.Parameters.AddWithValue("@failed_tool_calls", Math.Max(0, record.FailedToolCalls));
            cmd.Parameters.AddWithValue("@turn_count", Math.Max(0, record.TurnCount));
            cmd.Parameters.AddWithValue("@retry_count", Math.Max(0, record.RetryCount));
            cmd.Parameters.AddWithValue("@exit_reason", exitReason);
            cmd.ExecuteNonQuery();

            MaybeAutoPruneLocked(connection, now);
            EnforcePrivateFilePermissions();
        }
    }

    public void RecordTurn(SessionTurnStatsUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (string.IsNullOrWhiteSpace(update.SessionId)) return;

        var now = update.Timestamp ?? _timeProvider.GetUtcNow();
        var nowMs = now.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            if (_disposed) return;
            var connection = GetConnectionLocked();
            using var tx = connection.BeginTransaction();

            var existing = ReadSingleLocked(connection, update.SessionId, tx);
            var mergedCounts = existing is not null
                ? new Dictionary<string, int>(existing.GetToolCountsByCategory(), StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var addedToolCalls = 0;
            if (update.ToolCallsDeltaByCategory is not null)
            {
                foreach (var (category, delta) in update.ToolCallsDeltaByCategory)
                {
                    if (string.IsNullOrWhiteSpace(category) || delta <= 0) continue;
                    mergedCounts[category] = mergedCounts.GetValueOrDefault(category) + delta;
                    addedToolCalls += delta;
                }
            }

            var totalToolCalls = (existing?.TotalToolCalls ?? 0) + addedToolCalls;
            var countsJson = SessionStatsRecord.SerializeToolCounts(mergedCounts);
            var durationMs = (existing?.DurationMs ?? 0) + Math.Max(0, update.DurationMsDelta);
            var inputTokens = (existing?.InputTokens ?? 0) + Math.Max(0, update.InputTokensDelta);
            var outputTokens = (existing?.OutputTokens ?? 0) + Math.Max(0, update.OutputTokensDelta);
            var cachedTokens = (existing?.CachedTokens ?? 0) + Math.Max(0, update.CachedTokensDelta);
            var thoughtTokens = (existing?.ThoughtTokens ?? 0) + Math.Max(0, update.ThoughtTokensDelta);
            var totalTokensDelta = update.TotalTokensDelta > 0
                ? update.TotalTokensDelta
                : Math.Max(0, update.InputTokensDelta)
                    + Math.Max(0, update.OutputTokensDelta)
                    + Math.Max(0, update.CachedTokensDelta)
                    + Math.Max(0, update.ThoughtTokensDelta);
            var totalTokens = (existing?.TotalTokens ?? 0) + totalTokensDelta;

            var costUsd = existing?.EstimatedCostUsd;
            if (update.EstimatedCostUsdTotal.HasValue)
            {
                costUsd = Math.Max(0, update.EstimatedCostUsdTotal.Value);
            }
            else if (update.EstimatedCostUsdDelta.HasValue)
            {
                costUsd = (costUsd ?? 0.0) + Math.Max(0, update.EstimatedCostUsdDelta.Value);
            }

            var failedToolCalls = (existing?.FailedToolCalls ?? 0) + Math.Max(0, update.FailedToolCallsDelta);
            var turnCount = (existing?.TurnCount ?? 0) + Math.Max(0, update.TurnCountDelta);
            var retryCount = (existing?.RetryCount ?? 0) + Math.Max(0, update.RetryCountDelta);
            var exitReason = SessionExitReasons.IsValid(update.ExitReason)
                ? update.ExitReason!
                : (existing?.ExitReason ?? SessionExitReasons.Active);
            var endedAt = exitReason == SessionExitReasons.Active
                ? existing?.EndedAt
                : (existing?.EndedAt ?? now);

            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO session_stats (
                    session_id, project_id, agent_id, account_id, model,
                    started_at_ms, ended_at_ms, updated_at_ms, duration_ms,
                    input_tokens, output_tokens, cached_tokens, thought_tokens, total_tokens,
                    estimated_cost_usd, total_tool_calls, tool_counts_json, failed_tool_calls,
                    turn_count, retry_count, exit_reason
                ) VALUES (
                    @session_id, @project_id, @agent_id, @account_id, @model,
                    @started_at_ms, @ended_at_ms, @updated_at_ms, @duration_ms,
                    @input_tokens, @output_tokens, @cached_tokens, @thought_tokens, @total_tokens,
                    @estimated_cost_usd, @total_tool_calls, @tool_counts_json, @failed_tool_calls,
                    @turn_count, @retry_count, @exit_reason
                )
                ON CONFLICT(session_id) DO UPDATE SET
                    project_id = COALESCE(excluded.project_id, session_stats.project_id),
                    agent_id = CASE WHEN excluded.agent_id <> '' THEN excluded.agent_id ELSE session_stats.agent_id END,
                    account_id = COALESCE(excluded.account_id, session_stats.account_id),
                    model = COALESCE(excluded.model, session_stats.model),
                    ended_at_ms = excluded.ended_at_ms,
                    updated_at_ms = excluded.updated_at_ms,
                    duration_ms = excluded.duration_ms,
                    input_tokens = excluded.input_tokens,
                    output_tokens = excluded.output_tokens,
                    cached_tokens = excluded.cached_tokens,
                    thought_tokens = excluded.thought_tokens,
                    total_tokens = excluded.total_tokens,
                    estimated_cost_usd = excluded.estimated_cost_usd,
                    total_tool_calls = excluded.total_tool_calls,
                    tool_counts_json = excluded.tool_counts_json,
                    failed_tool_calls = excluded.failed_tool_calls,
                    turn_count = excluded.turn_count,
                    retry_count = excluded.retry_count,
                    exit_reason = excluded.exit_reason;
                """;
            cmd.Parameters.AddWithValue("@session_id", update.SessionId);
            cmd.Parameters.AddWithValue("@project_id", (object?)(update.ProjectId ?? existing?.ProjectId) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@agent_id", !string.IsNullOrWhiteSpace(update.AgentId) ? update.AgentId : (existing?.AgentId ?? ""));
            cmd.Parameters.AddWithValue("@account_id", (object?)(update.AccountId ?? existing?.AccountId) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@model", (object?)(update.Model ?? existing?.Model) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@started_at_ms", (existing?.StartedAt ?? now).ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("@ended_at_ms", endedAt.HasValue ? endedAt.Value.ToUnixTimeMilliseconds() : DBNull.Value);
            cmd.Parameters.AddWithValue("@updated_at_ms", Math.Max(existing?.UpdatedAt?.ToUnixTimeMilliseconds() ?? 0, nowMs));
            cmd.Parameters.AddWithValue("@duration_ms", durationMs);
            cmd.Parameters.AddWithValue("@input_tokens", inputTokens);
            cmd.Parameters.AddWithValue("@output_tokens", outputTokens);
            cmd.Parameters.AddWithValue("@cached_tokens", cachedTokens);
            cmd.Parameters.AddWithValue("@thought_tokens", thoughtTokens);
            cmd.Parameters.AddWithValue("@total_tokens", totalTokens);
            cmd.Parameters.AddWithValue("@estimated_cost_usd", costUsd.HasValue ? costUsd.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@total_tool_calls", totalToolCalls);
            cmd.Parameters.AddWithValue("@tool_counts_json", countsJson);
            cmd.Parameters.AddWithValue("@failed_tool_calls", failedToolCalls);
            cmd.Parameters.AddWithValue("@turn_count", turnCount);
            cmd.Parameters.AddWithValue("@retry_count", retryCount);
            cmd.Parameters.AddWithValue("@exit_reason", exitReason);
            cmd.ExecuteNonQuery();
            tx.Commit();

            MaybeAutoPruneLocked(connection, now);
            EnforcePrivateFilePermissions();
        }
    }

    public void FinalizeSession(string sessionId, DateTimeOffset endedAt, string exitReason, long? durationMs = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var normalizedExit = SessionExitReasons.Normalize(exitReason);
        var endedMs = endedAt.ToUnixTimeMilliseconds();

        lock (_gate)
        {
            if (_disposed) return;
            var connection = GetConnectionLocked();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                UPDATE session_stats
                SET ended_at_ms = @ended_at_ms,
                    updated_at_ms = MAX(updated_at_ms, @ended_at_ms),
                    exit_reason = @exit_reason,
                    duration_ms = CASE
                        WHEN @duration_ms IS NOT NULL THEN MAX(duration_ms, @duration_ms)
                        ELSE duration_ms
                    END
                WHERE session_id = @session_id;
                """;
            cmd.Parameters.AddWithValue("@session_id", sessionId);
            cmd.Parameters.AddWithValue("@ended_at_ms", endedMs);
            cmd.Parameters.AddWithValue("@exit_reason", normalizedExit);
            cmd.Parameters.AddWithValue("@duration_ms", durationMs.HasValue ? Math.Max(0, durationMs.Value) : DBNull.Value);
            cmd.ExecuteNonQuery();
            EnforcePrivateFilePermissions();
        }
    }

    public SessionStatsRecord? GetBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        lock (_gate)
        {
            if (_disposed) return null;
            var connection = GetConnectionLocked();
            return ReadSingleLocked(connection, sessionId, tx: null);
        }
    }

    public IReadOnlyDictionary<string, SessionStatsRecord> GetBySessionIds(IEnumerable<string> sessionIds)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        var ids = sessionIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Dictionary<string, SessionStatsRecord> result = [with(StringComparer.Ordinal)];
        if (ids.Count == 0) return result;

        lock (_gate)
        {
            if (_disposed) return result;
            var connection = GetConnectionLocked();
            for (var offset = 0; offset < ids.Count; offset += QueryBatchSize)
            {
                var count = Math.Min(QueryBatchSize, ids.Count - offset);
                using var cmd = connection.CreateCommand();
                var paramNames = new string[count];
                for (var i = 0; i < count; i++)
                {
                    var name = string.Create(CultureInfo.InvariantCulture, $"@p{i}");
                    paramNames[i] = name;
                    cmd.Parameters.AddWithValue(name, ids[offset + i]);
                }
                cmd.CommandText = $"""
                    SELECT session_id, project_id, agent_id, account_id, model,
                           started_at_ms, ended_at_ms, updated_at_ms, duration_ms,
                           input_tokens, output_tokens, cached_tokens, thought_tokens, total_tokens,
                           estimated_cost_usd, total_tool_calls, tool_counts_json, failed_tool_calls,
                           turn_count, retry_count, exit_reason
                    FROM session_stats
                    WHERE session_id IN ({string.Join(", ", paramNames)});
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var rec = ReadRecord(reader);
                    result[rec.SessionId] = rec;
                }
            }
        }
        return result;
    }

    public IReadOnlyList<SessionStatsRecord> QueryByProject(string projectId, int limit = 200)
    {
        if (string.IsNullOrWhiteSpace(projectId) || limit <= 0) return [];
        lock (_gate)
        {
            if (_disposed) return [];
            var connection = GetConnectionLocked();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT session_id, project_id, agent_id, account_id, model,
                       started_at_ms, ended_at_ms, updated_at_ms, duration_ms,
                       input_tokens, output_tokens, cached_tokens, thought_tokens, total_tokens,
                       estimated_cost_usd, total_tool_calls, tool_counts_json, failed_tool_calls,
                       turn_count, retry_count, exit_reason
                FROM session_stats
                WHERE project_id = @project_id
                ORDER BY updated_at_ms DESC, started_at_ms DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@project_id", projectId);
            cmd.Parameters.AddWithValue("@limit", limit);
            return ReadList(cmd);
        }
    }

    public IReadOnlyList<SessionStatsRecord> QueryRecent(int limit = 200)
    {
        if (limit <= 0) return [];
        lock (_gate)
        {
            if (_disposed) return [];
            var connection = GetConnectionLocked();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT session_id, project_id, agent_id, account_id, model,
                       started_at_ms, ended_at_ms, updated_at_ms, duration_ms,
                       input_tokens, output_tokens, cached_tokens, thought_tokens, total_tokens,
                       estimated_cost_usd, total_tool_calls, tool_counts_json, failed_tool_calls,
                       turn_count, retry_count, exit_reason
                FROM session_stats
                ORDER BY updated_at_ms DESC, started_at_ms DESC
                LIMIT @limit;
                """;
            cmd.Parameters.AddWithValue("@limit", limit);
            return ReadList(cmd);
        }
    }

    public int Prune(DateTimeOffset? now = null)
    {
        var effectiveNow = now ?? _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (_disposed) return 0;
            var connection = GetConnectionLocked();
            var deleted = PruneLocked(connection, effectiveNow);
            EnforcePrivateFilePermissions();
            return deleted;
        }
    }

    public void DeleteBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        lock (_gate)
        {
            if (_disposed) return;
            var connection = GetConnectionLocked();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM session_stats WHERE session_id = @session_id;";
            cmd.Parameters.AddWithValue("@session_id", sessionId);
            cmd.ExecuteNonQuery();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _connection?.Dispose();
            _connection = null;
        }
    }

    private SqliteConnection GetConnectionLocked()
    {
        if (_connection is { State: System.Data.ConnectionState.Open })
        {
            return _connection;
        }

        _connection?.Dispose();
        _connection = null;

        var dir = Path.GetDirectoryName(DatabasePath)!;
        UnixFile.EnsurePrivateDirectory(dir);
        EnsurePrivateDatabaseFileExists();

        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        if (!_schemaInitialized)
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 3000;
                PRAGMA temp_store = MEMORY;
                PRAGMA journal_size_limit = 8388608;
                """;
            pragma.ExecuteNonQuery();

            using var ddl = connection.CreateCommand();
            ddl.CommandText = """
                CREATE TABLE IF NOT EXISTS session_stats (
                    session_id TEXT PRIMARY KEY,
                    project_id TEXT NULL,
                    agent_id TEXT NOT NULL,
                    account_id TEXT NULL,
                    model TEXT NULL,
                    started_at_ms INTEGER NOT NULL,
                    ended_at_ms INTEGER NULL,
                    updated_at_ms INTEGER NOT NULL,
                    duration_ms INTEGER NOT NULL DEFAULT 0,
                    input_tokens INTEGER NOT NULL DEFAULT 0,
                    output_tokens INTEGER NOT NULL DEFAULT 0,
                    cached_tokens INTEGER NOT NULL DEFAULT 0,
                    thought_tokens INTEGER NOT NULL DEFAULT 0,
                    total_tokens INTEGER NOT NULL DEFAULT 0,
                    estimated_cost_usd REAL NULL,
                    total_tool_calls INTEGER NOT NULL DEFAULT 0,
                    tool_counts_json TEXT NOT NULL DEFAULT '{}',
                    failed_tool_calls INTEGER NOT NULL DEFAULT 0,
                    turn_count INTEGER NOT NULL DEFAULT 0,
                    retry_count INTEGER NOT NULL DEFAULT 0,
                    exit_reason TEXT NOT NULL DEFAULT 'active'
                );
                CREATE INDEX IF NOT EXISTS idx_session_stats_project_updated
                    ON session_stats (project_id, updated_at_ms DESC);
                DROP INDEX IF EXISTS idx_session_stats_updated;
                CREATE INDEX IF NOT EXISTS idx_session_stats_lru
                    ON session_stats (updated_at_ms ASC, started_at_ms ASC);
                """;
            ddl.ExecuteNonQuery();
            _schemaInitialized = true;
        }
        else
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = """
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 3000;
                PRAGMA temp_store = MEMORY;
                PRAGMA journal_size_limit = 8388608;
                """;
            pragma.ExecuteNonQuery();
        }

        _walPermissionsEnforced = false;
        EnforcePrivateFilePermissions();
        _connection = connection;
        return connection;
    }

    private void EnsurePrivateDatabaseFileExists()
    {
        if (File.Exists(DatabasePath)) return;
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.ReadWrite,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        try
        {
            using var stream = new FileStream(DatabasePath, options);
        }
        catch (IOException)
        {
            // Another thread/process created it first.
        }
    }

    private void EnforcePrivateFilePermissions()
    {
        if (OperatingSystem.IsWindows() || _walPermissionsEnforced) return;
        var allPresent = true;
        foreach (var path in (ReadOnlySpan<string>)[DatabasePath, DatabasePath + "-wal", DatabasePath + "-shm"])
        {
            try
            {
                if (File.Exists(path))
                {
                    UnixFile.StripGroupAndOtherPermissions(path);
                }
                else
                {
                    allPresent = false;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                allPresent = false;
            }
        }
        if (allPresent)
        {
            _walPermissionsEnforced = true;
        }
    }

    private void MaybeAutoPruneLocked(SqliteConnection connection, DateTimeOffset now)
    {
        if (_writesSincePrune == 0 || _writesSincePrune >= AutoPruneEveryWrites)
        {
            PruneLocked(connection, now);
            _writesSincePrune = 1;
        }
        else
        {
            _writesSincePrune++;
        }
    }

    private int PruneLocked(SqliteConnection connection, DateTimeOffset now)
    {
        if (_retentionDays <= 0 && _maxEntries <= 0) return 0;
        var deleted = 0;
        using var tx = connection.BeginTransaction();
        if (_retentionDays > 0)
        {
            var cutoffMs = (now - TimeSpan.FromDays(_retentionDays)).ToUnixTimeMilliseconds();
            using var ttlCmd = connection.CreateCommand();
            ttlCmd.Transaction = tx;
            ttlCmd.CommandText = "DELETE FROM session_stats WHERE updated_at_ms < @cutoff_ms;";
            ttlCmd.Parameters.AddWithValue("@cutoff_ms", cutoffMs);
            deleted += ttlCmd.ExecuteNonQuery();
        }
        if (_maxEntries > 0)
        {
            using var lruCmd = connection.CreateCommand();
            lruCmd.Transaction = tx;
            // Scanning idx_session_stats_lru (updated_at_ms ASC, started_at_ms ASC, implicit rowid ASC)
            // backwards yields (updated_at_ms DESC, started_at_ms DESC, rowid DESC) as a covering index scan
            // with no temp B-tree and only materializes rowids beyond @max_entries.
            lruCmd.CommandText = """
                DELETE FROM session_stats
                WHERE rowid IN (
                    SELECT rowid
                    FROM session_stats
                    ORDER BY updated_at_ms DESC, started_at_ms DESC, rowid DESC
                    LIMIT -1 OFFSET @max_entries
                );
                """;
            lruCmd.Parameters.AddWithValue("@max_entries", _maxEntries);
            deleted += lruCmd.ExecuteNonQuery();
        }
        tx.Commit();
        return deleted;
    }

    private static SessionStatsRecord? ReadSingleLocked(SqliteConnection connection, string sessionId, SqliteTransaction? tx)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT session_id, project_id, agent_id, account_id, model,
                   started_at_ms, ended_at_ms, updated_at_ms, duration_ms,
                   input_tokens, output_tokens, cached_tokens, thought_tokens, total_tokens,
                   estimated_cost_usd, total_tool_calls, tool_counts_json, failed_tool_calls,
                   turn_count, retry_count, exit_reason
            FROM session_stats
            WHERE session_id = @session_id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@session_id", sessionId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadRecord(reader) : null;
    }

    private static List<SessionStatsRecord> ReadList(SqliteCommand cmd)
    {
        var list = new List<SessionStatsRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadRecord(reader));
        }
        return list;
    }

    private static SessionStatsRecord ReadRecord(SqliteDataReader reader) => new()
    {
        SessionId = reader.GetString(0),
        ProjectId = reader.IsDBNull(1) ? null : reader.GetString(1),
        AgentId = reader.GetString(2),
        AccountId = reader.IsDBNull(3) ? null : reader.GetString(3),
        Model = reader.IsDBNull(4) ? null : reader.GetString(4),
        StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(5)),
        EndedAt = reader.IsDBNull(6) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
        UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(7)),
        DurationMs = reader.GetInt64(8),
        InputTokens = reader.GetInt64(9),
        OutputTokens = reader.GetInt64(10),
        CachedTokens = reader.GetInt64(11),
        ThoughtTokens = reader.GetInt64(12),
        TotalTokens = reader.GetInt64(13),
        EstimatedCostUsd = reader.IsDBNull(14) ? null : reader.GetDouble(14),
        TotalToolCalls = reader.GetInt32(15),
        ToolCountsByCategoryJson = reader.IsDBNull(16) ? "{}" : reader.GetString(16),
        FailedToolCalls = reader.GetInt32(17),
        TurnCount = reader.GetInt32(18),
        RetryCount = reader.GetInt32(19),
        ExitReason = reader.IsDBNull(20) ? SessionExitReasons.Active : reader.GetString(20),
    };
}
