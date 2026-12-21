using Octopus.Acp.Protocol;
using Octopus.App.Activity;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class SessionTelemetryServiceTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerSecond * 1000;
        private DateTimeOffset _utcNow = new(2026, 12, 13, 3, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            _ticks += delta.Ticks;
            _utcNow += delta;
        }
    }

    [Fact]
    public void Live_streaming_tps_ignores_long_tool_pauses_between_bursts()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("codex-item");
        service.RegisterSession("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        service.RecordTurnStart("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        // Burst 1: 40 ASCII chars (~10 tok) streamed over 0.5s -> ~40 tok/s (2 chunks of ~10 tok each = ~20 tok / 0.5s)
        service.RecordStreamChunk("codex-item", new string('a', 40), isThought: false);
        clock.Advance(TimeSpan.FromMilliseconds(500));
        service.RecordStreamChunk("codex-item", new string('b', 40), isThought: false);

        var afterBurst1 = service.Active!;
        Assert.True(afterBurst1.IsStreaming);
        Assert.InRange(afterBurst1.CurrentTps, 35.0, 45.0);

        // 60 seconds spent executing shell tools with zero text output.
        service.RecordToolCallState("codex-item", "call-1", isRunning: true);
        clock.Advance(TimeSpan.FromSeconds(60));
        service.RecordToolCallState("codex-item", "call-1", isRunning: false);

        // First tiny chunk after the 60s tool pause must NOT tank CurrentTps to ~0.3 tok/s.
        service.RecordStreamChunk("codex-item", "ok", isThought: false);
        var afterToolChunk = service.Active!;
        Assert.InRange(afterToolChunk.CurrentTps, 35.0, 45.0);

        // Burst 2: 200 ASCII chars (~50 tok) over 0.5s -> ~100 tok/s.
        clock.Advance(TimeSpan.FromMilliseconds(500));
        service.RecordStreamChunk("codex-item", new string('c', 200), isThought: false);
        var afterBurst2 = service.Active!;
        Assert.InRange(afterBurst2.CurrentTps, 95.0, 108.0);
    }

    [Fact]
    public void Turn_complete_excludes_tool_execution_time_from_final_tps()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("codex-item");
        service.RegisterSession("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        service.RecordTurnStart("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        // 2s model thinking/generation before tool call.
        clock.Advance(TimeSpan.FromSeconds(2));
        service.RecordStreamChunk("codex-item", new string('a', 80), isThought: false);

        // 40s overlapping tool calls.
        service.RecordToolCallState("codex-item", "tool-1", isRunning: true);
        clock.Advance(TimeSpan.FromSeconds(15));
        service.RecordToolCallState("codex-item", "tool-2", isRunning: true);
        clock.Advance(TimeSpan.FromSeconds(15));
        service.RecordToolCallState("codex-item", "tool-1", isRunning: false);
        clock.Advance(TimeSpan.FromSeconds(10));
        service.RecordToolCallState("codex-item", "tool-2", isRunning: false);

        // 3s final model generation -> total wall = 45s, tool wait = 40s, active model time = 5s.
        clock.Advance(TimeSpan.FromSeconds(3));
        service.RecordStreamChunk("codex-item", new string('b', 120), isThought: false);

        // Codex-ACP style usage: uncached input + cached read + output (thought is subset of output).
        service.RecordTurnComplete(
            "codex-item",
            "codex",
            "Codex CLI",
            "gpt-6.3-astra",
            new AcpUsage
            {
                InputTokens = 10_000,
                CachedReadTokens = 90_000,
                OutputTokens = 500,
                ThoughtTokens = 200,
                TotalTokens = 100_500,
            },
            elapsedSeconds: 45.0);

        var snap = service.Active!;
        Assert.False(snap.IsStreaming);
        Assert.False(snap.IsTpsEstimated);
        // 500 output tokens / (45s - 40s) = 100 tok/s (not 500/45 = 11.1 tok/s).
        Assert.InRange(snap.CurrentTps, 99.0, 101.0);
        Assert.Equal(100_500, snap.TotalTokens);
        Assert.NotNull(snap.CacheHitRate);
        Assert.InRange(snap.CacheHitRate!.Value, 0.899, 0.901);
    }

    [Fact]
    public void Cumulative_usage_preserves_provider_total_tokens_without_double_counting_thoughts()
    {
        var clock = new FakeTimeProvider();
        using var service = new SessionTelemetryService(timeProvider: clock);
        service.SetActiveItem("codex-item");
        service.RegisterSession("codex-item", "codex", "Codex CLI", "gpt-6.3-astra");

        service.RecordCumulativeUsage("codex-item", new AcpUsage
        {
            InputTokens = 410_280,
            CachedReadTokens = 3_972_608,
            OutputTokens = 83_154,
            ThoughtTokens = 32_510,
            TotalTokens = 4_466_042,
        });

        var snap = service.Active!;
        Assert.Equal(4_466_042, snap.TotalTokens);
        Assert.Equal(83_154, snap.TotalOutputTokens);
        Assert.Equal(32_510, snap.TotalThoughtTokens);
    }
}
