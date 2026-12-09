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

public class AcpAuthPreservationTests
{
    [Fact]
    public async Task Auth_required_during_process_start_preserves_session_for_authentication()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-auth-preserve-").FullName;
        var scriptPath = Path.Combine(tmpDir, "mock-auth-agent.sh");
        var script = """
            #!/bin/sh
            IFS= read -r _init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"auth-agent","version":"1.0.0"},"agentCapabilities":{},"authMethods":[]}}\n'
            IFS= read -r _new || exit 1
            printf '{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"Authentication required"}}\n'
            IFS= read -r _auth || exit 1
            printf '{"jsonrpc":"2.0","id":3,"result":{}}\n'
            while IFS= read -r _rest; do :; done
            """;
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        var plan = new AcpLaunchPlan(
            Executable: "/bin/sh",
            Arguments: [scriptPath],
            Environment: new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = "/usr/bin:/bin" },
            UnsetEnvironment: [],
            WorkingDirectory: tmpDir,
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "auth-agent");

        try
        {
            await using var session = new AcpProcessSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks());
            var ex = await Assert.ThrowsAsync<AcpAuthRequiredException>(() => session.StartAsync(tmpDir, cancellationToken: ct));
            Assert.Equal(-32000, ex.Code);
            Assert.False(session.IsConnected);

            await session.AuthenticateAsync("terminal", cancellationToken: ct);
            Assert.False(session.IsConnected);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }
    [Fact]
    public async Task Auth_required_during_remote_start_preserves_session_for_authentication()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetFreePort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/acp/");
        http.Start();

        var authenticationReadByClient = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            var ctx = await http.GetContextAsync();
            var wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null);
            using var ws = wsCtx.WebSocket;

            async Task<JsonDocument> ReceiveAsync()
            {
                var buffer = new byte[8192];
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Server closing", CancellationToken.None); } catch (WebSocketException) { }
                        throw new EndOfStreamException();
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);
                return JsonDocument.Parse(ms.ToArray());
            }

            async Task SendAsync(JsonNode node)
            {
                var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);
            }

            try
            {
                using var init = await ReceiveAsync();
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = init.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "remote-auth-agent", ["version"] = "1.0.0" },
                        ["agentCapabilities"] = new JsonObject(),
                        ["authMethods"] = new JsonArray(),
                    },
                });

                using var create = await ReceiveAsync();
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = create.RootElement.GetProperty("id").GetInt32(),
                    ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Authentication required" },
                });

                using var auth = await ReceiveAsync();
                Assert.Equal("authenticate", auth.RootElement.GetProperty("method").GetString());
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = auth.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject(),
                });
                await authenticationReadByClient.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (EndOfStreamException)
            {
                throw new InvalidOperationException("Remote session closed before authentication completed.");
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
            SourceLabel: "remote-auth-agent",
            Transport: "ws",
            Endpoint: $"ws://127.0.0.1:{port}/acp/");

        await using (var session = new AcpRemoteSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks()))
        {
            var ex = await Assert.ThrowsAsync<AcpAuthRequiredException>(() => session.StartAsync("/tmp", cancellationToken: ct));
            Assert.Equal(-32000, ex.Code);
            Assert.False(session.IsConnected);
            await session.AuthenticateAsync("terminal", cancellationToken: ct);
            Assert.False(session.IsConnected);
            authenticationReadByClient.TrySetResult();
        }
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }


    [Fact]
    public async Task Retrying_process_start_after_auth_reuses_the_retained_process()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-auth-retry-process-").FullName;
        var scriptPath = Path.Combine(tmpDir, "retry-auth-agent.sh");
        var pidPath = Path.Combine(tmpDir, "agent.pids");
        var scriptTemplate = """
            #!/bin/sh
            printf '%s\n' "$$" >> '__PID_FILE__'
            IFS= read -r init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"auth-retry-agent","version":"1.0.0"},"agentCapabilities":{},"authMethods":[]}}\n'
            IFS= read -r first_new || exit 1
            printf '{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"Authentication required"}}\n'
            IFS= read -r auth || exit 1
            printf '{"jsonrpc":"2.0","id":3,"result":{}}\n'
            IFS= read -r retry_new || exit 1
            printf '{"jsonrpc":"2.0","id":4,"result":{"sessionId":"retained-process-session"}}\n'
            while IFS= read -r rest; do :; done
            """;
        var script = scriptTemplate.Replace("__PID_FILE__", pidPath, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        try
        {
            var session = new AcpProcessSession(CreateLocalPlan(tmpDir, scriptPath), GenericAcpDialect.Instance, new AcpSessionCallbacks());
            try
            {
                var exitedBeforeStart = session.ProcessExited;
                await Assert.ThrowsAsync<AcpAuthRequiredException>(() => session.StartAsync(tmpDir, cancellationToken: ct));
                Assert.False(session.IsConnected);
                Assert.Same(exitedBeforeStart, session.ProcessExited);
                Assert.False(exitedBeforeStart.IsCompleted, "Auth retry must not complete the pre-start process-exit gate.");
                await session.AuthenticateAsync("terminal", cancellationToken: ct);
                Assert.False(session.IsConnected);

                var started = await session.StartAsync(tmpDir, cancellationToken: ct);

                Assert.True(session.IsConnected);
                Assert.Equal("retained-process-session", started.SessionId);
                Assert.Same(exitedBeforeStart, session.ProcessExited);
                Assert.False(exitedBeforeStart.IsCompleted, "Live auth retry reuse must keep the pre-start process-exit gate pending.");
                var pids = (await File.ReadAllLinesAsync(pidPath, ct)).Where(line => !string.IsNullOrWhiteSpace(line)).Distinct().ToArray();
                Assert.Single(pids);
                await session.DisposeAsync();
                await exitedBeforeStart.WaitAsync(TimeSpan.FromSeconds(2), ct);
                Assert.True(int.TryParse(pids[0], out var pid));
                Assert.False(IsUnixProcessAlive(pid), $"Retained process {pid} was still alive after DisposeAsync.");
            }
            finally
            {
                await session.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Retrying_remote_start_after_auth_reuses_the_retained_websocket_transport()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetFreePort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/acp/");
        http.Start();
        var secondConnection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRetryResponded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            var firstContext = await http.GetContextAsync();
            var firstWebSocket = (await firstContext.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
            _ = Task.Run(async () =>
            {
                try
                {
                    var secondContext = await http.GetContextAsync();
                    secondConnection.TrySetResult();
                    var secondWebSocket = (await secondContext.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
                    await HandleRetryRemoteConnectionAsync(secondWebSocket, rejectFirstSessionNew: false, firstRetryResponded: null);
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or WebSocketException or IOException)
                {
                }
            });
            await HandleRetryRemoteConnectionAsync(firstWebSocket, rejectFirstSessionNew: true, firstRetryResponded);
        });

        var plan = new AcpLaunchPlan(
            Executable: "remote",
            Arguments: [],
            Environment: new Dictionary<string, string>(),
            UnsetEnvironment: [],
            WorkingDirectory: "/tmp",
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "remote-auth-retry-agent",
            Transport: "ws",
            Endpoint: $"ws://127.0.0.1:{port}/acp/");

        await using (var session = new AcpRemoteSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks()))
        {
            var exitedBeforeStart = session.ProcessExited;
            await Assert.ThrowsAsync<AcpAuthRequiredException>(() => session.StartAsync("/tmp", cancellationToken: ct));
            Assert.False(session.IsConnected);
            Assert.Same(exitedBeforeStart, session.ProcessExited);
            Assert.False(exitedBeforeStart.IsCompleted, "Auth retry must not complete the pre-start process-exit gate.");
            await session.AuthenticateAsync("terminal", cancellationToken: ct);
            Assert.False(session.IsConnected);
            var started = await session.StartAsync("/tmp", cancellationToken: ct);
            Assert.True(session.IsConnected);
            Assert.Equal("retained-remote-session", started.SessionId);
            Assert.Same(exitedBeforeStart, session.ProcessExited);
            Assert.False(exitedBeforeStart.IsCompleted, "Live auth retry reuse must keep the pre-start process-exit gate pending.");
            await Task.Delay(200, ct);
            Assert.False(secondConnection.Task.IsCompleted, "Retry opened a second WebSocket instead of reusing the retained transport.");
            await firstRetryResponded.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await session.DisposeAsync();
            await exitedBeforeStart.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }

        try { http.Stop(); } catch { }
        try { await serverTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
    }


    [Fact]
    public async Task Retrying_process_start_after_retained_auth_process_dies_replaces_it_cleanly()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-auth-dead-process-").FullName;
        var scriptPath = Path.Combine(tmpDir, "dead-auth-agent.sh");
        var pidPath = Path.Combine(tmpDir, "agent.pids");
        var countPath = Path.Combine(tmpDir, "agent.count");
        var scriptTemplate = """
            #!/bin/sh
            count=0
            if [ -f '__COUNT_FILE__' ]; then IFS= read -r count < '__COUNT_FILE__'; fi
            count=$((count + 1))
            printf '%s\n' "$count" > '__COUNT_FILE__'
            printf '%s\n' "$$" >> '__PID_FILE__'
            IFS= read -r init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"dead-auth-agent","version":"1.0.0"},"agentCapabilities":{},"authMethods":[]}}\n'
            IFS= read -r new_session || exit 1
            if [ "$count" -eq 1 ]; then
              printf '{"jsonrpc":"2.0","id":2,"error":{"code":-32000,"message":"Authentication required"}}\n'
              IFS= read -r auth || exit 1
              printf '{"jsonrpc":"2.0","id":3,"result":{}}\n'
              exit 0
            fi
            printf '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"replacement-process-session"}}\n'
            while IFS= read -r rest; do :; done
            """;
        var script = scriptTemplate
            .Replace("__PID_FILE__", pidPath, StringComparison.Ordinal)
            .Replace("__COUNT_FILE__", countPath, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        try
        {
            var session = new AcpProcessSession(CreateLocalPlan(tmpDir, scriptPath), GenericAcpDialect.Instance, new AcpSessionCallbacks());
            try
            {
                var exitedBeforeStart = session.ProcessExited;
                await Assert.ThrowsAsync<AcpAuthRequiredException>(() => session.StartAsync(tmpDir, cancellationToken: ct));
                Assert.Same(exitedBeforeStart, session.ProcessExited);
                await session.AuthenticateAsync("terminal", cancellationToken: ct);
                var firstPidText = (await File.ReadAllLinesAsync(pidPath, ct)).First();
                Assert.True(int.TryParse(firstPidText, out var firstPid));
                await WaitForConditionAsync(() => !IsUnixProcessAlive(firstPid), TimeSpan.FromSeconds(2), "first auth process to exit");
                Assert.False(exitedBeforeStart.IsCompleted, "A dead auth-pending process must not complete the reusable session's exit gate.");

                var started = await session.StartAsync(tmpDir, cancellationToken: ct);

                Assert.Equal("replacement-process-session", started.SessionId);
                Assert.Same(exitedBeforeStart, session.ProcessExited);
                Assert.False(exitedBeforeStart.IsCompleted, "Dead-auth replacement must keep the pre-start process-exit gate pending.");
                var pids = (await File.ReadAllLinesAsync(pidPath, ct)).Where(line => !string.IsNullOrWhiteSpace(line)).Distinct().ToArray();
                Assert.Equal(2, pids.Length);
                await session.DisposeAsync();
                await exitedBeforeStart.WaitAsync(TimeSpan.FromSeconds(2), ct);
            }
            finally
            {
                await session.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Concurrent_process_start_is_rejected_before_spawning_a_second_process()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var tmpDir = Directory.CreateTempSubdirectory("octopus-acp-concurrent-process-").FullName;
        var scriptPath = Path.Combine(tmpDir, "concurrent-agent.sh");
        var pidPath = Path.Combine(tmpDir, "agent.pids");
        var scriptTemplate = """
            #!/bin/sh
            printf '%s\n' "$$" >> '__PID_FILE__'
            IFS= read -r init || exit 1
            printf '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1,"agentInfo":{"name":"concurrent-agent","version":"1.0.0"},"agentCapabilities":{}}}\n'
            IFS= read -r new_session || exit 1
            printf '{"jsonrpc":"2.0","id":2,"result":{"sessionId":"concurrent-process-session"}}\n'
            while IFS= read -r rest; do :; done
            """;
        var script = scriptTemplate.Replace("__PID_FILE__", pidPath, StringComparison.Ordinal);
        await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

        try
        {
            var session = new AcpProcessSession(CreateLocalPlan(tmpDir, scriptPath), GenericAcpDialect.Instance, new AcpSessionCallbacks());
            try
            {
                var first = session.StartAsync(tmpDir, cancellationToken: ct);
                await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync(tmpDir, cancellationToken: ct));
                Assert.Equal("concurrent-process-session", (await first).SessionId);
                await Task.Delay(150, ct);
                var pids = File.Exists(pidPath)
                    ? (await File.ReadAllLinesAsync(pidPath, ct)).Where(line => !string.IsNullOrWhiteSpace(line)).Distinct().ToArray()
                    : [];
                Assert.Single(pids);
            }
            finally
            {
                await session.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Retrying_remote_start_after_retained_auth_websocket_dies_replaces_it_cleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetFreePort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/acp/");
        http.Start();
        var secondAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            var firstContext = await http.GetContextAsync();
            using var firstSocket = (await firstContext.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
            using (var init = await ReceiveJsonAsync(firstSocket))
            {
                await SendJsonAsync(firstSocket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = init.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "dead-remote-auth-agent", ["version"] = "1.0.0" },
                        ["agentCapabilities"] = new JsonObject(),
                        ["authMethods"] = new JsonArray(),
                    },
                });
            }
            using (var create = await ReceiveJsonAsync(firstSocket))
            {
                await SendJsonAsync(firstSocket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = create.RootElement.GetProperty("id").GetInt32(),
                    ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Authentication required" },
                });
            }
            using (var auth = await ReceiveJsonAsync(firstSocket))
            {
                await SendJsonAsync(firstSocket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = auth.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject(),
                });
            }
            try { await firstSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "auth process ended", CancellationToken.None); } catch { }

            var secondContext = await http.GetContextAsync();
            secondAccepted.TrySetResult();
            var secondSocket = (await secondContext.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
            await HandleRetryRemoteConnectionAsync(secondSocket, rejectFirstSessionNew: false, firstRetryResponded: null);
        });

        var plan = new AcpLaunchPlan(
            Executable: "remote",
            Arguments: [],
            Environment: new Dictionary<string, string>(),
            UnsetEnvironment: [],
            WorkingDirectory: "/tmp",
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "dead-remote-auth-agent",
            Transport: "ws",
            Endpoint: $"ws://127.0.0.1:{port}/acp/");

        await using (var session = new AcpRemoteSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks()))
        {
            var firstClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.EventReceived += evt =>
            {
                if (evt is AcpClosedEvent) firstClosed.TrySetResult();
            };
            var exitedBeforeStart = session.ProcessExited;
            await Assert.ThrowsAsync<AcpAuthRequiredException>(() => session.StartAsync("/tmp", cancellationToken: ct));
            Assert.Same(exitedBeforeStart, session.ProcessExited);
            await session.AuthenticateAsync("terminal", cancellationToken: ct);
            await firstClosed.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.False(exitedBeforeStart.IsCompleted, "A dead auth-pending WebSocket must not complete the reusable session's exit gate.");

            var started = await session.StartAsync("/tmp", cancellationToken: ct);

            Assert.Equal("retained-remote-session", started.SessionId);
            await secondAccepted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            Assert.Same(exitedBeforeStart, session.ProcessExited);
            Assert.False(exitedBeforeStart.IsCompleted, "Dead-auth replacement must keep the pre-start process-exit gate pending.");
            await session.DisposeAsync();
            await exitedBeforeStart.WaitAsync(TimeSpan.FromSeconds(2), ct);
        }

        try { http.Stop(); } catch { }
        try { await serverTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
    }

    [Fact]
    public async Task Concurrent_remote_start_is_rejected_before_opening_a_second_websocket()
    {
        var ct = TestContext.Current.CancellationToken;
        var port = GetFreePort();
        using var http = new HttpListener();
        http.Prefixes.Add($"http://127.0.0.1:{port}/acp/");
        http.Start();
        var connectionCount = 0;
        var serverTask = Task.Run(async () =>
        {
            var context = await http.GetContextAsync();
            Interlocked.Increment(ref connectionCount);
            var socket = (await context.AcceptWebSocketAsync(subProtocol: null)).WebSocket;
            await HandleRetryRemoteConnectionAsync(socket, rejectFirstSessionNew: false, firstRetryResponded: null);
        });

        var plan = new AcpLaunchPlan(
            Executable: "remote",
            Arguments: [],
            Environment: new Dictionary<string, string>(),
            UnsetEnvironment: [],
            WorkingDirectory: "/tmp",
            DialectId: "generic",
            PermissionStrategy: AcpPermissionStrategy.ClientApproval,
            SourceLabel: "concurrent-remote-agent",
            Transport: "ws",
            Endpoint: $"ws://127.0.0.1:{port}/acp/");

        await using (var session = new AcpRemoteSession(plan, GenericAcpDialect.Instance, new AcpSessionCallbacks()))
        {
            var first = session.StartAsync("/tmp", cancellationToken: ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.StartAsync("/tmp", cancellationToken: ct));
            Assert.Equal("retained-remote-session", (await first).SessionId);
            await Task.Delay(150, ct);
            Assert.Equal(1, Volatile.Read(ref connectionCount));
        }

        try { http.Stop(); } catch { }
        try { await serverTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
    }

    private static AcpLaunchPlan CreateLocalPlan(string workingDirectory, string scriptPath) => new(
        Executable: "/bin/sh",
        Arguments: [scriptPath],
        Environment: new Dictionary<string, string>(StringComparer.Ordinal) { ["PATH"] = "/usr/bin:/bin" },
        UnsetEnvironment: [],
        WorkingDirectory: workingDirectory,
        DialectId: "generic",
        PermissionStrategy: AcpPermissionStrategy.ClientApproval,
        SourceLabel: "auth-retry-agent");

    private static async Task HandleRetryRemoteConnectionAsync(
        WebSocket socket,
        bool rejectFirstSessionNew,
        TaskCompletionSource? firstRetryResponded)
    {
        using (socket)
        {
            try
            {
                using var init = await ReceiveJsonAsync(socket);
                await SendJsonAsync(socket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = init.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "remote-auth-retry-agent", ["version"] = "1.0.0" },
                        ["agentCapabilities"] = new JsonObject(),
                        ["authMethods"] = new JsonArray(),
                    },
                });

                using var firstNew = await ReceiveJsonAsync(socket);
                if (rejectFirstSessionNew)
                {
                    await SendJsonAsync(socket, new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = firstNew.RootElement.GetProperty("id").GetInt32(),
                        ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Authentication required" },
                    });

                    using var auth = await ReceiveJsonAsync(socket);
                    await SendJsonAsync(socket, new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = auth.RootElement.GetProperty("id").GetInt32(),
                        ["result"] = new JsonObject(),
                    });
                }

                int retryId;
                if (rejectFirstSessionNew)
                {
                    using var retryNew = await ReceiveJsonAsync(socket);
                    retryId = retryNew.RootElement.GetProperty("id").GetInt32();
                }
                else
                {
                    retryId = firstNew.RootElement.GetProperty("id").GetInt32();
                }
                await SendJsonAsync(socket, new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = retryId,
                    ["result"] = new JsonObject { ["sessionId"] = "retained-remote-session" },
                });
                firstRetryResponded?.TrySetResult();

                while (true)
                {
                    using var ignored = await ReceiveJsonAsync(socket);
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or WebSocketException or IOException or ObjectDisposedException)
            {
            }
        }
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

    private static bool IsUnixProcessAlive(int pid)
    {
        if (UnixKill(pid, 0) == 0) return true;
        return Marshal.GetLastPInvokeError() != 3;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int UnixKill(int pid, int sig);

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

}
