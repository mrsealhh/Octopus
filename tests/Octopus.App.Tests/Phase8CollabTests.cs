using System.Text;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.AgentGui.Live;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Explorer;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Phase8CollabTests
{
    [Fact]
    public void AwCollabPolicy_evaluates_guardrails_auto_approve_and_bounds()
    {
        var settings = new InMemoryTestSettingsStore();
        settings.Update(s =>
        {
            s.Agents.Collab.Enabled = true;
            s.Agents.Collab.DefaultIsolation = CollabIsolationMode.Worktree;
            s.Agents.Collab.MaxDelegationDepth = 99;
            s.Agents.Collab.MaxNegotiationHops = 1;
            s.Agents.Collab.AllowRemoteHosts = true;
            s.Agents.Collab.AutoWakeupCaller = true;
        });

        var policy = new AwCollabPolicy(settings, maxConcurrentFanOut: 100, autoApproveReadOnly: true);

        // Bounds are clamped safely.
        Assert.Equal(AwCollabPolicy.MaxAllowedDelegationDepth, policy.MaxDelegationDepth);
        Assert.Equal(CollabSettings.MinNegotiationHops, policy.DefaultMaxHops);
        Assert.Equal(AwCollabPolicy.MaxAllowedConcurrentFanOut, policy.MaxConcurrentFanOut);
        Assert.Contains("Worktree", policy.PillLabel, StringComparison.Ordinal);
        Assert.Contains("Auto-RO", policy.PillLabel, StringComparison.Ordinal);

        policy.MaxConcurrentFanOut = 0;
        Assert.Equal(AwCollabPolicy.MinConcurrentFanOut, policy.MaxConcurrentFanOut);

        policy.MaxConcurrentFanOut = 3;
        Assert.True(policy.EvaluateFanOut(requestedTaskCount: 2, activeTaskCount: 1).Allowed);
        Assert.False(policy.EvaluateFanOut(requestedTaskCount: 3, activeTaskCount: 1).Allowed);
        Assert.False(policy.EvaluateFanOut(requestedTaskCount: 0).Allowed);

        // Delegation depth & remote/bot guardrails.
        settings.Update(s => s.Agents.Collab.MaxDelegationDepth = 2);
        Assert.True(policy.EvaluateDelegation(currentDepth: 1).Allowed);
        Assert.False(policy.EvaluateDelegation(currentDepth: 2).Allowed);
        Assert.False(policy.EvaluateDelegation(currentDepth: -1).Allowed);

        Assert.True(policy.EvaluateDelegation(currentDepth: 0, isRemote: true, requestedIsolation: CollabIsolationMode.Shared).Allowed);
        Assert.False(policy.EvaluateDelegation(currentDepth: 0, isRemote: true, requestedIsolation: CollabIsolationMode.Worktree).Allowed);
        Assert.True(policy.EvaluateDelegation(currentDepth: 0, isBotDelegation: true, requestedIsolation: CollabIsolationMode.Shared).Allowed);
        Assert.False(policy.EvaluateDelegation(currentDepth: 0, isBotDelegation: true, requestedIsolation: CollabIsolationMode.Worktree).Allowed);

        // Auto-approval for ReadOnly isolation or read-only tool names.
        var roDelegation = policy.EvaluateDelegation(currentDepth: 0, requestedIsolation: CollabIsolationMode.ReadOnly);
        Assert.True(roDelegation.Allowed);
        Assert.True(roDelegation.AutoApprove);

        Assert.True(policy.EvaluateAutoApproval("read_file").AutoApprove);
        Assert.False(policy.EvaluateAutoApproval("write_file", isolation: CollabIsolationMode.Worktree).AutoApprove);
        Assert.True(policy.EvaluateAutoApproval("custom_tool", isReadOnlyAction: true).AutoApprove);

        // Disabled policy blocks everything and reflects in PillLabel / summary.
        settings.Update(s => s.Agents.Collab.Enabled = false);
        Assert.Equal("Policy: Disabled", policy.PillLabel);
        Assert.False(policy.EvaluateDelegation(0).Allowed);
        Assert.False(policy.EvaluateFanOut(1).Allowed);
        Assert.False(policy.EvaluateAutoApproval("read_file").Allowed);

        var summary = policy.BuildSummary();
        Assert.False(summary.Enabled);
        Assert.Equal("Policy: Disabled", summary.PillLabel);
    }

    [Fact]
    public void AwCollabDeliveryTracker_tracks_lifecycle_retries_metrics_and_bounded_eviction()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));
        var tracker = new AwCollabDeliveryTracker(maxHistory: 3, timeProvider: clock);

        var d1 = tracker.Enqueue("lead", "worker-1", AwCollabDeliveryKind.FanOut, taskId: "t-1", summary: "Audit API");
        Assert.Equal(AwCollabDeliveryStatus.Queued, d1.Status);
        Assert.Equal(1, d1.AttemptCount);
        Assert.True(d1.IsPending);

        clock.Advance(TimeSpan.FromSeconds(5));
        var delivered = tracker.MarkDelivered(d1.DeliveryId);
        Assert.NotNull(delivered);
        Assert.Equal(AwCollabDeliveryStatus.Delivered, delivered!.Status);
        Assert.Equal(clock.GetUtcNow(), delivered.UpdatedAt);

        clock.Advance(TimeSpan.FromSeconds(3));
        var acked = tracker.MarkAcknowledged(d1.DeliveryId, "Accepted by worker-1");
        Assert.NotNull(acked);
        Assert.Equal(AwCollabDeliveryStatus.Acknowledged, acked!.Status);
        Assert.True(acked.IsTerminal);

        var d2 = tracker.Enqueue("lead", "bot:qa", AwCollabDeliveryKind.BotDelegation, taskId: "t-2", summary: "Run QA");
        var timedOut = tracker.MarkTimedOut(d2.DeliveryId, "Ack timeout");
        Assert.NotNull(timedOut);
        Assert.Equal(AwCollabDeliveryStatus.TimedOut, timedOut!.Status);
        Assert.Equal("Ack timeout", timedOut.ErrorMessage);

        var retried = tracker.RecordRetry(d2.DeliveryId, "Retry QA");
        Assert.NotNull(retried);
        Assert.Equal(AwCollabDeliveryStatus.Queued, retried!.Status);
        Assert.Equal(2, retried.AttemptCount);
        Assert.Null(retried.ErrorMessage);

        var failed = tracker.MarkFailed(d2.DeliveryId, "Bot offline");
        Assert.NotNull(failed);
        Assert.Equal(AwCollabDeliveryStatus.Failed, failed!.Status);
        Assert.Equal("Bot offline", failed.ErrorMessage);

        var d3 = tracker.Enqueue("lead", "worker-3", AwCollabDeliveryKind.Message, taskId: "t-3", summary: "Sync state");
        var metricsBeforeEvict = tracker.GetMetrics();
        Assert.Equal(3, metricsBeforeEvict.TotalTracked);
        Assert.Equal(1, metricsBeforeEvict.PendingCount);
        Assert.Equal(1, metricsBeforeEvict.AcknowledgedCount);
        Assert.Equal(1, metricsBeforeEvict.FailedCount);
        Assert.Equal(1, metricsBeforeEvict.BotDelegationCount);
        Assert.Equal(1, metricsBeforeEvict.TotalDeliveredOrAcknowledged);
        Assert.Equal(1, metricsBeforeEvict.TotalFailedOrTimedOut);
        Assert.Equal(d3.DeliveryId, tracker.GetLatestForTask("t-3")?.DeliveryId);

        // Enqueueing a 4th item evicts the oldest (d1) due to maxHistory = 3.
        var d4 = tracker.Enqueue("lead", "worker-4", AwCollabDeliveryKind.Delegation, taskId: "t-4", summary: "Fourth");
        Assert.Equal(3, tracker.Count);
        Assert.Null(tracker.Get(d1.DeliveryId));
        Assert.NotNull(tracker.Get(d4.DeliveryId));

        var recent = tracker.GetRecent(2);
        Assert.Equal(2, recent.Count);
        Assert.Equal(d4.DeliveryId, recent[0].DeliveryId);
        Assert.Equal(d3.DeliveryId, recent[1].DeliveryId);
    }

    [Fact]
    public void AwCollabLedger_appends_enforces_retention_and_exports_markdown()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 30, 0, TimeSpan.Zero));
        var ledger = new AwCollabLedger(maxEntries: 3, timeProvider: clock);

        var emptyMd = ledger.ExportMarkdown("Empty Test");
        Assert.Contains("# Empty Test", emptyMd, StringComparison.Ordinal);
        Assert.Contains("_No collaboration events recorded._", emptyMd, StringComparison.Ordinal);

        var appendedEvents = new List<AwCollabLedgerEntry>();
        ledger.EntryAppended += (_, e) => appendedEvents.Add(e);

        ledger.Append(AwCollabLedgerEventKind.FanOut, "lead", "Dispatched 2 workers", target: "2 workers", status: "queued");
        clock.Advance(TimeSpan.FromSeconds(10));
        ledger.Append(AwCollabLedgerEventKind.Delegation, "lead", "Delegate | parser\nfix", target: "worker-a", status: "queued");
        clock.Advance(TimeSpan.FromSeconds(10));
        ledger.Append(AwCollabLedgerEventKind.Approval, "user", "Allowed git status", target: "worker-a", status: "approved");
        clock.Advance(TimeSpan.FromSeconds(10));
        ledger.Append(AwCollabLedgerEventKind.Convergence, "lead", "Merged results", target: "batch-1", status: "settled");

        // Bounded retention kept the newest 3 entries while sequence remained monotonic (2, 3, 4).
        Assert.Equal(4, appendedEvents.Count);
        Assert.Equal(3, ledger.Count);
        Assert.Equal(4, ledger.LastSequence);

        var entries = ledger.GetEntries();
        Assert.Equal([2L, 3L, 4L], entries.Select(e => e.Sequence).ToArray());
        Assert.Single(ledger.QueryByKind(AwCollabLedgerEventKind.Approval));

        var recent = ledger.GetRecent(2);
        Assert.Equal(4L, recent[0].Sequence);
        Assert.Equal(3L, recent[1].Sequence);

        var policySummary = new AwCollabPolicy().BuildSummary();
        var deliveryMetrics = new AwCollabDeliveryMetrics(
            TotalTracked: 4,
            PendingCount: 1,
            DeliveredCount: 1,
            AcknowledgedCount: 1,
            TimedOutCount: 0,
            FailedCount: 1,
            BotDelegationCount: 1);

        var markdown = ledger.ExportMarkdown("Collab Report", policySummary, deliveryMetrics);
        Assert.Contains("# Collab Report", markdown, StringComparison.Ordinal);
        Assert.Contains("Entries: 3 / 3", markdown, StringComparison.Ordinal);
        Assert.Contains(policySummary.PillLabel, markdown, StringComparison.Ordinal);
        Assert.Contains("BotDelegations=1", markdown, StringComparison.Ordinal);
        Assert.Contains("Delegate \\| parser fix", markdown, StringComparison.Ordinal);
        Assert.Contains("| 4 | 12:30:30 | Convergence | lead | batch-1 | settled | Merged results |", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void AwCollabBridge_integrates_policy_delivery_tracker_ledger_and_diagnostics_projection()
    {
        using var session = AwTestApp.Fresh();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 14, 0, 0, TimeSpan.Zero));
        var projectStore = new JsonProjectStore(session.Paths);
        var projects = new ProjectService(projectStore, new PathComparer(!OperatingSystem.IsLinux()), session.Settings);
        var catalog = new AgentCatalog(session.Paths);
        var policy = new AwCollabPolicy(session.Settings, maxConcurrentFanOut: 2, autoApproveReadOnly: true);
        var bridge = new AwCollabBridge(
            projects,
            catalog,
            session.Settings,
            policy: policy,
            timeProvider: clock);

        var busyWorker = new FakeCollabSessionBridge("worker-busy", "claude", "Busy Worker", "/repo", isBusy: true);
        var idleWorker = new FakeCollabSessionBridge("worker-idle", "codex", "Idle Worker", "/repo", isBusy: false);
        bridge.RegisterSession(busyWorker);
        bridge.RegisterSession(idleWorker);

        // Fan-out exceeding concurrency limit (1 active + 2 requested > 2) is denied and logged as Error.
        var deniedFanOut = bridge.RecordFanOut("lead", ["w-1", "w-2"], "Too many workers", batchId: "batch-deny");
        Assert.False(deniedFanOut.Decision.Allowed);
        Assert.Empty(deniedFanOut.Deliveries);

        // Valid fan-out of 1 worker succeeds and queues a delivery.
        var okFanOut = bridge.RecordFanOut("lead", ["worker-idle"], "Review diff", batchId: "batch-1");
        Assert.True(okFanOut.Decision.Allowed);
        var fanOutDelivery = Assert.Single(okFanOut.Deliveries);

        // Bot delegation succeeds with Shared isolation and increments BotDelegations.
        var botDel = bridge.RecordDelegation(
            callerItemId: "lead",
            targetId: "bot:ops",
            summary: "Deploy staging",
            isBotDelegation: true,
            requestedIsolation: CollabIsolationMode.Shared,
            taskId: "worker-busy");
        Assert.True(botDel.Decision.Allowed);
        Assert.NotNull(botDel.Delivery);

        // Transition fan-out delivery to Delivered -> Acknowledged, and record approval + convergence.
        bridge.RecordDeliveryTransition(fanOutDelivery.DeliveryId, AwCollabDeliveryStatus.Delivered, actor: "lead");
        bridge.RecordDeliveryTransition(fanOutDelivery.DeliveryId, AwCollabDeliveryStatus.Acknowledged, actor: "worker-idle");
        bridge.RecordApproval("user", "Idle Worker", "Allow git diff", approved: true, taskId: "worker-idle");
        bridge.RecordConvergence("lead", "Batch 1 converged", target: "lead", batchId: "batch-1");

        // Cancelling the busy task cancels queued prompts and marks its pending bot delivery as failed.
        var cancelRow = new AwCollabTaskRow(
            TaskId: "worker-busy",
            Title: "Busy Worker",
            AgentId: "claude",
            StatusLabel: "Running",
            CanFocus: true,
            CanCancel: true);
        Assert.True(bridge.CancelCollabTask(cancelRow));
        Assert.Equal(AwCollabDeliveryStatus.Failed, bridge.DeliveryTracker.Get(botDel.Delivery!.DeliveryId)?.Status);

        var snapshot = bridge.CaptureDiagnosticsSnapshot(maxLedgerEntries: 10);
        Assert.Equal(2, snapshot.TotalSessions);
        Assert.Equal(1, snapshot.ActiveWorkers);
        Assert.Equal(0, snapshot.PendingDeliveries);
        Assert.Equal(1, snapshot.FailedDeliveries);
        Assert.Equal(1, snapshot.BotDelegations);
        Assert.Equal(policy.PillLabel, snapshot.PolicySummary.PillLabel);
        Assert.True(snapshot.RecentLedgerEntries.Count >= 6);

        var panelState = new AwCollabPanelState();
        bridge.ProjectDiagnosticsTo(panelState, maxLedgerEntries: 10);
        Assert.Equal(policy.PillLabel, panelState.PolicyBadgeText);
        Assert.Equal(0, panelState.PendingDeliveryCount);
        Assert.Equal(1, panelState.FailedDeliveryCount);
        Assert.Equal(1, panelState.BotDelegationCount);
        Assert.Equal(snapshot.RecentLedgerEntries.Count, panelState.LedgerEntries.Count);

        var md = bridge.ExportDiagnosticsMarkdown("Bridge Diagnostics");
        Assert.Contains("# Bridge Diagnostics", md, StringComparison.Ordinal);
        Assert.Contains("Batch 1 converged", md, StringComparison.Ordinal);
    }

    [Fact]
    public void AwCollabPanelView_renders_diagnostics_policy_badges_delivery_pills_and_toggles_ledger()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwCollabPanelState
        {
            ActiveTaskCount = 1,
            PendingExpectationCount = 2,
            ActiveWakeupCount = 1,
            PolicyBadgeText = "Shared · D2 · ≤4 · Auto-RO",
            PendingDeliveryCount = 2,
            FailedDeliveryCount = 1,
            BotDelegationCount = 3,
            IsDiagnosticsExpanded = false,
        };

        state.StandaloneTasks.Add(new AwCollabTaskRow(
            TaskId: "task-1",
            Title: "Parser Worker",
            AgentId: "claude",
            StatusLabel: "Running",
            SummaryPreview: "Checking syntax",
            CanFocus: true,
            CanCancel: true,
            DeliveryStatusLabel: "Delivered"));

        state.LedgerEntries.Add(new AwCollabLedgerRow(
            Sequence: 2,
            TimestampText: "14:05:12",
            KindLabel: "Error",
            Actor: "lead",
            Summary: "Worker timed out waiting for ack",
            Target: "worker-2",
            StatusLabel: "timedout",
            IsError: true));

        state.LedgerEntries.Add(new AwCollabLedgerRow(
            Sequence: 1,
            TimestampText: "14:05:00",
            KindLabel: "FanOut",
            Actor: "lead",
            Summary: "Dispatched 2 parallel workers",
            Target: "2 workers",
            StatusLabel: "queued"));

        var toggleCalls = new List<bool>();
        var view = new AwCollabPanelView
        {
            State = state,
            OnToggleDiagnostics = expanded => toggleCalls.Add(expanded),
        };

        using var mounted = session.MountNode(view, new Size(340, 720));
        session.PumpFrames(2);

        // Task delivery status badge & collapsed diagnostics summary badges render.
        var taskDeliveryBadge = FindBySlot(mounted.Root.RootElement, "collab-task-delivery-badge");
        Assert.NotNull(taskDeliveryBadge);
        Assert.Contains("Delivered", CollectAllText(taskDeliveryBadge!), StringComparison.Ordinal);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "collab-diagnostics-section"));
        var policyBadge = FindBySlot(mounted.Root.RootElement, "collab-policy-badge");
        Assert.NotNull(policyBadge);
        Assert.Contains("Shared · D2 · ≤4 · Auto-RO", CollectAllText(policyBadge!), StringComparison.Ordinal);

        var pendingBadge = FindBySlot(mounted.Root.RootElement, "collab-delivery-pending");
        var failedBadge = FindBySlot(mounted.Root.RootElement, "collab-delivery-failed");
        var botBadge = FindBySlot(mounted.Root.RootElement, "collab-bot-badge");
        Assert.NotNull(pendingBadge);
        Assert.NotNull(failedBadge);
        Assert.NotNull(botBadge);
        Assert.Contains("Pending 2", CollectAllText(pendingBadge!), StringComparison.Ordinal);
        Assert.Contains("Failed 1", CollectAllText(failedBadge!), StringComparison.Ordinal);
        Assert.Contains("Bot 3", CollectAllText(botBadge!), StringComparison.Ordinal);

        // Ledger list is collapsed initially.
        Assert.Null(FindBySlot(mounted.Root.RootElement, "collab-ledger-list"));

        // Clicking the toggle expands the ledger rows.
        var toggle = FindBySlot(mounted.Root.RootElement, "collab-diagnostics-toggle");
        Assert.NotNull(toggle);
        ClickElement(mounted, toggle!);
        session.PumpFrames(2);

        Assert.True(state.IsDiagnosticsExpanded);
        Assert.Equal([true], toggleCalls);
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "collab-ledger-list"));
        var rows = FindAllBySlot(mounted.Root.RootElement, "collab-ledger-row");
        Assert.Equal(2, rows.Count);

        var ledgerText = CollectAllText(FindBySlot(mounted.Root.RootElement, "collab-ledger-list")!);
        Assert.Contains("14:05:12", ledgerText, StringComparison.Ordinal);
        Assert.Contains("timedout", ledgerText, StringComparison.Ordinal);
        Assert.Contains("lead -> worker-2", ledgerText, StringComparison.Ordinal);
        Assert.Contains("Dispatched 2 parallel workers", ledgerText, StringComparison.Ordinal);
    }

    [Fact]
    public void AwCollabPanelView_shows_diagnostics_and_ledger_even_when_task_lists_are_empty()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwCollabPanelState
        {
            PolicyBadgeText = "Worktree · D2 · ≤4",
            PendingDeliveryCount = 1,
            IsDiagnosticsExpanded = true,
        };
        state.LedgerEntries.Add(new AwCollabLedgerRow(
            Sequence: 1,
            TimestampText: "09:15:00",
            KindLabel: "Delegation",
            Actor: "lead",
            Summary: "Queued bot task",
            Target: "bot:triage",
            StatusLabel: "queued"));

        Assert.True(state.IsEmpty);
        Assert.True(state.HasDiagnosticsSummary);

        var view = new AwCollabPanelView { State = state };
        using var mounted = session.MountNode(view, new Size(340, 720));
        session.PumpFrames(2);

        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "collab-empty-state"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "collab-diagnostics-section"));
        Assert.NotNull(FindBySlot(mounted.Root.RootElement, "collab-policy-badge"));
        Assert.Single(FindAllBySlot(mounted.Root.RootElement, "collab-ledger-row"));
    }

    // ---------------------------------------------------------------- Helpers

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static List<Element> FindAllBySlot(Element root, string slot)
    {
        var results = new List<Element>();
        CollectBySlot(root, slot, results);
        return results;
    }

    private static void CollectBySlot(Element node, string slot, List<Element> results)
    {
        if (string.Equals(node.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(node);
        }

        foreach (var child in node.Children)
        {
            CollectBySlot(child, slot, results);
        }
    }

    private static string CollectAllText(Element root)
    {
        var sb = new StringBuilder();
        CollectTextCore(root, sb);
        return sb.ToString();
    }

    private static void CollectTextCore(Element node, StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(node.TextContent))
        {
            sb.Append(node.TextContent).Append('\n');
        }

        foreach (var child in node.Children)
        {
            CollectTextCore(child, sb);
        }
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeCollabSessionBridge(
        string itemId,
        string agentId,
        string title,
        string cwd,
        bool isBusy) : ICollabSessionBridge
    {
        public string ItemId => itemId;

        public string AgentId => agentId;

        public string DisplayTitle => title;

        public string WorkingDirectory => cwd;

        public bool IsBusy => isBusy;

        public bool IsConnected => true;

        public string? CurrentStatusDetail => isBusy ? "Running" : "Idle";

        public Task<bool> DeliverCollabPromptAsync(
            string promptText,
            string? threadId = null,
            string? taskId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) => 1;

        public Task CancelActiveTurnAsync() => Task.CompletedTask;

        public string ReadRecentSummary(int maxTurns = 5) => string.Empty;
    }
}
