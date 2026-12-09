using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Octopus.App.Composition;
using Octopus.App.Debug;
using Octopus.App.Explorer;
using Octopus.App.Files.Code;
using Octopus.App.Services;
using Octopus.App.Tests.Explorer;
using Octopus.App.Tests.Files;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc;
using Xunit;

namespace Octopus.App.Tests;

public class DapDebuggerTests
{
    // ---- 1. Catalog & Experiments Gate -------------------------------------------------------------------------

    [Fact]
    public void Catalog_ships_netcoredbg_vscode_interpreter_with_install_hints_and_no_node_cdp()
    {
        Assert.Single(DebugAdapterCatalog.All);
        var netcoredbg = DebugAdapterCatalog.Default;
        Assert.Equal("netcoredbg", netcoredbg.Id);
        Assert.Equal("netcoredbg", netcoredbg.Executable);
        Assert.Equal("coreclr", netcoredbg.AdapterType);
        Assert.Contains("--interpreter=vscode", netcoredbg.Arguments);
        Assert.True(netcoredbg.IsSupported);
        Assert.Contains(netcoredbg.Install, r => r.Tool == "brew" && r.CommandLine.Contains("netcoredbg", StringComparison.Ordinal));
        Assert.Contains("github.com/Samsung/netcoredbg", netcoredbg.ReleasesUrl ?? "", StringComparison.OrdinalIgnoreCase);

        // Planned P1 specs are present for extensibility; Node --inspect (CDP) is explicitly excluded.
        Assert.Contains(DebugAdapterCatalog.Planned, s => s.Id == "debugpy" && !s.IsSupported);
        Assert.Contains(DebugAdapterCatalog.Planned, s => s.Id == "codelldb" && !s.IsSupported);
        Assert.DoesNotContain(DebugAdapterCatalog.All.Concat(DebugAdapterCatalog.Planned),
            s => s.Arguments.Any(a => a.Contains("--inspect", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void Debugger_experiment_defaults_to_off_and_persists_through_json_settings_store()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-dbg-exp-").FullName;
        try
        {
            var paths = new TempPaths(dir);
            using (var store = new JsonSettingsStore(paths))
            {
                store.Load();
                Assert.False(store.Current.Experiments.Debugger);

                store.Update(s => s.Experiments.Debugger = true);
                store.Flush();
            }

            using var reloaded = new JsonSettingsStore(paths);
            reloaded.Load();
            Assert.True(reloaded.Current.Experiments.Debugger);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- 2. DapProtocolClient: Content-Length framing & interleaved events/responses ---------------------------

    [Fact]
    public async Task Dap_client_handles_fragmented_content_length_utf8_and_interleaved_events_and_responses()
    {
        await using var harness = new MockDapHarness();
        var observedEvents = new ConcurrentQueue<string>();
        var outputs = new ConcurrentQueue<DapOutputEvent>();
        harness.Client.EventReceived += e => observedEvents.Enqueue(e.EventName);
        harness.Client.Output += e => outputs.Enqueue(e);

        // Respond out-of-order and interleave an event with multi-byte UTF-8 text ("调试输出 🚀").
        var seenReq1 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenReq2 = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Server.CustomHandler = async (seq, command, _, server) =>
        {
            if (command == "threads")
            {
                seenReq1.TrySetResult(seq);
                await seenReq2.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                // Send output event with multi-byte UTF-8 characters fragmented byte-by-byte before response!
                await server.SendEventAsync("output", w =>
                {
                    w.WriteString("category", "stdout");
                    w.WriteString("output", "调试输出 🚀\n");
                }, chunkSize: 3);
                await server.SendResponseAsync(seq, command, true, w =>
                {
                    w.WriteStartArray("threads");
                    w.WriteStartObject();
                    w.WriteNumber("id", 7);
                    w.WriteString("name", "Main Thread");
                    w.WriteEndObject();
                    w.WriteEndArray();
                }, chunkSize: 5);
                return true;
            }
            if (command == "evaluate")
            {
                seenReq2.TrySetResult(seq);
                // Reply to request #2 BEFORE request #1!
                await server.SendResponseAsync(seq, command, true, w =>
                {
                    w.WriteString("result", "你好世界");
                    w.WriteString("type", "string");
                    w.WriteNumber("variablesReference", 0);
                }, chunkSize: 4);
                return true;
            }
            return false;
        };

        var ct = TestContext.Current.CancellationToken;
        var t1 = harness.Client.ThreadsAsync(ct);
        await seenReq1.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var t2 = harness.Client.EvaluateAsync("greeting", frameId: 1, cancellationToken: ct);

        var eval = await t2.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var threads = await t1.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal("你好世界", eval.Result);
        Assert.Equal("string", eval.Type);
        Assert.Single(threads);
        Assert.Equal(7, threads[0].Id);
        Assert.Contains("output", observedEvents);
        Assert.Contains(outputs, o => o.Output == "调试输出 🚀\n");
    }

    [Fact]
    public async Task Dap_client_executes_full_p0_lifecycle_requests_and_cleans_up_on_eof()
    {
        await using var harness = new MockDapHarness();
        var initializedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppedTcs = new TaskCompletionSource<DapStoppedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuedTcs = new TaskCompletionSource<DapContinuedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminatedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        harness.Client.Initialized += () => initializedTcs.TrySetResult();
        harness.Client.Stopped += e => stoppedTcs.TrySetResult(e);
        harness.Client.Continued += e => continuedTcs.TrySetResult(e);
        harness.Client.Terminated += _ => terminatedTcs.TrySetResult();
        harness.Client.Disconnected += _ => disconnectedTcs.TrySetResult();

        var ct = TestContext.Current.CancellationToken;
        var caps = await harness.Client.InitializeAsync(cancellationToken: ct);
        Assert.True(caps.SupportsConfigurationDoneRequest);
        Assert.True(caps.SupportsTerminateRequest);
        await initializedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var bps = await harness.Client.SetBreakpointsAsync("/proj/Program.cs", [new DapSourceBreakpoint(12), new DapSourceBreakpoint(25)], ct);
        Assert.Equal(2, bps.Count);
        Assert.True(bps[0].Verified);
        Assert.False(bps[1].Verified);

        await harness.Client.ConfigurationDoneAsync(ct);
        await harness.Client.LaunchAsync(new DapLaunchRequest("/proj/bin/App.dll", Args: ["--demo"], Cwd: "/proj"), ct);

        var stopped = await stoppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("breakpoint", stopped.Reason);
        Assert.Equal(1, stopped.ThreadId);

        var threads = await harness.Client.ThreadsAsync(ct);
        Assert.Single(threads);

        var frames = await harness.Client.StackTraceAsync(1, cancellationToken: ct);
        Assert.Equal(2, frames.Count);
        Assert.Equal("Main", frames[0].Name);
        Assert.Equal(12, frames[0].Line);

        var scopes = await harness.Client.ScopesAsync(frames[0].Id, ct);
        Assert.Single(scopes);
        Assert.Equal("Locals", scopes[0].Name);

        var locals = await harness.Client.VariablesAsync(scopes[0].VariablesReference, cancellationToken: ct);
        Assert.Equal(2, locals.Count);
        Assert.Equal("counter", locals[0].Name);
        Assert.Equal("42", locals[0].Value);
        Assert.True(locals[1].HasChildren);

        var children = await harness.Client.VariablesAsync(locals[1].VariablesReference, cancellationToken: ct);
        Assert.Single(children);
        Assert.Equal("Name", children[0].Name);

        var eval = await harness.Client.EvaluateAsync("counter + 1", frameId: frames[0].Id, cancellationToken: ct);
        Assert.Equal("43", eval.Result);

        await harness.Client.NextAsync(1, ct);
        await harness.Client.StepInAsync(1, ct);
        await harness.Client.StepOutAsync(1, ct);
        var allContinued = await harness.Client.ContinueAsync(1, ct);
        Assert.True(allContinued);
        await continuedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await harness.Client.PauseAsync(1, ct);
        await harness.Client.AttachAsync(new DapAttachRequest(ProcessId: 1234), ct);
        await harness.Client.TerminateAsync(cancellationToken: ct);
        await terminatedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await harness.Client.DisconnectAsync(cancellationToken: ct);

        // Closing the server output stream triggers clean Disconnected notification and fails pending requests.
        harness.Server.CloseServerToClient();
        await disconnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.False(harness.Client.IsConnected);
        await Assert.ThrowsAsync<DapDisconnectedException>(() => harness.Client.ThreadsAsync(ct));

        Assert.Equal(
            [
                "initialize", "setBreakpoints", "configurationDone", "launch",
                "threads", "stackTrace", "scopes", "variables", "variables",
                "evaluate", "next", "stepIn", "stepOut", "continue",
                "pause", "attach", "terminate", "disconnect",
            ],
            harness.Server.ReceivedCommands.ToArray());
    }

    // ---- 3. BreakpointStore ------------------------------------------------------------------------------------

    [Fact]
    public void Breakpoint_store_toggles_updates_verification_shifts_lines_and_persists_per_project()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-bp-store-").FullName;
        var projectA = Path.Combine(dir, "projA");
        var projectB = Path.Combine(dir, "projB");
        var fileA = Path.Combine(projectA, "Program.cs");
        var fileB = Path.Combine(projectB, "Other.cs");
        try
        {
            var paths = new TempPaths(dir);
            var notifications = new List<BreakpointsChangedEventArgs>();
            using (var store = new BreakpointStore(paths))
            {
                store.Changed += (_, e) => notifications.Add(e);

                Assert.True(store.Toggle(projectA, fileA, 20));
                Assert.True(store.Toggle(projectA, fileA, 10));
                Assert.True(store.Toggle(projectB, fileB, 5));

                // Ordered ascending by line number.
                var entries = store.GetForFile(projectA, fileA);
                Assert.Equal([10, 20], entries.Select(b => b.Line));
                Assert.All(entries, b => Assert.Equal(BreakpointVerificationState.Pending, b.State));

                // Adapter verification update marks line 10 verified and line 20 unverified.
                store.UpdateVerification(projectA, fileA, [
                    new DapBreakpoint(101, true, 10),
                    new DapBreakpoint(102, false, 20, "No symbols loaded"),
                ]);
                entries = store.GetForFile(projectA, fileA);
                Assert.Equal(BreakpointVerificationState.Verified, entries[0].State);
                Assert.Equal(BreakpointVerificationState.Unverified, entries[1].State);
                Assert.Equal("No symbols loaded", entries[1].Message);
                Assert.True(notifications[^1].IsVerificationUpdate);

                // Line shift: inserting 3 lines at line 12 shifts line 20 -> 23 while keeping line 10.
                store.AdjustLinesForEdit(projectA, fileA, editStartLine: 12, lineDelta: 3);
                Assert.Equal([10, 23], store.GetForFile(projectA, fileA).Select(b => b.Line));

                // Deleting lines 9..11 removes line 10 and shifts line 23 -> 20.
                store.AdjustLinesForEdit(projectA, fileA, editStartLine: 9, lineDelta: -3);
                Assert.Equal([20], store.GetForFile(projectA, fileA).Select(b => b.Line));

                // ResetVerification returns entries to Pending.
                store.ResetVerification(projectA);
                Assert.Equal(BreakpointVerificationState.Pending, store.GetForFile(projectA, fileA)[0].State);

                // Toggle off removes breakpoint.
                Assert.False(store.Toggle(projectA, fileA, 20));
                Assert.Empty(store.GetForFile(projectA, fileA));

                // Re-add two breakpoints to verify disk persistence.
                store.Set(projectA, fileA, 7);
                store.Set(projectA, fileA, 15);
                store.Flush();
            }

            // Reloading from disk restores per-project breakpoints in sorted order with Pending state.
            using var reloaded = new BreakpointStore(paths);
            Assert.Equal([7, 15], reloaded.GetForFile(projectA, fileA).Select(b => b.Line));
            Assert.Equal([5], reloaded.GetForFile(projectB, fileB).Select(b => b.Line));
            reloaded.ClearProject(projectA);
            Assert.Empty(reloaded.GetForFile(projectA, fileA));
            Assert.Single(reloaded.GetForFile(projectB, fileB));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- 4. DebugSessionManager state machine, live breakpoint sync, and frame navigation ----------------------

    [Fact]
    public async Task Debug_session_manager_drives_full_state_machine_live_breakpoints_and_editor_navigation()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-dbg-mgr-").FullName;
        var sourceFile = Path.Combine(dir, "Program.cs");
        var helperFile = Path.Combine(dir, "Helper.cs");
        try
        {
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Experiments.Debugger = true);
            using var bpStore = new BreakpointStore();
            bpStore.Set(dir, sourceFile, 12);
            bpStore.Set(dir, sourceFile, 25);

            var opener = new RecordingItemOpener();
            MockDapServer? activeServer = null;
            var statuses = new ConcurrentQueue<DebugSessionStatus>();
            var outputs = new ConcurrentQueue<DebugOutputEventArgs>();

            using var manager = new DebugSessionManager(
                settings,
                new StubExecutableLocator("/fake/bin/netcoredbg"),
                new StubLoginEnvironment(),
                bpStore,
                opener,
                connectionFactory: (_, _) =>
                {
                    var server = new MockDapServer(sourceFile, helperFile);
                    activeServer = server;
                    return Task.FromResult<IDebugAdapterConnection>(server.CreateConnection());
                });

            manager.StateChanged += (_, e) => statuses.Enqueue(e.Snapshot.Status);
            manager.OutputReceived += (_, e) => outputs.Enqueue(e);

            var ct = TestContext.Current.CancellationToken;
            var snap = await manager.StartAsync(new DebugLaunchConfig(dir, Path.Combine(dir, "App.dll")), ct);
            await WaitUntilAsync(() => manager.GetSnapshot(dir).Status == DebugSessionStatus.Paused, ct);

            snap = manager.GetSnapshot(dir);
            Assert.Equal(DebugSessionStatus.Paused, snap.Status);
            Assert.Equal(1, snap.PausedThreadId);
            Assert.Equal(10, snap.PausedFrameId);
            Assert.Equal(sourceFile, snap.PausedSourcePath);
            Assert.Equal(12, snap.PausedLine);
            Assert.Equal(2, snap.SafeCallStack.Count);
            Assert.Equal(2, snap.SafeLocals.Count);

            // Breakpoint verification from initial setBreakpoints was applied to BreakpointStore.
            var bps = bpStore.GetForFile(dir, sourceFile);
            Assert.Equal(BreakpointVerificationState.Verified, bps[0].State);
            Assert.Equal(BreakpointVerificationState.Unverified, bps[1].State);

            // Auto-jumped editor to the stopped frame.
            Assert.Contains(opener.OpenedFiles, f => f.Path == sourceFile && f.Line == 12);

            // Selecting a different stack frame reloads locals and jumps editor to Helper.cs:44.
            await manager.SelectFrameAsync(dir, 11, ct);
            snap = manager.GetSnapshot(dir);
            Assert.Equal(11, snap.PausedFrameId);
            Assert.Equal(helperFile, snap.PausedSourcePath);
            Assert.Equal(44, snap.PausedLine);
            Assert.Contains(opener.OpenedFiles, f => f.Path == helperFile && f.Line == 44);
            Assert.Contains(snap.SafeLocals, v => v.Name == "helperArg");

            // Lazy child expansion via GetVariablesAsync.
            var children = await manager.GetVariablesAsync(dir, 200, ct);
            Assert.Single(children);
            Assert.Equal("Name", children[0].Name);

            // Evaluate expression in paused frame.
            var eval = await manager.EvaluateAsync(dir, "counter + 1", cancellationToken: ct);
            Assert.Equal("43", eval.Result);

            // Toggling a breakpoint while active syncs setBreakpoints live to the adapter.
            Assert.NotNull(activeServer);
            var setBpBefore = activeServer!.ReceivedCommands.Count(c => c == "setBreakpoints");
            bpStore.Toggle(dir, sourceFile, 30);
            await WaitUntilAsync(() => activeServer.ReceivedCommands.Count(c => c == "setBreakpoints") > setBpBefore, ct);

            // Stepping & continuing transitions Paused -> Running.
            await manager.StepOverAsync(dir, ct);
            await WaitUntilAsync(() => manager.GetSnapshot(dir).Status == DebugSessionStatus.Running, ct);

            // Terminating cleans up session and resets breakpoint verification state back to Pending.
            await manager.StopAsync(dir, ct);
            Assert.Equal(DebugSessionStatus.Terminated, manager.GetSnapshot(dir).Status);
            Assert.All(bpStore.GetForFile(dir, sourceFile), b => Assert.Equal(BreakpointVerificationState.Pending, b.State));
            Assert.Contains(DebugSessionStatus.Starting, statuses);
            Assert.Contains(DebugSessionStatus.Paused, statuses);
            Assert.Contains(DebugSessionStatus.Terminated, statuses);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Debug_session_manager_reports_missing_adapter_and_respects_experiment_gate()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-dbg-missing-").FullName;
        try
        {
            var settings = new InMemorySettingsStore();
            using var bpStore = new BreakpointStore();
            using var manager = new DebugSessionManager(
                settings,
                new StubExecutableLocator(foundPath: null),
                new StubLoginEnvironment(),
                bpStore);

            // Disabled experiment gate refuses launch cleanly.
            var ct = TestContext.Current.CancellationToken;
            var gated = await manager.StartAsync(new DebugLaunchConfig(dir, "App.dll"), ct);
            Assert.Equal(DebugSessionStatus.Error, gated.Status);
            Assert.Contains("Experiments", gated.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);

            // Enabled experiment gate with missing netcoredbg returns actionable install hint.
            settings.Update(s => s.Experiments.Debugger = true);
            var missing = await manager.StartAsync(new DebugLaunchConfig(dir, "App.dll"), ct);
            Assert.Equal(DebugSessionStatus.Error, missing.Status);
            Assert.Contains("netcoredbg", missing.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains("github.com/Samsung/netcoredbg", missing.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- 5. DebugPanelViewModel commands, lazy variable expansion, REPL, and missing adapter -------------------

    [Fact]
    public async Task Debug_panel_viewmodel_handles_missing_adapter_launch_stepping_lazy_vars_and_console_repl()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-dbg-vm-").FullName;
        var sourceFile = Path.Combine(dir, "Program.cs");
        var helperFile = Path.Combine(dir, "Helper.cs");
        try
        {
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Experiments.Debugger = true);
            using var bpStore = new BreakpointStore();

            // First test missing adapter hint.
            using (var missingMgr = new DebugSessionManager(settings, new StubExecutableLocator(null), new StubLoginEnvironment(), bpStore))
            using (var missingVm = new DebugPanelViewModel(missingMgr, bpStore, settings: settings))
            {
                missingVm.SetProject(dir);
                missingVm.ProgramPath = "App.dll";
                await missingVm.RefreshAdapterStatusAsync();
                Assert.True(missingVm.IsAdapterMissing);
                Assert.Contains("netcoredbg", missingVm.AdapterMissingMessage, StringComparison.OrdinalIgnoreCase);
                Assert.False(missingVm.CanStart);
            }

            // Now test full DebugPanelViewModel with mock DAP server.
            var opener = new RecordingItemOpener();
            MockDapServer? server = null;
            using var manager = new DebugSessionManager(
                settings,
                new StubExecutableLocator("/fake/bin/netcoredbg"),
                new StubLoginEnvironment(),
                bpStore,
                opener,
                connectionFactory: (_, _) =>
                {
                    server = new MockDapServer(sourceFile, helperFile);
                    return Task.FromResult<IDebugAdapterConnection>(server.CreateConnection());
                });

            using var vm = new DebugPanelViewModel(manager, bpStore, settings: settings);
            vm.SetProject(dir);
            await vm.RefreshAdapterStatusAsync();
            Assert.False(vm.IsAdapterMissing);
            Assert.Equal("/fake/bin/netcoredbg", vm.AdapterPath);

            vm.ProgramPath = Path.Combine(dir, "App.dll");
            vm.ArgumentsText = "--port 5000";
            Assert.True(vm.CanStart);

            var ct = TestContext.Current.CancellationToken;
            await vm.StartCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.IsPaused && vm.CallStack.Count == 2 && vm.Variables.Count == 2, ct);

            Assert.True(vm.CanStep);
            Assert.True(vm.CanContinue);
            Assert.True(vm.CanStop);
            Assert.True(vm.CanEvaluate);

            // Lazy child expansion in Variables list.
            var expandable = vm.Variables.First(v => v.CanExpand);
            Assert.False(expandable.IsExpanded);
            await vm.ToggleVariableExpandCommand.ExecuteAsync(expandable);
            Assert.True(expandable.IsExpanded);
            Assert.Equal(3, vm.Variables.Count);
            Assert.Equal("Name", vm.Variables[2].Name);
            Assert.Equal(1, vm.Variables[2].Depth);

            // Collapsing removes expanded child rows cleanly.
            await vm.ToggleVariableExpandCommand.ExecuteAsync(expandable);
            Assert.False(expandable.IsExpanded);
            Assert.Equal(2, vm.Variables.Count);

            // REPL evaluate in Debug Console.
            vm.ConsoleInput = "counter + 1";
            await vm.EvaluateConsoleCommand.ExecuteAsync(null);
            Assert.Equal("", vm.ConsoleInput);
            Assert.Contains(vm.ConsoleEntries, e => e.IsInput && e.Text == "> counter + 1");
            Assert.Contains(vm.ConsoleEntries, e => !e.IsInput && e.Text.Contains("43", StringComparison.Ordinal));

            // Adapter output event streams into Debug Console.
            Assert.NotNull(server);
            await server!.SendEventAsync("output", w =>
            {
                w.WriteString("category", "stdout");
                w.WriteString("output", "hello from debuggee\n");
            });
            await WaitUntilAsync(() => vm.ConsoleEntries.Any(e => e.Text.Contains("hello from debuggee", StringComparison.Ordinal)), ct);

            // Clicking second frame selects it and reloads locals.
            await vm.SelectFrameCommand.ExecuteAsync(vm.CallStack[1]);
            await WaitUntilAsync(() => vm.Variables.Any(v => v.Name == "helperArg"), ct);
            Assert.Contains(opener.OpenedFiles, f => f.Path == helperFile && f.Line == 44);

            // Step and stop commands work cleanly.
            await vm.StepOverCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.IsRunning, ct);
            await vm.StopCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.Status == DebugSessionStatus.Terminated, ct);

            vm.ClearConsoleCommand.Execute(null);
            Assert.Empty(vm.ConsoleEntries);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- 6. CodeViewerView gutter column + paused-line ModelDecoration + ExplorerTab.Debug ---------------------

    [AvaloniaFact]
    public async Task Code_viewer_registers_breakpoint_gutter_column_and_updates_paused_line_decoration()
    {
        var settings = AppHost.Get<ISettingsStore>();
        var bpStore = AppHost.Get<IBreakpointStore>();
        using var h = await FileTabHarness.OpenAsync("using System;\nclass Program\n{\n    static void Main()\n    {\n        var x = 1;\n    }\n}\n", "Program.cs");

        // Off by default until Experiments.Debugger is enabled.
        Assert.False(h.Code.UseDebugger);
        Assert.NotNull(h.CodeView.BreakpointGutterColumn);
        Assert.True(h.CodeView.BreakpointGutterColumn!.IsBeforeLineNumbers);
        Assert.Equal(18, h.CodeView.BreakpointGutterColumn.Width);
        Assert.False(h.CodeView.BreakpointGutterColumn.IsVisible);

        // Enabling Experiments.Debugger reveals the 18px gutter column before line numbers.
        settings.Update(s => s.Experiments.Debugger = true);
        await FileTabHarness.WaitUntil(() => h.Code.UseDebugger && h.CodeView.BreakpointGutterColumn.IsVisible);

        // Toggling a breakpoint updates BreakpointStore and DebugOverlay.
        Assert.True(h.CodeView.ToggleBreakpointAtLine(6));
        Assert.Single(bpStore.GetForFile(h.Directory, h.Path));
        Assert.Single(h.CodeView.DebugOverlayControl.Breakpoints);
        Assert.Equal(6, h.CodeView.DebugOverlayControl.Breakpoints[0].Line);

        // Applying a paused-line ModelDecoration highlights line 6 and clears when passed null.
        var decId = CodeEditorInterop.SetPausedLineDecoration(h.CodeEditor, 6);
        Assert.NotNull(decId);
        var range = CodeEditorInterop.GetDecorationRange(h.CodeEditor, decId);
        Assert.NotNull(range);
        Assert.Equal(6, range!.Value.StartLineNumber);

        var clearedId = CodeEditorInterop.SetPausedLineDecoration(h.CodeEditor, null);
        Assert.Null(clearedId);
        Assert.Null(CodeEditorInterop.GetDecorationRange(h.CodeEditor, decId));

        // Toggling off removes breakpoint.
        Assert.False(h.CodeView.ToggleBreakpointAtLine(6));
        Assert.Empty(bpStore.GetForFile(h.Directory, h.Path));
    }

    [AvaloniaFact]
    public async Task Explorer_shows_debug_tab_only_for_local_projects_when_debugger_experiment_is_enabled()
    {
        using var plain = new ExplorerFixture();
        plain.Write("Program.cs", "class Program {}\n");

        var settings = AppHost.Get<ISettingsStore>();
        var view = new ExplorerPanelView();
        var window = new Window { Width = 360, Height = 500, Content = view };
        window.Show();
        Frames.Pump();
        var group = view.GetVisualDescendants().OfType<ToggleGroup>().First();

        view.ProjectPath = plain.Root;
        await FileTabHarness.WaitUntil(() => view.Model.HasProject);
        Frames.Pump();

        // Off by default -> Debug tab hidden.
        Assert.False(view.Model.HasDebugTab);
        Assert.DoesNotContain("debug", group.Items.OfType<ToggleGroupOption>().Select(o => o.Value as string));

        // Enable Experiments.Debugger -> Debug tab appears and can be selected.
        settings.Update(s => s.Experiments.Debugger = true);
        await FileTabHarness.WaitUntil(() => view.Model.HasDebugTab);
        Frames.Pump();
        Assert.Contains("debug", group.Items.OfType<ToggleGroupOption>().Select(o => o.Value as string));

        view.Model.ShowDebugCommand.Execute(null);
        Frames.Pump();
        Assert.True(view.Model.IsDebugTab);
        Assert.Equal("debug", group.SelectedValue);
        Assert.NotNull(view.GetVisualDescendants().OfType<DebugPanelView>().FirstOrDefault());

        // Disable Experiments.Debugger -> Debug tab hides and falls back to Files.
        settings.Update(s => s.Experiments.Debugger = false);
        await FileTabHarness.WaitUntil(() => !view.Model.HasDebugTab && view.Model.IsFilesTab);
        Frames.Pump();
        Assert.DoesNotContain("debug", group.Items.OfType<ToggleGroupOption>().Select(o => o.Value as string));

        window.Close();
        view.Model.Dispose();
    }

    [Fact]
    public async Task Debug_session_manager_supports_prelaunch_build_delayed_initialized_and_settings_disable_stop()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-dbg-build-").FullName;
        var sourceFile = Path.Combine(dir, "Program.cs");
        var helperFile = Path.Combine(dir, "Helper.cs");
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var settings = new InMemorySettingsStore();
            settings.Update(s => s.Experiments.Debugger = true);
            using var bpStore = new BreakpointStore();
            bpStore.Set(dir, sourceFile, 12);

            var buildCommands = new List<string>();
            var buildExitCode = 1;

            using var manager = new DebugSessionManager(
                settings,
                new StubExecutableLocator("/fake/bin/netcoredbg"),
                new StubLoginEnvironment(),
                bpStore,
                opener: null,
                connectionFactory: (_, _) =>
                {
                    var server = new MockDapServer(sourceFile, helperFile, emitInitializedOnLaunch: true);
                    return Task.FromResult<IDebugAdapterConnection>(server.CreateConnection());
                },
                buildRunner: (cmd, _, _, onOutput, _) =>
                {
                    buildCommands.Add(cmd);
                    onOutput("stdout", "Building...\n");
                    return Task.FromResult(buildExitCode);
                });

            // Failing pre-launch build aborts launch with Error snapshot.
            var failed = await manager.StartAsync(new DebugLaunchConfig(dir, "App.dll", BuildBeforeLaunch: true), ct);
            Assert.Equal(DebugSessionStatus.Error, failed.Status);
            Assert.Contains("exit code 1", failed.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(["dotnet build"], buildCommands);

            // Succeeding pre-launch build + netcoredbg-style delayed `initialized` event (emitted during `launch`).
            buildExitCode = 0;
            _ = await manager.StartAsync(new DebugLaunchConfig(dir, "App.dll", BuildBeforeLaunch: true), ct);
            await WaitUntilAsync(() => manager.GetSnapshot(dir).Status == DebugSessionStatus.Paused, ct);
            Assert.Equal(BreakpointVerificationState.Verified, bpStore.GetForFile(dir, sourceFile)[0].State);

            // Disabling Experiments.Debugger stops the active session cleanly.
            settings.Update(s => s.Experiments.Debugger = false);
            await WaitUntilAsync(() => manager.GetSnapshot(dir).Status == DebugSessionStatus.Terminated, ct);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- Test doubles & in-process mock DAP server -------------------------------------------------------------

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct = default, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15, ct);
        }
        Assert.True(condition(), "Timed out waiting for async condition.");
    }

    private sealed class TempPaths(string root) : IAppPaths
    {
        public string DataDirectory => root;
        public string CacheDirectory => Path.Combine(root, "cache");
    }

    private sealed class StubExecutableLocator(string? foundPath) : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathOverride = null) =>
            foundPath is null ? [] : [foundPath];
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        private static readonly IReadOnlyDictionary<string, string> Env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = "/fake/bin",
        };

        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Env);
    }

