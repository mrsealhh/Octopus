using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AwA.Arc.Terminal;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Text.Testing;
using Octopus.Core.Terminals;
using Octopus.Terminal.AwAUI.CommandBlocks;
using Octopus.Terminal.AwAUI.InlineImages;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class CommandBlocksAndInlineImagesTests
{
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private sealed class WireFactory : ITerminalConnectionFactory
    {
        public volatile Conn Latest = new();

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            Latest = new Conn();
            return Latest;
        }

        public void Feed(string text) => Latest.Feed(text);
        public void FeedEvent(TerminalMirrorEvent e) => Latest.FeedEvent(e);

        public sealed class Conn : ITerminalMirrorConnection
        {
            private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
            private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Queue<TerminalMirrorEvent> _events = new();

            public int ProcessId => 1;
            public Task<TerminalExit> Exited => _exit.Task;
            public void Feed(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

            public void FeedEvent(TerminalMirrorEvent e)
            {
                lock (_events) _events.Enqueue(e);
                _output.Writer.TryWrite(ReadOnlyMemory<byte>.Empty);
            }

            public TerminalMirrorEvent? TakeEvent()
            {
                lock (_events) return _events.Count > 0 ? _events.Dequeue() : null;
            }

            public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken ct = default)
            {
                await foreach (var chunk in _output.Reader.ReadAllAsync(ct)) yield return chunk;
            }

            public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken ct = default) => ValueTask.CompletedTask;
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
    }

    [Fact]
    public void CommandBlockStore_TracksOsc133AndOsc633LifecycleCollapseAndNavigation()
    {
        var store = new TerminalCommandBlockStore();
        Assert.False(store.HasBlocks);

        // Block 1: OSC 133 succeeded
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.PromptStart, true, null, null, null), 0);
        store.OnUnknownOsc("133;E;echo ok"u8, 0);
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.OutputStart, true, null, null, null), 1);
        store.UpdateActiveEndRow(3);
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.CommandEnd, true, 0, null, null), 4);

        // Block 2: OSC 633 failed (exit 2)
        store.OnUnknownOsc("633;A"u8, 5);
        store.OnUnknownOsc("633;E;false;nonce123"u8, 5);
        store.OnUnknownOsc("633;C"u8, 6);
        store.UpdateActiveEndRow(8);
        store.OnUnknownOsc("633;D;2"u8, 9);

        Assert.True(store.HasBlocks);
        Assert.False(store.HasRunningBlock);
        var all = store.SnapshotAll();
        Assert.Equal(2, all.Count);
        Assert.True(all[0].IsSucceeded);
        Assert.Equal("echo ok", all[0].CommandLine);
        Assert.True(all[1].IsFailed);
        Assert.Equal(2, all[1].ExitCode);
        Assert.Equal("false", all[1].CommandLine);

        Assert.Equal(all[1].Id, store.FindPreviousFailedBlock(20)?.Id);
        Assert.Equal(all[0].Id, store.FindPreviousBlock(5)?.Id);
        Assert.Equal(all[1].Id, store.FindNextBlock(0)?.Id);
        Assert.Equal(all[1].Id, store.BlockAtAbsoluteRow(7)?.Id);

        Assert.True(store.ToggleCollapse(all[0].Id));
        Assert.True(store.FindById(all[0].Id)!.IsCollapsed);

        var visible = new List<TerminalCommandBlock>();
        store.CopyVisibleSnapshots(4, 10, visible);
        Assert.Single(visible);
        Assert.Equal(all[1].Id, visible[0].Id);

        // Render onto DrawingContext with TestTextEngine.
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(60, 12)));
        core.Write("prompt\r\noutput\r\n"u8);
        var frame = core.CaptureFrame(force: true)!;
        var layer = new TerminalCommandBlockLayer(() => store, () => true);
        using var dc = new DrawingContext();
        var ctx = new TerminalRenderContext(frame, CellMetrics.FromFont(13f, 1.2), new Rect(0, 0, 600, 300), 8f, new TestTextEngine(), 1f);
        layer.Render(dc, ctx);
        Assert.True(dc.CommandByteLength > 0);
    }

    [Fact]
    public async Task CommandBlocks_ClearOnRestartAndClearScreen()
    {
        var wire = new WireFactory();
        var spec = new LaunchSpec("sh", [], null, new Dictionary<string, string>());
        await using var session = new TerminalSession(spec, wire, new TerminalSize(80, 24), TerminalPalettes.Dark, ColorScheme.Dark, 500, () => false);
        session.Start();

        wire.Feed("\u001b]133;A\a$ echo hi\r\n\u001b]133;C\ahi\r\n\u001b]133;D;0\a");
        for (var i = 0; i < 200 && !session.CommandBlocks.HasBlocks; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(session.CommandBlocks.HasBlocks);

        session.ClearScreen();
        Assert.False(session.CommandBlocks.HasBlocks);

        wire.Feed("\u001b]133;A\a$ echo hi2\r\n\u001b]133;C\ahi2\r\n\u001b]133;D;0\a");
        for (var i = 0; i < 200 && !session.CommandBlocks.HasBlocks; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        Assert.True(session.CommandBlocks.HasBlocks);

        await session.RestartAsync();
        Assert.False(session.CommandBlocks.HasBlocks);
    }

    [Fact]
    public void InlineImages_KittyChunkedZlibITerm2AndLayerRenderingWork()
    {
        var store = new TerminalInlineImageStore();
        var replies = new List<string>();
        var parser = new TerminalInlineImageParser(store, () => (0L, 0), b => replies.Add(Encoding.ASCII.GetString(b)));

        // Kitty query
        parser.Feed("\x1b_Gi=7,s=1,v=1,a=q,t=d,f=24;AAAA\x1b\\"u8);
        Assert.Contains("\x1b_Gi=7;OK\x1b\\", replies);

        // Chunked PNG transmit+display below text
        var b64 = Convert.ToBase64String(OneByOnePng);
        var half = b64.Length / 2;
        parser.Feed(Encoding.ASCII.GetBytes($"\x1b_Ga=T,f=100,i=42,c=4,r=2,z=-1,m=1;{b64[..half]}\x1b\\"));
        parser.Feed(Encoding.ASCII.GetBytes($"\x1b_Gm=0;{b64[half..]}\x1b\\"));
        Assert.Equal(1, store.ImageCount);
        Assert.Single(store.SnapshotForLayer(belowText: true));

        // Zlib RGBA32 above text
        byte[] rgba = [255, 0, 0, 255, 0, 255, 0, 255];
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(rgba, 0, rgba.Length);
        }
        parser.Feed(Encoding.ASCII.GetBytes($"\x1b_Ga=T,f=32,o=z,s=2,v=1,i=43;{Convert.ToBase64String(ms.ToArray())}\x1b\\"));
        Assert.Equal(2, store.ImageCount);

        // iTerm2 OSC 1337
        parser.Feed(Encoding.ASCII.GetBytes($"\x1b]1337;File=inline=1;width=10;height=12px:{b64}\x07"));
        Assert.Equal(3, store.ImageCount);

        // Render both layers synchronously onto DrawingContext
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(40, 10)));
        core.Write("inline image row\r\n"u8);
        var frame = core.CaptureFrame(force: true)!;
        using var belowLayer = new TerminalInlineImageLayer(TerminalLayerPlacement.BelowText, () => store, () => true);
        using var aboveLayer = new TerminalInlineImageLayer(TerminalLayerPlacement.AboveText, () => store, () => true);
        using var dc = new DrawingContext();
        var ctx = new TerminalRenderContext(frame, CellMetrics.FromFont(13f, 1.2), new Rect(0, 0, 400, 200), 8f, null, 1f);
        belowLayer.Render(dc, ctx);
        aboveLayer.Render(dc, ctx);
        Assert.True(dc.CommandByteLength > 0);

        // Kitty delete
        parser.Feed("\x1b_Ga=d,d=I,i=42\x1b\\"u8);
        Assert.Equal(2, store.ImageCount);
        Assert.Empty(store.SnapshotForLayer(belowText: true));
    }
}
