using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using Octopus.Core.Terminals;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.Terminal.Tests;

/// <summary>
/// Regression tests for issue #295: command-block decorations (OSC 133/633 success/failure marks) survived a
/// terminal restart, because programmatic <see cref="TerminalCore.Reset"/> does not raise the FullReset effect
/// (only the RIS escape does), so neither a local restart nor a mirrored host-side restart cleared the store.
/// </summary>
[Collection(TerminalSessionCollection.Name)]
public class TerminalCommandBlockResetTests
{
    private static readonly LaunchSpec Spec = new("sh", [], null, new Dictionary<string, string>());

    /// <summary>A factory handing out one connection per start, so a restart gets a fresh byte stream.</summary>
    private sealed class Wire : ITerminalConnectionFactory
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

            /// <summary>A mirror event rides an empty chunk, at the exact place in the output it belongs.</summary>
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

    private static TerminalSession CreateSession(Wire wire, bool mirror) =>
        new(Spec, wire, new TerminalSize(80, 24, 0, 0), TerminalPalettes.Dark, ColorScheme.Dark, 1000, () => false)
        {
            IsMirror = mirror,
        };

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Timed out waiting for terminal session state.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static void FeedCommandBlock(Wire wire)
    {
        // One finished, successful command block via OSC 133: prompt, output, end (exit 0).
        wire.Feed("\u001b]133;A\a");
        wire.Feed("$ echo hi\r\n");
        wire.Feed("\u001b]133;C\a");
        wire.Feed("hi\r\n");
        wire.Feed("\u001b]133;D;0\a");
    }

    [Fact]
    public async Task Restart_clears_command_blocks_left_by_the_previous_process()
    {
        var wire = new Wire();
        await using var session = CreateSession(wire, mirror: false);
        session.Start();

        FeedCommandBlock(wire);
        await Until(() => session.CommandBlocks.HasBlocks);

        await session.RestartAsync();
        Assert.False(session.CommandBlocks.HasBlocks);
    }

    [Fact]
    public async Task Mirror_reset_event_clears_command_blocks()
    {
        var wire = new Wire();
        await using var session = CreateSession(wire, mirror: true);
        session.Start();

        FeedCommandBlock(wire);
        await Until(() => session.CommandBlocks.HasBlocks);

        // What the owning side sends when its terminal restarts (design/12: reset at exact stream position).
        wire.FeedEvent(new TerminalMirrorEvent(TerminalMirrorEventKind.Reset));
        await Until(() => !session.CommandBlocks.HasBlocks);
    }

    [Fact]
    public async Task Mirror_snapshot_event_clears_command_blocks_of_the_replaced_buffer()
    {
        var wire = new Wire();
        await using var session = CreateSession(wire, mirror: true);
        session.Start();

        FeedCommandBlock(wire);
        await Until(() => session.CommandBlocks.HasBlocks);

        byte[] snapshot;
        using (var donor = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(80, 24, 0, 0))))
        {
            donor.Write("restored\r\n"u8);
            snapshot = donor.EncodeSnapshot();
        }

        // The snapshot preserves the owning side's rows, but the anchors gathered against the replaced local
        // core cannot be proven to belong to it (the resync happened because the two diverged).
        wire.FeedEvent(new TerminalMirrorEvent(TerminalMirrorEventKind.Snapshot, Snapshot: snapshot));
        await Until(() => !session.CommandBlocks.HasBlocks);
    }

    [Fact]
    public async Task ClearScreen_clears_command_blocks_with_the_scrollback()
    {
        var wire = new Wire();
        await using var session = CreateSession(wire, mirror: false);
        session.Start();

        FeedCommandBlock(wire);
        await Until(() => session.CommandBlocks.HasBlocks);

        // The clear-screen shortcut: TerminalCore.Clear(ClearTarget.All) drops the scrollback without raising
        // FullReset, so the decorations of the wiped rows have to go with it.
        session.ClearScreen();
        Assert.False(session.CommandBlocks.HasBlocks);
    }

    private static readonly FieldInfo ScrollbarOffsetField =
        typeof(TerminalSession).GetField("_lastScrollbarOffset", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("TerminalSession._lastScrollbarOffset not found");

    [Fact]
    public async Task Restart_drops_the_stale_scrollbar_offset_before_the_first_new_prompt()
    {
        var wire = new Wire();
        await using var session = CreateSession(wire, mirror: false);
        session.Start();

        FeedCommandBlock(wire);
        await Until(() => session.CommandBlocks.HasBlocks);

        // Frames flowed while the old process filled its scrollback; no frame has been taken since.
        ScrollbarOffsetField.SetValue(session, 500L);

        await session.RestartAsync();
        Assert.Equal(0L, (long)(ScrollbarOffsetField.GetValue(session) ?? -1L));

        // The first prompt of the new process anchors at its own rows, not at the old core's offset.
        wire.Feed("\u001b]133;A\a");
        await Until(() => session.CommandBlocks.HasBlocks);
        var block = session.CommandBlocks.SnapshotAll()[^1];
        Assert.True(block.PromptRow < 100, $"prompt row {block.PromptRow} still carries the stale offset");
    }

    [Fact]
    public async Task Mirror_snapshot_event_syncs_the_scrollbar_offset_of_the_restored_core()
    {
        var wire = new Wire();
        await using var session = CreateSession(wire, mirror: true);
        session.Start();

        // The owning side scrolled well past one viewport before the resync.
        byte[] snapshot;
        using (var donor = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(80, 24, 0, 0))))
        {
            var lines = new StringBuilder();
            for (var i = 0; i < 200; i++) lines.Append("line ").Append(i).Append("\r\n");
            donor.Write(Encoding.UTF8.GetBytes(lines.ToString()));
            snapshot = donor.EncodeSnapshot();
        }

        wire.FeedEvent(new TerminalMirrorEvent(TerminalMirrorEventKind.Snapshot, Snapshot: snapshot));
        await Until(() => (long)(ScrollbarOffsetField.GetValue(session) ?? 0L) > 0);

        // A prompt arriving right after the resync anchors in the restored buffer's rows (beyond one viewport),
        // not at the viewport-local cursor row.
        wire.Feed("\u001b]133;A\a");
        await Until(() => session.CommandBlocks.HasBlocks);
        var block = session.CommandBlocks.SnapshotAll()[^1];
        Assert.True(block.PromptRow >= 24, $"prompt row {block.PromptRow} ignores the restored scrollback");
    }
}
