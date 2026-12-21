using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Octopus.Agents.Sessions;

/// <summary>
/// Reads Grok CLI's (<c>grok</c>) saved conversations under <c>&lt;GROK_HOME&gt;/sessions/&lt;encoded-cwd&gt;/&lt;session-id&gt;/</c>:
/// metadata lives in <c>summary.json</c> (titles, timestamps, model, git branch, hidden/subagent flags) and the
/// authoritative ACP update stream lives in <c>updates.jsonl</c>. Group directories URL-encode the working directory
/// (or store the path in <c>.cwd</c> when the encoded name exceeds 255 bytes). Hidden and subagent sessions, as well
/// as empty sessions without user/assistant messages, are skipped.
/// </summary>
public sealed class GrokSessionSource : ISessionSource
{
    public const string Id = "grok";

    public const int MaxTitleLength = 100;
    public const int MaxSummaryLength = 180;
    private const int MaxToolInputLength = 200;
    private const int MaxToolOutputLength = 4 * 1024;
    private const int FastProbeLength = 420;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsMacOS() || OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed record CachedScan(
        long UpdatesLength,
        long UpdatesWriteTicks,
        long SummaryLength,
        long SummaryWriteTicks,
        bool Excluded,
        string SessionId,
        string? Cwd,
        string? Title,
        string? Summary,
        string? SummaryRole,
        DateTimeOffset? StartedAt,
        DateTimeOffset? UpdatedAt,
        int MessageCount,
        string? Model,
        string? GitBranch);

    private readonly ConcurrentDictionary<string, CachedScan> _cache = new(StringComparer.Ordinal);
    private int _fullScans;

    public string AgentId => Id;

    /// <summary>How many session files were parsed from disk (for cache hit tests).</summary>
    internal int FullScans => Volatile.Read(ref _fullScans);

    public string? DefaultDirectory(string home) => Path.Combine(home, ".grok");

