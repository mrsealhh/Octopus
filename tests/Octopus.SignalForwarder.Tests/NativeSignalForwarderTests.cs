using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Octopus.SignalForwarder.Tests;

/// <summary>
/// Compiles and exercises the pure-C <c>octopus_signal.c</c> native executable end-to-end across
/// <c>statusline</c>, <c>hook</c>, <c>notify</c>, throttling, chained commands, and <c>--mcp</c> stdio-to-HTTP.
/// </summary>
public sealed class NativeSignalForwarderTests : IDisposable
{
    private static int s_sockCounter;
    private readonly string _dir = Directory.CreateTempSubdirectory("osig").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string CompileNativeBinary()
    {
        var repoRoot = FindRepoRoot();
        var src = Path.Combine(repoRoot, "src", "Octopus.SignalForwarder", "native", "octopus_signal.c");
        var bin = Path.Combine(_dir, OperatingSystem.IsWindows() ? "octopus-signal.exe" : "octopus-signal");

        var (compiler, args) = OperatingSystem.IsMacOS()
            ? ("xcrun", new[] { "clang", "-O2", "-Wall", "-Wextra", "-Werror", src, "-o", bin })
            : ("gcc", new[] { "-O2", "-Wall", "-Wextra", "-Werror", src, "-o", bin });

        var psi = new ProcessStartInfo(compiler)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start C compiler.");
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15_000);
        Assert.True(proc.ExitCode == 0, $"Native C compile failed ({proc.ExitCode}): {stderr}");
        return bin;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Octopus.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate Octopus.slnx.");
    }

    private static (string Path, Task<string> Received) ListenUnix(string directory, CancellationToken ct)
    {
        var path = Path.Combine(directory, $"s{Interlocked.Increment(ref s_sockCounter)}.sock");
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var received = Task.Run(async () =>
        {
            using (listener)
            using (var conn = await listener.AcceptAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct))
            {
                using var ms = new MemoryStream();
                var buf = new byte[4096];
                int n;
                while ((n = await conn.ReceiveAsync(buf, ct)) > 0)
                {
                    ms.Write(buf, 0, n);
                }

                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }, ct);
        return (path, received);
    }

    private static async Task<(int ExitCode, string Stdout)> RunBinaryAsync(
        string bin,
        IReadOnlyList<string> args,
        string? stdin,
        IReadOnlyDictionary<string, string>? extraEnv,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(bin)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
            {
                psi.Environment[k] = v;
            }
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start native octopus-signal.");
        var outTask = proc.StandardOutput.ReadToEndAsync(ct);
        if (stdin is not null)
        {
            await proc.StandardInput.WriteAsync(stdin.AsMemory(), ct);
        }

        proc.StandardInput.Close();
        await proc.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
        var stdout = await outTask;
        return (proc.ExitCode, stdout);
    }

    [Fact]
    public async Task Native_statusline_forwards_envelope_strips_token_and_passes_exit_code()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix socket and /bin/sh");
        var ct = TestContext.Current.CancellationToken;
        var bin = CompileNativeBinary();
        var (sock, received) = ListenUnix(_dir, ct);
        var payload = "{\"text\":\"引号\\\" 和换行\\n\",\"pct\":42}";

        var env = new Dictionary<string, string>
        {
            ["TMPDIR"] = Path.Combine(_dir, "tmp"),
            ["OCTOPUS_SIGNAL_ENDPOINT"] = sock,
            ["OCTOPUS_SIGNAL_TOKEN"] = "tok-secret",
            ["OCTOPUS_ITEM_ID"] = "item-native-1",
            ["OCTOPUS_SIGNAL_LINK_ID"] = "link-99",
            ["OCTOPUS_SIGNAL_ACCOUNT_VAR"] = "CLAUDE_CONFIG_DIR",
            ["CLAUDE_CONFIG_DIR"] = "/Users/张三/.claude",
            ["OCTOPUS_SIGNAL_CHAIN"] = "{\"shell\":\"printf '%s|%s|' \\\"$OCTOPUS_SIGNAL_TOKEN\\\" \\\"$OCTOPUS_ITEM_ID\\\"; cat; exit 7\"}",
        };
        Directory.CreateDirectory(env["TMPDIR"]);

        var (exit, stdout) = await RunBinaryAsync(bin, ["statusline", "--agent", "claude", "--channel", "statusline"], payload, env, ct);

        Assert.Equal(7, exit);
        Assert.Equal("|item-native-1|" + payload, stdout);

        using var doc = JsonDocument.Parse(await received);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal("tok-secret", root.GetProperty("token").GetString());
        Assert.Equal("item-native-1", root.GetProperty("item").GetString());
        Assert.Equal("claude", root.GetProperty("agent").GetString());
        Assert.Equal("statusline", root.GetProperty("channel").GetString());
        Assert.Equal("/Users/张三/.claude", root.GetProperty("account").GetString());
        Assert.Equal("link-99", root.GetProperty("link").GetString());
        Assert.Equal(payload, root.GetProperty("payload").GetString());
    }

    [Fact]
    public async Task Native_hook_and_notify_work_with_reply_and_chained_argv()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix socket and /bin/sh");
        var ct = TestContext.Current.CancellationToken;
        var bin = CompileNativeBinary();
        var tmp = Path.Combine(_dir, "tmp2");
        Directory.CreateDirectory(tmp);

        var (hookSock, hookReceived) = ListenUnix(_dir, ct);
        var (hookExit, hookOut) = await RunBinaryAsync(
            bin,
            ["hook", "--agent", "cursor", "--channel", "stop", "--reply", "{}"],
            "",
            new Dictionary<string, string>
            {
                ["TMPDIR"] = tmp,
                ["OCTOPUS_SIGNAL_ENDPOINT"] = hookSock,
                ["OCTOPUS_SIGNAL_TOKEN"] = "t1",
                ["OCTOPUS_ITEM_ID"] = "i1",
            },
            ct);
        Assert.Equal(0, hookExit);
        Assert.Equal("{}", hookOut);
        using var hookDoc = JsonDocument.Parse(await hookReceived);
        Assert.Equal("stop", hookDoc.RootElement.GetProperty("channel").GetString());

        var notifyOutFile = Path.Combine(_dir, "notify.txt");
        var notifyPayload = "{\"type\":\"agent-turn-complete\",\"msg\":\"it's ok\"}";
        var (notifySock, notifyReceived) = ListenUnix(_dir, ct);
        var chain = JsonSerializer.Serialize(new Dictionary<string, string[]>
        {
            ["argv"] = ["/bin/sh", "-c", $"printf %s \"$0\" > '{notifyOutFile}'"],
        });
        var (notifyExit, _) = await RunBinaryAsync(
            bin,
            ["notify", "--agent", "codex", "--channel", "turn-complete", notifyPayload],
            "",
            new Dictionary<string, string>
            {
                ["TMPDIR"] = tmp,
                ["OCTOPUS_SIGNAL_ENDPOINT"] = notifySock,
                ["OCTOPUS_SIGNAL_TOKEN"] = "t2",
                ["OCTOPUS_ITEM_ID"] = "i2",
                ["OCTOPUS_SIGNAL_CHAIN"] = chain,
            },
            ct);
        Assert.Equal(0, notifyExit);
        Assert.Equal(notifyPayload, await File.ReadAllTextAsync(notifyOutFile, ct));
        using var notifyDoc = JsonDocument.Parse(await notifyReceived);
        Assert.Equal(notifyPayload, notifyDoc.RootElement.GetProperty("payload").GetString());
    }

    [Fact]
    public async Task Native_mcp_bridge_handles_ndjson_chunked_202_and_blocks_redirects_and_bad_args()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "POSIX C compiler");
        var ct = TestContext.Current.CancellationToken;
        var bin = CompileNativeBinary();

        // 1. Rejects --token CLI arg and non-loopback URL
        var (badTokExit, _) = await RunBinaryAsync(
            bin,
            ["--mcp", "--token", "nope"],
            "",
            new Dictionary<string, string>
            {
                ["OCTOPUS_COLLAB_URL"] = "http://127.0.0.1:45678/mcp",
                ["OCTOPUS_COLLAB_TOKEN"] = "ok",
            },
            ct);
        Assert.Equal(1, badTokExit);

        var (nonLoopExit, _) = await RunBinaryAsync(
            bin,
            ["--mcp"],
            "",
            new Dictionary<string, string>
            {
                ["OCTOPUS_COLLAB_URL"] = "https://example.invalid/mcp",
                ["OCTOPUS_COLLAB_TOKEN"] = "ok",
            },
            ct);
        Assert.Equal(1, nonLoopExit);

        // 2. Real loopback TCP server: 1st req -> 200 chunked, 2nd notif -> 202, 3rd req (Content-Length) -> 307 redirect (must NOT follow)
        using var gateway = new TcpListener(IPAddress.Loopback, 0);
        gateway.Start();
        var port = ((IPEndPoint)gateway.LocalEndpoint).Port;
        var seenAuths = new List<string>();
        var serverTask = Task.Run(async () =>
        {
            for (var i = 0; i < 3; i++)
            {
                using var client = await gateway.AcceptTcpClientAsync(ct);
                using var stream = client.GetStream();
                var buf = new byte[8192];
                var n = await stream.ReadAsync(buf, ct);
                var reqText = Encoding.UTF8.GetString(buf, 0, n);
                foreach (var line in reqText.Split("\r\n"))
                {
                    if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                    {
                        seenAuths.Add(line);
                    }
                }

                string resp;
                if (i == 0)
                {
                    var body = "{\n\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"ok\":true}\n}";
                    var hex = Encoding.UTF8.GetByteCount(body).ToString("X", CultureInfo.InvariantCulture);
                    resp = $"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n{hex}\r\n{body}\r\n0\r\n\r\n";
                }
                else if (i == 1)
                {
                    resp = "HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                }
                else
                {
                    resp = "HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1:9/steal\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                }

                await stream.WriteAsync(Encoding.UTF8.GetBytes(resp), ct);
            }
        }, ct);

        var msg3 = """{"jsonrpc":"2.0","id":9,"method":"tools/list"}""";
        var stdin = """{"jsonrpc":"2.0","id":1,"method":"ping"}""" + "\n"
            + """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\n"
            + $"Content-Length: {Encoding.UTF8.GetByteCount(msg3)}\r\n\r\n{msg3}";

        var (exit, stdout) = await RunBinaryAsync(
            bin,
            ["--mcp"],
            stdin,
            new Dictionary<string, string>
            {
                ["OCTOPUS_COLLAB_URL"] = $"http://127.0.0.1:{port}/mcp",
                ["OCTOPUS_COLLAB_TOKEN"] = "native-mcp-tok",
            },
            ct);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal(0, exit);
        Assert.Equal(3, seenAuths.Count);
        Assert.All(seenAuths, h => Assert.Equal("Authorization: Bearer native-mcp-tok", h));

        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);

        using var r1 = JsonDocument.Parse(lines[0]);
        Assert.Equal(1, r1.RootElement.GetProperty("id").GetInt32());
        Assert.True(r1.RootElement.GetProperty("result").GetProperty("ok").GetBoolean());

        using var r3 = JsonDocument.Parse(lines[1]);
        Assert.Equal(9, r3.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(-32000, r3.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("307", r3.RootElement.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);
    }
}
