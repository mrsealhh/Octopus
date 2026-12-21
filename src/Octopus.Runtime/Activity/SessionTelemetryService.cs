using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;
using Octopus.App.Services;

namespace Octopus.App.Activity;

/// <summary>Live and cumulative telemetry for one agent session (TPS, cache hit rate, token breakdown, context window).</summary>
public sealed record SessionTelemetrySnapshot(
    string ItemId,
    string AgentId,
    string AgentName,
    string? ModelId,
    bool IsStreaming,
    double CurrentTps,
    double AverageTps,
    bool IsTpsEstimated,
    double? CacheHitRate,
    double? SessionCacheHitRate,
    long LastInputTokens,
    long LastOutputTokens,
    long LastThoughtTokens,
    long LastCachedReadTokens,
    long LastCachedWriteTokens,
    long LastTotalTokens,
    double LastTurnDurationSeconds,
    long TotalInputTokens,
    long TotalOutputTokens,
    long TotalThoughtTokens,
    long TotalCachedReadTokens,
    long TotalCachedWriteTokens,
    long TotalTokens,
    int TurnCount,
    long ContextUsed,
    long ContextSize,
    double? CostAmount,
    string? CostCurrency,
    DateTimeOffset UpdatedAt)
{
    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["itemId"] = ItemId,
            ["agentId"] = AgentId,
            ["agentName"] = AgentName,
            ["modelId"] = ModelId,
            ["isStreaming"] = IsStreaming,
            ["currentTps"] = Math.Round(CurrentTps, 2),
            ["averageTps"] = Math.Round(AverageTps, 2),
            ["isTpsEstimated"] = IsTpsEstimated,
            ["cacheHitRate"] = CacheHitRate is { } c ? Math.Round(c * 100.0, 1) : null,
            ["sessionCacheHitRate"] = SessionCacheHitRate is { } sc ? Math.Round(sc * 100.0, 1) : null,
            ["lastInputTokens"] = LastInputTokens,
            ["lastOutputTokens"] = LastOutputTokens,
            ["lastThoughtTokens"] = LastThoughtTokens,
            ["lastCachedReadTokens"] = LastCachedReadTokens,
            ["lastCachedWriteTokens"] = LastCachedWriteTokens,
            ["lastTotalTokens"] = LastTotalTokens,
            ["lastTurnDurationSeconds"] = Math.Round(LastTurnDurationSeconds, 2),
            ["totalInputTokens"] = TotalInputTokens,
            ["totalOutputTokens"] = TotalOutputTokens,
            ["totalThoughtTokens"] = TotalThoughtTokens,
            ["totalCachedReadTokens"] = TotalCachedReadTokens,
            ["totalCachedWriteTokens"] = TotalCachedWriteTokens,
            ["totalTokens"] = TotalTokens,
            ["turnCount"] = TurnCount,
            ["contextUsed"] = ContextUsed,
            ["contextSize"] = ContextSize,
            ["costAmount"] = CostAmount,
            ["costCurrency"] = CostCurrency,
            ["updatedAt"] = UpdatedAt.ToString("O"),
        };
        return obj;
    }
}

/// <summary>Tracks live TPS, cache hit rate, token totals and context window usage across open agent sessions.</summary>
public interface ISessionTelemetryService
{
    /// <summary>Telemetry for the currently active tab in the current project, or <c>null</c> when none.</summary>
    SessionTelemetrySnapshot? Active { get; }

    /// <summary>Raised whenever the active session's telemetry changes or the user switches tabs/projects.</summary>
    event EventHandler<SessionTelemetrySnapshot?>? Changed;

    SessionTelemetrySnapshot? Get(string itemId);
    void RegisterSession(string itemId, string agentId, string agentName, string? modelId);
    void RecordTurnStart(string itemId, string agentId, string agentName, string? modelId);
    void RecordStreamChunk(string itemId, string text, bool isThought);
    /// <summary>Tracks active tool execution windows so tool-wait wall time does not deflate generation TPS.</summary>
    void RecordToolCallState(string itemId, string toolCallId, bool isRunning) { }
    void RecordTurnComplete(string itemId, string agentId, string agentName, string? modelId, AcpUsage? usage, double elapsedSeconds);
    void RecordTurnCancelled(string itemId);
    void RecordContextUsage(string itemId, long used, long size, double? costAmount, string? costCurrency);
    /// <summary>Records authoritative cumulative token totals reported by the agent itself (rather than summing per-turn usage locally).</summary>
    void RecordCumulativeUsage(string itemId, AcpUsage usage);
    void Remove(string itemId);
}