    public Task<IReadOnlyList<AgentSessionInfo>> ListAsync(string accountDirectory, string projectPath, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentSessionInfo>>(() => ListInternal(accountDirectory, projectPath, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<AgentSessionInfo>> ListAllAsync(string accountDirectory, CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<AgentSessionInfo>>(() => ListInternal(accountDirectory, projectPath: null, cancellationToken), cancellationToken);

    public Task<SessionTranscript> ReadAsync(AgentSessionInfo session, CancellationToken cancellationToken = default) =>
        Task.Run(() => new SessionTranscript(session, ReadTurnsFromFile(session.FilePath, cancellationToken)), cancellationToken);

    /// <summary>Finds <c>updates.jsonl</c> for <paramref name="sessionId"/> under <paramref name="grokHome"/>/sessions.</summary>
    public static string? FindUpdatesFile(string grokHome, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(grokHome) || !IsPlainId(sessionId)) return null;
        var sessionsRoot = Path.Combine(grokHome, "sessions");
        if (!Directory.Exists(sessionsRoot)) return null;

        try
        {
            foreach (var groupDir in Directory.EnumerateDirectories(sessionsRoot))
            {
                var direct = Path.Combine(groupDir, sessionId, "updates.jsonl");
                if (File.Exists(direct)) return direct;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    /// <summary>Reads conversation turns directly from a Grok <c>updates.jsonl</c> file.</summary>
    public static IReadOnlyList<SessionTurn> ReadTurnsFromFile(string filePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return [];

        var turns = new List<TurnBuilder>();
        var toolsById = new Dictionary<string, TurnBuilder>(StringComparer.Ordinal);
        TurnBuilder? openUser = null;
        TurnBuilder? openAssistant = null;
        int? openUserPromptIndex = null;

        void FlushTextTurns()
        {
            openUser = null;
            openAssistant = null;
            openUserPromptIndex = null;
        }

        ReadJsonlLines(filePath, cancellationToken, skipScanOnlyUpdates: false, root =>
        {
            var envelopeTime = ExtractEnvelopeTimestamp(root);
            if (!TryGetUpdate(root, out var update, out var sessionUpdate)) return;

            switch (sessionUpdate)
            {
                case "user_message_chunk":
                {
                    openAssistant = null;
                    var text = ExtractContentText(update);
                    if (string.IsNullOrEmpty(text)) return;
                    var promptIndex = ExtractPromptIndex(update);
                    var canAppend = openUser is not null
                        && (promptIndex is null || openUserPromptIndex is null || promptIndex == openUserPromptIndex);
                    if (canAppend)
                    {
                        openUser!.AppendText(text);
                    }
                    else
                    {
                        openUser = new TurnBuilder(SessionTurnRole.User, envelopeTime);
                        openUser.AppendText(text);
                        openUserPromptIndex = promptIndex;
                        turns.Add(openUser);
                    }
                    break;
                }

                case "agent_message_chunk":
                {
                    openUser = null;
                    openUserPromptIndex = null;
                    var text = ExtractContentText(update);
                    if (string.IsNullOrEmpty(text)) return;
                    if (openAssistant is not null)
                    {
                        openAssistant.AppendText(text);
                    }
                    else
                    {
                        openAssistant = new TurnBuilder(SessionTurnRole.Assistant, envelopeTime);
                        openAssistant.AppendText(text);
                        turns.Add(openAssistant);
                    }
                    break;
                }

                case "tool_call":
                {
                    FlushTextTurns();
                    var callId = Str(update, "toolCallId") ?? Str(update, "id");
                    var tool = BuildToolTurn(update, envelopeTime);
                    turns.Add(tool);
                    if (!string.IsNullOrEmpty(callId))
                    {
                        toolsById[callId] = tool;
                    }
                    break;
                }

                case "tool_call_update":
                {
                    var callId = Str(update, "toolCallId") ?? Str(update, "id");
                    if (!string.IsNullOrEmpty(callId) && toolsById.TryGetValue(callId, out var existing))
                    {
                        ApplyToolUpdate(existing, update);
                    }
                    else if (HasToolMetadata(update))
                    {
                        FlushTextTurns();
                        var tool = BuildToolTurn(update, envelopeTime);
                        turns.Add(tool);
                        if (!string.IsNullOrEmpty(callId))
                        {
                            toolsById[callId] = tool;
                        }
                    }
                    break;
                }

                case "turn_completed":
                    FlushTextTurns();
                    break;
            }
        });

        var result = new List<SessionTurn>(turns.Count);
        foreach (var builder in turns)
        {
            var trimText = builder.Role is SessionTurnRole.User or SessionTurnRole.Assistant;
            if (builder.Build(trimText) is { } turn)
            {
                result.Add(turn);
            }
        }
        return result;
    }

    private List<AgentSessionInfo> ListInternal(string accountDirectory, string? projectPath, CancellationToken ct)
    {
        var sessionsRoot = Path.Combine(accountDirectory, "sessions");
        if (!Directory.Exists(sessionsRoot)) return [];

        var targetProject = string.IsNullOrWhiteSpace(projectPath) ? null : NormalizePath(projectPath);
        Dictionary<string, AgentSessionInfo> bySessionId = [with(StringComparer.Ordinal)];

        IEnumerable<string> groupDirs;
        try
        {
            groupDirs = Directory.EnumerateDirectories(sessionsRoot);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        foreach (var groupDir in groupDirs)
        {
            ct.ThrowIfCancellationRequested();
            var groupCwd = ResolveGroupCwd(groupDir);
            if (targetProject is not null && groupCwd is not null && !SamePath(groupCwd, targetProject))
            {
                continue;
            }

            IEnumerable<string> sessionDirs;
            try
            {
                sessionDirs = Directory.EnumerateDirectories(groupDir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var sessionDir in sessionDirs)
            {
                ct.ThrowIfCancellationRequested();
                var updatesPath = Path.Combine(sessionDir, "updates.jsonl");
                var scan = ScanCached(sessionDir, updatesPath, groupCwd, ct);
                if (scan is null || scan.Excluded) continue;

                var effectiveCwd = scan.Cwd ?? groupCwd;
                if (targetProject is not null && !SamePath(effectiveCwd, targetProject)) continue;

                var fallbackTime = new DateTimeOffset(scan.UpdatesWriteTicks, TimeSpan.Zero);
                var info = new AgentSessionInfo(
                    Id,
                    accountDirectory,
                    scan.SessionId,
                    scan.Title ?? scan.SessionId,
                    scan.StartedAt ?? scan.UpdatedAt ?? fallbackTime,
                    scan.UpdatedAt ?? fallbackTime,
                    scan.MessageCount,
                    scan.Model,
                    scan.GitBranch,
                    updatesPath,
                    WorkingDirectory: string.IsNullOrWhiteSpace(effectiveCwd) ? null : effectiveCwd,
                    Summary: scan.Summary,
                    SummaryRole: scan.SummaryRole);

                if (!bySessionId.TryGetValue(info.SessionId, out var existing) || info.UpdatedAt > existing.UpdatedAt)
                {
                    bySessionId[info.SessionId] = info;
                }
            }
        }

        var list = bySessionId.Values.ToList();
        list.Sort(static (a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        return list;
    }

    private CachedScan? ScanCached(string sessionDir, string updatesPath, string? groupCwd, CancellationToken ct)
    {
        try
        {
            var updatesInfo = new FileInfo(updatesPath);
            if (!updatesInfo.Exists || updatesInfo.Length == 0) return null;

            var summaryPath = Path.Combine(sessionDir, "summary.json");
            var summaryInfo = new FileInfo(summaryPath);
            var updatesLength = updatesInfo.Length;
            var updatesTicks = updatesInfo.LastWriteTimeUtc.Ticks;
            var summaryLength = summaryInfo.Exists ? summaryInfo.Length : -1L;
            var summaryTicks = summaryInfo.Exists ? summaryInfo.LastWriteTimeUtc.Ticks : 0L;

            if (_cache.TryGetValue(updatesPath, out var cached)
                && cached.UpdatesLength == updatesLength
                && cached.UpdatesWriteTicks == updatesTicks
                && cached.SummaryLength == summaryLength
                && cached.SummaryWriteTicks == summaryTicks)
            {
                return cached;
            }

            Interlocked.Increment(ref _fullScans);
            var scan = ScanSession(
                sessionDir,
                updatesPath,
                summaryPath,
                groupCwd,
                updatesLength,
                updatesTicks,
                summaryLength,
                summaryTicks,
                ct);
            _cache[updatesPath] = scan;
            return scan;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static CachedScan ScanSession(
        string sessionDir,
        string updatesPath,
        string summaryPath,
        string? groupCwd,
        long updatesLength,
        long updatesTicks,
        long summaryLength,
        long summaryTicks,
        CancellationToken ct)
    {
        var meta = summaryLength > 0 ? ReadSummaryMetadata(summaryPath) : default;
        if (meta.Hidden || IsSubagentSessionKind(meta.SessionKind))
        {
            return ExcludedScan(updatesLength, updatesTicks, summaryLength, summaryTicks);
        }

        string? updatesModel = null;
        string? infoTitle = null;
        string? firstPrompt = null;
        string? firstAssistant = null;
        string? lastUser = null;
        string? lastAssistant = null;
        DateTimeOffset? earliest = null;
        DateTimeOffset? latest = null;
        var userCount = 0;
        var assistantCount = 0;

        var openRole = OpenChunkRole.None;
        int? openUserPromptIndex = null;
        var currentUserBuffer = new StringBuilder();
        var currentAssistantBuffer = new StringBuilder();
        var turnRecordedAssistantStep = false;

        void FlushOpenChunks()
        {
            if (openRole == OpenChunkRole.User)
            {
                var full = currentUserBuffer.ToString().Trim();
                currentUserBuffer.Clear();
                if (full.Length > 0)
                {
                    userCount++;
                    firstPrompt ??= Shorten(full, MaxTitleLength);
                    lastUser = Shorten(full, MaxSummaryLength);
                }
            }
            else if (openRole == OpenChunkRole.Assistant)
            {
                var full = currentAssistantBuffer.ToString().Trim();
                currentAssistantBuffer.Clear();
                if (full.Length > 0)
                {
                    assistantCount++;
                    firstAssistant ??= Shorten(full, MaxTitleLength);
                    lastAssistant = Shorten(full, MaxSummaryLength);
                    turnRecordedAssistantStep = true;
                }
            }
            openRole = OpenChunkRole.None;
            openUserPromptIndex = null;
        }

        void RecordTimestamp(DateTimeOffset? ts)
        {
            if (ts is not { } value) return;
            earliest ??= value;
            if (latest is null || value > latest) latest = value;
        }

        ReadJsonlLines(updatesPath, ct, skipScanOnlyUpdates: true, root =>
        {
            RecordTimestamp(ExtractEnvelopeTimestamp(root));
            if (!TryGetUpdate(root, out var update, out var sessionUpdate)) return;

            switch (sessionUpdate)
            {
                case "user_message_chunk":
                {
                    var text = ExtractContentText(update);
                    if (update.TryGetProperty("_meta", out var uMeta) && uMeta.ValueKind == JsonValueKind.Object
                        && Str(uMeta, "modelId") is { Length: > 0 } modelId)
                    {
                        updatesModel = modelId;
                    }
                    if (string.IsNullOrEmpty(text)) return;

                    var promptIndex = ExtractPromptIndex(update);
                    if (openRole == OpenChunkRole.User
                        && (promptIndex is null || openUserPromptIndex is null || promptIndex == openUserPromptIndex))
                    {
                        currentUserBuffer.Append(text);
                    }
                    else
                    {
                        FlushOpenChunks();
                        turnRecordedAssistantStep = false;
                        openRole = OpenChunkRole.User;
                        openUserPromptIndex = promptIndex;
                        currentUserBuffer.Append(text);
                    }
                    break;
                }

                case "agent_message_chunk":
                {
                    var text = ExtractContentText(update);
                    if (string.IsNullOrEmpty(text)) return;
                    if (openRole == OpenChunkRole.Assistant)
                    {
                        currentAssistantBuffer.Append(text);
                    }
                    else
                    {
                        FlushOpenChunks();
                        openRole = OpenChunkRole.Assistant;
                        currentAssistantBuffer.Append(text);
                    }
                    break;
                }

                case "tool_call":
                    FlushOpenChunks();
                    if (!turnRecordedAssistantStep)
                    {
                        assistantCount++;
                        turnRecordedAssistantStep = true;
                    }
                    break;

                case "turn_completed":
                    FlushOpenChunks();
                    turnRecordedAssistantStep = false;
                    break;

                case "session_info_update":
                    if (NonEmpty(Str(update, "title")) is { } updatedTitle)
                    {
                        infoTitle = updatedTitle;
                    }
                    if (ParseTime(Str(update, "updatedAt")) is { } updatedAt)
                    {
                        RecordTimestamp(updatedAt);
                    }
                    break;
            }
        }, onSkippedLine: probe => RecordTimestamp(ExtractEnvelopeTimeFromProbe(probe)));

        FlushOpenChunks();

        var totalMessages = userCount + assistantCount;
        if (totalMessages == 0)
        {
            return ExcludedScan(updatesLength, updatesTicks, summaryLength, summaryTicks);
        }

        var sessionId = NonEmpty(meta.SessionId) ?? Path.GetFileName(sessionDir);
        var cwd = NonEmpty(meta.Cwd) ?? NonEmpty(groupCwd);

        var title = meta.TitleIsManual
            ? NonEmpty(meta.SessionSummary) ?? NonEmpty(meta.GeneratedTitle) ?? infoTitle ?? firstPrompt ?? firstAssistant
            : NonEmpty(meta.GeneratedTitle) ?? NonEmpty(meta.SessionSummary) ?? infoTitle ?? firstPrompt ?? firstAssistant;

        string? summary = null;
        string? summaryRole = null;
        if (!string.IsNullOrWhiteSpace(lastAssistant))
        {
            summary = lastAssistant;
            summaryRole = "assistant";
        }
        else if (NonEmpty(meta.LastTurnSummary) is { } turnSummary)
        {
            summary = Shorten(turnSummary, MaxSummaryLength);
            summaryRole = "assistant";
        }
        else if (!string.IsNullOrWhiteSpace(lastUser) && !string.Equals(lastUser, title, StringComparison.Ordinal))
        {
            summary = lastUser;
            summaryRole = "user";
        }

        var startedAt = meta.CreatedAt ?? earliest;
        var updatedAt = Latest(meta.UpdatedAt, meta.LastActiveAt, latest) ?? startedAt;
        var model = NonEmpty(meta.CurrentModelId) ?? NonEmpty(updatesModel);

        return new CachedScan(
            updatesLength,
            updatesTicks,
            summaryLength,
            summaryTicks,
            Excluded: false,
            sessionId,
            cwd,
            title,
            summary,
            summaryRole,
            startedAt,
            updatedAt,
            totalMessages,
            model,
            NonEmpty(meta.GitBranch));
    }

    private static CachedScan ExcludedScan(long updatesLength, long updatesTicks, long summaryLength, long summaryTicks) =>
        new(updatesLength, updatesTicks, summaryLength, summaryTicks, Excluded: true, "", null, null, null, null, null, null, 0, null, null);

    private readonly record struct SummaryMetadata(
        string? SessionId,
        string? Cwd,
        string? SessionSummary,
        string? GeneratedTitle,
        bool TitleIsManual,
        bool Hidden,
        string? SessionKind,
        string? CurrentModelId,
        string? GitBranch,
        string? LastTurnSummary,
        DateTimeOffset? CreatedAt,
        DateTimeOffset? UpdatedAt,
        DateTimeOffset? LastActiveAt);

    private static SummaryMetadata ReadSummaryMetadata(string summaryPath)
    {
        try
        {
            using var stream = new FileStream(summaryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return default;

            string? id = null;
            string? cwd = null;
            if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                id = Str(info, "id");
                cwd = Str(info, "cwd");
            }
            cwd ??= Str(root, "prompt_display_cwd") ?? Str(root, "source_workspace_dir");

            return new SummaryMetadata(
                id,
                cwd,
                Str(root, "session_summary"),
                Str(root, "generated_title"),
                Bool(root, "title_is_manual") == true,
                Bool(root, "hidden") == true,
                Str(root, "session_kind"),
                Str(root, "current_model_id"),
                Str(root, "head_branch"),
                Str(root, "last_turn_summary"),
                ParseTime(Str(root, "created_at")),
                ParseTime(Str(root, "updated_at")),
                ParseTime(Str(root, "last_active_at")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    private static bool IsSubagentSessionKind(string? kind) =>
        !string.IsNullOrWhiteSpace(kind) && kind.Contains("subagent", StringComparison.OrdinalIgnoreCase);

    internal static string? ResolveGroupCwd(string groupDir)
    {
        try
        {
            var cwdFile = Path.Combine(groupDir, ".cwd");
            if (File.Exists(cwdFile))
            {
                var content = File.ReadAllText(cwdFile, Encoding.UTF8).Trim();
                if (content.Length > 0) return content;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        var name = Path.GetFileName(groupDir.TrimEnd('/', '\\'));
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (!name.Contains('%', StringComparison.Ordinal)) return null;

        try
        {
            var decoded = Uri.UnescapeDataString(name);
            if (decoded.StartsWith('/') || LooksLikeWindowsDrivePath(decoded) || decoded.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return decoded;
            }
        }
        catch (UriFormatException)
        {
        }
        return null;
    }

    private static void ReadJsonlLines(
        string path,
        CancellationToken ct,
        bool skipScanOnlyUpdates,
        Action<JsonElement> handle,
        Action<string>? onSkippedLine = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024);
        var lines = 0;
        while (reader.ReadLine() is { } line)
        {
            if ((++lines & 63) == 0) ct.ThrowIfCancellationRequested();
            if (line.Length == 0 || line[0] != '{') continue;
            if (skipScanOnlyUpdates && IsSkippableScanLine(line))
            {
                onSkippedLine?.Invoke(line.Length <= FastProbeLength ? line : line[..FastProbeLength]);
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    handle(doc.RootElement);
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    internal static bool IsSkippableScanLine(string line)
    {
        var probe = line.Length <= FastProbeLength ? line : line[..FastProbeLength];
        return probe.Contains("\"sessionUpdate\":\"agent_thought_chunk\"", StringComparison.Ordinal)
            || probe.Contains("\"sessionUpdate\": \"agent_thought_chunk\"", StringComparison.Ordinal)
            || probe.Contains("\"sessionUpdate\":\"tool_call_update\"", StringComparison.Ordinal)
            || probe.Contains("\"sessionUpdate\": \"tool_call_update\"", StringComparison.Ordinal)
            || probe.Contains("\"sessionUpdate\":\"available_commands_update\"", StringComparison.Ordinal)
            || probe.Contains("\"sessionUpdate\": \"available_commands_update\"", StringComparison.Ordinal)
            || probe.Contains("\"sessionUpdate\":\"usage_update\"", StringComparison.Ordinal)
            || probe.Contains("\"sessionUpdate\": \"usage_update\"", StringComparison.Ordinal);
    }

    private static bool TryGetUpdate(JsonElement envelope, out JsonElement update, out string sessionUpdate)
    {
        update = default;
        sessionUpdate = "";
        if (!envelope.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object) return false;
        if (!p.TryGetProperty("update", out update) || update.ValueKind != JsonValueKind.Object) return false;
        sessionUpdate = Str(update, "sessionUpdate") ?? "";
        return sessionUpdate.Length > 0;
    }

    private static TurnBuilder BuildToolTurn(JsonElement update, DateTimeOffset? time)
    {
        var name = ResolveToolName(update) ?? "tool";
        var kind = Str(update, "kind");
        var rawInput = TryProp(update, "rawInput") ?? TryProp(update, "args");
        var firstLoc = FirstLocationPath(update);
        var title = NonEmpty(Str(update, "title"));

        string text;
        if (rawInput is { ValueKind: JsonValueKind.Object } inputObj)
        {
            text = SummarizeArgs(inputObj);
        }
        else if (rawInput is { ValueKind: JsonValueKind.String } inputStr && inputStr.GetString() is { Length: > 0 } str)
        {
            text = OneLine(str, MaxToolInputLength);
        }
        else if (firstLoc is not null)
        {
            text = OneLine(firstLoc, MaxToolInputLength);
        }
        else if (title is not null && !string.Equals(title, name, StringComparison.OrdinalIgnoreCase))
        {
            text = OneLine(title, MaxToolInputLength);
        }
        else
        {
            text = "";
        }

        var builder = new TurnBuilder(SessionTurnRole.Tool, time)
        {
            ToolName = name,
            Files = ExtractToolFiles(update, kind, name, rawInput, firstLoc),
        };
        if (text.Length > 0)
        {
            builder.SetText(text);
        }

        if (ExtractToolOutput(update) is { Length: > 0 } output)
        {
            builder.Output = Cut(output, MaxToolOutputLength);
        }
        return builder;
    }

    private static void ApplyToolUpdate(TurnBuilder existing, JsonElement update)
    {
        if ((string.IsNullOrWhiteSpace(existing.ToolName) || existing.ToolName == "tool")
            && ResolveToolName(update) is { } updatedName)
        {
            existing.ToolName = updatedName;
        }

        var kind = Str(update, "kind");
        var rawInput = TryProp(update, "rawInput") ?? TryProp(update, "args");
        var firstLoc = FirstLocationPath(update);

        if (!existing.HasText)
        {
            if (rawInput is { ValueKind: JsonValueKind.Object } inputObj)
            {
                existing.SetText(SummarizeArgs(inputObj));
            }
            else if (rawInput is { ValueKind: JsonValueKind.String } inputStr && inputStr.GetString() is { Length: > 0 } str)
            {
                existing.SetText(OneLine(str, MaxToolInputLength));
            }
            else if (firstLoc is not null)
            {
                existing.SetText(OneLine(firstLoc, MaxToolInputLength));
            }
        }

        var newFiles = ExtractToolFiles(update, kind, existing.ToolName ?? "tool", rawInput, firstLoc);
        if (newFiles is { Count: > 0 })
        {
            if (existing.Files is null or { Count: 0 })
            {
                existing.Files = newFiles;
            }
            else
            {
                var merged = new List<string>(existing.Files);
                foreach (var file in newFiles)
                {
                    if (!merged.Contains(file, StringComparer.Ordinal)) merged.Add(file);
                }
                existing.Files = merged;
            }
        }

        if (ExtractToolOutput(update) is { Length: > 0 } output)
        {
            existing.Output = Cut(output, MaxToolOutputLength);
        }
    }

    private static bool HasToolMetadata(JsonElement update) =>
        ResolveToolName(update) is not null
        || FirstLocationPath(update) is not null
        || TryProp(update, "rawInput") is not null;

    private static string? ResolveToolName(JsonElement update)
    {
        var explicitName = NonEmpty(Str(update, "toolName")) ?? NonEmpty(Str(update, "name"));
        if (explicitName is not null) return explicitName;

        if (update.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            if (NonEmpty(Str(meta, "toolName")) is { } metaName) return metaName;
        }

        return NonEmpty(Str(update, "title"));
    }

    private static string? FirstLocationPath(JsonElement update)
    {
        if (!update.TryGetProperty("locations", out var locs) || locs.ValueKind != JsonValueKind.Array) return null;
        foreach (var loc in locs.EnumerateArray())
        {
            if (loc.ValueKind != JsonValueKind.Object) continue;
            if (NonEmpty(Str(loc, "path")) is { } path) return path;
        }
        return null;
    }

    private static IReadOnlyList<string>? ExtractToolFiles(
        JsonElement update,
        string? kind,
        string toolName,
        JsonElement? rawInput,
        string? firstLocation)
    {
        List<string>? files = null;
        void AddFile(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            var trimmed = path.Trim();
            files ??= [];
            if (!files.Contains(trimmed, StringComparer.Ordinal)) files.Add(trimmed);
        }

        if (update.TryGetProperty("content", out var contents) && contents.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in contents.EnumerateArray())
            {
                if (block.ValueKind == JsonValueKind.Object && Str(block, "type") == "diff")
                {
                    AddFile(Str(block, "path"));
                }
            }
        }

        var isWriteOrEdit = string.Equals(kind, "edit", StringComparison.OrdinalIgnoreCase)
            || toolName.Contains("edit", StringComparison.OrdinalIgnoreCase)
            || toolName.Contains("write", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "apply_patch", StringComparison.OrdinalIgnoreCase);

        if (isWriteOrEdit)
        {
            if (rawInput is { ValueKind: JsonValueKind.Object } inputObj)
            {
                AddFile(Str(inputObj, "file_path") ?? Str(inputObj, "path") ?? Str(inputObj, "target_path") ?? Str(inputObj, "TargetFile") ?? Str(inputObj, "AbsolutePath"));
            }
            if (files is null && firstLocation is not null)
            {
                AddFile(firstLocation);
            }
        }

        return files;
    }

    private static string? ExtractToolOutput(JsonElement update)
    {
        if (TryProp(update, "rawOutput") is { } rawOut)
        {
            var text = FormatRawOutput(rawOut);
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }

        if (update.TryGetProperty("content", out var contents) && contents.ValueKind == JsonValueKind.Array)
        {
            StringBuilder? sb = null;
            foreach (var block in contents.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object) continue;
                var type = Str(block, "type");
                if (type == "content" && block.TryGetProperty("content", out var inner))
                {
                    AppendText(ref sb, ExtractContentElementText(inner));
                }
                else if (type is "text" or null)
                {
                    AppendText(ref sb, Str(block, "text"));
                }
            }
            if (sb is not null && sb.Length > 0) return sb.ToString();
        }

        return null;
    }

    private static string? FormatRawOutput(JsonElement rawOut)
    {
        switch (rawOut.ValueKind)
        {
            case JsonValueKind.String:
                return rawOut.GetString();
            case JsonValueKind.Object:
            {
                var stdout = Str(rawOut, "stdout");
                var stderr = Str(rawOut, "stderr");
                if (!string.IsNullOrEmpty(stdout) || !string.IsNullOrEmpty(stderr))
                {
                    if (!string.IsNullOrEmpty(stdout) && !string.IsNullOrEmpty(stderr))
                    {
                        return stdout.TrimEnd() + "\n" + stderr.TrimStart();
                    }
                    return !string.IsNullOrEmpty(stdout) ? stdout : stderr;
                }
                foreach (var key in (ReadOnlySpan<string>)["output", "content", "error", "text", "result", "message"])
                {
                    if (Str(rawOut, key) is { Length: > 0 } val) return val;
                }
                return rawOut.GetRawText();
            }
            case JsonValueKind.Array:
                return ExtractContentElementText(rawOut) ?? rawOut.GetRawText();
            default:
                return null;
        }
    }

    private static string? ExtractContentText(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var content)) return null;
        return ExtractContentElementText(content);
    }

    private static string? ExtractContentElementText(JsonElement content)
    {
        switch (content.ValueKind)
        {
            case JsonValueKind.String:
                return content.GetString();
            case JsonValueKind.Object:
            {
                var type = Str(content, "type");
                if (type is "text" or "input_text" or "output_text" or null)
                {
                    return Str(content, "text");
                }
                return null;
            }
            case JsonValueKind.Array:
            {
                StringBuilder? sb = null;
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind == JsonValueKind.String)
                    {
                        AppendText(ref sb, block.GetString());
                    }
                    else if (block.ValueKind == JsonValueKind.Object)
                    {
                        var type = Str(block, "type");
                        if (type is "text" or "input_text" or "output_text" or null)
                        {
                            AppendText(ref sb, Str(block, "text"));
                        }
                    }
                }
                return sb?.ToString();
            }
            default:
                return null;
        }
    }

    private static int? ExtractPromptIndex(JsonElement update)
    {
        if (update.TryGetProperty("_meta", out var meta)
            && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty("promptIndex", out var idx)
            && idx.ValueKind == JsonValueKind.Number
            && idx.TryGetInt32(out var value))
        {
            return value;
        }
        return null;
    }

    private static DateTimeOffset? ExtractEnvelopeTimestamp(JsonElement envelope)
    {
        if (envelope.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object
            && p.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && TryLong(meta, "agentTimestampMs") is { } agentMs)
        {
            return FromUnixMilliseconds(agentMs);
        }
        if (TryLong(envelope, "timestamp_us") is { } us && us > 0)
        {
            return FromUnixMilliseconds(us / 1000L);
        }
        if (TryLong(envelope, "timestamp") is { } sec && sec > 0)
        {
            return FromUnixSeconds(sec);
        }
        return null;
    }

    private static DateTimeOffset? ExtractEnvelopeTimeFromProbe(string probe)
    {
        const string usKey = "\"timestamp_us\":";
        var usIdx = probe.IndexOf(usKey, StringComparison.Ordinal);
        if (usIdx >= 0 && TryReadLeadingDigits(probe, usIdx + usKey.Length, out var us) && us > 0)
        {
            return FromUnixMilliseconds(us / 1000L);
        }
        const string secKey = "\"timestamp\":";
        var secIdx = probe.IndexOf(secKey, StringComparison.Ordinal);
        if (secIdx >= 0 && TryReadLeadingDigits(probe, secIdx + secKey.Length, out var sec) && sec > 0)
        {
            return FromUnixSeconds(sec);
        }
        return null;
    }

    private static bool TryReadLeadingDigits(string text, int start, out long value)
    {
        value = 0;
        var i = start;
        while (i < text.Length && text[i] == ' ') i++;
        var digitStart = i;
        while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
        return i > digitStart && long.TryParse(text.AsSpan(digitStart, i - digitStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    private static DateTimeOffset? FromUnixSeconds(long seconds)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static DateTimeOffset? FromUnixMilliseconds(long ms)
    {
        try { return DateTimeOffset.FromUnixTimeMilliseconds(ms); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static DateTimeOffset? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto)
            ? dto
            : null;
    }

    private static DateTimeOffset? Latest(params DateTimeOffset?[] times)
    {
        DateTimeOffset? result = null;
        foreach (var t in times)
        {
            if (t is { } v && (result is null || v > result.Value)) result = v;
        }
        return result;
    }

    private static string SummarizeArgs(JsonElement args)
    {
        foreach (var key in (ReadOnlySpan<string>)
            ["command", "cmd", "file_path", "path", "target_path", "TargetFile", "AbsolutePath", "query", "url", "pattern", "description", "task", "title", "skill"])
        {
            if (args.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String
                && prop.GetString() is { Length: > 0 } value)
            {
                return OneLine(value, MaxToolInputLength);
            }
        }
        return OneLine(args.GetRawText(), MaxToolInputLength);
    }

    private static void AppendText(ref StringBuilder? sb, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        sb ??= new StringBuilder();
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(text.Trim());
    }

    private static JsonElement? TryProp(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? value
            : null;

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? Bool(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private static long? TryLong(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt64(out var number)
            ? number
            : null;

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal static string NormalizePath(string path, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.Trim();
        var isWindows = isWindowsOverride ?? (OperatingSystem.IsWindows() || LooksLikeWindowsDrivePath(trimmed));
        if (isWindows)
        {
            trimmed = trimmed.Replace('/', '\\');
        }
        if (trimmed.Length <= 1) return trimmed;
        var withoutTrailing = trimmed.TrimEnd('/', '\\');
        if (withoutTrailing.Length == 0) return trimmed[..1];
        if (isWindows && withoutTrailing.Length == 2 && withoutTrailing[1] == ':')
        {
            return withoutTrailing + "\\";
        }
        return withoutTrailing;
    }

    private static bool LooksLikeWindowsDrivePath(string path) =>
        path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    internal static bool SamePath(string? a, string b, bool? isWindowsOverride = null)
    {
        if (string.IsNullOrWhiteSpace(a)) return false;
        var na = NormalizePath(a, isWindowsOverride);
        var nb = NormalizePath(b, isWindowsOverride);
        var cmp = isWindowsOverride == true || LooksLikeWindowsDrivePath(na) || LooksLikeWindowsDrivePath(nb)
            ? StringComparison.OrdinalIgnoreCase
            : PathComparison;
        return string.Equals(na, nb, cmp);
    }

    private static bool IsPlainId(string id) =>
        id.Length is > 0 and <= 128 && id.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string Shorten(string text, int max)
    {
        foreach (var line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            return OneLine(line, max);
        }
        return "";
    }

    private static string OneLine(string text, int max)
    {
        var sb = new StringBuilder(Math.Min(text.Length, max + 2));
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
            if (sb.Length > max) break;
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

    private enum OpenChunkRole
    {
        None,
        User,
        Assistant,
    }

    private sealed class TurnBuilder(SessionTurnRole role, DateTimeOffset? time)
    {
        private readonly StringBuilder _text = new();

        public SessionTurnRole Role => role;
        public bool HasText => _text.Length > 0;
        public string? ToolName { get; set; }
        public string? Output { get; set; }
        public IReadOnlyList<string>? Files { get; set; }

        public void AppendText(string text) => _text.Append(text);

        public void SetText(string text)
        {
            _text.Clear();
            _text.Append(text);
        }

        public SessionTurn? Build(bool trimText)
        {
            var text = _text.ToString();
            if (trimText)
            {
                if (string.IsNullOrWhiteSpace(text)) return null;
                text = text.Trim();
            }
            return new SessionTurn(role, text, time, ToolName, Output, Files);
        }
    }
}
