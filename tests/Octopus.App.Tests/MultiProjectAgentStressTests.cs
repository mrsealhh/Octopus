using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwAUI;
using AwAUI.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Composition;
using Octopus.App.Localization;
using Octopus.App.Runtime;
using Octopus.App.Shell;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Security;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Full-stack multi-project × 5-agent high-frequency concurrency stress test.
/// Mounts a real <see cref="OctopusAwShell"/> + <see cref="AwWorkbenchRuntime"/> on a 1280×800 headless window,
/// opens 4 projects × 5 live concurrent Agent sessions (20 simultaneous streaming agents), and verifies:
/// UI frame latency / jank, managed heap &amp; RSS growth stability, CPU usage, warm-docking LRU behavior,
/// and cross-session / cross-project switching isolation &amp; correctness.
/// </summary>
public sealed class MultiProjectAgentStressTests
{
    private const int ProjectCount = 4;
    private const int AgentsPerProject = 5;
    private const int TotalAgents = ProjectCount * AgentsPerProject;

    private static readonly string[] AgentCatalogIds = ["claude", "codex", "gemini", "cursor", "opencode"];

    private static readonly string[] MarkdownChunkTemplates =
    [
        "### Architecture Note\nAnalyzing concurrent pipeline state for ",
        "`AwAgentTurnBridge` and `AwWarmAgentDocking`.\n- Verified FIFO coalescing\n- Checking memory bounds\n\n```csharp\npublic sealed class WorkerTick\n{\n    public int Sequence { get; init; }\n    public string Tag { get; init; } = \"",
        "\";\n    public double LatencyMs => 4.25;\n}\n```\n\n",
        "| Metric | Target | Status |\n| --- | --- | --- |\n| P95 Frame | <16.7ms | OK |\n| Retained Streams | <=2 | OK |\n\n",
        "Continuing incremental verification of **cross-session isolation** and *stream pacing*.\n",
    ];

    [Fact]
    public void MultiProject_five_agents_each_high_frequency_streaming_and_cross_session_switching()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        using var env = new IsolatedStressEnv();