public sealed class SessionTelemetryService : ISessionTelemetryService, IDisposable
{
    private const double StreamEmitIntervalMs = 250.0;
    private const double MaxIntraBurstGapSeconds = 2.0;
    private const double MinBurstDurationSeconds = 0.20;

    private sealed class SessionState
    {
        public string ItemId { get; }
        public string AgentId { get; set; }
        public string AgentName { get; set; }
        public string? ModelId { get; set; }

        public bool IsStreaming { get; set; }
        public long TurnStartTimestamp { get; set; }
        public long FirstChunkTimestamp { get; set; }
        public long BurstStartTimestamp { get; set; }
        public long LastChunkTimestamp { get; set; }
        public long LastStreamEmitTimestamp { get; set; }
        public double EstimatedStreamTokens { get; set; }
        public double BurstEstimatedTokens { get; set; }
        public double ActiveStreamSeconds { get; set; }
        public HashSet<string> ActiveToolCallIds { get; } = new(StringComparer.Ordinal);
        public long ToolWaitStartTimestamp { get; set; }
        public double TurnToolExecutionSeconds { get; set; }
        public double CurrentTps { get; set; }
        public bool IsTpsEstimated { get; set; }

        public double? LastCacheHitRate { get; set; }
        public long LastInputTokens { get; set; }
        public long LastOutputTokens { get; set; }
        public long LastThoughtTokens { get; set; }
        public long LastCachedReadTokens { get; set; }
        public long LastCachedWriteTokens { get; set; }
        public long LastTotalTokens { get; set; }
        public double LastTurnDurationSeconds { get; set; }

        public long TotalInputTokens { get; set; }
        public long TotalOutputTokens { get; set; }
        public long TotalThoughtTokens { get; set; }
        public long TotalCachedReadTokens { get; set; }
        public long TotalCachedWriteTokens { get; set; }
        public long TotalTokens { get; set; }
        public long TotalCacheDenominator { get; set; }
        public double TotalGenerationSeconds { get; set; }
        public int TurnCount { get; set; }

        public bool HasReportedCumulativeUsage { get; set; }
        public long ReportedInputTokens { get; set; }
        public long ReportedOutputTokens { get; set; }
        public long ReportedThoughtTokens { get; set; }
        public long ReportedCachedReadTokens { get; set; }
        public long ReportedCachedWriteTokens { get; set; }
        public long ReportedTotalTokens { get; set; }
        public long TurnStartReportedInputTokens { get; set; }
        public long TurnStartReportedOutputTokens { get; set; }
        public long TurnStartReportedThoughtTokens { get; set; }
        public long TurnStartReportedCachedReadTokens { get; set; }
        public long TurnStartReportedCachedWriteTokens { get; set; }
        public long TurnStartReportedTotalTokens { get; set; }

        public long ContextUsed { get; set; }
        public long ContextSize { get; set; }
        public double? CostAmount { get; set; }
        public string? CostCurrency { get; set; }
        public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

        public SessionState(string itemId, string agentId, string agentName, string? modelId)
        {
            ItemId = itemId;
            AgentId = agentId;
            AgentName = agentName;
            ModelId = modelId;
        }

