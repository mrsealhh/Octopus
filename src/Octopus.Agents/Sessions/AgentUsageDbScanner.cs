using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Octopus.Agents.Sessions;

/// <summary>
/// One projected LLM usage record from a local SQLite session database. Contains only timing, model, working
/// directory, token counts and optional direct USD cost — never conversation prompts, replies or tool content.
/// </summary>
public sealed record UsageDbRow(
    string Id,
    long TimestampMs,
    string Model,
    string? Cwd,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    double? DirectCostUsd);

/// <summary>One page of incremental usage records scanned from a SQLite session database.</summary>
public sealed record UsageDbScanPage(
    IReadOnlyList<UsageDbRow> Rows,
    long NextCursor,
    bool Done,
    string? NextId = null);

/// <summary>
/// Read-only host scanner that projects token usage records out of Devin CLI's <c>sessions.db</c> and OpenCode's
/// <c>opencode.db</c> so plugins can chart usage history without ever seeing conversation text.
/// </summary>
public static class AgentUsageDbScanner
{
    public const int DefaultLimit = 5000;
    public const int MaxLimit = 50_000;

    public static UsageDbScanPage Scan(
        string dbPath,
        string kind,
        long afterCursor = 0,
        long sinceMs = 0,
        int limit = DefaultLimit,
        string? afterId = null,
        CancellationToken cancellationToken = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, MaxLimit);
        return kind switch
        {
            "devin" => ScanDevin(dbPath, afterCursor, sinceMs, clampedLimit, cancellationToken),
            "opencode" => ScanOpenCode(dbPath, afterCursor, afterId, sinceMs, clampedLimit, cancellationToken),
            _ => throw new ArgumentException($"Unsupported usage database kind '{kind}'.", nameof(kind)),
        };
    }

    private static UsageDbScanPage ScanDevin(
        string dbPath,
        long afterRowId,
        long sinceMs,
        int limit,
        CancellationToken ct)
    {
        if (!File.Exists(dbPath)) return new UsageDbScanPage([], afterRowId, Done: true);
        try
        {
            using var connection = OpenReadOnly(dbPath);
            if (!TableExists(connection, "message_nodes")) return new UsageDbScanPage([], afterRowId, Done: true);

            var hasSessions = TableExists(connection, "sessions");
            var sinceSec = sinceMs > 0 ? sinceMs / 1000 : 0;

            using var cmd = connection.CreateCommand();
            cmd.CommandText = hasSessions
                ? """
                  SELECT
                    m.row_id,
                    m.session_id,
                    m.created_at,
                    json_extract(m.chat_message, '$.metadata.created_at'),
                    COALESCE(NULLIF(json_extract(m.chat_message, '$.metadata.generation_model'), ''), NULLIF(s.model, ''), 'unknown'),
                    s.working_directory,
                    json_extract(m.chat_message, '$.metadata.request_id'),
                    json_extract(m.chat_message, '$.metadata.metrics.input_tokens'),
                    json_extract(m.chat_message, '$.metadata.metrics.output_tokens'),
                    json_extract(m.chat_message, '$.metadata.metrics.cache_read_tokens'),
                    json_extract(m.chat_message, '$.metadata.metrics.cache_creation_tokens')
                  FROM message_nodes m
                  LEFT JOIN sessions s ON s.id = m.session_id
                  WHERE m.row_id > $afterRowId
                    AND m.created_at >= $sinceSec
                    AND json_extract(m.chat_message, '$.role') = 'assistant'
                    AND json_extract(m.chat_message, '$.metadata.metrics') IS NOT NULL
                    AND json_extract(m.metadata, '$.extensions."compact/prior_node_ids"') IS NULL
                  ORDER BY m.row_id ASC
                  LIMIT $limit
                  """
                : """
                  SELECT
                    m.row_id,
                    m.session_id,
                    m.created_at,
                    json_extract(m.chat_message, '$.metadata.created_at'),
                    COALESCE(NULLIF(json_extract(m.chat_message, '$.metadata.generation_model'), ''), 'unknown'),
                    NULL,
                    json_extract(m.chat_message, '$.metadata.request_id'),
                    json_extract(m.chat_message, '$.metadata.metrics.input_tokens'),
                    json_extract(m.chat_message, '$.metadata.metrics.output_tokens'),
                    json_extract(m.chat_message, '$.metadata.metrics.cache_read_tokens'),
                    json_extract(m.chat_message, '$.metadata.metrics.cache_creation_tokens')
                  FROM message_nodes m
                  WHERE m.row_id > $afterRowId
                    AND m.created_at >= $sinceSec
                    AND json_extract(m.chat_message, '$.role') = 'assistant'
                    AND json_extract(m.chat_message, '$.metadata.metrics') IS NOT NULL
                    AND json_extract(m.metadata, '$.extensions."compact/prior_node_ids"') IS NULL
                  ORDER BY m.row_id ASC
                  LIMIT $limit
                  """;
            cmd.Parameters.AddWithValue("$afterRowId", afterRowId);
            cmd.Parameters.AddWithValue("$sinceSec", sinceSec);
            cmd.Parameters.AddWithValue("$limit", limit + 1);

            var rows = new List<UsageDbRow>();
            HashSet<string> seenInBatch = [with(StringComparer.Ordinal)];
            Dictionary<string, HashSet<string>>? priorBySession = null;
            var maxRowId = afterRowId;
            var fetched = 0;

            SqliteCommand? priorQuery = null;
            SqliteParameter? pSid = null;
            try
            {
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    ct.ThrowIfCancellationRequested();
                    if (++fetched > limit)
                    {
                        return new UsageDbScanPage(rows, maxRowId, Done: false);
                    }

                    var rowId = reader.GetInt64(0);
                    if (rowId > maxRowId) maxRowId = rowId;

                    var sessionId = reader.IsDBNull(1) ? "" : reader.GetString(1);
                    var createdAtSec = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
                    var isoCreated = reader.IsDBNull(3) ? null : reader.GetString(3);
                    var model = reader.IsDBNull(4) ? "unknown" : reader.GetString(4);
                    var cwd = reader.IsDBNull(5) ? null : reader.GetString(5);
                    var requestId = reader.IsDBNull(6) ? null : reader.GetString(6);
                    var input = ReadNonNegLong(reader, 7);
                    var output = ReadNonNegLong(reader, 8);
                    var cacheRead = ReadNonNegLong(reader, 9);
                    var cacheWrite = ReadNonNegLong(reader, 10);

                    if (input + output + cacheRead + cacheWrite <= 0) continue;

                    // Devin writes duplicate nodes for one inference request (e.g. null-metadata staging node + committed
                    // node, or branches) that share the exact same request_id. Deduplicate within the page and, on
                    // incremental scans, against rows already scanned (row_id <= afterRowId) in the same session.
                    string id;
                    if (!string.IsNullOrEmpty(requestId))
                    {
                        id = requestId;
                        if (!seenInBatch.Add(requestId)) continue;
                        if (afterRowId > 0 && sessionId.Length > 0)
                        {
                            priorBySession ??= new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                            if (!priorBySession.TryGetValue(sessionId, out var priorSet))
                            {
                                priorQuery ??= CreateDevinPriorSessionRequestsQuery(connection, afterRowId, out pSid);
                                priorSet = LoadDevinPriorRequestIds(priorQuery, pSid!, sessionId, ct);
                                priorBySession[sessionId] = priorSet;
                            }
                            if (priorSet.Contains(requestId)) continue;
                        }
                    }
                    else
                    {
                        id = $"row:{rowId}";
                    }

                    var tsMs = ParseIsoMs(isoCreated) ?? (createdAtSec > 0 ? createdAtSec * 1000L : 0L);
                    if (tsMs <= 0) continue;

                    rows.Add(new UsageDbRow(
                        id,
                        tsMs,
                        string.IsNullOrWhiteSpace(model) ? "unknown" : model,
                        string.IsNullOrWhiteSpace(cwd) ? null : cwd,
                        input,
                        output,
                        cacheRead,
                        cacheWrite,
                        DirectCostUsd: null));
                }
            }
            finally
            {
                priorQuery?.Dispose();
            }

            return new UsageDbScanPage(rows, maxRowId, Done: true);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new UsageDbScanPage([], afterRowId, Done: true);
        }
    }

    private static SqliteCommand CreateDevinPriorSessionRequestsQuery(
        SqliteConnection connection,
        long afterRowId,
        out SqliteParameter sidParam)
    {
        var query = connection.CreateCommand();
        query.CommandText = """
            SELECT DISTINCT json_extract(chat_message, '$.metadata.request_id')
            FROM message_nodes
            WHERE session_id = $sid
              AND row_id <= $afterRowId
              AND json_extract(chat_message, '$.role') = 'assistant'
              AND json_extract(chat_message, '$.metadata.metrics') IS NOT NULL
              AND json_extract(metadata, '$.extensions."compact/prior_node_ids"') IS NULL
              AND json_extract(chat_message, '$.metadata.request_id') IS NOT NULL
            """;
        query.Parameters.AddWithValue("$afterRowId", afterRowId);
        sidParam = query.Parameters.Add("$sid", SqliteType.Text);
        return query;
    }

    private static HashSet<string> LoadDevinPriorRequestIds(
        SqliteCommand query,
        SqliteParameter sidParam,
        string sessionId,
        CancellationToken ct)
    {
        sidParam.Value = sessionId;
        HashSet<string> ids = [with(StringComparer.Ordinal)];
        using var reader = query.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (!reader.IsDBNull(0))
            {
                var reqId = reader.GetString(0);
                if (!string.IsNullOrEmpty(reqId)) ids.Add(reqId);
            }
        }
        return ids;
    }

    private static UsageDbScanPage ScanOpenCode(
        string dbPath,
        long afterUpdatedMs,
        string? afterId,
        long sinceMs,
        int limit,
        CancellationToken ct)
    {
        if (!File.Exists(dbPath)) return new UsageDbScanPage([], afterUpdatedMs, Done: true);
        try
        {
            using var connection = OpenReadOnly(dbPath);
            if (!TableExists(connection, "message")) return new UsageDbScanPage([], afterUpdatedMs, Done: true);

            var hasSessions = TableExists(connection, "session");
            var hasTimeUpdated = ColumnExists(connection, "message", "time_updated");
            var orderExpr = hasTimeUpdated ? "COALESCE(m.time_updated, m.time_created)" : "m.time_created";
            var cursorWhere = !string.IsNullOrEmpty(afterId)
                ? $"({orderExpr} > $afterMs OR ({orderExpr} = $afterMs AND m.id > $afterId))"
                : $"{orderExpr} >= $afterMs";

            using var cmd = connection.CreateCommand();
            cmd.CommandText = hasSessions
                ? $"""
                   SELECT
                     m.id,
                     m.time_created,
                     {orderExpr} AS cursor_ts,
                     s.directory,
                     json_extract(m.data, '$.modelID'),
                     json_extract(m.data, '$.tokens'),
                     json_extract(m.data, '$.cost'),
                     json_extract(m.data, '$.time.completed')
                   FROM message m
                   LEFT JOIN session s ON s.id = m.session_id
                   WHERE {cursorWhere}
                     AND m.time_created >= $sinceMs
                     AND json_extract(m.data, '$.role') = 'assistant'
                   ORDER BY cursor_ts ASC, m.id ASC
                   LIMIT $limit
                   """
                : $"""
                   SELECT
                     m.id,
                     m.time_created,
                     {orderExpr} AS cursor_ts,
                     NULL,
                     json_extract(m.data, '$.modelID'),
                     json_extract(m.data, '$.tokens'),
                     json_extract(m.data, '$.cost'),
                     json_extract(m.data, '$.time.completed')
                   FROM message m
                   WHERE {cursorWhere}
                     AND m.time_created >= $sinceMs
                     AND json_extract(m.data, '$.role') = 'assistant'
                   ORDER BY cursor_ts ASC, m.id ASC
                   LIMIT $limit
                   """;
            cmd.Parameters.AddWithValue("$afterMs", afterUpdatedMs);
            if (!string.IsNullOrEmpty(afterId)) cmd.Parameters.AddWithValue("$afterId", afterId);
            cmd.Parameters.AddWithValue("$sinceMs", sinceMs);
            cmd.Parameters.AddWithValue("$limit", limit + 1);

            var rows = new List<UsageDbRow>();
            var maxCursor = afterUpdatedMs;
            var lastId = afterId;
            var fetched = 0;

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (++fetched > limit)
                {
                    return new UsageDbScanPage(rows, maxCursor, Done: false, NextId: lastId);
                }

                var id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                var createdMs = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);
                var cursorTs = reader.IsDBNull(2) ? createdMs : reader.GetInt64(2);
                if (cursorTs > maxCursor)
                {
                    maxCursor = cursorTs;
                    lastId = id;
                }
                else if (cursorTs == maxCursor)
                {
                    lastId = id;
                }

                var cwd = reader.IsDBNull(3) ? null : reader.GetString(3);
                var model = reader.IsDBNull(4) ? null : reader.GetString(4);
                var tokensJson = reader.IsDBNull(5) ? null : reader.GetString(5);
                var rawCost = ReadPositiveDouble(reader, 6);
                var completedMs = reader.IsDBNull(7) ? 0L : ReadNonNegLong(reader, 7);

                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(tokensJson)) continue;
                if (!TryParseOpenCodeTokens(tokensJson, out var input, out var output, out var cacheRead, out var cacheWrite))
                {
                    continue;
                }
                if (input + output + cacheRead + cacheWrite <= 0) continue;

                var tsMs = completedMs > 0 ? completedMs : createdMs;
                if (tsMs <= 0) continue;

                rows.Add(new UsageDbRow(
                    id,
                    tsMs,
                    string.IsNullOrWhiteSpace(model) ? "unknown" : model,
                    string.IsNullOrWhiteSpace(cwd) ? null : cwd,
                    input,
                    output,
                    cacheRead,
                    cacheWrite,
                    rawCost));
            }

            return new UsageDbScanPage(rows, maxCursor, Done: true, NextId: lastId);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return new UsageDbScanPage([], afterUpdatedMs, Done: true);
        }
    }

    private static bool TryParseOpenCodeTokens(
        string json,
        out long input,
        out long output,
        out long cacheRead,
        out long cacheWrite)
    {
        input = 0;
        output = 0;
        cacheRead = 0;
        cacheWrite = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            input = JsonLong(root, "input");
            // OpenCode separates reasoning tokens from text output tokens; both are output tokens.
            output = JsonLong(root, "output") + JsonLong(root, "reasoning");
            if (root.TryGetProperty("cache", out var cache) && cache.ValueKind == JsonValueKind.Object)
            {
                cacheRead = JsonLong(cache, "read");
                cacheWrite = JsonLong(cache, "write");
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static long JsonLong(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Number) return 0;
        if (prop.TryGetInt64(out var i)) return Math.Max(0, i);
        if (prop.TryGetDouble(out var d) && double.IsFinite(d) && d > 0) return (long)Math.Round(d);
        return 0;
    }

    private static long ReadNonNegLong(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return 0;
        try
        {
            var value = reader.GetValue(ordinal);
            return value switch
            {
                long l => Math.Max(0, l),
                int i => Math.Max(0, i),
                double d when double.IsFinite(d) && d > 0 => (long)Math.Round(d),
                string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => Math.Max(0, parsed),
                _ => 0,
            };
        }
        catch (InvalidCastException)
        {
            return 0;
        }
    }

    private static double? ReadPositiveDouble(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        try
        {
            var value = reader.GetValue(ordinal);
            var number = value switch
            {
                double d => d,
                float f => f,
                long l => l,
                int i => i,
                decimal m => (double)m,
                string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => 0d,
            };
            return double.IsFinite(number) && number > 0 ? number : null;
        }
        catch (InvalidCastException)
        {
            return null;
        }
    }

    private static long? ParseIsoMs(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return null;
        return DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.ToUnixTimeMilliseconds()
            : null;
    }

    private static bool TableExists(SqliteConnection connection, string name)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1";
        cmd.Parameters.AddWithValue("$name", name);
        return cmd.ExecuteScalar() is not null;
    }

    private static bool ColumnExists(SqliteConnection connection, string table, string column)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info({table})";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(1) && string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static SqliteConnection OpenReadOnly(string dbPath)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 2,
        }.ToString();
        var connection = new SqliteConnection(cs);
        connection.Open();
        return connection;
    }
}
