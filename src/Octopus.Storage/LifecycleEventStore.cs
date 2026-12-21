using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Storage;

/// <summary>
/// SQLite WAL store for cursor-resumable, privacy-minimal agent lifecycle events (<c>&lt;DataDirectory&gt;/events/lifecycle.db</c>).
/// Enforces <c>0700</c>/<c>0600</c> Unix permissions, bounded retention (TTL + max rows), epoch-tagged cursors for
/// gap/expiry detection, and per-project immediate purge on opt-in revocation (Issue #367).
/// </summary>
public sealed class LifecycleEventStore : ILifecycleEventStore, IDisposable
{
    public const int DefaultRetentionDays = 7;
    public const int DefaultMaxEvents = 10_000;
    public const int DefaultReadLimit = 100;
    public const int MaxReadLimit = 500;
    private const int AutoPruneEveryWrites = 64;
    private const string CursorPrefix = "v1:";
    private const string MetaLogEpoch = "log_epoch";
    private const string MetaPrunedThroughSeq = "pruned_through_seq";

    private readonly Lock _gate = new();
    private readonly int _retentionDays;
    private readonly int _maxEvents;
    private readonly TimeProvider _timeProvider;
    private readonly string _connectionString;
    private SqliteConnection? _connection;
    private bool _schemaInitialized;
    private bool _walPermissionsEnforced;
    private string? _logEpoch;
    private long _prunedThroughSeq;
    private int _writesSincePrune;
    private bool _disposed;

    public LifecycleEventStore(
        IAppPaths paths,
        int retentionDays = DefaultRetentionDays,
        int maxEvents = DefaultMaxEvents,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _retentionDays = Math.Max(1, retentionDays);
        _maxEvents = Math.Max(1, maxEvents);
        _timeProvider = timeProvider ?? TimeProvider.System;

        var dataDir = UnixFile.EnsurePrivateDirectory(paths.DataDirectory);
        var eventsDir = UnixFile.EnsurePrivateDirectory(Path.Combine(dataDir, "events"));
        DatabasePath = Path.Combine(eventsDir, "lifecycle.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString();
    }

    public string DatabasePath { get; }
    public int RetentionDays => _retentionDays;
    public int MaxEvents => _maxEvents;

    public AgentLifecycleEvent Append(AgentLifecycleEventInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (string.IsNullOrWhiteSpace(input.ProjectId)) throw new ArgumentException("ProjectId is required.", nameof(input));
        if (string.IsNullOrWhiteSpace(input.SessionId)) throw new ArgumentException("SessionId is required.", nameof(input));
        if (!AgentLifecycleEventKind.IsValid(input.Kind)) throw new ArgumentException($"Unsupported lifecycle event kind '{input.Kind}'.", nameof(input));

        var occurredAt = (input.OccurredAt ?? _timeProvider.GetUtcNow()).ToUniversalTime();
        var occurredAtMs = occurredAt.ToUnixTimeMilliseconds();
        var eventId = Guid.NewGuid().ToString("N");
        var surface = AgentLifecycleSurface.Normalize(input.Surface);
        var agentId = string.IsNullOrWhiteSpace(input.AgentId) ? "unknown" : input.AgentId.Trim();
        var turnId = string.IsNullOrWhiteSpace(input.TurnId) ? null : input.TurnId.Trim();
        var waitReason = input.Kind == AgentLifecycleEventKind.TurnWaiting
            ? AgentWaitReason.Normalize(input.WaitReason)
            : null;
        var failureKind = input.Kind == AgentLifecycleEventKind.TurnFailed
            ? AgentLifecycleFailureKind.Normalize(input.FailureKind)
            : null;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var connection = GetConnectionLocked();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO lifecycle_events (
                    event_id, occurred_at_ms, project_id, session_id, agent_id,
                    surface, kind, turn_id, wait_reason, failure_kind
                ) VALUES (
                    @event_id, @occurred_at_ms, @project_id, @session_id, @agent_id,
                    @surface, @kind, @turn_id, @wait_reason, @failure_kind
                );
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("@event_id", eventId);
            cmd.Parameters.AddWithValue("@occurred_at_ms", occurredAtMs);
            cmd.Parameters.AddWithValue("@project_id", input.ProjectId.Trim());
            cmd.Parameters.AddWithValue("@session_id", input.SessionId.Trim());
            cmd.Parameters.AddWithValue("@agent_id", agentId);
            cmd.Parameters.AddWithValue("@surface", surface);
            cmd.Parameters.AddWithValue("@kind", input.Kind);
            cmd.Parameters.AddWithValue("@turn_id", (object?)turnId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@wait_reason", (object?)waitReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@failure_kind", (object?)failureKind ?? DBNull.Value);

            var seq = Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            EnsureWalPermissionsLocked();

            if (++_writesSincePrune >= AutoPruneEveryWrites)
            {
                _writesSincePrune = 0;
                PruneLocked(connection);
            }

            var cursor = FormatCursor(_logEpoch!, seq);
            return new AgentLifecycleEvent(
                Sequence: seq,
                Cursor: cursor,
                EventId: eventId,
                OccurredAt: DateTimeOffset.FromUnixTimeMilliseconds(occurredAtMs),
                ProjectId: input.ProjectId.Trim(),
                SessionId: input.SessionId.Trim(),
                AgentId: agentId,
                Surface: surface,
                Kind: input.Kind,
                TurnId: turnId,
                WaitReason: waitReason,
                FailureKind: failureKind);
        }
    }