        public SessionTelemetrySnapshot ToSnapshot()
        {
            var averageTps = TotalGenerationSeconds > 0.05 && TotalOutputTokens > 0
                ? TotalOutputTokens / TotalGenerationSeconds
                : CurrentTps;
            double? sessionCacheHitRate = TotalCacheDenominator > 0
                ? Math.Clamp((double)TotalCachedReadTokens / TotalCacheDenominator, 0.0, 1.0)
                : null;
            return new SessionTelemetrySnapshot(
                ItemId,
                AgentId,
                AgentName,
                ModelId,
                IsStreaming,
                CurrentTps,
                averageTps,
                IsTpsEstimated,
                LastCacheHitRate ?? sessionCacheHitRate,
                sessionCacheHitRate,
                LastInputTokens,
                LastOutputTokens,
                LastThoughtTokens,
                LastCachedReadTokens,
                LastCachedWriteTokens,
                LastTotalTokens,
                LastTurnDurationSeconds,
                TotalInputTokens,
                TotalOutputTokens,
                TotalThoughtTokens,
                TotalCachedReadTokens,
                TotalCachedWriteTokens,
                TotalTokens,
                TurnCount,
                ContextUsed,
                ContextSize,
                CostAmount,
                CostCurrency,
                UpdatedAt);
        }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly IProjectService? _projects;
    private readonly TimeProvider _time;
    private string? _activeItemId;
    private volatile SessionTelemetrySnapshot? _active;

    public SessionTelemetryService(IProjectService? projects = null, TimeProvider? timeProvider = null)
    {
        _projects = projects;
        _time = timeProvider ?? TimeProvider.System;
        if (_projects is not null)
        {
            _projects.Changed += OnProjectsChanged;
            _activeItemId = ResolveActiveItemId(_projects);
        }
    }

    public SessionTelemetrySnapshot? Active => _active;
    public event EventHandler<SessionTelemetrySnapshot?>? Changed;

