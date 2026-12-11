using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Octopus.Agents.Sessions;

/// <summary>
/// Reads OpenCode's saved conversations from <c>opencode.db</c> (v1.19+/v2 storage): sessions are indexed in the
/// <c>session</c> table, user/assistant envelopes in <c>message</c>, and their text and tool parts in <c>part</c>.
/// Child sessions (subagents) and archived sessions are left out.
/// </summary>
public sealed class OpenCodeSessionSource : ISessionSource
{
    public const string Id = "opencode";

    private const int MaxTitleLength = 80;
    private const int MaxToolInputLength = 200;
    private const int MaxToolOutputLength = 4 * 1024;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public string AgentId => Id;

    public string? DefaultDirectory(string home)
    {
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var root = !string.IsNullOrWhiteSpace(xdg) ? xdg : Path.Combine(home, ".local", "share");
        return Path.Combine(root, "opencode");
    }

    public Task<IReadOnlyList<AgentSessionInfo>> ListAsync(string accountDirectory, string projectPath, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentSessionInfo>>(() => List(accountDirectory, projectPath, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<AgentSessionInfo>> ListAllAsync(string accountDirectory, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentSessionInfo>>(() => List(accountDirectory, projectPath: null, cancellationToken), cancellationToken);

    public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(session, cancellationToken), cancellationToken);

    internal static string DatabasePath(string accountDirectory)
    {
        var custom = Environment.GetEnvironmentVariable("OPENCODE_DB");
        if (!string.IsNullOrWhiteSpace(custom) && custom != ":memory:")
        {
            return Path.IsPathRooted(custom) ? custom : Path.Combine(accountDirectory, custom);
        }
        return Path.Combine(accountDirectory, "opencode.db");
    }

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
        var dbPath = DatabasePath(accountDirectory);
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
                        SELECT id, directory, title, model, time_created, time_updated
                        FROM session
                        WHERE (parent_id IS NULL OR parent_id = '')
                          AND time_archived IS NULL
                        ORDER BY time_updated DESC
                        """;
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        var directory = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        rows.Add(new SessionRow(
                            reader.GetString(0),
                            string.IsNullOrWhiteSpace(directory) ? null : directory,
                            reader.IsDBNull(2) ? null : reader.GetString(2),
                            reader.IsDBNull(3) ? null : reader.GetString(3),
                            reader.GetInt64(4),
                            reader.GetInt64(5)));
                    }
                }

                List<AgentSessionInfo> built = [with(capacity: rows.Count)];
                foreach (var row in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    var summary = ReadMessageSummary(connection, row.Id, ct);
                    if (summary.UserCount + summary.AssistantCount == 0) continue;
                    var title = NonEmpty(row.Title) ?? Shorten(summary.FirstPrompt) ?? row.Id;
                    var preview = summary.LastAssistant;
                    var previewRole = preview is not null ? "assistant" : null;
                    built.Add(new AgentSessionInfo(
                        Id,
                        accountDirectory,
                        row.Id,
                        title,
                        UnixMilliseconds(row.CreatedAt),
                        UnixMilliseconds(row.UpdatedAt),
                        summary.UserCount + summary.AssistantCount,
                        summary.Model ?? ModelOf(row.ModelJson),
                        GitBranch: null,
                        dbPath,
                        WorkingDirectory: row.Directory,
                        Summary: preview,
                        SummaryRole: previewRole));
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
        var dbPath = File.Exists(session.FilePath) ? session.FilePath : DatabasePath(session.AccountDirectory);
        using var connection = OpenReadOnly(dbPath);
        var messageRoles = new Dictionary<string, string?>(StringComparer.Ordinal);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT id, data
                FROM message
                WHERE session_id = $sid
                """;
            command.Parameters.AddWithValue("$sid", session.SessionId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.IsDBNull(1)) continue;
                using var doc = JsonDocument.Parse(reader.GetString(1));
                messageRoles[reader.GetString(0)] = Str(doc.RootElement, "role");
            }
        }

        var turns = new List<TurnBuilder>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT message_id, time_created, data
                FROM part
                WHERE session_id = $sid
                ORDER BY time_created, id
                """;
            command.Parameters.AddWithValue("$sid", session.SessionId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (reader.IsDBNull(2) || !messageRoles.TryGetValue(reader.GetString(0), out var role)) continue;
                AddPart(turns, role, reader.GetInt64(1), reader.GetString(2));
            }
        }
        return new SessionTranscript(session, turns.ConvertAll(static t => t.Build()));
    }

    private static void AddPart(List<TurnBuilder> turns, string? role, long partTime, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var part = doc.RootElement;
        if (part.ValueKind != JsonValueKind.Object) return;
        var time = UnixMilliseconds(partTime);
        switch (Str(part, "type"))
        {
            case "text" when Str(part, "text") is { Length: > 0 } text && !string.IsNullOrWhiteSpace(text):
                if (role == "user") turns.Add(new TurnBuilder(SessionTurnRole.User, time) { Text = text.Trim() });
                else if (role == "assistant") turns.Add(new TurnBuilder(SessionTurnRole.Assistant, time) { Text = text.Trim() });
                break;
            case "tool" when role == "assistant":
                var state = part.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.Object ? s : default;
                var input = state.ValueKind == JsonValueKind.Object && state.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object ? i : default;
                var name = Str(part, "tool") ?? "tool";
                var inputSummary = input.ValueKind == JsonValueKind.Object ? SummarizeArgs(input) : "";
                var stateTitle = state.ValueKind == JsonValueKind.Object ? Str(state, "title") : null;
                var tool = new TurnBuilder(SessionTurnRole.Tool, time)
                {
                    ToolName = name,
                    Text = inputSummary.Length > 0 ? inputSummary : (stateTitle ?? ""),
                    Files = input.ValueKind == JsonValueKind.Object ? FilesOf(name, input) : null,
                };
                if (state.ValueKind == JsonValueKind.Object
                    && (Str(state, "output") ?? Str(state, "error")) is { Length: > 0 } output)
                {
                    tool.Output = Cut(output.Trim(), MaxToolOutputLength);
                }
                turns.Add(tool);
                break;
        }
    }

    private sealed record SessionRow(string Id, string? Directory, string? Title, string? ModelJson, long CreatedAt, long UpdatedAt);
    private sealed record MessageSummary(int UserCount, int AssistantCount, string? FirstPrompt, string? LastAssistant, string? Model);

    private static MessageSummary ReadMessageSummary(SqliteConnection connection, string sessionId, CancellationToken ct)
    {
        var users = 0;
        var assistants = 0;
        string? firstPrompt = null;
        string? lastAssistant = null;
        string? model = null;
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.data,
                   (SELECT p.data FROM part p
                    WHERE p.message_id = m.id AND json_extract(p.data, '$.type') = 'text'
                    ORDER BY p.time_created, p.id LIMIT 1)
            FROM message m
            WHERE m.session_id = $sid
            ORDER BY m.time_created, m.id
            """;
        command.Parameters.AddWithValue("$sid", sessionId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (reader.IsDBNull(0)) continue;
            using var doc = JsonDocument.Parse(reader.GetString(0));
            var root = doc.RootElement;
            var role = Str(root, "role");
            string? text = null;
            if (!reader.IsDBNull(1))
            {
                using var partDoc = JsonDocument.Parse(reader.GetString(1));
                text = Str(partDoc.RootElement, "text");
            }
            if (role == "user" && !string.IsNullOrWhiteSpace(text))
            {
                users++;
                firstPrompt ??= Shorten(text);
            }
            else if (role == "assistant")
            {
                assistants++;
                model = Str(root, "modelID") ?? model;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    lastAssistant = Shorten(text);
                }
            }
        }
        return new MessageSummary(users, assistants, firstPrompt, lastAssistant, model);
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