        try
        {
            var transportFactory = new ControllableStressTransportFactory();
            env.ConfigureHost(session.Platform, services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAwAgentTransportFactory>(transportFactory));
            });

            var runtime = AwAppHost.Get<AwWorkbenchRuntime>();
            AwaitOnUi(session, runtime.InitializeAsync(ct), ct);

            // Create 4 realistic isolated project directories.
            var projects = new List<Project>(ProjectCount);
            for (var p = 0; p < ProjectCount; p++)
            {
                var projDir = CreateSampleProjectDir(env.Root, $"stress-project-{p}");
                var proj = AwaitOnUi(session, runtime.AddProjectAsync(projDir, $"Project-{p + 1}", activate: p == 0, ct), ct);
                projects.Add(proj);
            }

            var shell = new OctopusAwShell
            {
                Runtime = runtime,
                ThemeService = runtime.ThemeService,
            };

            using var mounted = session.MountNode(shell, new Size(1280, 800));
            session.PumpFrames(3);

            var process = Process.GetCurrentProcess();
            var telemetry = new StressTelemetry();

            // Force clean baseline GC before Phase 0 snapshot.
            ForceFullGc();
            telemetry.RecordPhaseSample("baseline", process, runtime, activeStreams: 0);

            // Run phases 1-5 inside a NoInlining helper so JIT local stack slots (slots/targetSlot)
            // cannot artificially pin closed AwAcpSessionController / AwAgentGuiTabState instances during GC.
            var (controllerWeakRefs, stateWeakRefs, itemIdsByProject) = RunMultiProjectStressWorkload(
                session,
                runtime,
                transportFactory,
                projects,
                process,
                telemetry,
                ct);

            // Verify memory reclamation after closing all 20 agent tabs.
            for (var p = 0; p < ProjectCount; p++)
            {
                AwaitOnUi(session, runtime.SelectProjectAsync(projects[p].Id, ct), ct);
                var dock = runtime.ActiveProjectDock;
                Assert.NotNull(dock);
                foreach (var itemId in itemIdsByProject[p])
                {
                    AwaitOnUi(session, dock.CloseTabAsync(itemId, force: true), ct);
                }

                session.PumpFrames(1);
            }

            Assert.Equal(0, runtime.ActiveAgentSessionCount);
            session.PumpFrames(3);
            ForceFullGc();
            telemetry.RecordPhaseSample("after_close_all_gc", process, runtime, activeStreams: 0);
            telemetry.AliveControllerTagsAfterClose.AddRange(controllerWeakRefs.Where(static x => x.Ref.IsAlive).Select(static x => x.Tag));
            telemetry.AliveControllersAfterClose = telemetry.AliveControllerTagsAfterClose.Count;
            telemetry.AliveStatesAfterClose = stateWeakRefs.Count(static x => x.Ref.IsAlive);

            // Second open/stream/close cycle to distinguish one-time static caches from true per-session leaks.
            RunCycle2OpenStreamClose(session, runtime, transportFactory, projects, ct);

            Assert.Equal(0, runtime.ActiveAgentSessionCount);
            session.PumpFrames(3);
            ForceFullGc();
            telemetry.RecordPhaseSample("after_cycle2_close_gc", process, runtime, activeStreams: 0);

            runtime.Dispose();
            ForceFullGc();
            telemetry.AliveControllersAfterRuntimeDispose = controllerWeakRefs.Count(static x => x.Ref.IsAlive);

            // Optional rich telemetry export for benchmark reporting & charting.
            var reportPath = Environment.GetEnvironmentVariable("OCTOPUS_STRESS_REPORT_PATH");
            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                telemetry.WriteJsonReport(reportPath);
            }

            // =========================================================================
            // Hard performance & memory guardrails
            // =========================================================================
            var steadyP95 = Percentile(telemetry.SteadyFrameMs, 0.95);
            var warmSwitchP95 = telemetry.SameProjectWarmSwitchMs.Count > 0 ? Percentile(telemetry.SameProjectWarmSwitchMs, 0.95) : 0;
            var crossProjP95 = Percentile(telemetry.CrossProjectSwitchMs, 0.95);

            Assert.True(steadyP95 < 250.0, $"Steady 20-agent streaming P95 frame time {steadyP95:F2}ms exceeded CI guardrail (250ms).");
            Assert.True(warmSwitchP95 < 500.0, $"Warm tab switch P95 {warmSwitchP95:F2}ms exceeded CI guardrail (500ms).");
            Assert.True(crossProjP95 < 500.0, $"Cross-project switch P95 {crossProjP95:F2}ms exceeded CI guardrail (500ms).");
            Assert.Equal(0, telemetry.AliveControllersAfterClose);
            Assert.Equal(0, telemetry.AliveStatesAfterClose);

            // Memory plateau check: Turn 4 post-GC heap should not grow explosively vs Turn 2 post-GC heap (< +40 MB).
            var turn2HeapMb = telemetry.TurnRetentionSamples[0].ManagedHeapMb;
            var turn4HeapMb = telemetry.TurnRetentionSamples[^1].ManagedHeapMb;
            Assert.True(
                turn4HeapMb - turn2HeapMb < 40.0,
                $"Managed heap grew too much across turns 2->4: {turn2HeapMb:F2}MB -> {turn4HeapMb:F2}MB (+{turn4HeapMb - turn2HeapMb:F2}MB).");
        }
        finally
        {
            CleanupGlobalState();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (
        List<(string Tag, WeakReference Ref)> ControllerRefs,
        List<(string Tag, WeakReference Ref)> StateRefs,
        List<List<string>> ItemIdsByProject)
        RunMultiProjectStressWorkload(
            AwTestSession session,
            AwWorkbenchRuntime runtime,
            ControllableStressTransportFactory transportFactory,
            List<Project> projects,
            Process process,
            StressTelemetry telemetry,
            CancellationToken ct)
    {
        // =========================================================================
        // PHASE 1: Ramp-up — open 5 concurrent agents in each of the 4 projects (20 total)
        // =========================================================================
        var phase1StartWall = Stopwatch.GetTimestamp();
        var phase1StartCpu = process.TotalProcessorTime;

        var slots = new AgentSlot[ProjectCount, AgentsPerProject];
        var allSlots = new List<AgentSlot>(TotalAgents);

        for (var p = 0; p < ProjectCount; p++)
        {
            AwaitOnUi(session, runtime.SelectProjectAsync(projects[p].Id, ct), ct);
            session.PumpFrames(1);

            for (var a = 0; a < AgentsPerProject; a++)
            {
                var agentId = AgentCatalogIds[a % AgentCatalogIds.Length];
                var title = $"P{p + 1}-A{a + 1}-{agentId}";
                var pane = runtime.OpenAgentTab(agentId, title: title);
                Assert.NotNull(pane);
                var controller = runtime.FindAgentSession(pane.Id);
                Assert.NotNull(controller);

                var slot = new AgentSlot(
                    projectIndex: p,
                    agentIndex: a,
                    projectId: projects[p].Id,
                    itemId: pane.Id,
                    tag: $"[P{p + 1}-A{a + 1}]",
                    controller: controller);
                slots[p, a] = slot;
                allSlots.Add(slot);
            }

            session.PumpFrames(1);
        }

        Assert.Equal(TotalAgents, runtime.ActiveAgentSessionCount);

        // Switch back to Project 0, Agent 0 and ensure all 20 transports are connected.
        AwaitOnUi(session, runtime.SelectProjectAsync(projects[0].Id, ct), ct);
        runtime.ActiveProjectDock?.ActivateTab(slots[0, 0].ItemId);
        session.PumpFrames(2);

        foreach (var slot in allSlots)
        {
            AwaitOnUi(session, slot.Controller.EnsureStartedAsync(cancellationToken: ct), ct);
            Assert.NotNull(slot.Controller.SessionId);
            slot.ActiveTransport = transportFactory.FindBySessionId(slot.Controller.SessionId);
            Assert.NotNull(slot.ActiveTransport);
        }

        session.PumpFrames(2);
        Assert.Equal(TotalAgents, transportFactory.CreatedTransports.Count);

        var phase1WallMs = ElapsedMs(phase1StartWall);
        var phase1CpuMs = (process.TotalProcessorTime - phase1StartCpu).TotalMilliseconds;
        telemetry.RecordPhaseSummary("ramp_up_20_agents", phase1WallMs, phase1CpuMs, process, runtime, CountOwnedStreams(allSlots));

        // =========================================================================
        // PHASE 2: Sustained high-frequency streaming on ALL 20 agents simultaneously
        // =========================================================================
        var round1Tasks = StartConcurrentTurnOnAll(session, allSlots, turnNumber: 1, ct);
        PumpFramesTimed(session, 2, telemetry.SteadyFrameMs);

        var phase2StartWall = Stopwatch.GetTimestamp();
        var phase2StartCpu = process.TotalProcessorTime;
        var steadyFrames = 100;
        var eventsEmittedPhase2 = 0;

        for (var frame = 0; frame < steadyFrames; frame++)
        {
            var tickStart = Stopwatch.GetTimestamp();

            for (var idx = 0; idx < allSlots.Count; idx++)
            {
                var slot = allSlots[idx];
                if (slot.ActiveTransport is not { } transport)
                {
                    continue;
                }

                var chunk = BuildMarkdownChunk(slot.Tag, turnNumber: 1, frame);
                transport.Emit(new AcpTextDeltaEvent("message", chunk, $"m-t1-{slot.ItemId}"));
                eventsEmittedPhase2++;

                if ((frame + idx) % 4 == 0)
                {
                    transport.Emit(new AcpTextDeltaEvent("reasoning", $"Step {frame} for {slot.Tag}: checking constraints.\n", $"r-t1-{slot.ItemId}"));
                    eventsEmittedPhase2++;
                }

                if ((frame + idx) % 10 == 0)
                {
                    var toolId = $"tc-t1-{(frame / 10) % 3}";
                    var isStart = frame < 30;
                    transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = toolId,
                        Title = $"Run check {toolId}",
                        Status = frame >= steadyFrames - 10 ? "completed" : "in_progress",
                        StdoutDelta = $"[{slot.Tag}] tick={frame} ok=true elapsed=1.2ms\n",
                    })
                    {
                        IsToolCallUpdate = !isStart,
                        IsTerminalOutput = true,
                    });
                    eventsEmittedPhase2++;
                }
            }

            var emitMs = ElapsedMs(tickStart);
            var renderMs = PumpSingleFrameTimed(session);
            var totalFrameMs = emitMs + renderMs;
            telemetry.SteadyEmitMs.Add(emitMs);
            telemetry.SteadyRenderMs.Add(renderMs);
            telemetry.SteadyFrameMs.Add(totalFrameMs);

            if (frame % 10 == 9)
            {
                telemetry.RecordTimelinePoint($"steady_f{frame + 1}", totalFrameMs, process, runtime, CountOwnedStreams(allSlots));
            }
        }

        var phase2WallMs = ElapsedMs(phase2StartWall);
        var phase2CpuMs = (process.TotalProcessorTime - phase2StartCpu).TotalMilliseconds;
        telemetry.EventsEmittedPhase2 = eventsEmittedPhase2;
        telemetry.RecordPhaseSummary("steady_20_agent_stream", phase2WallMs, phase2CpuMs, process, runtime, CountOwnedStreams(allSlots));

        // =========================================================================
        // PHASE 3: Rapid cross-session & cross-project switching UNDER FULL 20-AGENT LOAD
        // =========================================================================
        var phase3StartWall = Stopwatch.GetTimestamp();
        var phase3StartCpu = process.TotalProcessorTime;
        var phase3Tick = 0;

        void EmitAllAgentsOneTick(int turnNumber)
        {
            phase3Tick++;
            for (var idx = 0; idx < allSlots.Count; idx++)
            {
                var slot = allSlots[idx];
                if (slot.ActiveTransport is not { } transport)
                {
                    continue;
                }

                transport.Emit(new AcpTextDeltaEvent(
                    "message",
                    BuildMarkdownChunk(slot.Tag, turnNumber, 1000 + phase3Tick),
                    $"m-t{turnNumber}-{slot.ItemId}"));

                if ((phase3Tick + idx) % 5 == 0)
                {
                    transport.Emit(new AcpTextDeltaEvent(
                        "reasoning",
                        $"Switch-load reasoning {phase3Tick} {slot.Tag}\n",
                        $"r-t{turnNumber}-{slot.ItemId}"));
                }
            }
        }

        // 3A-1. 20 rapid same-project switches within working set (A0 <-> A1 <-> A2)
        for (var s = 0; s < 20; s++)
        {
            EmitAllAgentsOneTick(turnNumber: 1);
            var targetSlot = slots[0, s % 3];

            var sw = Stopwatch.GetTimestamp();
            var activated = runtime.ActiveProjectDock?.ActivateTab(targetSlot.ItemId) ?? false;
            Assert.True(activated);
            var activateMs = ElapsedMs(sw);
            var renderMs = PumpSingleFrameTimed(session);
            var switchMs = activateMs + renderMs;

            telemetry.SameProjectHot3SwitchMs.Add(switchMs);
            telemetry.SameProjectHot3ActivateMs.Add(activateMs);
        }

        // 3A-1b. Control: 20 steady streaming frames with 3 warm tabs mounted (NO tab switching)
        for (var f = 0; f < 20; f++)
        {
            var tickStart = Stopwatch.GetTimestamp();
            EmitAllAgentsOneTick(turnNumber: 1);
            session.Platform.RunFrame();
            telemetry.SteadyWith3MountedWarmMs.Add(ElapsedMs(tickStart));
        }

        // 3A-2. 40 rapid same-project round-robin switches across ALL 5 agents
        var warmHits = 0;
        var warmMisses = 0;
        for (var s = 0; s < 40; s++)
        {
            EmitAllAgentsOneTick(turnNumber: 1);
            var targetAgentIdx = (s + 1) % AgentsPerProject;
            var targetSlot = slots[0, targetAgentIdx];
            var wasWarm = runtime.WarmDocking.Contains(targetSlot.ItemId);

            var sw = Stopwatch.GetTimestamp();
            var activated = runtime.ActiveProjectDock?.ActivateTab(targetSlot.ItemId) ?? false;
            Assert.True(activated);
            var activateMs = ElapsedMs(sw);
            var renderMs = PumpSingleFrameTimed(session);
            var switchMs = activateMs + renderMs;

            if (wasWarm)
            {
                warmHits++;
                telemetry.SameProjectWarmSwitchMs.Add(switchMs);
            }
            else
            {
                warmMisses++;
                telemetry.SameProjectColdSwitchMs.Add(switchMs);
            }

            if (s % 10 == 9)
            {
                telemetry.RecordTimelinePoint($"tab_switch_{s + 1}", switchMs, process, runtime, CountOwnedStreams(allSlots));
            }
        }

        // 3B. 24 rapid cross-project switches while all 20 agents stream
        for (var ps = 0; ps < 24; ps++)
        {
            EmitAllAgentsOneTick(turnNumber: 1);
            var targetProjIdx = (ps + 1) % ProjectCount;

            var sw = Stopwatch.GetTimestamp();
            AwaitOnUi(session, runtime.SelectProjectAsync(projects[targetProjIdx].Id, ct), ct);
            session.Platform.RunFrame();
            var switchMs = ElapsedMs(sw);
            telemetry.CrossProjectSwitchMs.Add(switchMs);

            Assert.Equal(projects[targetProjIdx].Id, runtime.CurrentProject?.Id);
            Assert.Equal(projects[targetProjIdx].Id, runtime.ActiveProjectDock?.Project.Id);

            if (ps % 6 == 5)
            {
                telemetry.RecordTimelinePoint($"proj_switch_{ps + 1}", switchMs, process, runtime, CountOwnedStreams(allSlots));
            }
        }

        // 3C. 16 direct cross-project + cross-session jumps
        for (var j = 0; j < 16; j++)
        {
            EmitAllAgentsOneTick(turnNumber: 1);
            var targetProjIdx = (j * 3 + 1) % ProjectCount;
            var targetAgentIdx = (j * 2 + 2) % AgentsPerProject;
            var targetSlot = slots[targetProjIdx, targetAgentIdx];

            var sw = Stopwatch.GetTimestamp();
            AwaitOnUi(session, runtime.SelectProjectAsync(targetSlot.ProjectId, ct), ct);
            var activated = runtime.ActiveProjectDock?.ActivateTab(targetSlot.ItemId) ?? false;
            Assert.True(activated);
            session.Platform.RunFrame();
            var jumpMs = ElapsedMs(sw);
            telemetry.CrossSessionJumpMs.Add(jumpMs);

            Assert.Equal(targetSlot.ItemId, runtime.ActiveProjectDock?.ActivePane?.Id);
            Assert.Equal(targetSlot.ItemId, runtime.SidebarState.ActiveSessionId);
        }

        CompleteAllActiveTurns(allSlots);
        AwaitOnUi(session, Task.WhenAll(round1Tasks), ct);
        session.PumpFrames(3);

        var phase3WallMs = ElapsedMs(phase3StartWall);
        var phase3CpuMs = (process.TotalProcessorTime - phase3StartCpu).TotalMilliseconds;
        telemetry.WarmHits = warmHits;
        telemetry.WarmMisses = warmMisses;
        telemetry.RecordPhaseSummary("cross_session_switching", phase3WallMs, phase3CpuMs, process, runtime, CountOwnedStreams(allSlots));

        // =========================================================================
        // PHASE 4: Multi-Turn Endurance (Turns 2, 3, 4 across all 20 agents)
        // =========================================================================
        var phase4StartWall = Stopwatch.GetTimestamp();
        var phase4StartCpu = process.TotalProcessorTime;

        for (var turn = 2; turn <= 4; turn++)
        {
            var turnTasks = StartConcurrentTurnOnAll(session, allSlots, turn, ct);

            if (turn is 2 or 3)
            {
                AwaitOnUi(session, runtime.SelectProjectAsync(projects[0].Id, ct), ct);
                runtime.ActiveProjectDock?.ActivateTab(slots[0, 0].ItemId);
            }

            for (var step = 0; step < 25; step++)
            {
                var tickStart = Stopwatch.GetTimestamp();
                for (var idx = 0; idx < allSlots.Count; idx++)
                {
                    var slot = allSlots[idx];
                    if (slot.ActiveTransport is not { } transport)
                    {
                        continue;
                    }

                    transport.Emit(new AcpTextDeltaEvent(
                        "message",
                        BuildMarkdownChunk(slot.Tag, turn, step),
                        $"m-t{turn}-{slot.ItemId}"));

                    if (step == 12)
                    {
                        transport.Emit(new AcpToolCallEvent(new AcpToolCallUpdate
                        {
                            ToolCallId = $"tc-t{turn}",
                            Title = $"Tool T{turn}",
                            Status = "completed",
                            StdoutDelta = $"Tool output {slot.Tag} T{turn}\n",
                        })
                        {
                            IsTerminalOutput = true,
                        });
                    }
                }

                if (turn == 4 && step % 5 == 0)
                {
                    var pIdx = (step / 5) % ProjectCount;
                    var aIdx = step % AgentsPerProject;
                    AwaitOnUi(session, runtime.SelectProjectAsync(projects[pIdx].Id, ct), ct);
                    runtime.ActiveProjectDock?.ActivateTab(slots[pIdx, aIdx].ItemId);
                }

                session.Platform.RunFrame();
                var frameMs = ElapsedMs(tickStart);
                telemetry.EnduranceFrameMs.Add(frameMs);
            }

            CompleteAllActiveTurns(allSlots);
            AwaitOnUi(session, Task.WhenAll(turnTasks), ct);
            session.PumpFrames(3);

            foreach (var slot in allSlots)
            {
                Assert.True(
                    slot.Controller.Bridge.OwnedStreamCount <= AwAgentTurnBridge.MaxRetainedCompletedStreams,
                    $"Agent {slot.Tag} retained {slot.Controller.Bridge.OwnedStreamCount} streams (cap {AwAgentTurnBridge.MaxRetainedCompletedStreams}).");
            }

            telemetry.RecordTimelinePoint($"after_turn_{turn}_live", 0, process, runtime, CountOwnedStreams(allSlots));
            ForceFullGc();
            telemetry.RecordTurnRetentionSample(turn, process, runtime, CountOwnedStreams(allSlots));
        }

        var phase4WallMs = ElapsedMs(phase4StartWall);
        var phase4CpuMs = (process.TotalProcessorTime - phase4StartCpu).TotalMilliseconds;
        telemetry.RecordPhaseSummary("multi_turn_endurance", phase4WallMs, phase4CpuMs, process, runtime, CountOwnedStreams(allSlots));

        // =========================================================================
        // PHASE 5: Cross-Session & Cross-Project Isolation + Background Integrity
        // =========================================================================
        for (var p = 0; p < ProjectCount; p++)
        {
            AwaitOnUi(session, runtime.SelectProjectAsync(projects[p].Id, ct), ct);
            session.PumpFrames(1);

            for (var a = 0; a < AgentsPerProject; a++)
            {
                var slot = slots[p, a];
                Assert.True(runtime.ActiveProjectDock?.ActivateTab(slot.ItemId) ?? false);
                session.PumpFrames(1);

                var messages = slot.Controller.State.Messages;
                Assert.Equal(8, messages.Count);

                var combinedAssistantMarkdown = new StringBuilder();
                for (var m = 0; m < messages.Count; m++)
                {
                    var msg = messages[m];
                    if (msg.Kind == AwTimelineItemKind.Assistant)
                    {
                        Assert.False(msg.IsStreaming, $"Agent {slot.Tag} message {m} still marked streaming after turn completion.");
                        combinedAssistantMarkdown.AppendLine(msg.MarkdownText);
                    }
                }

                var allText = combinedAssistantMarkdown.ToString();
                for (var turn = 1; turn <= 4; turn++)
                {
                    Assert.Contains($"{slot.Tag}::T{turn}", allText, StringComparison.Ordinal);
                }

                foreach (var other in allSlots)
                {
                    if (ReferenceEquals(other, slot))
                    {
                        continue;
                    }

                    Assert.DoesNotContain(other.Tag, allText, StringComparison.Ordinal);
                }
            }
        }

        var controllerRefs = allSlots.Select(static s => (s.Tag, Ref: new WeakReference(s.Controller))).ToList();
        var stateRefs = allSlots.Select(static s => (s.Tag, Ref: new WeakReference(s.Controller.State))).ToList();
        var itemIdsByProject = new List<List<string>>(ProjectCount);
        for (var p = 0; p < ProjectCount; p++)
        {
            var ids = new List<string>(AgentsPerProject);
            for (var a = 0; a < AgentsPerProject; a++)
            {
                ids.Add(slots[p, a].ItemId);
            }

            itemIdsByProject.Add(ids);
        }

        return (controllerRefs, stateRefs, itemIdsByProject);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunCycle2OpenStreamClose(
        AwTestSession session,
        AwWorkbenchRuntime runtime,
        ControllableStressTransportFactory transportFactory,
        List<Project> projects,
        CancellationToken ct)
    {
        var cycle2ItemIds = new List<(string ProjectId, string ItemId)>(TotalAgents);
        for (var p = 0; p < ProjectCount; p++)
        {
            AwaitOnUi(session, runtime.SelectProjectAsync(projects[p].Id, ct), ct);
            for (var a = 0; a < AgentsPerProject; a++)
            {
                var pane = runtime.OpenAgentTab(AgentCatalogIds[a % AgentCatalogIds.Length], title: $"C2-P{p + 1}-A{a + 1}");
                Assert.NotNull(pane);
                cycle2ItemIds.Add((projects[p].Id, pane.Id));
                var ctrl = runtime.FindAgentSession(pane.Id);
                Assert.NotNull(ctrl);
                AwaitOnUi(session, ctrl.EnsureStartedAsync(cancellationToken: ct), ct);
                Assert.NotNull(ctrl.SessionId);
                var t = transportFactory.FindBySessionId(ctrl.SessionId);
                Assert.NotNull(t);
                var promptTask = ctrl.SendPromptAsync(CreateSendPayload("Cycle 2 check"), cancellationToken: ct);
                while (!t.HasPendingPrompt)
                {
                    session.Platform.RunFrame();
                }

                for (var k = 0; k < 5; k++)
                {
                    t.Emit(new AcpTextDeltaEvent("message", BuildMarkdownChunk($"[C2-P{p + 1}-A{a + 1}]", 1, k), $"c2-{pane.Id}"));
                }

                t.CompletePrompt();
                AwaitOnUi(session, promptTask, ct);
            }

            session.PumpFrames(1);
        }

        foreach (var group in cycle2ItemIds.GroupBy(static x => x.ProjectId))
        {
            AwaitOnUi(session, runtime.SelectProjectAsync(group.Key, ct), ct);
            var dock = runtime.ActiveProjectDock;
            Assert.NotNull(dock);
            foreach (var entry in group)
            {
                AwaitOnUi(session, dock.CloseTabAsync(entry.ItemId, force: true), ct);
            }

            session.PumpFrames(1);
        }
    }

    private static List<Task<AcpPromptResult>> StartConcurrentTurnOnAll(AwTestSession session, List<AgentSlot> allSlots, int turnNumber, CancellationToken ct)
    {
        var tasks = new List<Task<AcpPromptResult>>(allSlots.Count);
        foreach (var slot in allSlots)
        {
            var payload = CreateSendPayload($"Run stress task {slot.Tag} turn {turnNumber}");
            var task = slot.Controller.SendPromptAsync(payload, cancellationToken: ct);
            tasks.Add(task);
        }

        // Pump headless dispatcher frames until all 20 transports register their active PromptAsync gate.
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            session.Platform.RunFrame();
            var ready = true;
            for (var i = 0; i < allSlots.Count; i++)
            {
                if (allSlots[i].ActiveTransport?.HasPendingPrompt != true)
                {
                    ready = false;
                    break;
                }
            }

            if (ready)
            {
                break;
            }

            Thread.Sleep(2);
        }

        return tasks;
    }

    private static void AwaitOnUi(AwTestSession session, Task task, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (!task.IsCompleted)
        {
            ct.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for async operation on headless UI pump.");
            }

            session.Platform.RunFrame();
            if (!task.IsCompleted)
            {
                Thread.Sleep(1);
            }
        }

        task.GetAwaiter().GetResult();
    }

    private static T AwaitOnUi<T>(AwTestSession session, Task<T> task, CancellationToken ct)
    {
        AwaitOnUi(session, (Task)task, ct);
        return task.GetAwaiter().GetResult();
    }

    private static void CompleteAllActiveTurns(List<AgentSlot> allSlots)
    {
        foreach (var slot in allSlots)
        {
            slot.ActiveTransport?.CompletePrompt();
        }
    }

    private static int CountOwnedStreams(List<AgentSlot> allSlots)
    {
        var total = 0;
        for (var i = 0; i < allSlots.Count; i++)
        {
            total += allSlots[i].Controller.Bridge.OwnedStreamCount;
        }

        return total;
    }

    private static string BuildMarkdownChunk(string tag, int turnNumber, int step)
    {
        var template = MarkdownChunkTemplates[step % MarkdownChunkTemplates.Length];
        return string.Concat(template, tag, "::T", turnNumber.ToString(CultureInfo.InvariantCulture), "#", step.ToString(CultureInfo.InvariantCulture), " ");
    }

    private static double PumpSingleFrameTimed(AwTestSession session)
    {
        var sw = Stopwatch.GetTimestamp();
        session.Platform.RunFrame();
        return ElapsedMs(sw);
    }

    private static void PumpFramesTimed(AwTestSession session, int count, List<double> sink)
    {
        for (var i = 0; i < count; i++)
        {
            sink.Add(PumpSingleFrameTimed(session));
        }
    }

    private static double ElapsedMs(long startTimestamp) =>
        (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency;

    private static void ForceFullGc()
    {
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var copy = values.ToArray();
        Array.Sort(copy);
        var idx = Math.Clamp((int)Math.Ceiling(p * copy.Length) - 1, 0, copy.Length - 1);
        return copy[idx];
    }

    private static string CreateSampleProjectDir(string root, string folderName)
    {
        var dir = Path.Combine(root, folderName);
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "README.md"), $"# {folderName}\nStress test workspace.\n");
        File.WriteAllText(Path.Combine(dir, "src", "Program.cs"), "Console.WriteLine(\"stress\");\n");
        return dir;
    }

    private static AwComposerSendPayload CreateSendPayload(string text) => new(
        Text: text,
        Attachments: [],
        ModeId: "default",
        CustomAgentId: null,
        ModelId: "claude-sonnet-4",
        PermissionId: "default",
        EffortIndex: 1,
        FastMode: false,
        ThinkingEnabled: true);

    private static void CleanupGlobalState()
    {
        AwAppHost.Reset();
        AwAppHost.ConfigureOverrides = null;
        AwAppHost.PlatformBackend = null;
        AppLangResources.SetLanguage("zh-CN");
        ArcThemeManager.Apply(ArcThemeState.Default);
    }

    private sealed class AgentSlot(
        int projectIndex,
        int agentIndex,
        string projectId,
        string itemId,
        string tag,
        AwAcpSessionController controller)
    {
        public int ProjectIndex { get; } = projectIndex;
        public int AgentIndex { get; } = agentIndex;
        public string ProjectId { get; } = projectId;
        public string ItemId { get; } = itemId;
        public string Tag { get; } = tag;
        public AwAcpSessionController Controller { get; } = controller;

        public ControllableStressTransport? ActiveTransport { get; set; }
    }

    private sealed class ControllableStressTransportFactory : IAwAgentTransportFactory
    {
        private readonly ConcurrentQueue<ControllableStressTransport> _created = new();

        public IReadOnlyCollection<ControllableStressTransport> CreatedTransports => _created;

        public ControllableStressTransport? FindBySessionId(string sessionId) =>
            _created.FirstOrDefault(t => string.Equals(t.SessionId, sessionId, StringComparison.Ordinal));

        public IAwAgentTransport Create(string agentId)
        {
            var transport = new ControllableStressTransport(agentId);
            _created.Enqueue(transport);
            return transport;
        }
    }

    private sealed class ControllableStressTransport(string agentId) : IAwAgentTransport
    {
        private readonly object _gate = new();
        private TaskCompletionSource<AcpPromptResult>? _pendingPrompt;
        private bool _connected;
        private string? _sessionId;

        public event Action<AcpRuntimeEvent>? EventReceived;

        public bool IsConnected => _connected;

        public string? SessionId => _sessionId;

        public int ProtocolVersion => 2;

        public string SourceLabel => "StressACP";

        public AcpSessionModeState? Modes => null;

        public AcpSessionModelState? Models => null;

        public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

        public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

        public bool HasPendingPrompt
        {
            get
            {
                lock (_gate)
                {
                    return _pendingPrompt is { Task.IsCompleted: false };
                }
            }
        }

        public Task<AcpSessionStartResult> StartAsync(
            AwAgentTransportStartRequest request,
            AcpSessionCallbacks callbacks,
            CancellationToken cancellationToken = default)
        {
            _connected = true;
            _sessionId = "stress-" + agentId + "-" + Guid.NewGuid().ToString("N")[..6];
            return Task.FromResult(new AcpSessionStartResult
            {
                SessionId = _sessionId,
            });
        }

        public Task<AcpPromptResult> PromptAsync(
            string text,
            IReadOnlyList<AcpPromptAttachment>? attachments = null,
            Action? onPromptWritten = null,
            CancellationToken cancellationToken = default)
        {
            TaskCompletionSource<AcpPromptResult> tcs;
            lock (_gate)
            {
                tcs = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingPrompt = tcs;
            }

            onPromptWritten?.Invoke();
            return tcs.Task;
        }

        public void Emit(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);

        public void CompletePrompt(string stopReason = "end_turn")
        {
            TaskCompletionSource<AcpPromptResult>? tcs;
            lock (_gate)
            {
                tcs = _pendingPrompt;
                _pendingPrompt = null;
            }

            tcs?.TrySetResult(new AcpPromptResult { StopReason = stopReason });
        }

        public Task CancelAsync(CancellationToken cancellationToken = default)
        {
            CompletePrompt("cancelled");
            return Task.CompletedTask;
        }

        public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            CompletePrompt("disposed");
            _connected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class IsolatedStressEnv : IDisposable
    {
        public IsolatedStressEnv()
        {
            Paths = new TempAppPaths();
            Directory.CreateDirectory(Paths.DataDirectory);
            Directory.CreateDirectory(Paths.CacheDirectory);
            Directory.CreateDirectory(Paths.Home);
        }

        public TempAppPaths Paths { get; }

        public string Root => Paths.Root;

        public void ConfigureHost(PlatformBackend? platform = null, Action<IServiceCollection>? extraOverrides = null)
        {
            AwAppHost.Reset();
            AwAppHost.PlatformBackend = platform;
            AwAppHost.ConfigureOverrides = services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(Paths));
                services.Replace(ServiceDescriptor.Singleton<IAutoStartService, NoAutoStartService>());
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new FileSecretStore(Paths)));
                services.Replace(ServiceDescriptor.Singleton(new UserHome(Paths.Home)));
                services.Replace(ServiceDescriptor.Singleton(new AgentCustomizationService(Paths.Home)));
                extraOverrides?.Invoke(services);
            };
        }

        public void Dispose() => Paths.Dispose();
    }

    private sealed record MemorySample(
        string Label,
        double FrameMs,
        double ManagedHeapMb,
        double RssMb,
        int Gen0,
        int Gen1,
        int Gen2,
        int WarmCount,
        int HiddenWarmCount,
        int ActiveRegistryCount,
        int DetachedRegistryCount,
        int OwnedStreams);

    private sealed record PhaseSummary(
        string Name,
        double WallMs,
        double CpuMs,
        double CpuPercent,
        double ManagedHeapMb,
        double RssMb,
        int OwnedStreams);

    private sealed class StressTelemetry
    {
        public List<double> SteadyFrameMs { get; } = [];
        public List<double> SteadyEmitMs { get; } = [];
        public List<double> SteadyRenderMs { get; } = [];
        public List<double> SameProjectHot3SwitchMs { get; } = [];
        public List<double> SameProjectHot3ActivateMs { get; } = [];
        public List<double> SteadyWith3MountedWarmMs { get; } = [];
        public List<double> SameProjectWarmSwitchMs { get; } = [];
        public List<double> SameProjectColdSwitchMs { get; } = [];
        public List<double> CrossProjectSwitchMs { get; } = [];
        public List<double> CrossSessionJumpMs { get; } = [];
        public List<double> EnduranceFrameMs { get; } = [];
        public List<MemorySample> Timeline { get; } = [];
        public List<MemorySample> TurnRetentionSamples { get; } = [];
        public List<PhaseSummary> Phases { get; } = [];
        public int EventsEmittedPhase2 { get; set; }
        public int WarmHits { get; set; }
        public int WarmMisses { get; set; }
        public int AliveControllersAfterClose { get; set; }
        public int AliveStatesAfterClose { get; set; }
        public int AliveControllersAfterRuntimeDispose { get; set; }
        public List<string> AliveControllerTagsAfterClose { get; } = [];

        public void RecordPhaseSample(string label, Process process, AwWorkbenchRuntime runtime, int activeStreams)
        {
            Timeline.Add(CaptureSample(label, 0, process, runtime, activeStreams));
        }

        public void RecordTimelinePoint(string label, double frameMs, Process process, AwWorkbenchRuntime runtime, int activeStreams)
        {
            Timeline.Add(CaptureSample(label, frameMs, process, runtime, activeStreams));
        }

        public void RecordTurnRetentionSample(int turn, Process process, AwWorkbenchRuntime runtime, int activeStreams)
        {
            var sample = CaptureSample($"after_turn_{turn}_gc", 0, process, runtime, activeStreams);
            TurnRetentionSamples.Add(sample);
            Timeline.Add(sample);
        }

        public void RecordPhaseSummary(string name, double wallMs, double cpuMs, Process process, AwWorkbenchRuntime runtime, int activeStreams)
        {
            process.Refresh();
            var cpuPct = wallMs > 0 ? (cpuMs / wallMs) * 100.0 : 0.0;
            Phases.Add(new PhaseSummary(
                Name: name,
                WallMs: wallMs,
                CpuMs: cpuMs,
                CpuPercent: cpuPct,
                ManagedHeapMb: GC.GetTotalMemory(false) / (1024.0 * 1024.0),
                RssMb: process.WorkingSet64 / (1024.0 * 1024.0),
                OwnedStreams: activeStreams));
        }

        private static MemorySample CaptureSample(string label, double frameMs, Process process, AwWorkbenchRuntime runtime, int activeStreams)
        {
            process.Refresh();
            var registry = runtime.TabRegistry as AwTabContentRegistry;
            return new MemorySample(
                Label: label,
                FrameMs: frameMs,
                ManagedHeapMb: GC.GetTotalMemory(false) / (1024.0 * 1024.0),
                RssMb: process.WorkingSet64 / (1024.0 * 1024.0),
                Gen0: GC.CollectionCount(0),
                Gen1: GC.CollectionCount(1),
                Gen2: GC.CollectionCount(2),
                WarmCount: runtime.WarmDocking.WarmCount,
                HiddenWarmCount: runtime.WarmDocking.HiddenCount,
                ActiveRegistryCount: registry?.ActiveCount ?? 0,
                DetachedRegistryCount: registry?.DetachedCount ?? 0,
                OwnedStreams: activeStreams);
        }

        public void WriteJsonReport(string path)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var stream = File.Create(path);
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            writer.WriteStartObject();
            writer.WriteNumber("projectCount", ProjectCount);
            writer.WriteNumber("agentsPerProject", AgentsPerProject);
            writer.WriteNumber("totalAgents", TotalAgents);
            writer.WriteNumber("eventsEmittedPhase2", EventsEmittedPhase2);
            writer.WriteNumber("warmHits", WarmHits);
            writer.WriteNumber("warmMisses", WarmMisses);
            writer.WriteNumber("aliveControllersAfterClose", AliveControllersAfterClose);
            writer.WriteNumber("aliveStatesAfterClose", AliveStatesAfterClose);
            writer.WriteNumber("aliveControllersAfterRuntimeDispose", AliveControllersAfterRuntimeDispose);
            writer.WriteStartArray("aliveControllerTagsAfterClose");
            foreach (var tag in AliveControllerTagsAfterClose)
            {
                writer.WriteStringValue(tag);
            }

            writer.WriteEndArray();

            WriteLatencyStats(writer, "steadyFrameMs", SteadyFrameMs);
            WriteLatencyStats(writer, "steadyEmitMs", SteadyEmitMs);
            WriteLatencyStats(writer, "steadyRenderMs", SteadyRenderMs);
            WriteLatencyStats(writer, "steadyWith3MountedWarmMs", SteadyWith3MountedWarmMs);
            WriteLatencyStats(writer, "sameProjectHot3SwitchMs", SameProjectHot3SwitchMs);
            WriteLatencyStats(writer, "sameProjectHot3ActivateMs", SameProjectHot3ActivateMs);
            WriteLatencyStats(writer, "sameProjectWarmSwitchMs", SameProjectWarmSwitchMs);
            WriteLatencyStats(writer, "sameProjectColdSwitchMs", SameProjectColdSwitchMs);
            WriteLatencyStats(writer, "crossProjectSwitchMs", CrossProjectSwitchMs);
            WriteLatencyStats(writer, "crossSessionJumpMs", CrossSessionJumpMs);
            WriteLatencyStats(writer, "enduranceFrameMs", EnduranceFrameMs);

            writer.WriteStartArray("phases");
            foreach (var p in Phases)
            {
                writer.WriteStartObject();
                writer.WriteString("name", p.Name);
                writer.WriteNumber("wallMs", Math.Round(p.WallMs, 2));
                writer.WriteNumber("cpuMs", Math.Round(p.CpuMs, 2));
                writer.WriteNumber("cpuPercent", Math.Round(p.CpuPercent, 1));
                writer.WriteNumber("managedHeapMb", Math.Round(p.ManagedHeapMb, 2));
                writer.WriteNumber("rssMb", Math.Round(p.RssMb, 2));
                writer.WriteNumber("ownedStreams", p.OwnedStreams);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            writer.WriteStartArray("timeline");
            foreach (var t in Timeline)
            {
                writer.WriteStartObject();
                writer.WriteString("label", t.Label);
                writer.WriteNumber("frameMs", Math.Round(t.FrameMs, 2));
                writer.WriteNumber("managedHeapMb", Math.Round(t.ManagedHeapMb, 2));
                writer.WriteNumber("rssMb", Math.Round(t.RssMb, 2));
                writer.WriteNumber("gen0", t.Gen0);
                writer.WriteNumber("gen1", t.Gen1);
                writer.WriteNumber("gen2", t.Gen2);
                writer.WriteNumber("warmCount", t.WarmCount);
                writer.WriteNumber("hiddenWarmCount", t.HiddenWarmCount);
                writer.WriteNumber("activeRegistryCount", t.ActiveRegistryCount);
                writer.WriteNumber("detachedRegistryCount", t.DetachedRegistryCount);
                writer.WriteNumber("ownedStreams", t.OwnedStreams);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        private static void WriteLatencyStats(Utf8JsonWriter writer, string name, List<double> samples)
        {
            writer.WriteStartObject(name);
            writer.WriteNumber("count", samples.Count);
            if (samples.Count > 0)
            {
                var avg = samples.Average();
                var p50 = Percentile(samples, 0.50);
                var p95 = Percentile(samples, 0.95);
                var p99 = Percentile(samples, 0.99);
                var max = samples.Max();
                var over16 = samples.Count(static x => x > 16.67);
                var over33 = samples.Count(static x => x > 33.33);
                writer.WriteNumber("avg", Math.Round(avg, 2));
                writer.WriteNumber("p50", Math.Round(p50, 2));
                writer.WriteNumber("p95", Math.Round(p95, 2));
                writer.WriteNumber("p99", Math.Round(p99, 2));
                writer.WriteNumber("max", Math.Round(max, 2));
                writer.WriteNumber("over16_7ms", over16);
                writer.WriteNumber("over33_3ms", over33);
            }

            writer.WriteStartArray("raw");
            foreach (var v in samples)
            {
                writer.WriteNumberValue(Math.Round(v, 2));
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }
    }
}