    public SessionTelemetrySnapshot? Get(string itemId)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(itemId, out var state) ? state.ToSnapshot() : null;
        }
    }

    public void RegisterSession(string itemId, string agentId, string agentName, string? modelId)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        SessionTelemetrySnapshot? toEmit = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state))
            {
                state = new SessionState(itemId, agentId, agentName, modelId);
                _sessions[itemId] = state;
            }
            else
            {
                state.AgentId = agentId;
                state.AgentName = agentName;
                if (!string.IsNullOrWhiteSpace(modelId)) state.ModelId = modelId;
            }
            if (IsActiveLocked(itemId))
            {
                _active = state.ToSnapshot();
                toEmit = _active;
            }
        }
        if (toEmit is not null) Changed?.Invoke(this, toEmit);
    }

    public void RecordTurnStart(string itemId, string agentId, string agentName, string? modelId)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        SessionTelemetrySnapshot? toEmit = null;
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            var state = GetOrCreateLocked(itemId, agentId, agentName, modelId);
            state.IsStreaming = true;
            state.TurnStartTimestamp = now;
            state.FirstChunkTimestamp = 0;
            state.BurstStartTimestamp = 0;
            state.LastChunkTimestamp = 0;
            state.LastStreamEmitTimestamp = 0;
            state.EstimatedStreamTokens = 0;
            state.BurstEstimatedTokens = 0;
            state.ActiveStreamSeconds = 0;
            state.ActiveToolCallIds.Clear();
            state.ToolWaitStartTimestamp = 0;
            state.TurnToolExecutionSeconds = 0;
            state.IsTpsEstimated = true;
            state.TurnStartReportedInputTokens = state.ReportedInputTokens;
            state.TurnStartReportedOutputTokens = state.ReportedOutputTokens;
            state.TurnStartReportedThoughtTokens = state.ReportedThoughtTokens;
            state.TurnStartReportedCachedReadTokens = state.ReportedCachedReadTokens;
            state.TurnStartReportedCachedWriteTokens = state.ReportedCachedWriteTokens;
            state.TurnStartReportedTotalTokens = state.ReportedTotalTokens;
            state.UpdatedAt = _time.GetUtcNow();
            if (IsActiveLocked(itemId))
            {
                _active = state.ToSnapshot();
                toEmit = _active;
            }
        }
        if (toEmit is not null) Changed?.Invoke(this, toEmit);
    }

    public void RecordToolCallState(string itemId, string toolCallId, bool isRunning)
    {
        if (string.IsNullOrEmpty(itemId) || string.IsNullOrWhiteSpace(toolCallId)) return;
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state) || !state.IsStreaming) return;
            if (isRunning)
            {
                if (state.ActiveToolCallIds.Add(toolCallId) && state.ActiveToolCallIds.Count == 1)
                {
                    state.ToolWaitStartTimestamp = now;
                }
            }
            else if (state.ActiveToolCallIds.Remove(toolCallId) && state.ActiveToolCallIds.Count == 0 && state.ToolWaitStartTimestamp != 0)
            {
                state.TurnToolExecutionSeconds += Math.Max(0, _time.GetElapsedTime(state.ToolWaitStartTimestamp, now).TotalSeconds);
                state.ToolWaitStartTimestamp = 0;
            }
        }
    }

    public void RecordStreamChunk(string itemId, string text, bool isThought)
    {
        if (string.IsNullOrEmpty(itemId) || string.IsNullOrEmpty(text)) return;
        var addedTokens = EstimateTokens(text);
        if (addedTokens <= 0) return;

        SessionTelemetrySnapshot? toEmit = null;
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state)) return;
            if (!state.IsStreaming)
            {
                state.IsStreaming = true;
                state.TurnStartTimestamp = now;
                state.FirstChunkTimestamp = 0;
                state.BurstStartTimestamp = 0;
                state.LastChunkTimestamp = 0;
                state.EstimatedStreamTokens = 0;
                state.BurstEstimatedTokens = 0;
                state.ActiveStreamSeconds = 0;
                state.ActiveToolCallIds.Clear();
                state.ToolWaitStartTimestamp = 0;
                state.TurnToolExecutionSeconds = 0;
            }

            if (state.FirstChunkTimestamp == 0)
            {
                state.FirstChunkTimestamp = now;
            }

            // Isolate active text-streaming bursts from multi-second tool-execution / silent-reasoning gaps
            // so agentic turns do not collapse live TPS to ~1 tok/s.
            if (state.LastChunkTimestamp == 0)
            {
                state.BurstStartTimestamp = now;
                state.BurstEstimatedTokens = addedTokens;
                state.LastChunkTimestamp = now;
            }
            else
            {
                var gapSeconds = Math.Max(0, _time.GetElapsedTime(state.LastChunkTimestamp, now).TotalSeconds);
                if (gapSeconds > MaxIntraBurstGapSeconds)
                {
                    state.BurstStartTimestamp = now;
                    state.BurstEstimatedTokens = addedTokens;
                }
                else
                {
                    state.ActiveStreamSeconds += gapSeconds;
                    state.BurstEstimatedTokens += addedTokens;
                }
                state.LastChunkTimestamp = now;
            }

            state.EstimatedStreamTokens += addedTokens;
            var burstElapsed = Math.Max(0, _time.GetElapsedTime(state.BurstStartTimestamp, now).TotalSeconds);
            if (burstElapsed >= MinBurstDurationSeconds)
            {
                state.CurrentTps = state.BurstEstimatedTokens / burstElapsed;
                state.IsTpsEstimated = true;
            }
            else if (state.CurrentTps <= 0 && state.BurstEstimatedTokens >= 4.0)
            {
                state.CurrentTps = state.BurstEstimatedTokens / Math.Max(0.25, burstElapsed);
                state.IsTpsEstimated = true;
            }
            state.UpdatedAt = _time.GetUtcNow();

            var shouldEmit = state.LastStreamEmitTimestamp == 0
                || _time.GetElapsedTime(state.LastStreamEmitTimestamp, now).TotalMilliseconds >= StreamEmitIntervalMs;
            if (shouldEmit && IsActiveLocked(itemId))
            {
                state.LastStreamEmitTimestamp = now;
                _active = state.ToSnapshot();
                toEmit = _active;
            }
        }
        if (toEmit is not null) Changed?.Invoke(this, toEmit);
    }

    public void RecordTurnComplete(string itemId, string agentId, string agentName, string? modelId, AcpUsage? usage, double elapsedSeconds)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        SessionTelemetrySnapshot? toEmit = null;
        var now = _time.GetTimestamp();
        lock (_gate)
        {
            var state = GetOrCreateLocked(itemId, agentId, agentName, modelId);
            if (state.ToolWaitStartTimestamp != 0)
            {
                state.TurnToolExecutionSeconds += Math.Max(0, _time.GetElapsedTime(state.ToolWaitStartTimestamp, now).TotalSeconds);
                state.ToolWaitStartTimestamp = 0;
            }
            state.ActiveToolCallIds.Clear();

            var streamElapsed = state.FirstChunkTimestamp > 0
                ? _time.GetElapsedTime(state.FirstChunkTimestamp, now).TotalSeconds
                : elapsedSeconds;
            double effectiveDuration;
            if (state.TurnToolExecutionSeconds > 0)
            {
                var turnElapsed = state.TurnStartTimestamp > 0
                    ? _time.GetElapsedTime(state.TurnStartTimestamp, now).TotalSeconds
                    : elapsedSeconds;
                var totalWall = turnElapsed > 0.05 ? turnElapsed : Math.Max(0.05, elapsedSeconds);
                var activeModelDuration = totalWall - state.TurnToolExecutionSeconds;
                effectiveDuration = activeModelDuration > 0.05
                    ? Math.Max(activeModelDuration, state.ActiveStreamSeconds)
                    : Math.Max(state.ActiveStreamSeconds, 0.05);
            }
            else
            {
                effectiveDuration = streamElapsed > 0.05 ? streamElapsed : Math.Max(0.05, elapsedSeconds);
            }
            state.IsStreaming = false;
            state.LastTurnDurationSeconds = Math.Max(0, elapsedSeconds);
            state.TurnCount++;

            var reportedDelta = state.HasReportedCumulativeUsage
                ? new AcpUsage
                {
                    InputTokens = Math.Max(0, state.ReportedInputTokens - state.TurnStartReportedInputTokens),
                    OutputTokens = Math.Max(0, state.ReportedOutputTokens - state.TurnStartReportedOutputTokens),
                    ThoughtTokens = Math.Max(0, state.ReportedThoughtTokens - state.TurnStartReportedThoughtTokens),
                    CachedReadTokens = Math.Max(0, state.ReportedCachedReadTokens - state.TurnStartReportedCachedReadTokens),
                    CachedWriteTokens = Math.Max(0, state.ReportedCachedWriteTokens - state.TurnStartReportedCachedWriteTokens),
                }
                : null;
            if (reportedDelta is { } delta)
            {
                var reportedTotalDelta = state.ReportedTotalTokens - state.TurnStartReportedTotalTokens;
                delta.TotalTokens = reportedTotalDelta > 0
                    ? reportedTotalDelta
                    : delta.InputTokens + delta.OutputTokens
                        + (delta.ThoughtTokens ?? 0) + (delta.CachedReadTokens ?? 0) + (delta.CachedWriteTokens ?? 0);
            }

            var hasPromptUsage = usage is not null && (usage.InputTokens > 0 || usage.OutputTokens > 0 || usage.TotalTokens > 0);
            var effectiveUsage = reportedDelta is { TotalTokens: > 0 } ? reportedDelta : hasPromptUsage ? usage : null;
            if (effectiveUsage is not null)
            {
                var input = Math.Max(0, effectiveUsage.InputTokens);
                var output = Math.Max(0, effectiveUsage.OutputTokens);
                var thought = Math.Max(0, effectiveUsage.ThoughtTokens ?? 0);
                var cachedRead = Math.Max(0, effectiveUsage.CachedReadTokens ?? 0);
                var cachedWrite = Math.Max(0, effectiveUsage.CachedWriteTokens ?? 0);
                var total = Math.Max(0, effectiveUsage.TotalTokens);

                state.LastInputTokens = input;
                state.LastOutputTokens = output;
                state.LastThoughtTokens = thought;
                state.LastCachedReadTokens = cachedRead;
                state.LastCachedWriteTokens = cachedWrite;
                state.LastTotalTokens = total > 0 ? total : input + output + thought + cachedRead + cachedWrite;

                if (!state.HasReportedCumulativeUsage)
                {
                    state.TotalInputTokens += input;
                    state.TotalOutputTokens += output;
                    state.TotalThoughtTokens += thought;
                    state.TotalCachedReadTokens += cachedRead;
                    state.TotalCachedWriteTokens += cachedWrite;
                    state.TotalTokens += state.LastTotalTokens;
                }

                var effectiveOutput = output > 0 ? output : (long)Math.Round(state.EstimatedStreamTokens);
                if (effectiveOutput > 0)
                {
                    var tpsDuration = output > 0
                        ? effectiveDuration
                        : state.ActiveStreamSeconds >= 0.15 ? state.ActiveStreamSeconds : effectiveDuration;
                    state.CurrentTps = effectiveOutput / tpsDuration;
                    state.IsTpsEstimated = output == 0;
                    state.TotalGenerationSeconds += tpsDuration;
                }

                var (hitRate, cacheDenominator) = ComputeCacheHitRate(input, output, cachedRead, cachedWrite, total, effectiveUsage.CachedReadTokens.HasValue);
                if (hitRate.HasValue)
                {
                    state.LastCacheHitRate = hitRate;
                    state.TotalCacheDenominator += cacheDenominator;
                }
            }
            else if (state.EstimatedStreamTokens > 0)
            {
                var est = (long)Math.Round(state.EstimatedStreamTokens);
                state.LastOutputTokens = est;
                if (!state.HasReportedCumulativeUsage)
                {
                    state.TotalOutputTokens += est;
                    state.TotalTokens += est;
                }
                var tpsDuration = state.ActiveStreamSeconds >= 0.15 ? state.ActiveStreamSeconds : effectiveDuration;
                state.CurrentTps = state.EstimatedStreamTokens / tpsDuration;
                state.IsTpsEstimated = true;
                state.TotalGenerationSeconds += tpsDuration;
            }

            state.UpdatedAt = _time.GetUtcNow();
            if (IsActiveLocked(itemId))
            {
                _active = state.ToSnapshot();
                toEmit = _active;
            }
        }
        if (toEmit is not null) Changed?.Invoke(this, toEmit);
    }

    public void RecordTurnCancelled(string itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        SessionTelemetrySnapshot? toEmit = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state)) return;
            state.IsStreaming = false;
            state.ActiveToolCallIds.Clear();
            state.ToolWaitStartTimestamp = 0;
            state.UpdatedAt = _time.GetUtcNow();
            if (IsActiveLocked(itemId))
            {
                _active = state.ToSnapshot();
                toEmit = _active;
            }
        }
        if (toEmit is not null) Changed?.Invoke(this, toEmit);
    }

    public void RecordContextUsage(string itemId, long used, long size, double? costAmount, string? costCurrency)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        SessionTelemetrySnapshot? toEmit = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state)) return;
            var changed = state.ContextUsed != used
                || state.ContextSize != size
                || state.CostAmount != costAmount
                || !string.Equals(state.CostCurrency, costCurrency, StringComparison.Ordinal);
            if (!changed) return;
            state.ContextUsed = used;
            state.ContextSize = size;
            state.CostAmount = costAmount;
            state.CostCurrency = costCurrency;
            state.UpdatedAt = _time.GetUtcNow();
            if (IsActiveLocked(itemId))
            {
                _active = state.ToSnapshot();
                toEmit = _active;
            }
        }
        if (toEmit is not null) Changed?.Invoke(this, toEmit);
    }

    public void RecordCumulativeUsage(string itemId, AcpUsage usage)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        SessionTelemetrySnapshot? toEmit = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(itemId, out var state)) return;
            state.HasReportedCumulativeUsage = true;
            state.ReportedInputTokens = Math.Max(0, usage.InputTokens);
            state.ReportedOutputTokens = Math.Max(0, usage.OutputTokens);
            state.ReportedThoughtTokens = Math.Max(0, usage.ThoughtTokens ?? 0);
            state.ReportedCachedReadTokens = Math.Max(0, usage.CachedReadTokens ?? 0);
            state.ReportedCachedWriteTokens = Math.Max(0, usage.CachedWriteTokens ?? 0);
            state.ReportedTotalTokens = usage.TotalTokens > 0
                ? usage.TotalTokens
                : state.ReportedInputTokens + state.ReportedOutputTokens + state.ReportedThoughtTokens
                    + state.ReportedCachedReadTokens + state.ReportedCachedWriteTokens;

            state.TotalInputTokens = state.ReportedInputTokens;
            state.TotalOutputTokens = state.ReportedOutputTokens;
            state.TotalThoughtTokens = state.ReportedThoughtTokens;
            state.TotalCachedReadTokens = state.ReportedCachedReadTokens;
            state.TotalCachedWriteTokens = state.ReportedCachedWriteTokens;
            state.TotalTokens = state.ReportedTotalTokens;
            state.UpdatedAt = _time.GetUtcNow();
            if (IsActiveLocked(itemId))
            {
                _active = state.ToSnapshot();
                toEmit = _active;
            }
        }
        if (toEmit is not null) Changed?.Invoke(this, toEmit);
    }

    public void Remove(string itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        var emit = false;
        lock (_gate)
        {
            if (!_sessions.Remove(itemId)) return;
            if (IsActiveLocked(itemId))
            {
                _active = null;
                emit = true;
            }
        }
        if (emit) Changed?.Invoke(this, null);
    }

    /// <summary>Sets the active session item explicitly (primarily for tests without an <see cref="IProjectService"/>).</summary>
    public void SetActiveItem(string? itemId)
    {
        SessionTelemetrySnapshot? next;
        lock (_gate)
        {
            if (string.Equals(_activeItemId, itemId, StringComparison.Ordinal)) return;
            _activeItemId = itemId;
            next = itemId is not null && _sessions.TryGetValue(itemId, out var state) ? state.ToSnapshot() : null;
            _active = next;
        }
        Changed?.Invoke(this, next);
    }

    /// <summary>
    /// Normalizes cache hit rate across providers:
    /// OpenAI / Gemini report <c>CachedReadTokens</c> as a subset of <c>InputTokens</c>, while Anthropic reports
    /// uncached <c>InputTokens</c> separately from <c>CachedReadTokens</c> and <c>CachedWriteTokens</c>.
    /// </summary>
    internal static (double? HitRate, long Denominator) ComputeCacheHitRate(
        long inputTokens,
        long outputTokens,
        long cachedReadTokens,
        long cachedWriteTokens,
        long totalTokens,
        bool hasCachedField)
    {
        if (!hasCachedField && cachedReadTokens == 0)
        {
            return (null, 0);
        }
        if (cachedReadTokens == 0 && inputTokens == 0 && cachedWriteTokens == 0)
        {
            return (null, 0);
        }

        var nonOutput = totalTokens > outputTokens ? totalTokens - outputTokens : 0;
        var isSubsetStyle = inputTokens > 0
            && cachedReadTokens <= inputTokens
            && (nonOutput == 0 || Math.Abs(nonOutput - inputTokens) <= Math.Max(32, cachedWriteTokens + 32));
        var denominator = isSubsetStyle
            ? inputTokens
            : inputTokens + cachedReadTokens + cachedWriteTokens;
        if (denominator <= 0) return (null, 0);
        return (Math.Clamp((double)cachedReadTokens / denominator, 0.0, 1.0), denominator);
    }

    /// <summary>Lightweight CJK-aware token count estimate used only while streaming before final provider usage arrives.</summary>
    internal static double EstimateTokens(string text)
    {
        var score = 0.0;
        foreach (var ch in text)
        {
            score += ch >= 0x2E80 ? 0.65 : 0.25;
        }
        return score;
    }

    private SessionState GetOrCreateLocked(string itemId, string agentId, string agentName, string? modelId)
    {
        if (!_sessions.TryGetValue(itemId, out var state))
        {
            state = new SessionState(itemId, agentId, agentName, modelId);
            _sessions[itemId] = state;
        }
        else
        {
            state.AgentId = agentId;
            state.AgentName = agentName;
            if (!string.IsNullOrWhiteSpace(modelId)) state.ModelId = modelId;
        }
        return state;
    }

    private bool IsActiveLocked(string itemId) =>
        string.Equals(_activeItemId, itemId, StringComparison.Ordinal);

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_projects is null) return;
        if (e.Kind is not (ProjectChangeKind.CurrentProject or ProjectChangeKind.Active or ProjectChangeKind.Items or ProjectChangeKind.Projects))
        {
            return;
        }
        SetActiveItem(ResolveActiveItemId(_projects));
    }

    private static string? ResolveActiveItemId(IProjectService projects)
    {
        var current = projects.Current;
        if (current is null) return null;
        if (string.IsNullOrEmpty(current.ActiveItemId)) return null;
        return current.ActiveItemId;
    }

    public void Dispose()
    {
        _projects?.Changed -= OnProjectsChanged;
    }
}
