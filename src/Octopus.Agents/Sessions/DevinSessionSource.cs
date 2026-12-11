using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Octopus.Agents.Sessions;

/// <summary>
/// Reads Devin CLI's saved conversations from <c>&lt;data&gt;/sessions.db</c>. Devin keeps messages as a parent-linked
/// tree; a session's <c>main_chain_id</c> is the leaf of the active branch, so both listing and transcripts walk that
/// chain backwards instead of counting copied or abandoned branches.
/// </summary>
public sealed class DevinSessionSource : ISessionSource
{
    public const string Id = "devin";

    private const int MaxTitleLength = 80;
    private const int MaxToolInputLength = 200;
    private const int MaxToolOutputLength = 4 * 1024;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string AgentId => Id;

    public string? DefaultDirectory(string home)
    {
        var custom = Environment.GetEnvironmentVariable("DEVIN_SESSIONS_DIR");
        if (!string.IsNullOrWhiteSpace(custom)) return custom;
        if (OperatingSystem.IsWindows())
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(roaming.Length > 0 ? roaming : home, "devin", "cli");
        }
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        return Path.Combine(!string.IsNullOrWhiteSpace(xdg) ? xdg : Path.Combine(home, ".local", "share"), "devin", "cli");
    }

    public Task<IReadOnlyList<AgentSessionInfo>> ListAsync(string accountDirectory, string projectPath, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentSessionInfo>>(() => List(accountDirectory, projectPath, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<AgentSessionInfo>> ListAllAsync(string accountDirectory, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentSessionInfo>>(() => List(accountDirectory, projectPath: null, cancellationToken), cancellationToken);

    public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(session, cancellationToken), cancellationToken);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedDbSessions> _dbCache = new(StringComparer.Ordinal);
    private sealed record CachedDbSessions(long Length, long WriteTicks, long WalLength, long WalTicks, IReadOnlyList<AgentSessionInfo> Sessions);

    private static (long Length, long WriteTicks, long WalLength, long WalTicks) ReadDbStamp(string dbPath)
    {
        var dbInfo = new FileInfo(dbPath);
        var walInfo = new FileInfo(dbPath + "-wal");
        return (
            dbInfo.Exists ? dbInfo.Length : -1,
            dbInfo.Exists ? dbInfo.LastWriteTimeUtc.Ticks : 0,
            walInfo.Exists ? walInfo.Length : -1,
            walInfo.Exists ? walInfo.LastWriteTimeUtc.Ticks : 0);
    }

    private List<AgentSessionInfo> List(string accountDirectory, string? projectPath, CancellationToken ct)
    {
        var dbPath = Path.Combine(accountDirectory, "sessions.db");
        if (!File.Exists(dbPath)) return [];
        try
        {
            var stamp = ReadDbStamp(dbPath);
            IReadOnlyList<AgentSessionInfo> allSessions;
            if (_dbCache.TryGetValue(dbPath, out var cached)
                && cached.Length == stamp.Length
                && cached.WriteTicks == stamp.WriteTicks
                && cached.WalLength == stamp.WalLength
                && cached.WalTicks == stamp.WalTicks)
            {
                allSessions = cached.Sessions;
            }
            else
            {
                using var connection = OpenReadOnly(dbPath);
                var rows = new List<SessionRow>();
                using (var command = connection.CreateCommand())
                {
                    command.CommandText = """
                        SELECT id, working_directory, title, model, created_at, last_activity_at, main_chain_id
                        FROM sessions
                        WHERE hidden = 0
                        ORDER BY last_activity_at DESC
                        """;
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        var workingDirectory = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        rows.Add(new SessionRow(
                            reader.GetString(0),
                            string.IsNullOrWhiteSpace(workingDirectory) ? null : workingDirectory,
                            reader.IsDBNull(2) ? null : reader.GetString(2),
                            reader.IsDBNull(3) ? null : reader.GetString(3),
                            reader.GetInt64(4),
                            reader.GetInt64(5),
                            reader.IsDBNull(6) ? null : reader.GetInt64(6)));
                    }
                }

                List<AgentSessionInfo> built = [with(capacity: rows.Count)];
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var summary = ReadChainSummary(connection, row.Id, row.MainChainId, ct);
                    if (summary.UserCount + summary.AssistantCount == 0) continue;
                    var title = NonEmpty(row.Title) ?? Shorten(summary.FirstPrompt) ?? row.Id;
                    built.Add(new AgentSessionInfo(
                        Id,
                        accountDirectory,
                        row.Id,
                        title,
                        UnixSeconds(row.CreatedAt),
                        UnixSeconds(row.UpdatedAt),
                        summary.UserCount + summary.AssistantCount,
                        summary.Model ?? row.Model,
                        GitBranch: null,
                        dbPath,
                        WorkingDirectory: row.WorkingDirectory,
                        Summary: summary.LastAssistant,
                        SummaryRole: summary.LastAssistant is not null ? "assistant" : null));
                }
                built.Sort(static (a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
                if (_dbCache.Count >= 16) _dbCache.Clear();
                _dbCache[dbPath] = new CachedDbSessions(stamp.Length, stamp.WriteTicks, stamp.WalLength, stamp.WalTicks, built);
                allSessions = built;
            }

            if (projectPath is null) return [.. allSessions];
            List<AgentSessionInfo> filtered = [];
            foreach (var item in allSessions)
            {
                if (SamePath(item.WorkingDirectory ?? "", projectPath))
                {
                    filtered.Add(item);
                }
            }
            return filtered;
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private SessionTranscript Read(AgentSessionInfo session, CancellationToken ct)
    {
        var dbPath = File.Exists(session.FilePath) ? session.FilePath : Path.Combine(session.AccountDirectory, "sessions.db");
        using var connection = OpenReadOnly(dbPath);
        long? leaf;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT main_chain_id FROM sessions WHERE id = $id LIMIT 1";
            command.Parameters.AddWithValue("$id", session.SessionId);
            leaf = command.ExecuteScalar() is long value ? value : null;
        }

        var turns = new List<TurnBuilder>();
        Dictionary<string, TurnBuilder> tools = [with(StringComparer.Ordinal)];
        foreach (var row in ReadChainRows(connection, session.SessionId, leaf, ct))
        {
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(row.ChatMessage);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;
            var role = Str(root, "role");
            var time = UnixSeconds(row.CreatedAt);
            if (role == "user")
            {
                if (!IsUserInput(root) || ContentText(root) is not { Length: > 0 } text) continue;
                turns.Add(new TurnBuilder(SessionTurnRole.User, time) { Text = text.Trim() });
                continue;
            }
            if (role == "assistant")
            {
                if (ContentText(root) is { Length: > 0 } reply && !string.IsNullOrWhiteSpace(reply))
                {
                    turns.Add(new TurnBuilder(SessionTurnRole.Assistant, time) { Text = reply.Trim() });
                }
                if (root.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in calls.EnumerateArray())
                    {
                        if (call.ValueKind != JsonValueKind.Object) continue;
                        var tool = new TurnBuilder(SessionTurnRole.Tool, time)
                        {
                            ToolName = Str(call, "name") ?? "tool",
                            Text = call.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object
                                ? SummarizeArgs(args)
                                : "",
                            Files = call.TryGetProperty("arguments", out var fileArgs) && fileArgs.ValueKind == JsonValueKind.Object
                                ? FilesOf(Str(call, "name"), fileArgs)
                                : null,
                        };
                        turns.Add(tool);
                        if (Str(call, "id") is { Length: > 0 } id) tools[id] = tool;
                    }
                }
                continue;
            }
            if (role == "tool")
            {
                var output = ContentText(root);
                if (string.IsNullOrWhiteSpace(output)) continue;
                if (Str(root, "tool_call_id") is { Length: > 0 } id && tools.TryGetValue(id, out var tool))
                {
                    tool.Output = Cut(output.Trim(), MaxToolOutputLength);
                }
            }
        }
        return new SessionTranscript(session, turns.ConvertAll(static t => t.Build()));
    }

    private sealed record SessionRow(string Id, string? WorkingDirectory, string? Title, string? Model, long CreatedAt, long UpdatedAt, long? MainChainId);
    private sealed record ChainSummary(int UserCount, int AssistantCount, string? FirstPrompt, string? LastAssistant, string? Model);
    private sealed record ChainRow(long CreatedAt, string ChatMessage);

    private static ChainSummary ReadChainSummary(SqliteConnection connection, string sessionId, long? leaf, CancellationToken ct)
    {
        var users = 0;
        var assistants = 0;
        string? firstPrompt = null;
        string? lastAssistant = null;
        string? model = null;
        using var command = ChainCommand(connection, sessionId, leaf, summary: true);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var role = reader.IsDBNull(1) ? "" : reader.GetString(1);
            if (role == "user" && Truth(reader.GetValue(2)))
            {
                users++;
                if (firstPrompt is null && !reader.IsDBNull(3))
                {
                    firstPrompt = Shorten(ExtractExtractedContentText(reader.GetString(3)));
                }
            }
            else if (role == "assistant")
            {
                assistants++;
                if (!reader.IsDBNull(4) && reader.GetString(4) is { Length: > 0 } generationModel) model = generationModel;
                if (!reader.IsDBNull(5) && reader.GetString(5) is { Length: > 0 } replyText)
                {
                    var extracted = ExtractExtractedContentText(replyText);
                    var preview = Shorten(extracted);
                    if (!string.IsNullOrEmpty(preview)) lastAssistant = preview;
                }
            }
        }
        return new ChainSummary(users, assistants, firstPrompt, lastAssistant, model);
    }

    private static string? ExtractExtractedContentText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length == 0) return null;
        if (trimmed[0] == '[')
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var text = new StringBuilder();
                    foreach (var block in doc.RootElement.EnumerateArray())
                    {
                        if (block.ValueKind == JsonValueKind.String && block.GetString() is { Length: > 0 } str)
                        {
                            text.Append(text.Length > 0 ? "\n" : "").Append(str);
                        }
                        else if (block.ValueKind == JsonValueKind.Object)
                        {
                            var blockType = Str(block, "type");
                            if (blockType is not (null or "text" or "output_text" or "input_text")) continue;
                            if (Str(block, "text") is { Length: > 0 } part)
                            {
                                text.Append(text.Length > 0 ? "\n" : "").Append(part);
                            }
                        }
                    }
                    return text.Length == 0 ? null : text.ToString();
                }
            }
            catch (JsonException)
            {
            }
        }
        return trimmed;
    }

    private static List<ChainRow> ReadChainRows(SqliteConnection connection, string sessionId, long? leaf, CancellationToken ct)
    {
        var rows = new List<ChainRow>();
        using var command = ChainCommand(connection, sessionId, leaf, summary: false);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (!reader.IsDBNull(1)) rows.Add(new ChainRow(reader.GetInt64(0), reader.GetString(1)));
        }
        return rows;
    }

    private static SqliteCommand ChainCommand(SqliteConnection connection, string sessionId, long? leaf, bool summary)
    {
        var command = connection.CreateCommand();
        var select = summary
            ? """
              m.created_at,
              json_extract(m.chat_message, '$.role'),
              json_extract(m.chat_message, '$.metadata.is_user_input'),
              CASE WHEN json_extract(m.chat_message, '$.role') = 'user'
                    AND json_extract(m.chat_message, '$.metadata.is_user_input') = 1
                   THEN json_extract(m.chat_message, '$.content') END,
              json_extract(m.chat_message, '$.metadata.generation_model'),
              CASE WHEN json_extract(m.chat_message, '$.role') = 'assistant'
                   THEN json_extract(m.chat_message, '$.content') END
              """
            : "m.created_at, m.chat_message";
        // Compaction restarts the parent chain at a fresh system prefix and copies the tail it keeps. A copied node
        // records its immediate source in compact/prior_node_ids (oldest first, direct source last), so the walk jumps
        // from a copy to that source and skips the copy itself. That reconstructs the original conversation instead of
        // losing everything before the first compaction or listing the copied prefix once per compaction.
        const string prior = """
            CASE WHEN json_array_length(json_extract(metadata, '$.extensions."compact/prior_node_ids"')) > 0
                 THEN json_extract(json_extract(metadata, '$.extensions."compact/prior_node_ids"'),
                                   '$[' || (json_array_length(json_extract(metadata, '$.extensions."compact/prior_node_ids"')) - 1) || ']')
            END
            """;
        const string priorM = """
            CASE WHEN json_array_length(json_extract(m.metadata, '$.extensions."compact/prior_node_ids"')) > 0
                 THEN json_extract(json_extract(m.metadata, '$.extensions."compact/prior_node_ids"'),
                                   '$[' || (json_array_length(json_extract(m.metadata, '$.extensions."compact/prior_node_ids"')) - 1) || ']')
            END
            """;
        command.CommandText = $"""
            WITH RECURSIVE chain(node_id, parent_node_id, prior_id, depth) AS (
              SELECT node_id, parent_node_id, {prior}, 0
              FROM message_nodes
              WHERE session_id = $sid AND node_id = COALESCE($leaf, (SELECT MAX(node_id) FROM message_nodes WHERE session_id = $sid))
              UNION ALL
              SELECT m.node_id, m.parent_node_id, {priorM}, c.depth + 1
              FROM message_nodes m
              JOIN chain c ON m.node_id = COALESCE(c.prior_id, c.parent_node_id)
              WHERE m.session_id = $sid AND c.depth < 10000
            )
            SELECT {select}
            FROM chain c
            JOIN message_nodes m ON m.session_id = $sid AND m.node_id = c.node_id
            WHERE c.prior_id IS NULL
            ORDER BY c.depth DESC
            """;
        command.Parameters.AddWithValue("$sid", sessionId);
        command.Parameters.AddWithValue("$leaf", leaf is { } value ? value : DBNull.Value);
        return command;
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

    private static bool IsUserInput(JsonElement message) =>
        message.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
        && metadata.TryGetProperty("is_user_input", out var value) && value.ValueKind == JsonValueKind.True;

    private static string? ContentText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;
        var text = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (Str(block, "text") is { } part) text.Append(text.Length > 0 ? "\n" : "").Append(part);
        }
        return text.ToString();
    }

    private static string SummarizeArgs(JsonElement args)
    {
        foreach (var key in (ReadOnlySpan<string>)["command", "file_path", "path", "query", "url", "pattern", "task", "title", "skill"])
        {
            if (ArgString(args, key) is { Length: > 0 } value) return OneLine(value, MaxToolInputLength);
        }
        return OneLine(args.GetRawText(), MaxToolInputLength);
    }

    private static IReadOnlyList<string>? FilesOf(string? tool, JsonElement args)
    {
        if (tool is not ("edit" or "write")) return null;
        var path = ArgString(args, "file_path") ?? ArgString(args, "path");
        return string.IsNullOrWhiteSpace(path) ? null : [path];
    }

    private static string? ArgString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Truth(object value) => value is long number ? number != 0 : value is bool b && b;

    private static bool SamePath(string? a, string? b) =>
        string.Equals(NormalizePath(a), NormalizePath(b), PathComparison);

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var normalized = OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
        return normalized.Length > 1 ? normalized.TrimEnd('/', '\\') is { Length: > 0 } trimmed ? trimmed : normalized[..1] : normalized;
    }

    private static DateTimeOffset UnixSeconds(long value)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(value); }
        catch (ArgumentOutOfRangeException) { return DateTimeOffset.UnixEpoch; }
    }

    private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? Shorten(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return OneLine(text, MaxTitleLength);
    }

    private static string OneLine(string text, int max)
    {
        var sb = new StringBuilder();
        var space = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                space = sb.Length > 0;
                continue;
            }
            if (char.IsControl(ch)) continue;
            if (space) sb.Append(' ');
            space = false;
            sb.Append(ch);
            if (sb.Length >= max) break;
        }
        return Cut(sb.ToString(), max);
    }

    private static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private sealed class TurnBuilder(SessionTurnRole role, DateTimeOffset? time)
    {
        public string Text { get; set; } = "";
        public string? ToolName { get; set; }
        public string? Output { get; set; }
        public IReadOnlyList<string>? Files { get; set; }

        public SessionTurn Build() => new(role, Text, time, ToolName, Output, Files);
    }
}