    public LifecycleEventReadResult Read(
        string? cursor,
        IReadOnlyCollection<string> allowedProjectIds,
        int limit = DefaultReadLimit,
        bool fromStart = false)
    {
        ArgumentNullException.ThrowIfNull(allowedProjectIds);
        var clampedLimit = Math.Clamp(limit, 1, MaxReadLimit);

        lock (_gate)
        {
            if (_disposed)
            {
                return new LifecycleEventReadResult([], "", false, false, null, 0, _retentionDays);
            }

            var connection = GetConnectionLocked();
            var epoch = _logEpoch!;
            var (oldestSeq, latestSeq) = GetSequenceBoundsLocked(connection);
            var tailCursor = FormatCursor(epoch, latestSeq);
            var oldestCursor = oldestSeq is { } minSeq ? FormatCursor(epoch, minSeq) : null;

            long afterSeq;
            if (string.IsNullOrWhiteSpace(cursor))
            {
                if (!fromStart)
                {
                    return new LifecycleEventReadResult([], tailCursor, false, false, oldestCursor, latestSeq, _retentionDays);
                }
                afterSeq = 0;
            }
            else if (!TryParseCursor(cursor, out var parsedEpoch, out var parsedSeq)
                || !string.Equals(parsedEpoch, epoch, StringComparison.Ordinal)
                || parsedSeq < _prunedThroughSeq
                || parsedSeq > latestSeq)
            {
                return new LifecycleEventReadResult([], tailCursor, false, CursorExpired: true, oldestCursor, latestSeq, _retentionDays);
            }
            else
            {
                afterSeq = parsedSeq;
            }

            if (allowedProjectIds.Count == 0)
            {
                return new LifecycleEventReadResult([], tailCursor, false, false, oldestCursor, latestSeq, _retentionDays);
            }

            List<string> normalizedProjects = [with(capacity: allowedProjectIds.Count)];
            foreach (var projectId in allowedProjectIds)
            {
                if (!string.IsNullOrWhiteSpace(projectId))
                {
                    normalizedProjects.Add(projectId.Trim());
                }
            }
            if (normalizedProjects.Count == 0)
            {
                return new LifecycleEventReadResult([], tailCursor, false, false, oldestCursor, latestSeq, _retentionDays);
            }

            using var cmd = connection.CreateCommand();
            var sb = new StringBuilder();
            sb.Append("""
                SELECT seq, event_id, occurred_at_ms, project_id, session_id, agent_id,
                       surface, kind, turn_id, wait_reason, failure_kind
                FROM lifecycle_events
                WHERE seq > @after_seq AND project_id IN (
                """);
            cmd.Parameters.AddWithValue("@after_seq", afterSeq);
            for (var i = 0; i < normalizedProjects.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var paramName = $"@p{i}";
                sb.Append(paramName);
                cmd.Parameters.AddWithValue(paramName, normalizedProjects[i]);
            }
            sb.Append(") ORDER BY seq ASC LIMIT @fetch_limit;");
            cmd.Parameters.AddWithValue("@fetch_limit", clampedLimit + 1);
            cmd.CommandText = sb.ToString();

            var events = new List<AgentLifecycleEvent>(Math.Min(clampedLimit, 64));
            var hasMore = false;
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (events.Count == clampedLimit)
                    {
                        hasMore = true;
                        break;
                    }
                    var seq = reader.GetInt64(0);
                    events.Add(new AgentLifecycleEvent(
                        Sequence: seq,
                        Cursor: FormatCursor(epoch, seq),
                        EventId: reader.GetString(1),
                        OccurredAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                        ProjectId: reader.GetString(3),
                        SessionId: reader.GetString(4),
                        AgentId: reader.GetString(5),
                        Surface: reader.GetString(6),
                        Kind: reader.GetString(7),
                        TurnId: reader.IsDBNull(8) ? null : reader.GetString(8),
                        WaitReason: reader.IsDBNull(9) ? null : reader.GetString(9),
                        FailureKind: reader.IsDBNull(10) ? null : reader.GetString(10)));
                }
            }

