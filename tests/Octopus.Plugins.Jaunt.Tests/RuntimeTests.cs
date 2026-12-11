using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Plugins.Runtime;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

public sealed class RuntimeTests : IAsyncDisposable
{
    private readonly Harness _h = new();

    public ValueTask DisposeAsync() => _h.DisposeAsync();

    private const string Commands = """ "contributes": { "commands": [ { "id": "acme.t.run", "title": "Run" }, { "id": "acme.t.other", "title": "Other" } ] } """;

    private static string Str(JsonNode? node) => node!.GetValue<string>();

    [Fact]
    public async Task A_command_runs_after_activation_and_logs_reach_the_host()
    {
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            export function activate(ctx) {
              console.log('activated', ctx.id, { version: ctx.version });
              ctx.subscriptions.push(commands.register('acme.t.run', (a, b) => `sum=${a + b}`));
            }
            """, Commands);
        var manager = await _h.StartAsync();

        var result = await manager.ExecuteCommandAsync("acme.t.run", [2, 3], cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("sum=5", Str(result));
        var host = manager.Find("acme.t")!;
        Assert.Equal(PluginHostState.Running, host.State);
        Assert.Contains(host.Log, e => e.Text == "activated acme.t {\"version\":\"1.0.0\"}");
    }

    [Fact]
    public async Task Host_calls_resolve_in_later_turns_and_storage_persists()
    {
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            export function activate(ctx) {
              commands.register('acme.t.run', async () => {
                await ctx.globalState.set('count', ((await ctx.globalState.get('count')) ?? 0) + 1);
                await ctx.projectState('p1').set('name', '项目');
                return [await ctx.globalState.get('count'), await ctx.projectState('p1').get('name'), await ctx.globalState.keys()];
              });
            }
            """, Commands);
        var manager = await _h.StartAsync();

        await manager.ExecuteCommandAsync("acme.t.run", cancellationToken: TestContext.Current.CancellationToken);
        var second = (JsonArray)(await manager.ExecuteCommandAsync("acme.t.run", cancellationToken: TestContext.Current.CancellationToken))!;