    private sealed class RecordingItemOpener : IItemOpener
    {
        public ConcurrentQueue<(string Path, int? Line, int? Column)> OpenedFiles { get; } = new();

        public ProjectItem? OpenTerminal(string? workspaceId = null, string? workingDirectory = null) => null;
        public ProjectItem? OpenAgent(string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null) => null;
        public ProjectItem? OpenFile(string path) => OpenFile(path, null, null);
        public ProjectItem? OpenFile(string path, int? line, int? column = null)
        {
            OpenedFiles.Enqueue((path, line, column));
            return new ProjectItem { Kind = ProjectItemKind.File, FilePath = path };
        }
        public Task<ProjectItem?> OpenRemoteFileAsync(string remotePath) => Task.FromResult<ProjectItem?>(null);
        public ProjectItem? OpenView(string viewId, string title, PluginViewState? state = null) => null;
        public Task<ProjectItem?> PickAndOpenFileAsync(string? workspaceId = null) => Task.FromResult<ProjectItem?>(null);
        public Task<Project?> PickAndAddProjectAsync() => Task.FromResult<Project?>(null);
        public ProjectItem? OpenDefaultAgent(string? workspaceId = null, AgentLaunchOptions? launch = null) => null;
        public ProjectItem? OpenRunConfiguration(ProjectRunConfiguration configuration, string? workspaceId = null, IReadOnlyDictionary<string, string>? resolvedEnvironment = null) => null;
    }