    private static string? ModelOf(string? modelJson)
    {
        if (string.IsNullOrWhiteSpace(modelJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(modelJson);
            return Str(doc.RootElement, "id") ?? Str(doc.RootElement, "modelID");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string SummarizeArgs(JsonElement args)
    {
        foreach (var key in (ReadOnlySpan<string>)["command", "filePath", "file_path", "path", "query", "url", "pattern", "description"])
        {
            if (ArgString(args, key) is { Length: > 0 } value) return OneLine(value, MaxToolInputLength);
        }
        return OneLine(args.GetRawText(), MaxToolInputLength);
    }

    private static IReadOnlyList<string>? FilesOf(string tool, JsonElement args)
    {
        if (tool is not ("write" or "edit" or "patch" or "multiedit")) return null;
        var path = ArgString(args, "filePath") ?? ArgString(args, "file_path") ?? ArgString(args, "path");
        return string.IsNullOrWhiteSpace(path) ? null : [path];
    }

    private static string? ArgString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool SamePath(string? a, string? b) =>
        string.Equals(NormalizePath(a), NormalizePath(b), PathComparison);

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var normalized = OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
        return normalized.Length > 1 ? normalized.TrimEnd('/', '\\') is { Length: > 0 } trimmed ? trimmed : normalized[..1] : normalized;
    }

    private static DateTimeOffset UnixMilliseconds(long value)
    {
        try { return DateTimeOffset.FromUnixTimeMilliseconds(value); }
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