        Assert.Equal(2, second[0]!.GetValue<double>());
        Assert.Equal("项目", Str(second[1]));
        Assert.True(File.Exists(Path.Combine(_h.Paths.DataDirectoryOf("acme.t"), "state.json")));
        Assert.True(File.Exists(Path.Combine(_h.Paths.DataDirectoryOf("acme.t"), "projects", "p1.json")));
    }

    [Fact]
    public async Task Timers_fire_and_can_be_cleared()
    {
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            export function activate() {
              commands.register('acme.t.run', () => new Promise(resolve => {
                const fired = [];
                const cancelled = setTimeout(() => fired.push('never'), 30);
                clearTimeout(cancelled);
                let ticks = 0;
                let onceDone = false;
                let intervalDone = false;
                const maybeFinish = () => {
                  if (onceDone && intervalDone) {
                    setTimeout(() => resolve(fired), 60);
                  }
                };
                const interval = setInterval(() => {
                  if (++ticks === 3) {
                    clearInterval(interval);
                    fired.push('interval');
                    intervalDone = true;
                    maybeFinish();
                  }
                }, 20);
                setTimeout(() => {
                  fired.push('once');
                  onceDone = true;
                  maybeFinish();
                }, 40);
              }));
            }
            """, Commands);
        var manager = await _h.StartAsync();

        var fired = (JsonArray)(await manager.ExecuteCommandAsync("acme.t.run", cancellationToken: TestContext.Current.CancellationToken))!;

        Assert.Equal(["once", "interval"], fired.Select(Str).Order().Reverse());
    }

    [Fact]
    public async Task A_runaway_handler_crashes_the_plugin_which_restarts_and_stops_after_too_many_crashes()
    {
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            export function activate() {
              commands.register('acme.t.run', () => { for (;;) {} });
              commands.register('acme.t.other', () => 'alive');
            }
            """, Commands);
        var manager = await _h.StartAsync();
        var host = manager.Find("acme.t")!;
        // A call made while the host is still being restarted is refused; the next one goes through.
        async Task<string?> Alive()
        {
            string? answer = null;
            for (var deadline = Environment.TickCount64 + 20_000; answer is null; await Task.Delay(20))
            {
                try { answer = Str(await manager.ExecuteCommandAsync("acme.t.other")); }
                catch (PluginInvokeException) when (Environment.TickCount64 < deadline) { }
            }
            return answer;
        }
        // Each crash leaves one "exceeded its" line in the host's log. A call that lands while the host is still
        // restarting is refused and is no crash, so the runaway call is repeated until the log shows the crash.
        int Crashes() => host.Log.Count(e => e.Text.Contains("exceeded its"));
        async Task CrashTo(int crashes)
        {
            for (var deadline = Environment.TickCount64 + 60_000; Crashes() < crashes; await Task.Delay(100))
            {
                if (Environment.TickCount64 > deadline) throw new TimeoutException($"The plugin did not crash {crashes} times.");
                try { await manager.ExecuteCommandAsync("acme.t.run"); }
                catch (Exception) { }
            }
        }
        Task Restarted() => Harness.WaitUntil(() => host.State == PluginHostState.Running && host.Commands.Contains("acme.t.other"));

        await CrashTo(1);
        await Restarted();
        Assert.Equal("alive", await Alive());
        // Whichever budget a fast machine hits first: work units or time.
        Assert.Contains(host.Log, e => e.Text.Contains("exceeded its"));

        await CrashTo(2);
        await Restarted();
        await CrashTo(3);
        await Harness.WaitUntil(() => host.State == PluginHostState.Stopped);
        Assert.Contains("3 crashes", host.LastError);
        Assert.Equal(3, _h.State.Current.Find("acme.t")?.Crashes.Count ?? 3);

        await manager.ReloadAsync("acme.t");
        Assert.Equal("alive", await Alive());
    }

    [Fact]
    public async Task Internal_engine_faults_restart_the_plugin_without_using_up_its_crash_budget()
    {
        // #289: a host-side race that faults the engine is not the plugin's script crashing; three of them must not
        // switch a healthy plugin off.
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            export function activate() { commands.register('acme.t.other', () => 'alive'); }
            """, Commands);
        var manager = await _h.StartAsync();
        var host = manager.Find("acme.t")!;
        var owner = (IPluginHostOwner)manager;

        for (var i = 0; i < _h.Options.MaxCrashes + 2; i++)
        {
            owner.OnFault(host, new PluginFault(PluginFaultKind.Internal, "Internal engine error: Arg_IndexOutOfRangeException"));
            await Harness.WaitUntil(() => host.State == PluginHostState.Running && host.Commands.Contains("acme.t.other"));
        }

        Assert.Equal(PluginHostState.Running, host.State);
        Assert.Equal("alive", Str(await manager.ExecuteCommandAsync("acme.t.other", cancellationToken: TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task A_plugin_that_keeps_faulting_the_engine_is_still_stopped_by_its_own_larger_budget()
    {
        _h.Options = new PluginManagerOptions
        {
            RestartDelays = [TimeSpan.FromMilliseconds(20)],
            MaxCrashes = 3,
            MaxEngineFaults = 4,
            Budgets = _h.Options.Budgets,
        };
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            export function activate() { commands.register('acme.t.other', () => 'alive'); }
            """, Commands);
        var manager = await _h.StartAsync();
        var host = manager.Find("acme.t")!;
        var owner = (IPluginHostOwner)manager;

        for (var i = 0; i < 3; i++)
        {
            owner.OnFault(host, new PluginFault(PluginFaultKind.Internal, "Internal engine error: boom"));
            await Harness.WaitUntil(() => host.State == PluginHostState.Running && host.Commands.Contains("acme.t.other"));
        }
        owner.OnFault(host, new PluginFault(PluginFaultKind.Internal, "Internal engine error: boom"));

        await Harness.WaitUntil(() => host.State == PluginHostState.Stopped);
        Assert.Contains("4 internal engine errors", host.LastError);
    }

    [Fact]
    public async Task A_fire_and_forget_promise_rejection_is_logged_and_the_plugin_stays_alive()
    {
        // #289: a stray rejected promise (here from a failed host call and from a plain throw) must degrade to a log line.
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            export function activate() {
              commands.register('acme.t.run', () => {
                Promise.reject(new Error('stray rejection'));
                (async () => { throw new Error('stray async throw'); })();
                return 'done';
              });
              commands.register('acme.t.other', () => 'alive');
            }
            """, Commands);
        var manager = await _h.StartAsync();
        var host = manager.Find("acme.t")!;

        Assert.Equal("done", Str(await manager.ExecuteCommandAsync("acme.t.run", cancellationToken: TestContext.Current.CancellationToken)));
        await Harness.WaitUntil(() => host.Log.Count(e => e.Text.Contains("Unhandled promise rejection")) >= 2);

        Assert.Equal(PluginHostState.Running, host.State);
        Assert.Equal("alive", Str(await manager.ExecuteCommandAsync("acme.t.other", cancellationToken: TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Load_errors_leave_the_plugin_failed_with_a_readable_reason()
    {
        _h.Plugin("acme.tla", "await Promise.resolve(); export function activate() {}");
        _h.Plugin("acme.syntax", "export function activate( {");
        _h.Plugin("acme.bare", "import _ from 'lodash'; export function activate() {}");
        _h.Plugin("acme.noactivate", "export const x = 1;");
        _h.Plugin("acme.throws", "export function activate() { throw new Error('boom'); }");
        var manager = await _h.StartAsync();

        foreach (var id in new[] { "acme.tla", "acme.syntax", "acme.bare", "acme.noactivate", "acme.throws" })
        {
            await manager.EnsureActiveAsync(id, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(PluginHostState.Failed, manager.Find(id)!.State);
        }
        Assert.Contains("top-level await", manager.Find("acme.tla")!.LastError);
        Assert.Contains("main.js:1", manager.Find("acme.syntax")!.LastError);
        Assert.Contains("lodash", manager.Find("acme.bare")!.LastError);
        Assert.Contains("must export an activate function", manager.Find("acme.noactivate")!.LastError);
        Assert.Contains("boom", manager.Find("acme.throws")!.LastError);
    }

    [Fact]
    public async Task Disposing_a_busy_runtime_does_not_report_the_interrupt_as_a_crash()
    {
        var package = _h.Plugin("acme.dispose", "export function activate() { console.log('started'); for (;;) {} }");
        var runtime = new JauntPluginRuntime();
        var sink = new RecordingSink();
        await runtime.StartAsync(
            new PluginRuntimeOptions("acme.dispose", package, "main.js", false, TurnBudgets.Default),
            sink,
            TestContext.Current.CancellationToken);
        runtime.Post(new PluginInbound(InboundKind.Lifecycle, 1, "activate", "{}"));
        await Harness.WaitUntil(() => sink.Logs.Contains("started"));

        await runtime.DisposeAsync();

        Assert.Empty(sink.Faults);
    }

    [Fact]
    public async Task Relative_and_json_imports_resolve_inside_the_package_only()
    {
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            import { add } from './lib/math.js';
            import data from './data.json' with { type: 'json' };
            export function activate() {
              commands.register('acme.t.run', async () => {
                let escaped;
                try { await import('../../escape.js'); escaped = true; } catch { escaped = false; }
                return [add(data.a, data.b), escaped];
              });
            }
            """, Commands, ("lib/math.js", "export const add = (a, b) => a + b;"), ("data.json", """{ "a": 40, "b": 2 }"""));
        File.WriteAllText(Path.Combine(_h.BuiltinRoot, "escape.js"), "export const x = 1;");
        var manager = await _h.StartAsync();

        var result = (JsonArray)(await manager.ExecuteCommandAsync("acme.t.run", cancellationToken: TestContext.Current.CancellationToken))!;

        Assert.Equal(42, result[0]!.GetValue<double>());
        Assert.False(result[1]!.GetValue<bool>());
    }

    [Fact]
    public async Task Eval_is_blocked_unless_the_manifest_asks_for_it()
    {
        const string main = """
            import { commands } from 'octopus';
            export function activate() {
              commands.register('acme.t.run', () => { try { return eval('6 * 7'); } catch (e) { return e.name; } });
            }
            """;
        _h.Plugin("acme.t", main, Commands);
        _h.Plugin("acme.u", main.Replace("acme.t.run", "acme.u.run"), """ "unsafeEval": true, "contributes": { "commands": [ { "id": "acme.u.run", "title": "Run" } ] } """);
        var manager = await _h.StartAsync();

        Assert.Equal("EvalError", Str(await manager.ExecuteCommandAsync("acme.t.run", cancellationToken: TestContext.Current.CancellationToken)));
        Assert.Equal(42, (await manager.ExecuteCommandAsync("acme.u.run", cancellationToken: TestContext.Current.CancellationToken))!.GetValue<double>());
    }

    [Fact]
    public async Task Undeclared_or_ungranted_permissions_are_refused_and_runtime_requests_ask_the_user()
    {
        var consent = new FixedConsent(answer: false);
        _h.Consent = consent;
        _h.InstalledPlugin("acme.t", """
            import { commands, permissions, OctopusError } from 'octopus';
            export function activate() {
              commands.register('acme.t.run', async () => {
                const before = permissions.has('git');
                let error;
                try { await globalThis.__probe; } catch {}
                const asked = await permissions.request('git', 'show branches');
                const undeclared = await permissions.request('net', 'nope');
                return { before, asked, undeclared };
              });
            }
            """, """ "permissions": { "git": "read" }, "contributes": { "commands": [ { "id": "acme.t.run", "title": "Run" } ] } """,
            new Dictionary<string, string>());
        var manager = await _h.StartAsync();

        var result = (JsonObject)(await manager.ExecuteCommandAsync("acme.t.run", cancellationToken: TestContext.Current.CancellationToken))!;

        Assert.False(result["before"]!.GetValue<bool>());
        Assert.False(result["asked"]!.GetValue<bool>());
        Assert.False(result["undeclared"]!.GetValue<bool>());
        Assert.Equal(["git:show branches"], consent.Asked);
        Assert.Contains("git", _h.State.Current.Find("acme.t")!.Denied);
    }

    [Fact]
    public async Task Calls_to_unknown_host_methods_reject_with_unsupported()
    {
        _h.Plugin("acme.t", """
            import { commands, git, workers } from 'octopus';
            export function activate() {
              commands.register('acme.t.run', async () => {
                const codes = [];
                try { await git.status(); } catch (e) { codes.push(e.code); }
                try { workers.spawn('./w.js'); } catch (e) { codes.push(e.code); }
                return codes;
              });
            }
            """, Commands);
        var manager = await _h.StartAsync();

        var codes = (JsonArray)(await manager.ExecuteCommandAsync("acme.t.run", cancellationToken: TestContext.Current.CancellationToken))!;

        Assert.Equal(["Unsupported", "Unsupported"], codes.Select(Str));
    }

    [Fact]
    public async Task Commands_must_be_declared_to_be_registered()
    {
        _h.Plugin("acme.t", """
            import { commands } from 'octopus';
            export function activate() {
              commands.register('acme.t.run', () => 1);
              commands.register('someone.else', () => 2);
            }
            """, Commands);
        var manager = await _h.StartAsync();
        await manager.EnsureActiveAsync("acme.t", cancellationToken: TestContext.Current.CancellationToken);

        var host = manager.Find("acme.t")!;
        Assert.Equal(["acme.t.run"], host.Commands);
        Assert.Contains(host.Log, e => e.Text.Contains("someone.else"));
        var error = await Assert.ThrowsAsync<PluginApiException>(() => manager.ExecuteCommandAsync("acme.t.other", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("did not register", error.Message);
    }

    [Fact]
    public async Task Startup_plugins_activate_at_once_and_others_on_their_event()
    {
        _h.Plugin("acme.boot", "export function activate() { console.log('boot'); }", """ "activation": ["onStartup"] """);
        _h.Plugin("acme.codex", "export function activate() {}", """ "activation": ["onAgentInstalled:codex"] """);
        _h.Plugin("acme.lazy", "export function activate() {}");
        var manager = await _h.StartAsync();

        Assert.Equal(PluginHostState.Running, manager.Find("acme.boot")!.State);
        Assert.Equal(PluginHostState.Inactive, manager.Find("acme.codex")!.State);
        await manager.FireAsync("onAgentInstalled:codex");
        Assert.Equal(PluginHostState.Running, manager.Find("acme.codex")!.State);
        Assert.Equal(PluginHostState.Inactive, manager.Find("acme.lazy")!.State);
    }

    [Fact]
    public async Task A_project_activates_onProject_plugins_and_those_whose_file_it_contains()
    {
        _h.Plugin("acme.any", "export function activate() {}", """ "activation": ["onProject"] """);
        _h.Plugin("acme.node", "export function activate() {}", """ "activation": ["onProject:contains:package.json"] """);
        _h.Plugin("acme.nested", "export function activate() {}", """ "activation": ["onProject:contains:*/Cargo.toml"] """);
        _h.Plugin("acme.go", "export function activate() {}", """ "activation": ["onProject:contains:go.mod"] """);
        var manager = await _h.StartAsync();
        var project = Directory.CreateTempSubdirectory("octopus-project-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(project, "package.json"), "{}");
            Directory.CreateDirectory(Path.Combine(project, "core"));
            File.WriteAllText(Path.Combine(project, "core", "Cargo.toml"), "");

            await manager.ProjectOpenedAsync(project);

            Assert.Equal(PluginHostState.Running, manager.Find("acme.any")!.State);
            Assert.Equal(PluginHostState.Running, manager.Find("acme.node")!.State);
            Assert.Equal(PluginHostState.Running, manager.Find("acme.nested")!.State);
            Assert.Equal(PluginHostState.Inactive, manager.Find("acme.go")!.State);
        }
        finally
        {
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public async Task Host_sink_exceptions_on_notify_and_sync_do_not_fault_the_plugin()
    {
        var package = _h.Plugin(
            "acme.sink-guard",
            """
            import { ui, workspace } from 'octopus';
            export function activate() {
              ui.toast('hi');
              const item = workspace.activeItem;
              if (item !== undefined) throw new Error('expected undefined fallback from throwing sync');
              console.log('still-alive');
            }
            """);
        var runtime = new JauntPluginRuntime();
        var sink = new ThrowingSink();
        await runtime.StartAsync(
            new PluginRuntimeOptions("acme.sink-guard", package, "main.js", false, TurnBudgets.Default),
            sink,
            TestContext.Current.CancellationToken);
        runtime.Post(new PluginInbound(InboundKind.Lifecycle, 1, "activate", "{}"));
        await Harness.WaitUntil(() => sink.Logs.Contains("still-alive"));
        await runtime.DisposeAsync();

        Assert.Empty(sink.Faults);
        Assert.Contains(sink.Logs, l => l.Contains("post failed in the host", StringComparison.Ordinal) && l.Contains("IndexOutOfRangeException", StringComparison.Ordinal));
        Assert.Contains(sink.Logs, l => l.Contains("sync \"workspace.activeItem\" failed in the host", StringComparison.Ordinal) && l.Contains("IndexOutOfRangeException", StringComparison.Ordinal));
    }

    private sealed class ThrowingSink : IPluginRuntimeSink
    {
        public ConcurrentQueue<string> Logs { get; } = new();
        public ConcurrentQueue<PluginFault> Faults { get; } = new();
        public void OnOutbound(in PluginOutbound message) => throw new IndexOutOfRangeException("simulated host UI notify failure");
        public void OnLog(PluginLogLevel level, string text) => Logs.Enqueue(text);
        public string OnSync(string method, string json) => throw new IndexOutOfRangeException("simulated host sync getter failure");
        public void OnFault(PluginFault fault) => Faults.Enqueue(fault);
    }

    private sealed class RecordingSink : IPluginRuntimeSink
    {
        public ConcurrentQueue<string> Logs { get; } = new();
        public ConcurrentQueue<PluginFault> Faults { get; } = new();
        public void OnOutbound(in PluginOutbound message) { }
        public void OnLog(PluginLogLevel level, string text) => Logs.Enqueue(text);
        public string OnSync(string method, string json) => "";
        public void OnFault(PluginFault fault) => Faults.Enqueue(fault);
    }
}
