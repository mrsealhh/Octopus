using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Octopus.Core.Terminals;
using Octopus.Remote.Host;
using Octopus.Runtime.Headless;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class HeadlessTerminalSessionTests
{
    [Fact]
    public async Task Headless_terminal_answers_split_dsr_cursor_position_query_like_gh_auth_login()
    {
        var conn = new CapturingTerminalConnection();
        await using var session = new HeadlessTerminalSession(
            () => new LaunchSpec("/bin/sh", [], null, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            columns: 80,
            rows: 24);

        var sink = new CountingSink();
        using var att = session.Attach(80, 24, claimSize: true, sink, resumeFrom: null);

        // Simulate `gh auth login` (survey.Confirm) printing a prompt then emitting CSI 6 n across chunks.
        var prompt = "? Authenticate Git with your GitHub credentials? (Y/n) ";
        conn.Emit(prompt + "\x1b");
        conn.Emit("[6n");

        var reply = await conn.ReadWriteAsync();
        Assert.Equal($"\x1b[1;{prompt.Length + 1}R", reply);

        // Attaching a second viewer replays the ring snapshot but MUST NOT emit a duplicate reply to the PTY.
        var sink2 = new CountingSink();
        using var att2 = session.Attach(80, 24, claimSize: false, sink2, resumeFrom: null);
        Assert.False(conn.TryReadWrite(out _));
    }

    [Fact]
    public async Task Headless_terminal_answers_da1_da2_dsr_status_osc_colors_kitty_and_decrqm()
    {
        var conn = new CapturingTerminalConnection();
        await using var session = new HeadlessTerminalSession(
            () => new LaunchSpec("/bin/sh", [], null, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            columns: 80,
            rows: 24);

        session.EnsureStarted();

        conn.Emit("\x1b[5n");
        Assert.Equal("\x1b[0n", await conn.ReadWriteAsync());

        conn.Emit("\x1b[c");
        Assert.Equal("\x1b[?62;22c", await conn.ReadWriteAsync());

        conn.Emit("\x1b[>0c");
        Assert.Equal("\x1b[>1;10;0c", await conn.ReadWriteAsync());

        conn.Emit("\x1b[?u");
        Assert.Equal("\x1b[?0u", await conn.ReadWriteAsync());

        conn.Emit("\x1b[?2026$p");
        Assert.Equal("\x1b[?2026;0$y", await conn.ReadWriteAsync());

        conn.Emit("\x1b]10;?\x07");
        Assert.Equal("\x1b]10;rgb:e6e6/e6e6/e6e6\x07", await conn.ReadWriteAsync());

        conn.Emit("\x1b]11;?\x1b\\");
        Assert.Equal("\x1b]11;rgb:1414/1414/1414\x1b\\", await conn.ReadWriteAsync());
    }

    [Fact]
    public async Task Headless_terminal_tracks_cursor_across_newlines_cup_utf8_and_resize()
    {
        var conn = new CapturingTerminalConnection();
        await using var session = new HeadlessTerminalSession(
            () => new LaunchSpec("/bin/sh", [], null, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            columns: 40,
            rows: 10);

        var sink = new CountingSink();
        using var att = session.Attach(40, 10, claimSize: true, sink, resumeFrom: null);

        // Move to row 8, col 7 via CUP, write a 2-char UTF-8 string ("你好" = 6 bytes, 2 leading bytes) -> col 9.
        conn.Emit("\x1b[8;7H你好\x1b[6n");
        Assert.Equal("\x1b[8;9R", await conn.ReadWriteAsync());

        // Shrink terminal to 10x5 -> cursor clamps to (5, 9), then newline keeps row at 5, CR resets col to 1.
        att.Resize(10, 5, claim: true);
        conn.Emit("\r\n\x1b[6n");
        Assert.Equal("\x1b[5;1R", await conn.ReadWriteAsync());
    }

    private sealed class SingleConnectionFactory(ITerminalConnection connection) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => connection;
    }

    private sealed class CapturingTerminalConnection : ITerminalConnection
    {
        private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly Channel<string> _writes = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 4242;
        public Task<TerminalExit> Exited => _exit.Task;

        public void Emit(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public async Task<string> ReadWriteAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            return await _writes.Reader.ReadAsync(cts.Token).ConfigureAwait(false);
        }

        public bool TryReadWrite(out string? written) => _writes.Reader.TryRead(out written);

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
        {
            _writes.Writer.TryWrite(Encoding.ASCII.GetString(input.Span));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _writes.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingSink : ISessionSink
    {
        public void Output(ulong position, ReadOnlySpan<byte> bytes) { }
        public void Resized(ulong position, int columns, int rows) { }
        public void Reset(ulong position) { }
        public void Exited(int? exitCode) { }
    }
}
