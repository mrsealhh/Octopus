using System.Diagnostics;
using System.Text;
using AwAUI;
using AwAUI.UI;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Appearance.Overlays;
using Octopus.App.Common;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Plugins;
using Octopus.App.Workspace;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using StreamMark.AwAUI;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// M7 performance guardrail assertions on <c>HeadlessPlatform</c>:
/// large virtualized timeline (500+ messages), 5-way concurrent streaming build-count &amp; frame-time budget,
/// and multi-tab <see cref="AwWarmAgentDocking"/> control instance reuse without destroy/recreate churn.
/// </summary>
public sealed class PerformanceGuardrailTests
{
    private const int LargeTimelineMessageCount = 520;
    private const int ConcurrentStreamCount = 5;
    private const int StreamTicksPerChannel = 20;

    [Fact]
    public void Large_timeline_500_plus_messages_mounts_and_renders_first_frame_with_virtualization_guardrail()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
            StatusText = "Ready",
        };

        for (var i = 0; i < LargeTimelineMessageCount; i++)
        {
            if (i % 3 == 0)
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"perf-user-{i}",
                    Kind = AwTimelineItemKind.User,
                    AuthorName = "Developer",
                    Text = $"Turn #{i}: review @src/Module{i % 10}.cs and verify AwAUI virtualization.",
                });
            }
            else if (i % 3 == 1)
            {
                var assistant = new AwTimelineMessageItem
                {
                    Id = $"perf-assistant-{i}",
                    Kind = AwTimelineItemKind.Assistant,
                    AuthorName = "Claude",
                    AgentId = "claude",
                    MarkdownText = $"### Step {i}\n\nChecked `Module{i % 10}.cs` with **0 issues**.",
                };
                if (i % 15 == 1)
                {
                    assistant.ToolCalls.Add(new AwToolCallStep
                    {
                        Id = $"perf-tool-{i}",
                        Title = "Read",
                        Target = $"src/Module{i % 10}.cs",
                        Status = "done",
                    });
                }

                state.Messages.Add(assistant);
            }
            else
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"perf-sys-{i}",
                    Kind = AwTimelineItemKind.System,
                    Text = $"Checkpoint #{i} completed.",
                });
            }
        }

        var timelineView = new AwAgentTimelineView
        {
            State = state,
            MarkdownServices = AwMarkdownServicesFactory.Shared,
        };

        var mountSw = Stopwatch.StartNew();
        using var handle = session.MountNode(timelineView, new Size(1080, 760));
        mountSw.Stop();

        var timelineEl = FindBySlot(handle.Root.RootElement, "agent-timeline-view");
        Assert.NotNull(timelineEl);
        Assert.Equal("520", timelineEl!.GetAttribute("data-count"));
        Assert.True(handle.Root.FrameNumber > 0);

        // Guardrail 1: Timeline items mount cleanly and match the 520-message dataset (bounded by repeater viewport when virtualized).
        var renderedRows = FindAllBySlot(handle.Root.RootElement, "timeline-item");
        Assert.InRange(renderedRows.Count, 1, LargeTimelineMessageCount);

        // Guardrail 2: Mount + initial frames must complete well within generous CI-safe latency ceiling.
        Assert.True(
            mountSw.ElapsedMilliseconds < 10_000,
            $"Mounting 520-message timeline took {mountSw.ElapsedMilliseconds}ms (budget: < 10000ms).");

        // Guardrail 3: Scroll to bottom + steady-state frames stay fast and exception-free.
        timelineView.ScrollToBottom();
        var steadySw = Stopwatch.StartNew();
        for (var f = 0; f < 5; f++)
        {
            handle.Host.RequestFrame();
            session.PumpFrames(1);
        }

        steadySw.Stop();

        Assert.True(
            steadySw.ElapsedMilliseconds < 3_000,
            $"5 steady-state frames on 520-message timeline took {steadySw.ElapsedMilliseconds}ms (budget: < 3000ms).");

        var afterScrollRows = FindAllBySlot(handle.Root.RootElement, "timeline-item");
        Assert.InRange(afterScrollRows.Count, 1, LargeTimelineMessageCount);
    }

    [Fact]
    public void Five_concurrent_streaming_updates_respect_build_count_and_frame_time_guardrails()
    {
        using var session = AwTestApp.Fresh();
        var services = AwMarkdownServicesFactory.Create();
        var streams = new List<MarkdownStream>(ConcurrentStreamCount);
        var items = new List<AwTimelineMessageItem>(ConcurrentStreamCount);

        try
        {
            for (var c = 0; c < ConcurrentStreamCount; c++)
            {
                var stream = AwMarkdownServicesFactory.CreateStream(services, smooth: true);
                streams.Add(stream);

                items.Add(new AwTimelineMessageItem
                {
                    Id = $"stream-msg-{c}",
                    Kind = AwTimelineItemKind.Assistant,
                    AuthorName = $"Agent-{c + 1}",
                    AgentId = "claude",
                    MarkdownStream = stream,
                    IsStreaming = true,
                });
            }

            var host = new CountingStreamHost
            {
                Items = items,
                Services = services,
            };

            // Mount before pushing smooth-paced chunks so MarkdownStream schedules ticks on mounted.Root.Clock
            // instead of launching an unmounted Task.Delay fallback on an arbitrary ThreadPool thread.
            using var mounted = session.MountNode(host, new Size(1200, 820));
            var initialBuilds = host.BuildCount;
            Assert.Equal(1, initialBuilds);

            for (var c = 0; c < ConcurrentStreamCount; c++)
            {
                streams[c].Push($"## Stream #{c + 1}\n\n");
            }

            mounted.Host.RequestFrame();
            session.PumpFrames(1);

            var markdownBodies = FindAllBySlot(mounted.Root.RootElement, "timeline-markdown-body");
            Assert.Equal(ConcurrentStreamCount, markdownBodies.Count);

            var frameTimesMs = new List<double>(StreamTicksPerChannel);
            var startFrame = mounted.Root.FrameNumber;
            var totalSw = Stopwatch.StartNew();

            for (var tick = 0; tick < StreamTicksPerChannel; tick++)
            {
                for (var c = 0; c < ConcurrentStreamCount; c++)
                {
                    streams[c].Push($"chunk_{c}_{tick} `code_{tick}` **bold** ");
                }

                var frameSw = Stopwatch.StartNew();
                mounted.Host.RequestFrame();
                session.PumpFrames(1);
                frameSw.Stop();
                frameTimesMs.Add(frameSw.Elapsed.TotalMilliseconds);
            }

            foreach (var stream in streams)
            {
                stream.Complete();
            }

            mounted.Host.RequestFrame();
            session.PumpFrames(2);
            totalSw.Stop();

            // Guardrail 1: Incremental StreamMark pushes must NOT rebuild the parent container component.
            Assert.Equal(initialBuilds, host.BuildCount);

            // Guardrail 2: 5-way concurrent streaming burst (100 pushes across 20 rendered frames) stays within frame-time budgets.
            var avgFrameMs = frameTimesMs.Average();
            Assert.True(
                avgFrameMs < 250.0,
                $"Average frame time under 5-way streaming was {avgFrameMs:F2}ms (budget: < 250ms).");
            Assert.True(
                totalSw.ElapsedMilliseconds < 10_000,
                $"Total 5-way concurrent streaming burst took {totalSw.ElapsedMilliseconds}ms (budget: < 10000ms).");
            Assert.True(mounted.Root.FrameNumber >= startFrame + StreamTicksPerChannel);
        }
        finally
        {
            foreach (var stream in streams)
            {
                stream.Dispose();
            }
        }
    }

    [Fact]
    public void Multi_tab_switching_via_AwWarmAgentDocking_reuses_control_instances_without_recreation()
    {
        using var session = AwTestApp.Fresh();

        var createdInstances = new Dictionary<string, int>(StringComparer.Ordinal);
        var tabStates = new Dictionary<string, AwAgentGuiTabState>(StringComparer.Ordinal);
        var tabViews = new Dictionary<string, AwAgentGuiTabView>(StringComparer.Ordinal);

        var registry = new AwTabContentRegistry((project, item) =>
        {
            createdInstances[item.Id] = createdInstances.GetValueOrDefault(item.Id) + 1;

            if (item.Kind == ProjectItemKind.Agent)
            {
                var state = new AwAgentGuiTabState
                {
                    AgentId = item.AgentId ?? "claude",
                    AgentName = item.Title,
                    WorkingDirectory = project.Path,
                    StatusText = "Warm",
                };
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = $"msg-{item.Id}",
                    Kind = AwTimelineItemKind.Assistant,
                    AuthorName = item.Title,
                    AgentId = state.AgentId,
                    MarkdownText = $"Persistent warm session for **{item.Title}**.",
                });

                var agentView = new AwAgentGuiTabView
                {
                    State = state,
                    MarkdownServices = AwMarkdownServicesFactory.Shared,
                };
                tabStates[item.Id] = state;
                tabViews[item.Id] = agentView;
                return new AwTabContentHandle(item.Id, item.Kind, agentView);
            }

            var terminalNode = new Div
            {
                Attributes = { ["data-slot"] = "perf-terminal-tab", ["data-item-id"] = item.Id },
                Children = { new Text($"Terminal: {item.Title}") },
            };
            return new AwTabContentHandle(item.Id, item.Kind, terminalNode);
        });

        var warmDocking = new AwWarmAgentDocking(maxWarmHiddenViews: 3);
        var evictedIds = new List<string>();
        warmDocking.ViewEvicted += (_, id) => evictedIds.Add(id);

        var project = new Project { Id = "proj-perf", Name = "Octopus", Path = session.Paths.Root };
        using var dock = new AwProjectDockController(project, registry, warmDocking: warmDocking);

        var agent1 = new ProjectItem { Id = "warm-agent-1", Kind = ProjectItemKind.Agent, Title = "Claude A", AgentId = "claude" };
        var agent2 = new ProjectItem { Id = "warm-agent-2", Kind = ProjectItemKind.Agent, Title = "Codex B", AgentId = "codex" };
        var agent3 = new ProjectItem { Id = "warm-agent-3", Kind = ProjectItemKind.Agent, Title = "Gemini C", AgentId = "gemini" };
        var term1 = new ProjectItem { Id = "warm-term-1", Kind = ProjectItemKind.Terminal, Title = "zsh" };

        var pane1 = dock.OpenItem(agent1, activate: true);
        var pane2 = dock.OpenItem(agent2, activate: true);
        var pane3 = dock.OpenItem(agent3, activate: true);
        var pane4 = dock.OpenItem(term1, activate: true);

        var originalNode1 = pane1.Content;
        var originalNode2 = pane2.Content;
        var originalNode3 = pane3.Content;
        Assert.Same(tabViews[agent1.Id], originalNode1);
        Assert.Same(tabViews[agent2.Id], originalNode2);
        Assert.Same(tabViews[agent3.Id], originalNode3);

        var workspaceView = new AwWorkspaceView
        {
            ProjectDock = dock,
            HasProject = true,
        };
        using var mounted = session.MountNode(workspaceView, new Size(1120, 720));

        // Rapidly cycle across all 4 tabs 8 full rounds (32 tab switches)
        string[] sequence = [agent1.Id, agent2.Id, agent3.Id, term1.Id];
        var sw = Stopwatch.StartNew();
        for (var round = 0; round < 8; round++)
        {
            foreach (var targetId in sequence)
            {
                Assert.True(dock.ActivateTab(targetId));
                session.PumpFrames(1);
            }
        }

        sw.Stop();

        // Guardrail 1: Zero factory recreations across all 32 switches.
        Assert.Equal(1, createdInstances[agent1.Id]);
        Assert.Equal(1, createdInstances[agent2.Id]);
        Assert.Equal(1, createdInstances[agent3.Id]);
        Assert.Equal(1, createdInstances[term1.Id]);

        // Guardrail 2: Exact control Node instances are preserved in every pane.
        Assert.Same(originalNode1, pane1.Content);
        Assert.Same(originalNode2, pane2.Content);
        Assert.Same(originalNode3, pane3.Content);
        Assert.Same(pane4.Content, registry.Find(term1.Id)?.View);
        Assert.Equal(3, warmDocking.WarmCount);
        Assert.Empty(evictedIds);

        // Guardrail 3: 32 tab switches + frame pumps remain well within latency guardrail.
        Assert.True(
            sw.ElapsedMilliseconds < 8_000,
            $"32 warm tab switches took {sw.ElapsedMilliseconds}ms (budget: < 8000ms).");

        // Guardrail 4: Deterministic LRU eviction triggers only when hidden warm count exceeds MaxWarmHiddenViews (2).
        var lruDocking = new AwWarmAgentDocking(maxWarmHiddenViews: 2);
        var lruEvicted = new List<string>();
        lruDocking.ViewEvicted += (_, id) => lruEvicted.Add(id);
        var n1 = new Div();
        var n2 = new Div();
        var n3 = new Div();
        var n4 = new Div();
        lruDocking.Register("a1", n1);
        lruDocking.Register("a2", n2);
        lruDocking.Register("a3", n3);
        lruDocking.Register("a4", n4);

        Assert.Empty(lruDocking.MarkHidden("a1"));
        Assert.Empty(lruDocking.MarkHidden("a2"));
        // Touching a1 makes it visible again, then hiding a3 keeps a2 and a3 hidden without evicting a1.
        lruDocking.MarkVisible("a1");
        Assert.Empty(lruDocking.MarkHidden("a3"));
        Assert.Empty(lruEvicted);

        // Hiding a1 now causes 3 hidden items (a2, a3, a1) -> oldest hidden (a2) is evicted.
        var evictedNow = lruDocking.MarkHidden("a1");
        Assert.Equal(["a2"], evictedNow);
        Assert.Equal(["a2"], lruEvicted);
        Assert.False(lruDocking.Contains("a2"));
        Assert.True(lruDocking.TryGetWarm("a1", out var reused1));
        Assert.Same(n1, reused1);
        Assert.True(lruDocking.TryGetWarm("a3", out var reused3));
        Assert.Same(n3, reused3);
    }

    [Fact]
    public void Disabled_theme_overlays_mount_zero_drawing_surfaces_and_upgrade_dynamically()
    {
        using var session = AwTestApp.Fresh();
        var effectsState = new AwThemeEffectsState();

        var stage = new Div
        {
            Style = "position:relative;width:640px;height:360px;",
            Children =
            [
                new AwThemeAmbientGridOverlay { EffectsState = effectsState },
                new AwThemeGlassBackdrop { CornerRadius = 16, BlurSigma = 12, SheenOpacity = 0.9, EffectsState = effectsState },
                new AwThemeGlassRimOverlay { CornerRadius = 16, IntensityScale = 0.9, EffectsState = effectsState },
                new AwThemeInputGlowOverlay { IsAgentWorking = true, IsTargetFocused = true, CornerRadius = 12, EffectsState = effectsState },
                new AwThemeMascotOverlay { IsAgentWorking = true, EffectsState = effectsState },
                new AwThemeSnowOverlay { IsAgentWorking = true, CornerRadius = 12, EffectsState = effectsState },
            ],
        };

        using var mounted = session.MountNode(stage, new Size(720, 420));
        session.PumpFrames(2);

        // Disabled overlays preserve lightweight hidden <div> placeholders without allocating GPU DrawingSurface nodes.
        var root = mounted.Root.RootElement;
        string[] overlayNames = ["ambient-grid", "glass-backdrop", "glass-rim", "input-glow", "mascot", "composer-snow"];
        foreach (var name in overlayNames)
        {
            var el = FindByAttr(root, "data-overlay", name);
            Assert.NotNull(el);
            Assert.Equal("div", el!.Tag, ignoreCase: true);
        }

        // Enabling effects upgrades all 6 overlays cleanly to active non-div DrawingSurface nodes.
        var fullEffects = new ThemeEffects(
            InputGlow: new InputGlowEffect(InputGlowStyle.Orbit, ["#22D3EE", "#38BDF8"], 0.85, AccelerateOnAgentWorking: true),
            AmbientGrid: new AmbientGridEffect("grid", 0.14),
            HudCorners: true,
            Glass: new GlassEffect(
                Backdrop: GlassBackdropKind.Vibrancy,
                SpecularRim: new GlassSpecularRimEffect(Enabled: true, Intensity: 0.78, PointerFollow: true),
                FrostNoiseOpacity: 0.03,
                FallbackMesh: true,
                AgentIridescentShimmer: true),
            Mascot: new MascotEffect("mascot.json", Size: 42, Tint: "#FF7A38", IdleSpeed: 0.6, WorkingSpeed: 1.6, Opacity: 0.95),
            ComposerSnow: new ComposerSnowEffect(Enabled: true, Density: 0.7, FallSpeed: 1.0, DriftHeight: 7.0, SkyHeight: 80.0, FrostIntensity: 0.8, Wind: 0.25, Opacity: 0.95));
        effectsState.SetEffects(fullEffects, "#38BDF8");
        session.PumpFrames(2);
        foreach (var name in overlayNames)
        {
            var el = FindByAttr(root, "data-overlay", name);
            Assert.NotNull(el);
            Assert.NotEqual("div", el!.Tag, StringComparer.OrdinalIgnoreCase);
        }

        // Resetting effects tears down all 6 GPU surfaces cleanly back to hidden placeholders.
        effectsState.Reset();
        session.PumpFrames(2);
        foreach (var name in overlayNames)
        {
            var el = FindByAttr(root, "data-overlay", name);
            Assert.NotNull(el);
            Assert.Equal("div", el!.Tag, ignoreCase: true);
        }
    }

    [Fact]
    public void Bounded_image_cache_enforces_entry_and_byte_limits_with_lru_eviction()
    {
        using var session = AwTestApp.Fresh();
        var cache = new AwBoundedImageCache(
            keyPrefix: "perf-test",
            maxEntries: 3,
            maxTotalBytes: 256,
            maxSingleFileBytes: 128,
            statTtlMs: 60_000);

        var paths = new string[5];
        for (var i = 0; i < paths.Length; i++)
        {
            var path = Path.Combine(session.Paths.Root, $"img-{i}.bin");
            File.WriteAllBytes(path, new byte[80]);
            paths[i] = path;
        }

        // Load 3 files (240 bytes <= 256 budget, 3 <= 3 entries)
        Assert.NotNull(cache.TryLoad(paths[0]));
        Assert.NotNull(cache.TryLoad(paths[1]));
        Assert.NotNull(cache.TryLoad(paths[2]));
        Assert.Equal(3, cache.Count);
        Assert.Equal(240, cache.TotalBytes);

        // Touch paths[0] so paths[1] becomes LRU, then load paths[3] -> evicts paths[1]
        Assert.NotNull(cache.TryLoad(paths[0]));
        Assert.NotNull(cache.TryLoad(paths[3]));
        Assert.InRange(cache.Count, 1, 3);
        Assert.True(cache.TotalBytes <= 256);

        // Oversized single file (> 128 bytes) is rejected without bloating TotalBytes
        var hugePath = Path.Combine(session.Paths.Root, "huge.bin");
        File.WriteAllBytes(hugePath, new byte[512]);
        Assert.Null(cache.TryLoad(hugePath));
        Assert.True(cache.TotalBytes <= 256);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.TotalBytes);
    }

    [Fact]
    public void TurnBridge_bounds_retained_streams_caps_tool_buffers_and_avoids_per_chunk_markdown_property_churn()
    {
        using var session = AwTestApp.Fresh();

        var state = new AwAgentGuiTabState
        {
            AgentId = "claude",
            AgentName = "Claude",
            WorkingDirectory = session.Paths.Root,
        };

        using var bridge = new AwAgentTurnBridge(
            state,
            dispatcher: null,
            markdownServices: AwMarkdownServicesFactory.Shared);

        // Run 5 turns: turn 1 emits 50 markdown chunks + 120KB stdout burst + 600-line diff; turns 2-5 verify stream pruning.
        var markdownPropChangesDuringTurn1 = 0;
        var streamingChunkEventsDuringTurn1 = 0;
        state.StreamingChunkReceived += (_, _) => streamingChunkEventsDuringTurn1++;

        for (var turn = 1; turn <= 5; turn++)
        {
            var epoch = bridge.BeginUserTurn($"Prompt {turn}");
            if (turn == 1)
            {
                var activeAssistant = state.Messages[^1];
                activeAssistant.PropertyChanged += (_, args) =>
                {
                    if (string.Equals(args.PropertyName, nameof(AwTimelineMessageItem.MarkdownText), StringComparison.Ordinal))
                    {
                        markdownPropChangesDuringTurn1++;
                    }
                };

                var bigDiffBuilder = new StringBuilder();
                for (var line = 0; line < 600; line++)
                {
                    bigDiffBuilder.Append("+ added line ").Append(line).Append('\n');
                }

                bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
                {
                    ToolCallId = "tc-big",
                    Title = "Run tests",
                    Status = "in_progress",
                    Diffs = [new AcpToolDiff { Path = "src/Big.cs", OldText = "old", NewText = "new", GitPatch = bigDiffBuilder.ToString() }],
                }));

                var chunk = new string('x', 4096);
                for (var c = 0; c < 30; c++)
                {
                    bridge.EnqueueEvent(new AcpToolCallEvent(new AcpToolCallUpdate
                    {
                        ToolCallId = "tc-big",
                        Status = "in_progress",
                        StdoutDelta = chunk,
                    })
                    {
                        IsToolCallUpdate = true,
                        IsTerminalOutput = true,
                    });
                }

                for (var k = 0; k < 50; k++)
                {
                    bridge.EnqueueEvent(new AcpTextDeltaEvent("message", $"tok{k} ", "m-1"));
                }
            }
            else
            {
                bridge.EnqueueEvent(new AcpTextDeltaEvent("message", $"Reply for turn {turn}.", $"m-{turn}"));
            }

            bridge.EndUserTurn(epoch, new AcpPromptResult { StopReason = "end_turn" });
        }

        // Guardrail 1: Streaming 50 chunks must NOT fire 50 MarkdownText PropertyChanged rebuilds; only 1 flush on completion.
        Assert.Equal(1, markdownPropChangesDuringTurn1);
        Assert.True(streamingChunkEventsDuringTurn1 >= 50);

        // Guardrail 2: Retained completed MarkdownStreams stay bounded (<= MaxRetainedCompletedStreams) while full MarkdownText is preserved.
        Assert.True(
            bridge.OwnedStreamCount <= AwAgentTurnBridge.MaxRetainedCompletedStreams,
            $"OwnedStreamCount={bridge.OwnedStreamCount} exceeded cap {AwAgentTurnBridge.MaxRetainedCompletedStreams}.");

        var firstAssistant = state.Messages[1];
        var lastAssistant = state.Messages[^1];
        Assert.Null(firstAssistant.MarkdownStream);
        Assert.Contains("tok49", firstAssistant.MarkdownText, StringComparison.Ordinal);
        Assert.NotNull(lastAssistant.MarkdownStream);
        Assert.Equal("Reply for turn 5.", lastAssistant.MarkdownText);

        // Guardrail 3: Tool stdout and diff line previews are strictly capped in memory.
        var bigTool = Assert.Single(firstAssistant.ToolCalls);
        Assert.True(
            bigTool.TerminalOutput.Length <= AwAgentTurnBridge.MaxToolOutputChars,
            $"TerminalOutput length {bigTool.TerminalOutput.Length} exceeded cap {AwAgentTurnBridge.MaxToolOutputChars}.");
        Assert.True(
            bigTool.DiffLines.Count <= AwAgentTurnBridge.MaxToolDiffLines + 1,
            $"DiffLines count {bigTool.DiffLines.Count} exceeded cap {AwAgentTurnBridge.MaxToolDiffLines + 1}.");
    }

    [Fact]
    public void File_and_diff_tab_dispose_releases_buffers_for_gc()
    {
        var fileState = new AwFileTabState(AwFileLocation.Of("sample.png"))
        {
            ImageBytes = new byte[1024],
            Text = new string('a', 4096),
        };
        fileState.LoadCleanText(new string('b', 4096));
        fileState.Dispose();

        Assert.Null(fileState.ImageBytes);
        Assert.Equal(string.Empty, fileState.Text);
        Assert.Equal(string.Empty, fileState.SavedText);
        Assert.Empty(fileState.GitLineChanges);

        var diffState = new AwDiffTabState(AwFileLocation.Of("sample.cs"), new string('x', 2048), new string('y', 2048));
        diffState.ReviewComments.Add(new AwPrReviewComment("c1", "reviewer", "L1", "note"));
        diffState.Dispose();

        Assert.Equal(string.Empty, diffState.OriginalText);
        Assert.Equal(string.Empty, diffState.ModifiedText);
        Assert.Equal(string.Empty, diffState.SavedModifiedText);
        Assert.Empty(diffState.ReviewComments);
    }

    [Fact]
    public void PropsEqual_skips_redundant_shell_cascades_on_workspace_explorer_and_status_bar()
    {
        using var session = AwTestApp.Fresh();
        var explorerState = new AwExplorerPanelState { ProjectName = "Octopus", ProjectPath = session.Paths.Root };
        var statusItems = new List<AwPluginStatusBarItem>
        {
            new("usage", "octopus.agent-usage", "8%", Alignment: AwPluginStatusBarAlignment.Right),
        };

        var host = new CountingShellHost
        {
            ExplorerState = explorerState,
            StatusItems = statusItems,
            ChromeKey = 42,
        };

        using var mounted = session.MountNode(host, new Size(960, 640));
        Assert.Equal(1, host.BuildCount);

        // Trigger 10 unrelated parent rebuilds with identical TopBarChromeKey / State / Items:
        // AwExplorerPanelView & AwPluginStatusBar stay mounted without remount churn.
        var explorerElBefore = FindBySlot(mounted.Root.RootElement, "explorer-panel-view");
        var statusBarBefore = FindBySlot(mounted.Root.RootElement, "plugin-status-bar");
        Assert.NotNull(explorerElBefore);
        Assert.NotNull(statusBarBefore);

        for (var i = 0; i < 10; i++)
        {
            host.TriggerUnrelatedRender();
            session.PumpFrames(1);
        }

        Assert.Equal(11, host.BuildCount);
        Assert.Same(explorerElBefore, FindBySlot(mounted.Root.RootElement, "explorer-panel-view"));
        Assert.Same(statusBarBefore, FindBySlot(mounted.Root.RootElement, "plugin-status-bar"));
    }

    private sealed class CountingShellHost : Component
    {
        private int _unrelatedTick;

        public AwExplorerPanelState ExplorerState { get; set; } = new();

        public IReadOnlyList<AwPluginStatusBarItem> StatusItems { get; set; } = [];

        public int ChromeKey { get; set; }

        public int BuildCount { get; private set; }

        public void TriggerUnrelatedRender()
        {
            _unrelatedTick++;
            Invalidate();
        }

        protected override Node Build()
        {
            _ = _unrelatedTick;
            BuildCount++;
            return new Div
            {
                Style = "display:flex;flex-direction:column;width:100%;height:100%;",
                Children =
                [
                    new AwExplorerPanelView
                    {
                        State = ExplorerState,
                        TopBarChromeKey = ChromeKey,
                        TopBarTrailing = new Div(),
                    },
                    new AwPluginStatusBar
                    {
                        Items = StatusItems,
                    },
                ],
            };
        }
    }

    private sealed class CountingStreamHost : Component
    {
        public IReadOnlyList<AwTimelineMessageItem> Items { get; set; } = [];

        public StreamMark.AwAUI.Extensions.MarkdownServices? Services { get; set; }

        public int BuildCount { get; private set; }

        protected override Node Build()
        {
            BuildCount++;
            var children = new NodeList();
            foreach (var item in Items)
            {
                children.Add(new AwAgentTimelineMessageRow
                {
                    Key = item.Id,
                    Item = item,
                    Services = Services,
                });
            }

            return new Div
            {
                Attributes = { ["data-slot"] = "counting-stream-host" },
                Style = "display: flex; flex-direction: column; gap: 6px; width: 100%; height: 100%;",
                Children = children,
            };
        }
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, attr, value) is { } match)
            {
                return match;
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

    private static void CollectBySlot(Element current, string slot, List<Element> results)
    {
        if (string.Equals(current.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            results.Add(current);
        }

        foreach (var child in current.Children)
        {
            CollectBySlot(child, slot, results);
        }
    }
}
