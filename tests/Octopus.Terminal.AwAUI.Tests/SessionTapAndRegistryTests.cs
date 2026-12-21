using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AwA.Arc.Terminal;
using Octopus.Core.Terminals;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class SessionTapAndRegistryTests
{
    private sealed class Wire : ITerminalMirrorConnection, ITerminalConnectionFactory
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly Queue<TerminalMirrorEvent> _events = new();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StringBuilder _written = new();

        public int Starts { get; private set; }
        public bool Disposed { get; private set; }
        public int ProcessId => 1;
        public Task<TerminalExit> Exited => _exit.Task;
        public string Written { get { lock (_written) return _written.ToString(); } }

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            Starts++;
            return this;
        }

        public void Feed(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public void Announce(TerminalMirrorEvent change)
        {
            lock (_events) _events.Enqueue(change);
            _output.Writer.TryWrite([]);
        }

        public TerminalMirrorEvent? TakeEvent()
        {
            lock (_events) return _events.Count > 0 ? _events.Dequeue() : null;
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(ct).ConfigureAwait(false)) yield return chunk;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default)
        {
            lock (_written) _written.Append(Encoding.UTF8.GetString(input.Span));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Mirror : ITerminalTap, IDisposable
    {
        private readonly object _gate = new();
        private readonly List<(ulong Position, string Kind)> _events = [];
        private readonly List<(string Kind, ulong Position, byte[]? Bytes, TerminalSize Size)> _pending = [];
        private TerminalCore? _core;
        private ulong _next;

        public void Begin(TerminalTapStart start)
        {
            lock (_gate)
            {
                var options = new TerminalCoreOptions(start.Size) { ScrollbackMaxLines = 1000 };
                if (start.Format == TerminalSnapshotFormat.Native)
                {
                    _core = TerminalCore.Restore(start.Snapshot, options);
                }
                else
                {
                    _core = TerminalCore.Create(options);
                    _core.Write(start.Snapshot);
                }
                _next = start.Position;
                foreach (var item in _pending)
                {
                    ApplyLocked(item.Kind, item.Position, item.Bytes, item.Size);
                }
                _pending.Clear();
            }
        }

        public IReadOnlyList<(ulong Position, string Kind)> Events { get { lock (_gate) return [.. _events]; } }
        public string Text { get { lock (_gate) return _core?.FormatPlainText() ?? ""; } }
        public InputModes Modes { get { lock (_gate) return _core!.ReadInputModes(); } }
        public TerminalSize Size { get { lock (_gate) return _core!.Size; } }

        public void OnOutput(ulong position, ReadOnlySpan<byte> bytes)
        {
            lock (_gate)
            {
                if (_core is null) { _pending.Add(("output", position, bytes.ToArray(), default)); return; }
                ApplyLocked("output", position, bytes, default);
            }
        }

        public void OnResize(ulong position, TerminalSize size)
        {
            lock (_gate)
            {
                if (_core is null) { _pending.Add(("resize", position, null, size)); return; }
                ApplyLocked("resize", position, ReadOnlySpan<byte>.Empty, size);
            }
        }

        public void OnReset(ulong position)
        {
            lock (_gate)
            {
                if (_core is null) { _pending.Add(("reset", position, null, default)); return; }
                ApplyLocked("reset", position, ReadOnlySpan<byte>.Empty, default);
            }
        }

        private void ApplyLocked(string kind, ulong position, ReadOnlySpan<byte> bytes, TerminalSize size)
        {
            Assert.Equal(_next, position);
            _events.Add((position, kind));
            switch (kind)
            {
                case "output":
                    _core!.Write(bytes);
                    _next = position + (ulong)bytes.Length;
                    break;
                case "resize":
                    _core!.Resize(size);
                    _next = position + 1;
                    break;
                case "reset":
                    _core!.Reset();
                    _next = position + 1;
                    break;
            }
        }

        public void Dispose() { lock (_gate) { _core?.Dispose(); _core = null; _pending.Clear(); } }
    }

    private static readonly LaunchSpec Spec = new("zsh", [], null, new Dictionary<string, string>());

    private static TerminalSession CreateSession(Wire wire, bool mirror = false) =>
        new(Spec, wire, new TerminalSize(60, 12), TerminalPalettes.Dark, ColorScheme.Dark, 1000, () => false) { IsMirror = mirror };

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(done());
    }

    [Theory]
    [InlineData(TerminalSnapshotFormat.Native)]
    [InlineData(TerminalSnapshotFormat.Vt)]
    public async Task Tap_CapturesSnapshotAndStreamsContiguousDelta(TerminalSnapshotFormat format)
    {
        var wire = new Wire();
        await using var session = CreateSession(wire);
        session.Start();
        wire.Feed("first line\r\nsecond \u001b[38;2;240;80;60mred\u001b[0m line\r\n");
        await UntilAsync(() => session.ReadText().Contains("second"));

        using var mirror = new Mirror();
        using (session.Tap(mirror, format, out var start))
        {
            mirror.Begin(start);
            Assert.Equal(session.ReadText(), mirror.Text);
            Assert.Equal(new TerminalSize(60, 12), start.Size);

            wire.Feed("third line\r\nfourth 中文 line");
            await UntilAsync(() => session.ReadText().Contains("fourth"));
            Assert.Equal(session.ReadText(), mirror.Text);
        }

        wire.Feed("\r\nfifth line");
        await UntilAsync(() => session.ReadText().Contains("fifth"));
        Assert.DoesNotContain("fifth", mirror.Text);
    }

    [Fact]
    public async Task Tap_ResumesFromHistoryRingWithoutReEncodingSnapshot()
    {
        var wire = new Wire();
        await using var session = CreateSession(wire);
        session.Start();
        wire.Feed("initial line\r\n");
        await UntilAsync(() => session.ReadText().Contains("initial line"));

        using var mirror = new Mirror();
        ulong resumePos;
        using (session.Tap(mirror, TerminalSnapshotFormat.Native, out var start))
        {
            Assert.False(start.Resumed);
            Assert.NotEmpty(start.Snapshot);
            mirror.Begin(start);
            resumePos = start.Position;
        }

        wire.Feed("missed 1\r\n");
        await UntilAsync(() => session.ReadText().Contains("missed 1"));
        session.Resize(new TerminalSize(50, 14));
        wire.Feed("missed 2\r\n");
        await UntilAsync(() => session.ReadText().Contains("missed 2"));

        using (session.Tap(mirror, TerminalSnapshotFormat.Native, resumePos, out var resumed))
        {
            Assert.True(resumed.Resumed);
            Assert.Empty(resumed.Snapshot);
            Assert.Equal(new TerminalSize(50, 14), mirror.Size);
            Assert.Equal(session.ReadText(), mirror.Text);
        }
    }

    [Fact]
    public async Task NativeSnapshot_PreservesAlternateScreenAndPrimaryScreenRecovery()
    {
        var ownerWire = new Wire();
        await using var owner = CreateSession(ownerWire);
        owner.Start();
        ownerWire.Feed("shell line before\r\n\u001b[?1049h\u001b[?2004h\u001b[2J\u001b[1;1Heditor screen");
        await UntilAsync(() => owner.ReadText().Contains("editor screen"));
        var snapshot = owner.Read(c => c.EncodeSnapshot());

        var mirrorWire = new Wire();
        await using var mirror = CreateSession(mirrorWire, mirror: true);
        mirror.Start();
        mirrorWire.Announce(new TerminalMirrorEvent(TerminalMirrorEventKind.Snapshot, Snapshot: snapshot));
        mirrorWire.Feed(" + more");
        await UntilAsync(() => mirror.ReadText().Contains("editor screen + more"));
        Assert.True(mirror.ReadInputModes().AlternateScreen);
        Assert.True(mirror.ReadInputModes().BracketedPaste);

        mirrorWire.Feed("\u001b[?1049l");
        await UntilAsync(() => !mirror.ReadInputModes().AlternateScreen);
        Assert.Contains("shell line before", mirror.ReadText());
    }

    [Fact]
    public async Task Mirror_DoesNotAnswerDeviceQueriesButForwardsUserInput()
    {
        const string queries = "\u001b[c\u001b[6n";
        var ownerWire = new Wire();
        await using var owner = CreateSession(ownerWire);
        owner.Start();
        ownerWire.Feed(queries + "x");
        await UntilAsync(() => owner.ReadText().Contains('x'));
        await UntilAsync(() => ownerWire.Written.Length > 0);
        Assert.Contains("\u001b[", ownerWire.Written);

        var mirrorWire = new Wire();
        await using var mirror = CreateSession(mirrorWire, mirror: true);
        mirror.Start();
        mirrorWire.Feed(queries + "x");
        await UntilAsync(() => mirror.ReadText().Contains('x'));
        mirror.Send("typed");
        await UntilAsync(() => mirrorWire.Written.Length > 0);
        Assert.Equal("typed", mirrorWire.Written);
    }

    [Fact]
    public async Task Registry_StartsOnceAndClosesCleanly()
    {
        var wire = new Wire();
        var registry = new TerminalSessionRegistry();
        var changes = new List<string>();
        registry.Changed += changes.Add;

        var first = registry.GetOrStart("item", Spec, wire, new TerminalSize(80, 24), TerminalPalettes.Dark, ColorScheme.Dark, 500, out var created);
        Assert.True(created);
        var again = registry.GetOrStart("item", Spec, wire, new TerminalSize(80, 24), TerminalPalettes.Dark, ColorScheme.Dark, 500, out created);
        Assert.False(created);
        Assert.Same(first, again);
        Assert.Equal(1, wire.Starts);
        Assert.Equal(["item"], registry.Keys);

        await registry.CloseAsync("item");
        Assert.Null(registry.Find("item"));
        Assert.True(wire.Disposed);
        Assert.Equal(["item", "item"], changes);
    }

    [Fact]
    public async Task Osc52_WritesValidUtf8AndCollabRecoveryFencesCancelledPaste()
    {
        var wire = new Wire();
        await using var session = CreateSession(wire);
        var copied = new List<string>();
        session.ClipboardWriteDispatcher = a => a();
        session.ClipboardWriteRequested += copied.Add;
        session.Start();

        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("hello osc52 中文"));
        wire.Feed($"\u001b]52;c;{b64}\u0007ok");
        await UntilAsync(() => copied.Count > 0);
        Assert.Equal("hello osc52 中文", copied[0]);

        // Cancelled collab paste enters pending recovery and unfences on MarkInputClean.
        Assert.True(session.TryBeginCollabSubmission(session.Generation, out var scope));
        Assert.NotNull(scope);
        using (scope)
        {
            scope.MarkPasteLanded();
        }
        var recovery = session.GetPendingInputRecovery();
        Assert.NotNull(recovery);
        Assert.False(session.TryBeginCollabSubmission(session.Generation, out _));
        Assert.True(session.MarkInputClean(recovery.RecoveryId));
        Assert.Null(session.GetPendingInputRecovery());
    }
}
