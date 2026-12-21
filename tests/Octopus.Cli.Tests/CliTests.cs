using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Octopus.Cli.Control;
using Octopus.Cli.Runtime;
using Octopus.Runtime.Headless;
using Octopus.Cli.Service;
using Octopus.Core.Terminals;
using Octopus.Remote.Host;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class CliTests
{
    [Fact]
    public void Global_options_parse_and_preserve_passthrough_arguments()
    {
        Assert.True(CliGlobalOptions.TryParse(
            ["--json", "--data-dir", "/tmp/octo", "--server=https://example.test", "exec", "my-host", "--", "--json", "-q"],
            out var opts,
            out var error));

        Assert.Null(error);
        Assert.True(opts.Json);
        Assert.False(opts.Quiet);
        Assert.Equal("/tmp/octo", opts.DataDirectory);
        Assert.Equal("https://example.test", opts.ServerUrl);
        Assert.Equal(["exec", "my-host", "--", "--json", "-q"], opts.CommandArgs);
    }

    [Fact]
    public void Global_options_reject_missing_flag_values()
    {
        Assert.False(CliGlobalOptions.TryParse(["--data-dir"], out _, out var err1));
        Assert.NotNull(err1);
        Assert.False(CliGlobalOptions.TryParse(["--server"], out _, out var err2));
        Assert.NotNull(err2);
    }

    [Fact]
    public void Lock_guard_enforces_exclusivity_and_records_daemon_role()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-cli-lock-").FullName;
        try
        {
            Assert.True(CliLockGuard.TryAcquire(dir, out var first, out var holder1));
            Assert.NotNull(first);
            Assert.Null(holder1);

            Assert.False(CliLockGuard.TryAcquire(dir, out var second, out var holder2));
            Assert.Null(second);
            Assert.NotNull(holder2);
            Assert.Equal(Environment.ProcessId, holder2!.Pid);
            Assert.Equal(CliLockGuard.DaemonRole, holder2.Role);

            first!.Dispose();

            Assert.True(CliLockGuard.TryAcquire(dir, out var third, out _));
            Assert.NotNull(third);
            third!.Dispose();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Control_server_and_client_roundtrip_json_messages()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-cli-ctl-").FullName;
        try
        {
            await using var server = new ControlServer(dir, (req, _) =>
            {
                if (req.Method == "ping")
                {
                    return Task.FromResult(new ControlResponse(true, Message: $"pong:{req.Arg1}"));
                }
                return Task.FromResult(new ControlResponse(false, Error: "unknown"));
            });
            server.Start();

            var response = await ControlClient.TrySendAsync(dir, new ControlRequest("ping", "hello"));
            Assert.NotNull(response);
            Assert.True(response!.Ok);
            Assert.Equal("pong:hello", response.Message);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Service_templates_include_platform_safety_and_hidden_powershell()
    {
        var linux = ServiceManager.BuildLinuxUnitContent("/home/u/.local/share/octopus-cli/current/octopus");
        Assert.Contains("RestartPreventExitStatus=64", linux, StringComparison.Ordinal);
        Assert.Contains("daemon run", linux, StringComparison.Ordinal);

        var mac = ServiceManager.BuildMacPlistContent("/Users/u/.local/share/octopus-cli/current/octopus", "/Users/u/Library/Logs/Octopus");
        Assert.Contains("<string>si.octoterm.octopus</string>", mac, StringComparison.Ordinal);
        Assert.Contains("<string>daemon</string>", mac, StringComparison.Ordinal);
        Assert.Contains("<string>run</string>", mac, StringComparison.Ordinal);

        var winArgs = ServiceManager.BuildWindowsTaskArguments(@"C:\Users\u\AppData\Local\Octopus\cli\current\octopus.exe");
        Assert.Contains("-WindowStyle Hidden", winArgs, StringComparison.Ordinal);
        Assert.Contains("daemon run", winArgs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Headless_terminal_session_serves_vt_snapshots_and_incremental_resume()
    {
        var fakeConn = new FakeTerminalConnection();
        var factory = new FakeTerminalFactory(fakeConn);
        await using var session = new HeadlessTerminalSession(
            () => new LaunchSpec("/bin/sh", [], null, new Dictionary<string, string>()),
            factory,
            80,
            24);

        var sink1 = new RecordingSink();
        using var att1 = session.Attach(80, 24, claimSize: true, sink1, resumeFrom: null);
        Assert.False(att1.IsNative);

        fakeConn.Emit("hello ");
        await sink1.WaitForBytesAsync(6);
        var posAfterFirst = sink1.LastPosition;

        fakeConn.Emit("world");
        await sink1.WaitForBytesAsync(11);

        // Second viewer attaching from posAfterFirst should resume incrementally with only "world".
        var sink2 = new RecordingSink();
        using var att2 = session.Attach(80, 24, claimSize: false, sink2, resumeFrom: posAfterFirst);
        Assert.True(att2.Resumed);
        Assert.Equal("world", Encoding.UTF8.GetString(att2.TakeSnapshot()));

        // Third viewer attaching without resume gets full ring buffer ("hello world").
        var sink3 = new RecordingSink();
        using var att3 = session.Attach(80, 24, claimSize: false, sink3, resumeFrom: null);
        Assert.False(att3.Resumed);
        Assert.Equal("hello world", Encoding.UTF8.GetString(att3.TakeSnapshot()));
    }

    [Fact]
    public void Cli_config_store_defaults_trust_account_off_and_persists_toggle()
    {
        var dir = Directory.CreateTempSubdirectory("octopus-cli-cfg-").FullName;
        try
        {
            var store = new CliConfigStore(dir);
            Assert.False(store.Load().TrustAccountDevices);

            store.Save(new CliConfigModel { TrustAccountDevices = true });
            Assert.True(store.Load().TrustAccountDevices);

            store.Save(new CliConfigModel { TrustAccountDevices = false });
            Assert.False(store.Load().TrustAccountDevices);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class FakeTerminalFactory(ITerminalConnection connection) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => connection;
    }

    private sealed class FakeTerminalConnection : ITerminalConnection
    {
        private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 1234;
        public Task<TerminalExit> Exited => _exit.Task;

        public void Emit(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingSink : ISessionSink
    {
        private readonly MemoryStream _received = new();
        private readonly SemaphoreSlim _signal = new(0);
        public ulong LastPosition { get; private set; }

        public void Output(ulong position, ReadOnlySpan<byte> bytes)
        {
            lock (_received)
            {
                _received.Write(bytes);
                LastPosition = position + (ulong)bytes.Length;
            }
            _signal.Release();
        }

        public void Resized(ulong position, int columns, int rows) { }
        public void Reset(ulong position) { }
        public void Exited(int? exitCode) { }

        public async Task WaitForBytesAsync(int expectedCount)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                lock (_received)
                {
                    if (_received.Length >= expectedCount)
                    {
                        return;
                    }
                }
                await _signal.WaitAsync(cts.Token).ConfigureAwait(false);
            }
        }
    }
}