    private sealed class MockDapHarness : IAsyncDisposable
    {
        public MockDapServer Server { get; }
        public DapProtocolClient Client { get; }

        public MockDapHarness(string primarySource = "/proj/Program.cs", string secondarySource = "/proj/Helper.cs")
        {
            Server = new MockDapServer(primarySource, secondarySource);
            Client = new DapProtocolClient(Server.ClientReadStream, Server.ClientWriteStream, leaveOpen: true);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    /// <summary>
    /// Full in-process stdio/stream mock DAP server over bidirectional <see cref="Pipe"/> streams.
    /// Speaks real <c>Content-Length: N\r\n\r\n&lt;json&gt;</c> DAP framing with zero reflection.
    /// </summary>
    private sealed class MockDapServer : IAsyncDisposable
    {
        private readonly Pipe _clientToServer = new();
        private readonly Pipe _serverToClient = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly Task _loopTask;
        private readonly string _primarySource;
        private readonly string _secondarySource;
        private readonly bool _emitInitializedOnLaunch;
        private int _serverSeq;

        public MockDapServer(string primarySource, string secondarySource, bool emitInitializedOnLaunch = false)
        {
            _primarySource = primarySource;
            _secondarySource = secondarySource;
            _emitInitializedOnLaunch = emitInitializedOnLaunch;
            ClientWriteStream = _clientToServer.Writer.AsStream();
            ClientReadStream = _serverToClient.Reader.AsStream();
            _loopTask = Task.Run(ServeLoopAsync);
        }

        public Stream ClientWriteStream { get; }
        public Stream ClientReadStream { get; }
        public ConcurrentQueue<string> ReceivedCommands { get; } = new();
        public Func<int, string, JsonElement?, MockDapServer, Task<bool>>? CustomHandler { get; set; }

        public IDebugAdapterConnection CreateConnection() => new PipeAdapterConnection(this);

        public void CloseServerToClient()
        {
            try { _serverToClient.Writer.Complete(); } catch { }
        }

        public async Task SendResponseAsync(
            int requestSeq,
            string command,
            bool success,
            Action<Utf8JsonWriter>? writeBody = null,
            string? message = null,
            int chunkSize = 0)
        {
            var seq = Interlocked.Increment(ref _serverSeq);
            var frame = DapProtocolClient.BuildResponseFrame(seq, requestSeq, command, success, message, writeBody);
            await WriteFrameAsync(frame, chunkSize).ConfigureAwait(false);
        }

        public async Task SendEventAsync(string eventName, Action<Utf8JsonWriter>? writeBody = null, int chunkSize = 0)
        {
            var seq = Interlocked.Increment(ref _serverSeq);
            var buf = new ArrayBufferWriter<byte>(128);
            using (var w = new Utf8JsonWriter(buf))
            {
                w.WriteStartObject();
                w.WriteNumber("seq", seq);
                w.WriteString("type", "event");
                w.WriteString("event", eventName);
                if (writeBody is not null)
                {
                    w.WriteStartObject("body");
                    writeBody(w);
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            await WriteFrameAsync(DapProtocolClient.FramePayload(buf.WrittenSpan), chunkSize).ConfigureAwait(false);
        }

        private async Task WriteFrameAsync(byte[] frame, int chunkSize)
        {
            await _writeLock.WaitAsync(_cts.Token).ConfigureAwait(false);
            try
            {
                var stream = _serverToClient.Writer.AsStream(leaveOpen: true);
                if (chunkSize <= 0 || chunkSize >= frame.Length)
                {
                    await stream.WriteAsync(frame, _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                    return;
                }
                for (var offset = 0; offset < frame.Length; offset += chunkSize)
                {
                    var len = Math.Min(chunkSize, frame.Length - offset);
                    await stream.WriteAsync(frame.AsMemory(offset, len), _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                _writeLock.Release();
            }
        }

        private async Task ServeLoopAsync()
        {
            try
            {
                var stream = _clientToServer.Reader.AsStream();
                while (!_cts.IsCancellationRequested)
                {
                    var payload = await ReadFramedPayloadAsync(stream, _cts.Token).ConfigureAwait(false);
                    if (payload is null) break;
                    using var doc = JsonDocument.Parse(payload);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("command", out var cmdEl) || cmdEl.ValueKind != JsonValueKind.String) continue;
                    var command = cmdEl.GetString()!;
                    var seq = root.TryGetProperty("seq", out var seqEl) ? seqEl.GetInt32() : 0;
                    var args = root.TryGetProperty("arguments", out var argsEl) ? (JsonElement?)argsEl.Clone() : null;
                    ReceivedCommands.Enqueue(command);

                    // Dispatch each request asynchronously so out-of-order handlers never deadlock the reader.
                    _ = Task.Run(() => HandleRequestAsync(seq, command, args));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
            }
        }

        private async Task HandleRequestAsync(int seq, string command, JsonElement? args)
        {
            if (CustomHandler is not null && await CustomHandler(seq, command, args, this).ConfigureAwait(false))
            {
                return;
            }

            switch (command)
            {
                case "initialize":
                    await SendResponseAsync(seq, command, true, w =>
                    {
                        w.WriteBoolean("supportsConfigurationDoneRequest", true);
                        w.WriteBoolean("supportsTerminateRequest", true);
                    }).ConfigureAwait(false);
                    if (!_emitInitializedOnLaunch)
                    {
                        await SendEventAsync("initialized").ConfigureAwait(false);
                    }
                    break;

                case "setBreakpoints":
                    await SendResponseAsync(seq, command, true, w =>
                    {
                        w.WriteStartArray("breakpoints");
                        var idx = 0;
                        if (args is { ValueKind: JsonValueKind.Object } obj
                            && obj.TryGetProperty("breakpoints", out var arr)
                            && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var bp in arr.EnumerateArray())
                            {
                                var line = bp.TryGetProperty("line", out var lEl) ? lEl.GetInt32() : 1;
                                var verified = line != 25;
                                w.WriteStartObject();
                                w.WriteNumber("id", 100 + (++idx));
                                w.WriteBoolean("verified", verified);
                                w.WriteNumber("line", line);
                                if (!verified) w.WriteString("message", "No executable code at line 25");
                                w.WriteEndObject();
                            }
                        }
                        w.WriteEndArray();
                    }).ConfigureAwait(false);
                    break;

                case "configurationDone":
                    await SendResponseAsync(seq, command, true).ConfigureAwait(false);
                    break;

                case "launch":
                    if (_emitInitializedOnLaunch)
                    {
                        await SendEventAsync("initialized").ConfigureAwait(false);
                    }
                    await SendResponseAsync(seq, command, true).ConfigureAwait(false);
                    await SendEventAsync("stopped", w =>
                    {
                        w.WriteString("reason", "breakpoint");
                        w.WriteNumber("threadId", 1);
                        w.WriteBoolean("allThreadsStopped", true);
                    }).ConfigureAwait(false);
                    break;

                case "attach":
                case "next":
                case "stepIn":
                case "stepOut":
                case "pause":
                case "disconnect":
                    await SendResponseAsync(seq, command, true).ConfigureAwait(false);
                    break;

                case "continue":
                    await SendResponseAsync(seq, command, true, w => w.WriteBoolean("allThreadsContinued", true)).ConfigureAwait(false);
                    await SendEventAsync("continued", w =>
                    {
                        w.WriteNumber("threadId", 1);
                        w.WriteBoolean("allThreadsContinued", true);
                    }).ConfigureAwait(false);
                    break;

                case "terminate":
                    await SendResponseAsync(seq, command, true).ConfigureAwait(false);
                    await SendEventAsync("terminated").ConfigureAwait(false);
                    break;

                case "threads":
                    await SendResponseAsync(seq, command, true, w =>
                    {
                        w.WriteStartArray("threads");
                        w.WriteStartObject();
                        w.WriteNumber("id", 1);
                        w.WriteString("name", "Main Thread");
                        w.WriteEndObject();
                        w.WriteEndArray();
                    }).ConfigureAwait(false);
                    break;

                case "stackTrace":
                    await SendResponseAsync(seq, command, true, w =>
                    {
                        w.WriteStartArray("stackFrames");
                        w.WriteStartObject();
                        w.WriteNumber("id", 10);
                        w.WriteString("name", "Main");
                        w.WriteNumber("line", 12);
                        w.WriteNumber("column", 5);
                        w.WriteStartObject("source");
                        w.WriteString("name", Path.GetFileName(_primarySource));
                        w.WriteString("path", _primarySource);
                        w.WriteEndObject();
                        w.WriteEndObject();

                        w.WriteStartObject();
                        w.WriteNumber("id", 11);
                        w.WriteString("name", "Helper.Compute");
                        w.WriteNumber("line", 44);
                        w.WriteNumber("column", 1);
                        w.WriteStartObject("source");
                        w.WriteString("name", Path.GetFileName(_secondarySource));
                        w.WriteString("path", _secondarySource);
                        w.WriteEndObject();
                        w.WriteEndObject();
                        w.WriteEndArray();
                    }).ConfigureAwait(false);
                    break;

                case "scopes":
                {
                    var frameId = args is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("frameId", out var fEl)
                        ? fEl.GetInt32()
                        : 10;
                    var scopeRef = frameId == 11 ? 101 : 100;
                    await SendResponseAsync(seq, command, true, w =>
                    {
                        w.WriteStartArray("scopes");
                        w.WriteStartObject();
                        w.WriteString("name", "Locals");
                        w.WriteNumber("variablesReference", scopeRef);
                        w.WriteBoolean("expensive", false);
                        w.WriteEndObject();
                        w.WriteEndArray();
                    }).ConfigureAwait(false);
                    break;
                }

                case "variables":
                {
                    var varRef = args is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("variablesReference", out var rEl)
                        ? rEl.GetInt32()
                        : 0;
                    await SendResponseAsync(seq, command, true, w =>
                    {
                        w.WriteStartArray("variables");
                        if (varRef == 100)
                        {
                            w.WriteStartObject();
                            w.WriteString("name", "counter");
                            w.WriteString("value", "42");
                            w.WriteString("type", "int");
                            w.WriteNumber("variablesReference", 0);
                            w.WriteEndObject();

                            w.WriteStartObject();
                            w.WriteString("name", "user");
                            w.WriteString("value", "{User}");
                            w.WriteString("type", "App.User");
                            w.WriteNumber("variablesReference", 200);
                            w.WriteEndObject();
                        }
                        else if (varRef == 101)
                        {
                            w.WriteStartObject();
                            w.WriteString("name", "helperArg");
                            w.WriteString("value", "\"ok\"");
                            w.WriteString("type", "string");
                            w.WriteNumber("variablesReference", 0);
                            w.WriteEndObject();
                        }
                        else if (varRef == 200)
                        {
                            w.WriteStartObject();
                            w.WriteString("name", "Name");
                            w.WriteString("value", "\"Ada\"");
                            w.WriteString("type", "string");
                            w.WriteNumber("variablesReference", 0);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }).ConfigureAwait(false);
                    break;
                }

                case "evaluate":
                {
                    var expr = args is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("expression", out var eEl)
                        ? eEl.GetString() ?? ""
                        : "";
                    await SendResponseAsync(seq, command, true, w =>
                    {
                        w.WriteString("result", expr == "counter + 1" ? "43" : $"eval({expr})");
                        w.WriteString("type", "int");
                        w.WriteNumber("variablesReference", 0);
                    }).ConfigureAwait(false);
                    break;
                }

                default:
                    await SendResponseAsync(seq, command, false, message: $"Unknown command '{command}'").ConfigureAwait(false);
                    break;
            }
        }

        private static async Task<byte[]?> ReadFramedPayloadAsync(Stream stream, CancellationToken ct)
        {
            var headerBytes = new MemoryStream();
            var contentLength = -1;
            var single = new byte[1];
            while (true)
            {
                headerBytes.SetLength(0);
                while (true)
                {
                    var n = await stream.ReadAsync(single, ct).ConfigureAwait(false);
                    if (n == 0) return null;
                    if (single[0] == (byte)'\n') break;
                    if (single[0] != (byte)'\r') headerBytes.WriteByte(single[0]);
                }
                if (headerBytes.Length == 0)
                {
                    if (contentLength >= 0) break;
                    continue;
                }
                var line = Encoding.ASCII.GetString(headerBytes.GetBuffer(), 0, (int)headerBytes.Length);
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    contentLength = int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            var body = new byte[contentLength];
            var read = 0;
            while (read < contentLength)
            {
                var n = await stream.ReadAsync(body.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
                if (n == 0) return null;
                read += n;
            }
            return body;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _clientToServer.Writer.Complete(); } catch { }
            try { _serverToClient.Writer.Complete(); } catch { }
            try { await _loopTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            _writeLock.Dispose();
            _cts.Dispose();
        }

        private sealed class PipeAdapterConnection(MockDapServer server) : IDebugAdapterConnection
        {
            public Stream Input => server.ClientReadStream;
            public Stream Output => server.ClientWriteStream;
            public bool LeaveStreamsOpen => true;
            public void Kill() => server.CloseServerToClient();
            public ValueTask DisposeAsync() => server.DisposeAsync();
        }
    }
}
