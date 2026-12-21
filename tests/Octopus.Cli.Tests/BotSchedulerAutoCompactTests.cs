using Octopus.Agents;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Runtime;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class BotSchedulerAutoCompactTests
{
    [Theory]
    [InlineData("Error: context_length_exceeded for model", true)]
    [InlineData("prompt is too long: 210000 tokens > 200000 maximum", true)]
    [InlineData("HTTP 413 Request too large (token limit)", true)]
    [InlineData("上下文达到上限，无法继续", true)]
    [InlineData("network timeout contacting api", false)]
    [InlineData(null, false)]
    public void IsContextLimitError_detects_context_overflow_messages(string? error, bool expected)
    {
        Assert.Equal(expected, BotScheduler.IsContextLimitError(error));
    }

    [Fact]
    public async Task Scheduled_patrol_proactively_compacts_when_usage_crosses_threshold()
    {
        using var harness = new Harness();
        var bot = harness.CreateBot(autoCompactEnabled: true, thresholdPercent: 80);
        harness.Target.ContextUsage = new ConversationContextUsage(85_000, 100_000, SupportsCompaction: true);
        harness.Target.OnPrompt = (text, opId) =>
        {
            if (text.StartsWith("/compact", StringComparison.Ordinal))
            {
                harness.Target.ContextUsage = new ConversationContextUsage(18_000, 100_000, SupportsCompaction: true);
                return ("Compacted context.", false, null);
            }
            return ("Patrol complete: all clear.", false, null);
        };

        var schedule = harness.AddDueSchedule(bot.Id, "Check CI");
        await harness.Scheduler.TickAsync();
        await harness.Scheduler.WaitForActiveRunsAsync();

        Assert.Equal(2, harness.Target.DeliveredPrompts.Count);
        Assert.StartsWith("/compact", harness.Target.DeliveredPrompts[0], StringComparison.Ordinal);
        Assert.Contains("Check CI", harness.Target.DeliveredPrompts[1], StringComparison.Ordinal);
        Assert.Equal(0, harness.Target.FreshSessionResets);

        var run = harness.GetLastRun(bot.Id, schedule.Id);
        Assert.Equal(BotScheduleRunStatus.Sent, run.Status);
        Assert.Contains("上下文已自动压缩", run.Summary);
        Assert.Contains("Patrol complete", run.Summary);
    }

    [Fact]
    public async Task Scheduled_patrol_recovers_from_context_limit_error_via_emergency_compact_and_single_retry()
    {
        using var harness = new Harness();
        var bot = harness.CreateBot(autoCompactEnabled: true, thresholdPercent: 80);
        harness.Target.ContextUsage = new ConversationContextUsage(0, 0, SupportsCompaction: true);
        var patrolAttempts = 0;
        harness.Target.OnPrompt = (text, _) =>
        {
            if (text.StartsWith("/compact", StringComparison.Ordinal))
            {
                return ("Compacted.", false, null);
            }
            patrolAttempts++;
            return patrolAttempts == 1
                ? (null, false, "context_length_exceeded: prompt is too long")
                : ("Recovered patrol reply.", false, null);
        };

        var schedule = harness.AddDueSchedule(bot.Id, "Run patrol");
        await harness.Scheduler.TickAsync();
        await harness.Scheduler.WaitForActiveRunsAsync();

        Assert.Equal(3, harness.Target.DeliveredPrompts.Count);
        Assert.Contains("Run patrol", harness.Target.DeliveredPrompts[0], StringComparison.Ordinal);
        Assert.StartsWith("/compact", harness.Target.DeliveredPrompts[1], StringComparison.Ordinal);
        Assert.Contains("Run patrol", harness.Target.DeliveredPrompts[2], StringComparison.Ordinal);

        var run = harness.GetLastRun(bot.Id, schedule.Id);
        Assert.Equal(BotScheduleRunStatus.Sent, run.Status);
        Assert.Null(run.Error);
        Assert.Contains("Recovered patrol reply", run.Summary);
    }

    [Fact]
    public async Task Scheduled_patrol_falls_back_to_fresh_session_when_compact_fails_or_times_out()
    {
        using var harness = new Harness();
        harness.Scheduler.CompactTurnTimeout = TimeSpan.FromMilliseconds(80);
        var bot = harness.CreateBot(autoCompactEnabled: true, thresholdPercent: 80);
        harness.Target.ContextUsage = new ConversationContextUsage(92_000, 100_000, SupportsCompaction: true);
        harness.Target.OnPromptAsync = async (text, _, ct) =>
        {
            if (text.StartsWith("/compact", StringComparison.Ordinal))
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return ("never", false, null);
            }
            return ("Fresh session patrol succeeded.", false, null);
        };

        var schedule = harness.AddDueSchedule(bot.Id, "Check inbox");
        await harness.Scheduler.TickAsync();
        await harness.Scheduler.WaitForActiveRunsAsync();

        Assert.Equal(1, harness.Target.CancelCount);
        Assert.Equal(1, harness.Target.FreshSessionResets);
        Assert.Equal(2, harness.Target.DeliveredPrompts.Count);
        var run = harness.GetLastRun(bot.Id, schedule.Id);
        Assert.Equal(BotScheduleRunStatus.Sent, run.Status);
        Assert.Contains("已自动重置会话", run.Summary);
        Assert.Contains("Fresh session patrol succeeded", run.Summary);
    }

    [Fact]
    public async Task Timed_out_patrol_is_cancelled_and_does_not_block_next_scheduled_run()
    {
        using var harness = new Harness();
        harness.Scheduler.ScheduleTurnTimeout = TimeSpan.FromMilliseconds(100);
        var bot = harness.CreateBot(autoCompactEnabled: false, thresholdPercent: 80);
        var call = 0;
        harness.Target.OnPromptAsync = async (_, _, ct) =>
        {
            if (Interlocked.Increment(ref call) == 1)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return ("never", false, null);
            }
            return ("Second run succeeded.", false, null);
        };

        var s1 = harness.AddDueSchedule(bot.Id, "First hung patrol");
        await harness.Scheduler.TickAsync();
        await harness.Scheduler.WaitForActiveRunsAsync();

        Assert.Equal(1, harness.Target.CancelCount);
        var run1 = harness.GetLastRun(bot.Id, s1.Id);
        Assert.Equal(BotScheduleRunStatus.Failed, run1.Status);
        Assert.Contains("timed out", run1.Error, StringComparison.OrdinalIgnoreCase);

        var s2 = harness.AddDueSchedule(bot.Id, "Second healthy patrol");
        await harness.Scheduler.TickAsync();
        await harness.Scheduler.WaitForActiveRunsAsync();

        var run2 = harness.GetLastRun(bot.Id, s2.Id);
        Assert.Equal(BotScheduleRunStatus.Sent, run2.Status);
        Assert.Contains("Second run succeeded", run2.Summary);
    }

    private sealed class Harness : IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("octopus-bot-compact-");
        private readonly BotService _bots;
        public FakeConversationTarget Target { get; } = new();
        public BotScheduler Scheduler { get; }

        public Harness()
        {
            var store = new InMemoryBotStore();
            var settings = new InMemorySettingsStore();
            var paths = new TempPaths(_dir.FullName);
            var home = new BotHomeManager(new BotRootOptions(Path.Combine(_dir.FullName, "bots")));
            _bots = new BotService(store, new AgentCatalog(paths), new EmptyScanner(), settings, new PathComparer(false), home);
            var host = new FakeSessionHost(Target);
            Scheduler = new BotScheduler(_bots, () => host, TimeProvider.System);
        }

        public BotDefinition CreateBot(bool autoCompactEnabled, int thresholdPercent)
        {
            var bot = _bots.CreateBot(new NewBotRequest("PatrolBot", "claude", "#5b5bd6", null, null));
            _bots.UpdateBotSettings(bot.Id, b =>
            {
                b.LookAroundEnabled = false;
                b.TidyUpMemoryEnabled = false;
                b.AutoCompactEnabled = autoCompactEnabled;
                b.AutoCompactThresholdPercent = thresholdPercent;
            });
            return _bots.Bots.First(b => b.Id == bot.Id);
        }

        public BotSchedule AddDueSchedule(string botId, string prompt)
        {
            var now = DateTimeOffset.UtcNow;
            var created = Scheduler.Create(botId, prompt, cron: null, runAt: now.AddMinutes(5), title: prompt);
            _bots.MutateSchedules(botId, list =>
            {
                var target = list.First(s => s.Id == created.Id);
                target.NextRunAt = now.AddSeconds(-5);
                return true;
            });
            return created;
        }

        public BotScheduleRunRecord GetLastRun(string botId, string scheduleId)
        {
            var bot = _bots.Bots.First(b => b.Id == botId);
            var sched = bot.Schedules.First(s => s.Id == scheduleId);
            return sched.RecentRuns[^1];
        }

        public void Dispose()
        {
            Scheduler.Dispose();
            try { _dir.Delete(recursive: true); } catch { }
        }
    }

    private sealed class FakeSessionHost(IAgentConversationTarget target) : IRuntimeSessionHost
    {
        public Func<Task>? CaptureForRelease(string itemId) => null;
        public IAgentConversationTarget? GetOrCreateConversationTarget(Project project, ProjectItem item) => target;
        public IAgentConversationTarget? FindConversationTarget(string itemId) => target;
    }

    private sealed class FakeConversationTarget : IAgentConversationTarget
    {
        public string ItemId => "bot-chat-item";
        public IReadOnlyList<AgentGuiPendingApproval> PendingApprovals => [];
        public ConversationContextUsage ContextUsage { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public int FreshSessionResets { get; private set; }
        public int CancelCount { get; private set; }

        public Func<string, string?, (string? Markdown, bool Aborted, string? Error)>? OnPrompt { get; set; }
        public Func<string, string?, CancellationToken, Task<(string? Markdown, bool Aborted, string? Error)>>? OnPromptAsync { get; set; }

        private CancellationTokenSource? _activeCts;

        public event Action<string, string?>? TurnStarted;
        public event Action<string, string?, string>? TurnStreaming;
        public event Action<string, string?, string, string>? TurnActivity;
        public event Action<string, string?, string?, bool, string?>? TurnFinished;
        public event Action<AgentGuiPendingApproval>? PermissionApprovalAdded;
        public event Action<string>? PermissionApprovalCleared;

        public ConversationContextUsage GetContextUsage() => ContextUsage;

        public Task<bool> DeliverPromptAsync(string text, IEnumerable<string>? attachments, string? opId, string? permissionOverride, CancellationToken cancellationToken)
        {
            DeliveredPrompts.Add(text);
            _activeCts?.Dispose();
            var cts = new CancellationTokenSource();
            _activeCts = cts;
            _ = Task.Run(async () =>
            {
                try
                {
                    TurnStarted?.Invoke(ItemId, opId);
                    var (markdown, aborted, error) = OnPromptAsync is not null
                        ? await OnPromptAsync(text, opId, cts.Token).ConfigureAwait(false)
                        : OnPrompt is not null
                            ? OnPrompt(text, opId)
                            : ("ok", false, null);
                    TurnFinished?.Invoke(ItemId, opId, markdown, aborted, error);
                }
                catch (OperationCanceledException)
                {
                    TurnFinished?.Invoke(ItemId, opId, null, true, null);
                }
            });
            return Task.FromResult(true);
        }

        public void CancelActiveTurn()
        {
            CancelCount++;
            _activeCts?.Cancel();
        }

        public void SetPermissionMode(string permissionMode) { }

        public Task PrepareFreshSessionRetryAsync()
        {
            FreshSessionResets++;
            ContextUsage = new ConversationContextUsage(0, ContextUsage.Size, ContextUsage.SupportsCompaction);
            return Task.CompletedTask;
        }

        public List<BotGroupFileChange> ExtractLiveFileChanges(bool latestTurnOnly) => [];
        public (bool IsStreaming, string? CurrentToolTitle, int ToolCallCount) GetLiveTurnSummary(bool includeToolTitle) => (false, null, 0);
        public IReadOnlyList<BotGroupTraceStep> GetGroupTraceSteps() => [];

        public string AgentId => "claude";
        public string DisplayTitle => "PatrolBot";
        public string WorkingDirectory => "";
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public Task<bool> DeliverCollabPromptAsync(string promptText, string? senderDisplayName = null, string? correlationId = null, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public string ReadRecentSummary(int maxTurns = 6) => "";
        public void SuppressEmptyEvents()
        {
            _ = TurnStreaming;
            _ = TurnActivity;
            _ = PermissionApprovalAdded;
            _ = PermissionApprovalCleared;
        }
    }

    private sealed class TempPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class EmptyScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }
}