            var nextCursor = hasMore
                ? events[^1].Cursor
                : tailCursor;

            return new LifecycleEventReadResult(
                Events: events,
                NextCursor: nextCursor,
                HasMore: hasMore,
                CursorExpired: false,
                OldestCursor: oldestCursor,
                LatestSequence: latestSeq,
                RetentionDays: _retentionDays);
        }
    }

    public string GetTailCursor()
    {
        lock (_gate)
        {
            if (_disposed) return "";
            var connection = GetConnectionLocked();
            var (_, latestSeq) = GetSequenceBoundsLocked(connection);
            return FormatCursor(_logEpoch!, latestSeq);
        }
    }

    public int PurgeProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) return 0;

        lock (_gate)
        {
            if (_disposed) return 0;
            var connection = GetConnectionLocked();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM lifecycle_events WHERE project_id = @project_id;";
            cmd.Parameters.AddWithValue("@project_id", projectId.Trim());
            return cmd.ExecuteNonQuery();
        }
    }

    public int Prune()
    {
        lock (_gate)
        {
            if (_disposed) return 0;
            var connection = GetConnectionLocked();
            return PruneLocked(connection);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _connection?.Dispose();
            _connection = null;
        }
    }

    internal static string FormatCursor(string epoch, long sequence) =>
        string.Concat(CursorPrefix, epoch, ":", sequence.ToString(CultureInfo.InvariantCulture));

    internal static bool TryParseCursor(string? cursor, out string epoch, out long sequence)
    {
        epoch = "";
        sequence = 0;
        if (string.IsNullOrWhiteSpace(cursor)) return false;
        var span = cursor.AsSpan().Trim();
        if (!span.StartsWith(CursorPrefix, StringComparison.Ordinal)) return false;
        var rest = span[CursorPrefix.Length..];
        var sep = rest.IndexOf(':');
        if (sep <= 0 || sep >= rest.Length - 1) return false;
        var epochSpan = rest[..sep];
        var seqSpan = rest[(sep + 1)..];
        if (!long.TryParse(seqSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
        {
            return false;
        }
        epoch = epochSpan.ToString();
        sequence = parsed;
        return true;
    }

    private SqliteConnection GetConnectionLocked()
    {
        if (_connection is not null && _schemaInitialized) return _connection;

        var connection = _connection ?? new SqliteConnection(_connectionString);
        if (connection.State != System.Data.ConnectionState.Open)
        {
            connection.Open();
        }
        _connection = connection;

        if (!_schemaInitialized)
        {
            using var pragma = connection.CreateCommand();
            pragma.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;
                """;
            pragma.ExecuteNonQuery();

            using var schema = connection.CreateCommand();
            schema.CommandText = """
                CREATE TABLE IF NOT EXISTS lifecycle_meta (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS lifecycle_events (
                    seq INTEGER PRIMARY KEY AUTOINCREMENT,
                    event_id TEXT NOT NULL,
                    occurred_at_ms INTEGER NOT NULL,
                    project_id TEXT NOT NULL,
                    session_id TEXT NOT NULL,
                    agent_id TEXT NOT NULL,
                    surface TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    turn_id TEXT NULL,
                    wait_reason TEXT NULL,
                    failure_kind TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_lifecycle_events_project_seq
                    ON lifecycle_events (project_id, seq);
                CREATE INDEX IF NOT EXISTS idx_lifecycle_events_occurred_at
                    ON lifecycle_events (occurred_at_ms);
                """;
            schema.ExecuteNonQuery();

            _logEpoch = ReadMetaLocked(connection, MetaLogEpoch);
            if (string.IsNullOrWhiteSpace(_logEpoch))
            {
                _logEpoch = Guid.NewGuid().ToString("N");
                WriteMetaLocked(connection, MetaLogEpoch, _logEpoch);
            }

            var prunedText = ReadMetaLocked(connection, MetaPrunedThroughSeq);
            _prunedThroughSeq = long.TryParse(prunedText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPruned)
                ? parsedPruned
                : 0;

            UnixFile.StripGroupAndOtherPermissions(DatabasePath);
            EnsureWalPermissionsLocked();
            _schemaInitialized = true;
        }

        return connection;
    }

    private void EnsureWalPermissionsLocked()
    {
        if (_walPermissionsEnforced) return;
        var wal = DatabasePath + "-wal";
        var shm = DatabasePath + "-shm";
        if (File.Exists(wal)) UnixFile.StripGroupAndOtherPermissions(wal);
        if (File.Exists(shm)) UnixFile.StripGroupAndOtherPermissions(shm);
        if (File.Exists(wal) && File.Exists(shm))
        {
            _walPermissionsEnforced = true;
        }
    }

    private int PruneLocked(SqliteConnection connection)
    {
        var cutoffMs = _timeProvider.GetUtcNow().AddDays(-_retentionDays).ToUnixTimeMilliseconds();
        var maxPrunedSeq = _prunedThroughSeq;
        var totalDeleted = 0;

        using var tx = connection.BeginTransaction();

        using (var ttlMaxCmd = connection.CreateCommand())
        {
            ttlMaxCmd.Transaction = tx;
            ttlMaxCmd.CommandText = "SELECT MAX(seq) FROM lifecycle_events WHERE occurred_at_ms < @cutoff_ms;";
            ttlMaxCmd.Parameters.AddWithValue("@cutoff_ms", cutoffMs);
            var scalar = ttlMaxCmd.ExecuteScalar();
            if (scalar is long ttlMax && ttlMax > maxPrunedSeq)
            {
                maxPrunedSeq = ttlMax;
            }
        }

        using (var ttlDelCmd = connection.CreateCommand())
        {
            ttlDelCmd.Transaction = tx;
            ttlDelCmd.CommandText = "DELETE FROM lifecycle_events WHERE occurred_at_ms < @cutoff_ms;";
            ttlDelCmd.Parameters.AddWithValue("@cutoff_ms", cutoffMs);
            totalDeleted += ttlDelCmd.ExecuteNonQuery();
        }

        long count;
        using (var countCmd = connection.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT COUNT(*) FROM lifecycle_events;";
            count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        if (count > _maxEvents)
        {
            var excess = count - _maxEvents;
            long? overflowCutoffSeq = null;
            using (var cutoffCmd = connection.CreateCommand())
            {
                cutoffCmd.Transaction = tx;
                cutoffCmd.CommandText = """
                    SELECT MAX(seq) FROM (
                        SELECT seq FROM lifecycle_events ORDER BY seq ASC LIMIT @excess
                    );
                    """;
                cutoffCmd.Parameters.AddWithValue("@excess", excess);
                var scalar = cutoffCmd.ExecuteScalar();
                if (scalar is long seq) overflowCutoffSeq = seq;
            }

            if (overflowCutoffSeq is { } cutSeq)
            {
                if (cutSeq > maxPrunedSeq) maxPrunedSeq = cutSeq;
                using var delOverflow = connection.CreateCommand();
                delOverflow.Transaction = tx;
                delOverflow.CommandText = "DELETE FROM lifecycle_events WHERE seq <= @cut_seq;";
                delOverflow.Parameters.AddWithValue("@cut_seq", cutSeq);
                totalDeleted += delOverflow.ExecuteNonQuery();
            }
        }

        if (maxPrunedSeq > _prunedThroughSeq)
        {
            WriteMetaLocked(connection, MetaPrunedThroughSeq, maxPrunedSeq.ToString(CultureInfo.InvariantCulture), tx);
            _prunedThroughSeq = maxPrunedSeq;
        }

        tx.Commit();
        return totalDeleted;
    }

    private static (long? OldestSeq, long LatestSeq) GetSequenceBoundsLocked(SqliteConnection connection)
    {
        long? oldest = null;
        long latest = 0;
        using (var boundsCmd = connection.CreateCommand())
        {
            boundsCmd.CommandText = "SELECT MIN(seq), MAX(seq) FROM lifecycle_events;";
            using var reader = boundsCmd.ExecuteReader();
            if (reader.Read())
            {
                if (!reader.IsDBNull(0)) oldest = reader.GetInt64(0);
                if (!reader.IsDBNull(1)) latest = reader.GetInt64(1);
            }
        }

        // Also check sqlite_sequence so LatestSeq never moves backwards after PurgeProject or Prune.
        using (var seqCmd = connection.CreateCommand())
        {
            seqCmd.CommandText = "SELECT seq FROM sqlite_sequence WHERE name = 'lifecycle_events';";
            var scalar = seqCmd.ExecuteScalar();
            if (scalar is long sqliteSeq && sqliteSeq > latest)
            {
                latest = sqliteSeq;
            }
        }

        return (oldest, latest);
    }

    private static string? ReadMetaLocked(SqliteConnection connection, string key)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM lifecycle_meta WHERE key = @key;";
        cmd.Parameters.AddWithValue("@key", key);
        return cmd.ExecuteScalar() as string;
    }

    private static void WriteMetaLocked(SqliteConnection connection, string key, string value, SqliteTransaction? tx = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO lifecycle_meta (key, value) VALUES (@key, @value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@value", value);
        cmd.ExecuteNonQuery();
    }
}
