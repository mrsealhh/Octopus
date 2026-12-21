using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Core.Agents;

namespace Octopus.Acp.Tests;

public sealed class AcpSessionHostHardeningTests
{
    [Fact]
    public async Task Startup_stderr_redacts_antigravity_signin_urls()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-stderr-redact-").FullName;
        var scriptPath = Path.Combine(tmpDir, "failing-agent.sh");
        var script = """
            #!/bin/sh
            printf '%s\n' 'authenticate here https://accounts.google.com/o/oauth2/auth?client_id=secret123' >&2
            exit 1
            """;
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        try
        {
            await using var session = new AcpProcessSession(CreatePlan(tmpDir, scriptPath), new AntigravityAcpDialect(), new AcpSessionCallbacks());
            // A slow or busy runner can lose the startup race either way: the process exits before the first
            // write (AcpException) or the write itself hits the closed stdin pipe (AcpConnectionClosedException).
            var ex = await Assert.ThrowsAnyAsync<AcpException>(() => session.StartAsync(tmpDir, cancellationToken: ct));
            var combined = ex.ToString() + "\n" + session.GetStderrSnapshot();
            Assert.DoesNotContain("accounts.google.com", combined);
            Assert.DoesNotContain("secret123", combined);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Stdout_close_after_startup_does_not_complete_process_exited_while_leader_is_alive()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-close-live-leader-").FullName;
        var scriptPath = Path.Combine(tmpDir, "close-stdout-agent.sh");
        var pidPath = Path.Combine(tmpDir, "leader.pid");
        var closeStdoutTrigger = Path.Combine(tmpDir, "close-stdout");
        var exitTrigger = Path.Combine(tmpDir, "exit-leader");
        var script = """
            #!/bin/sh
            printf '%s\n' "$$" > '__PID_PATH__'
            IFS= read -r _init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"close-stdout","version":"1.0.0"},"agentCapabilities":{}}}\n'
            IFS= read -r _new || exit 1
            printf '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"close-stdout-session"}}\n'
            while [ ! -f '__CLOSE_STDOUT_TRIGGER__' ]; do
                sleep 0.02
            done
            exec 1>&-
            while [ ! -f '__EXIT_TRIGGER__' ]; do
                sleep 0.02
            done
            exit 0
            """
            .Replace("__PID_PATH__", pidPath, StringComparison.Ordinal)
            .Replace("__CLOSE_STDOUT_TRIGGER__", closeStdoutTrigger, StringComparison.Ordinal)
            .Replace("__EXIT_TRIGGER__", exitTrigger, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        AcpProcessSession? session = null;
        var leaderPid = -1;
        try
        {
            session = new AcpProcessSession(CreatePlan(tmpDir, scriptPath), GenericAcpDialect.Instance, new AcpSessionCallbacks());
            var processExited = session.ProcessExited;
            var closedSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closeSnapshots = new ConcurrentQueue<(bool ProcessExitedCompleted, bool LeaderAlive)>();
            session.EventReceived += evt =>
            {
                if (evt is not AcpClosedEvent) return;
                closeSnapshots.Enqueue((
                    processExited.IsCompleted,
                    leaderPid > 0 && IsUnixProcessAlive(leaderPid)));
                closedSeen.TrySetResult();
            };

            var started = await session.StartAsync(tmpDir, cancellationToken: ct);
            Assert.Equal("close-stdout-session", started.SessionId);
            Assert.True(int.TryParse((await File.ReadAllTextAsync(pidPath, ct)).Trim(), out leaderPid));
            Assert.True(IsUnixProcessAlive(leaderPid));
            Assert.False(processExited.IsCompleted);

            await File.WriteAllTextAsync(closeStdoutTrigger, "close", ct);
            await closedSeen.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

            Assert.True(closeSnapshots.TryPeek(out var snapshot), "The close event snapshot was not captured.");
            Assert.True(snapshot.LeaderAlive, "The OS leader should still be alive immediately after stdout EOF.");
            Assert.False(snapshot.ProcessExitedCompleted, "stdout EOF must not complete the local process-exit gate while the leader is alive.");

            await File.WriteAllTextAsync(exitTrigger, "exit", ct);
            await processExited.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            try { File.WriteAllText(exitTrigger, "exit"); } catch { }
            if (leaderPid > 0 && IsUnixProcessAlive(leaderPid))
            {
                _ = UnixKill(leaderPid, 9);
            }
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Stdout_eof_after_session_new_fails_startup_and_reaps_sleeping_leader()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-startup-eof-").FullName;
        var scriptPath = Path.Combine(tmpDir, "eof-startup-agent.sh");
        var pidPath = Path.Combine(tmpDir, "leader.pid");
        var script = """
            #!/bin/sh
            printf '%s\n' "$$" > '__PID_PATH__'
            IFS= read -r _init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"eof-startup","version":"1.0.0"},"agentCapabilities":{}}}\n'
            IFS= read -r _new || exit 1
            printf '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"eof-startup-session"}}\n'
            exec 1>&-
            sleep 20
            """
            .Replace("__PID_PATH__", pidPath, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        AcpProcessSession? session = null;
        var leaderPid = -1;
        try
        {
            session = new AcpProcessSession(CreatePlan(tmpDir, scriptPath), GenericAcpDialect.Instance, new AcpSessionCallbacks());

            await Assert.ThrowsAsync<AcpConnectionClosedException>(() => session.StartAsync(tmpDir, cancellationToken: ct));

            Assert.False(session.IsConnected);
            Assert.True(File.Exists(pidPath), "The leader pid file was not written.");
            Assert.True(int.TryParse((await File.ReadAllTextAsync(pidPath, ct)).Trim(), out leaderPid));
            await WaitForConditionAsync(() => !IsUnixProcessAlive(leaderPid), TimeSpan.FromSeconds(2), "sleeping startup leader to be reaped");
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            if (leaderPid > 0 && IsUnixProcessAlive(leaderPid))
            {
                _ = UnixKill(leaderPid, 9);
            }
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Immediate_leader_exit_after_session_new_fails_startup_and_reaps_descendants()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-startup-leader-exit-").FullName;
        var scriptPath = Path.Combine(tmpDir, "exit-leader-agent.sh");
        var descendantPath = Path.Combine(tmpDir, "descendant.pid");
        var scriptTemplate = """
            #!/bin/sh
            exec 3<&0
            sleep 20 >/dev/null 2>&1 &
            descendant=$!
            printf '%s\n' "$descendant" > '__DESCENDANT_PATH__'
            (
              IFS= read -r init <&3 || exit 1
              printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"exit-leader","version":"1.0.0"},"agentCapabilities":{}}}\n'
              IFS= read -r session_new <&3 || exit 1
              sleep 0.2
              printf '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"startup-close"}}\n'
            ) <&3 &
            exit 0
            """;
        var script = scriptTemplate.Replace("__DESCENDANT_PATH__", descendantPath, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        var descendantPid = -1;
        AcpProcessSession? session = null;
        try
        {
            session = new AcpProcessSession(CreatePlan(tmpDir, scriptPath), GenericAcpDialect.Instance, new AcpSessionCallbacks());
            var exitedBeforeStart = session.ProcessExited;

            await Assert.ThrowsAsync<AcpConnectionClosedException>(() => session.StartAsync(tmpDir, cancellationToken: ct));

            Assert.False(session.IsConnected);
            await exitedBeforeStart.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.True(File.Exists(descendantPath), "The descendant pid file was not written.");
            Assert.True(int.TryParse(await File.ReadAllTextAsync(descendantPath, ct), out descendantPid));
            await WaitForConditionAsync(() => !IsUnixProcessAlive(descendantPid), TimeSpan.FromSeconds(2), "startup descendant to be reaped");
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            if (descendantPid > 0 && IsUnixProcessAlive(descendantPid))
            {
                _ = UnixKill(descendantPid, 9);
            }
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Immediate_websocket_close_after_session_new_fails_remote_startup()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetFreePort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/acp/");
        http.Start();

        using var sessionNewWireSeen = new ManualResetEventSlim(false);
        using var releaseSessionNewWire = new ManualResetEventSlim(false);
        var closeSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            var context = await http.GetContextAsync();
            using var socket = (await context.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
            using (var initialize = await ReceiveJsonAsync(socket))
            {
                await SendJsonAsync(socket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = initialize.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "closing-remote-agent", ["version"] = "1.0.0" },
                        ["agentCapabilities"] = new JsonObject(),
                    },
                });
            }
            using (var sessionNew = await ReceiveJsonAsync(socket))
            {
                await SendJsonAsync(socket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = sessionNew.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject { ["sessionId"] = "closing-remote-session" },
                });
                try
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing immediately", CancellationToken.None);
                    closeSent.TrySetResult();
                }
                catch (Exception ex)
                {
                    closeSent.TrySetException(ex);
                }
            }
        });

        var plan = new AcpLaunchPlan(
            Executable: "remote",
            Arguments: [],
            Environment: new Dictionary<string, string>(),
            UnsetEnvironment: [],
            WorkingDirectory: "/tmp",
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "closing-remote-agent",
            Transport: "ws",
            Endpoint: $"ws://127.0.0.1:{port}/acp/");

        try
        {
            var callbacks = new AcpSessionCallbacks
            {
                EnableWireLogging = true,
                StartupCloseObservationWindowOverride = TimeSpan.FromMilliseconds(300),
                OnWireLog = line =>
                {
                    if (!line.Contains("closing-remote-session", StringComparison.Ordinal)) return;
                    sessionNewWireSeen.Set();
                    releaseSessionNewWire.Wait(TimeSpan.FromSeconds(2));
                },
            };
            await using var session = new AcpRemoteSession(plan, GenericAcpDialect.Instance, callbacks);
            var startTask = session.StartAsync("/tmp", cancellationToken: ct);

            Assert.True(sessionNewWireSeen.Wait(TimeSpan.FromSeconds(2)), "The session/new reply did not reach the client wire logger.");
            await closeSent.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            // Allow loopback WebSocket close frame to arrive in the client receive buffer before releasing session/new.
            await Task.Delay(30, ct);
            releaseSessionNewWire.Set();

            await Assert.ThrowsAsync<AcpConnectionClosedException>(() => startTask);
            Assert.False(session.IsConnected);
        }
        finally
        {
            releaseSessionNewWire.Set();
            try { http.Stop(); } catch { }
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    [Fact]
    public async Task Remote_close_and_dispose_during_startup_observation_fails_start()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetFreePort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/acp/");
        http.Start();

        using var sessionNewWireSeen = new ManualResetEventSlim(false);
        using var releaseSessionNewWire = new ManualResetEventSlim(false);
        using var closedEventSeen = new ManualResetEventSlim(false);
        var closeSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            var context = await http.GetContextAsync();
            using var socket = (await context.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
            using (var initialize = await ReceiveJsonAsync(socket))
            {
                await SendJsonAsync(socket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = initialize.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "dispose-close-remote-agent", ["version"] = "1.0.0" },
                        ["agentCapabilities"] = new JsonObject(),
                    },
                });
            }
            using (var sessionNew = await ReceiveJsonAsync(socket))
            {
                await SendJsonAsync(socket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = sessionNew.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject { ["sessionId"] = "dispose-close-remote-session" },
                });
                try
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing immediately", CancellationToken.None);
                    closeSent.TrySetResult();
                }
                catch (Exception ex)
                {
                    closeSent.TrySetException(ex);
                }
            }
        });

        var plan = new AcpLaunchPlan(
            Executable: "remote",
            Arguments: [],
            Environment: new Dictionary<string, string>(),
            UnsetEnvironment: [],
            WorkingDirectory: "/tmp",
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "dispose-close-remote-agent",
            Transport: "ws",
            Endpoint: $"ws://127.0.0.1:{port}/acp/");

        AcpRemoteSession? session = null;
        try
        {
            var callbacks = new AcpSessionCallbacks
            {
                EnableWireLogging = true,
                StartupCloseObservationWindowOverride = TimeSpan.FromMilliseconds(300),
                OnWireLog = line =>
                {
                    if (!line.Contains("dispose-close-remote-session", StringComparison.Ordinal)) return;
                    sessionNewWireSeen.Set();
                    releaseSessionNewWire.Wait(TimeSpan.FromSeconds(2));
                },
            };
            session = new AcpRemoteSession(plan, GenericAcpDialect.Instance, callbacks);
            session.EventReceived += evt =>
            {
                if (evt is not AcpClosedEvent) return;
                closedEventSeen.Set();
                if (session is { } current)
                {
                    _ = current.DisposeAsync().AsTask();
                }
            };
            var startTask = session.StartAsync("/tmp", cancellationToken: ct);

            Assert.True(sessionNewWireSeen.Wait(TimeSpan.FromSeconds(2)), "The session/new reply did not reach the client wire logger.");
            await closeSent.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            // Allow loopback WebSocket close frame to arrive in the client receive buffer before releasing session/new.
            await Task.Delay(30, ct);
            releaseSessionNewWire.Set();

            await Assert.ThrowsAsync<AcpConnectionClosedException>(() => startTask);
            Assert.True(closedEventSeen.Wait(TimeSpan.FromSeconds(2)), "The remote close event did not fire.");
            Assert.False(session.IsConnected);
        }
        finally
        {
            releaseSessionNewWire.Set();
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            try { http.Stop(); } catch { }
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    [Fact]
    public async Task Dispose_during_dead_auth_restart_cleanup_prevents_respawn()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-dispose-restart-").FullName;
        var scriptPath = Path.Combine(tmpDir, "dead-auth-agent.sh");
        var pidPath = Path.Combine(tmpDir, "agent.pids");
        var scriptTemplate = """
            #!/bin/sh
            printf '%s\n' "$$" >> '__PID_FILE__'
            trap '' TERM
            IFS= read -r init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"dead-auth-agent","version":"1.0.0"},"agentCapabilities":{},"authMethods":[]}}\n'
            IFS= read -r first_new || exit 1
            printf '{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"Authentication required"}}\n'
            exec 1>&-
            sleep 30
            """;
        var script = scriptTemplate.Replace("__PID_FILE__", pidPath, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        var session = new AcpProcessSession(CreatePlan(tmpDir, scriptPath), GenericAcpDialect.Instance, new AcpSessionCallbacks());
        try
        {
            await Assert.ThrowsAsync<AcpAuthRequiredException>(() => session.StartAsync(tmpDir, cancellationToken: ct));
            await Task.Delay(250, ct);

            var restartTask = session.StartAsync(tmpDir, cancellationToken: ct);
            await Task.Delay(60, ct);
            var disposeTask = session.DisposeAsync().AsTask();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => restartTask);
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(3), ct);
            var pids = (await File.ReadAllLinesAsync(pidPath, ct)).Where(line => !string.IsNullOrWhiteSpace(line)).Distinct().ToArray();
            Assert.Single(pids);
        }
        finally
        {
            try { await session.DisposeAsync(); } catch { }
            if (File.Exists(pidPath))
            {
                foreach (var line in await File.ReadAllLinesAsync(pidPath, ct))
                {
                    if (int.TryParse(line, out var pid) && IsUnixProcessAlive(pid))
                    {
                        try { System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { }
                    }
                }
            }
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Dispose_during_remote_connect_cleans_up_when_connect_finishes()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetFreePort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/acp/");
        http.Start();
        using var allowUpgrade = new ManualResetEventSlim(false);
        var upgradeRequestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            var context = await http.GetContextAsync();
            upgradeRequestSeen.TrySetResult();
            allowUpgrade.Wait(TimeSpan.FromSeconds(2));
            var webSocketContext = await context.AcceptWebSocketAsync(subProtocol: null);
            using var socket = webSocketContext.WebSocket;
            await Task.Delay(250);
        });

        var plan = new AcpLaunchPlan(
            Executable: "remote",
            Arguments: [],
            Environment: new Dictionary<string, string>(),
            UnsetEnvironment: [],
            WorkingDirectory: "/tmp",
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "dispose-connect-remote-agent",
            Transport: "ws",
            Endpoint: $"ws://127.0.0.1:{port}/acp/");

        var session = new AcpRemoteSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks());
        try
        {
            var startTask = session.StartAsync("/tmp", cancellationToken: ct);
            await upgradeRequestSeen.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), ct);

            await Assert.ThrowsAsync<ObjectDisposedException>(() => startTask.WaitAsync(TimeSpan.FromSeconds(2), ct));
            Assert.False(session.IsConnected);
            allowUpgrade.Set();
        }
        finally
        {
            allowUpgrade.Set();
            try { await session.DisposeAsync(); } catch { }
            try { http.Stop(); } catch { }
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    [Fact]
    public async Task Cancel_during_startup_observation_window_cancels_and_disposes_process_session()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-cancel-startup-window-").FullName;
        var scriptPath = Path.Combine(tmpDir, "cancel-window-agent.sh");
        var pidPath = Path.Combine(tmpDir, "leader.pid");
        var script = """
            #!/bin/sh
            printf '%s\n' "$$" > '__PID_PATH__'
            IFS= read -r _init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"cancel-window","version":"1.0.0"},"agentCapabilities":{}}}\n'
            IFS= read -r _new || exit 1
            printf '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"cancel-window-process-session"}}\n'
            sleep 20
            """
            .Replace("__PID_PATH__", pidPath, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        AcpProcessSession? session = null;
        var leaderPid = -1;
        try
        {
            var sessionNewSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbacks = new AcpSessionCallbacks
            {
                EnableWireLogging = true,
                StartupCloseObservationWindowOverride = TimeSpan.FromSeconds(5),
                OnWireLog = line =>
                {
                    if (line.Contains("cancel-window-process-session", StringComparison.Ordinal))
                    {
                        sessionNewSeen.TrySetResult();
                    }
                },
            };
            session = new AcpProcessSession(CreatePlan(tmpDir, scriptPath), GenericAcpDialect.Instance, callbacks);
            using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var startTask = session.StartAsync(tmpDir, cancellationToken: startCts.Token);

            await sessionNewSeen.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Task.Delay(30, ct);
            startCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startTask.WaitAsync(TimeSpan.FromSeconds(10), ct));
            Assert.False(session.IsConnected);
            await session.ProcessExited.WaitAsync(TimeSpan.FromSeconds(10), ct);
            Assert.True(File.Exists(pidPath), "The leader pid file was not written.");
            Assert.True(int.TryParse((await File.ReadAllTextAsync(pidPath, ct)).Trim(), out leaderPid));
            await WaitForConditionAsync(() => !IsUnixProcessAlive(leaderPid), TimeSpan.FromSeconds(10), "cancelled startup leader to be reaped");
        }
        finally
        {
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            if (leaderPid > 0 && IsUnixProcessAlive(leaderPid))
            {
                _ = UnixKill(leaderPid, 9);
            }
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Cancel_during_startup_observation_window_cancels_and_disposes_remote_session()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetFreePort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/acp/");
        http.Start();

        var serverDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            var context = await http.GetContextAsync();
            using var socket = (await context.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
            using (var initialize = await ReceiveJsonAsync(socket))
            {
                await SendJsonAsync(socket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = initialize.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "cancel-window-remote-agent", ["version"] = "1.0.0" },
                        ["agentCapabilities"] = new JsonObject(),
                    },
                });
            }
            using (var sessionNew = await ReceiveJsonAsync(socket))
            {
                await SendJsonAsync(socket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = sessionNew.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject { ["sessionId"] = "cancel-window-remote-session" },
                });
            }
            await serverDone.Task.WaitAsync(TimeSpan.FromSeconds(15));
        });

        var plan = new AcpLaunchPlan(
            Executable: "remote",
            Arguments: [],
            Environment: new Dictionary<string, string>(),
            UnsetEnvironment: [],
            WorkingDirectory: "/tmp",
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "cancel-window-remote-agent",
            Transport: "ws",
            Endpoint: $"ws://127.0.0.1:{port}/acp/");

        AcpRemoteSession? session = null;
        try
        {
            var sessionNewSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbacks = new AcpSessionCallbacks
            {
                EnableWireLogging = true,
                StartupCloseObservationWindowOverride = TimeSpan.FromSeconds(5),
                OnWireLog = line =>
                {
                    if (line.Contains("cancel-window-remote-session", StringComparison.Ordinal))
                    {
                        sessionNewSeen.TrySetResult();
                    }
                },
            };
            session = new AcpRemoteSession(plan, GenericAcpDialect.Instance, callbacks);
            using var startCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var startTask = session.StartAsync("/tmp", cancellationToken: startCts.Token);

            await sessionNewSeen.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            await Task.Delay(30, ct);
            startCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startTask.WaitAsync(TimeSpan.FromSeconds(10), ct));
            Assert.False(session.IsConnected);
            await session.ProcessExited.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
        finally
        {
            serverDone.TrySetResult();
            if (session is not null)
            {
                await session.DisposeAsync();
            }
            try { http.Stop(); } catch { }
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    private static AcpLaunchPlan CreatePlan(string workingDirectory, string scriptPath) => new(
        Executable: "/bin/sh",
        Arguments: [scriptPath],
        Environment: new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = "/usr/bin:/bin" },
        UnsetEnvironment: [],
        WorkingDirectory: workingDirectory,
        DialectId: "generic",
        PermissionStrategy: AcpPermissionStrategy.ClientApproval,
        SourceLabel: "hardening-test");

    private static async Task<T> WaitForEventAsync<T>(ConcurrentQueue<AcpRuntimeEvent> events, TimeSpan timeout) where T : AcpRuntimeEvent
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            if (events.OfType<T>().FirstOrDefault() is { } found) return found;
            try { await Task.Delay(10, cts.Token); } catch (OperationCanceledException) { break; }
        }
        throw new TimeoutException($"Timed out waiting for {typeof(T).Name}.");
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, TimeSpan timeout, string description)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.IsCancellationRequested)
        {
            if (condition()) return;
            try { await Task.Delay(15, cts.Token); } catch (OperationCanceledException) { break; }
        }
        throw new TimeoutException($"Timed out waiting for {description}.");
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(WebSocket socket)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException();
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonDocument.Parse(ms.ToArray());
    }

    private static async Task SendJsonAsync(WebSocket socket, JsonNode node)
    {
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static bool IsUnixProcessAlive(int pid)
    {
        if (UnixKill(pid, 0) == 0) return true;
        return Marshal.GetLastPInvokeError() != 3;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int UnixKill(int pid, int sig);
}
