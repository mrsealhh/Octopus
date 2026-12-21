using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.Render;
using AwAUI.Text.Testing;
using AwAUI.UI;
using Octopus.Core.Terminals;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class TerminalControlHeadlessTests
{
    private sealed class MockPty : ITerminalConnection, ITerminalConnectionFactory
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly StringBuilder _written = new();

        public int ProcessId => 42;
        public Task<TerminalExit> Exited => _exit.Task;
        public string Written { get { lock (_written) return _written.ToString(); } }

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => this;

        public void Feed(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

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
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private static void PumpUntil(HeadlessPlatform platform, UIHost host, Func<bool> condition, int maxIterations = 80)
    {
        for (var i = 0; i < maxIterations && !condition(); i++)
        {
            platform.RunFrame();
            host.RunFrame();
            Thread.Sleep(10);
        }
        platform.RunFrame();
        host.RunFrame();
        Assert.True(condition());
    }

    [Fact]
    public async Task TerminalControl_MountsRendersAndUpdatesPaintWithoutVdomRebuild()
    {
        var platform = new HeadlessPlatform { DefaultScale = 1 };
        using var window = (HeadlessWindow)platform.CreateWindow(new WindowOptions
        {
            Title = "Terminal Smoke",
            Size = new Size(800, 480),
        });
        using var backend = new SoftwareRenderBackend();
        var textEngine = new TestTextEngine();
        using var host = new UIHost(window, backend, textEngine, platform.Dispatcher);

        var pty = new MockPty();
        var control = new TerminalControl();
        var spec = new LaunchSpec("zsh", [], null, new Dictionary<string, string>());

        host.Mount(control);
        platform.RunFrame();
        host.RunFrame();

        Assert.True(control.IsMounted);
        Assert.NotNull(control.ViewGridSize);
        Assert.True(control.PaintCount >= 1);

        control.Start(spec, pty);
        PumpUntil(platform, host, () => control.IsRunning);

        // Snapshot build count after mount/start — high-frequency PTY output must NEVER rebuild VDOM!
        var buildsAfterStart = control.BuildCount;
        var paintsBeforeOutput = control.PaintCount;

        // Feed 24-bit color + U+23FA record circle + OSC 8 hyperlink + OSC 133 command block.
        pty.Feed("\u001b]133;A\a\u001b[38;2;99;179;237m⏺ Claude\u001b[0m \u001b]8;;https://octoterm.si\aOctopus\u001b]8;;\a\r\n");
        pty.Feed("\u001b]133;C\ahello awaui terminal\r\n\u001b]133;D;0\a");

        PumpUntil(platform, host, () => control.ReadScreenText().Contains("hello awaui terminal"));
        PumpUntil(platform, host, () => control.PaintCount > paintsBeforeOutput);

        Assert.Equal(buildsAfterStart, control.BuildCount);
        Assert.Contains("https://octoterm.si", control.ExtractVisibleWebUrls());
        Assert.Contains("hello awaui terminal", control.ReadVisibleTailText());

        // Keyboard input & file drop reach PTY
        control.SendKey(TerminalKey.ArrowUp);
        Assert.True(control.DropPaths(["/tmp/my file.txt"], isWindows: false));
        PumpUntil(platform, host, () => pty.Written.Contains("'/tmp/my file.txt'"));
        Assert.Contains("\u001b[A", pty.Written);

        // CJK IME composition & commit via DrawingSurface.TextInputClient (zero VDOM rebuild!)
        var surfaceEl = FindDrawingSurface(control);
        Assert.NotNull(surfaceEl);
        var ime = surfaceEl!.CustomTextInputClient;
        Assert.NotNull(ime);

        var paintsBeforeIme = control.PaintCount;
        ime!.SetComposition("nihao", new TextInputRange(0, 5));
        platform.RunFrame();
        host.RunFrame();
        Assert.True(control.PaintCount > paintsBeforeIme);
        Assert.Equal(buildsAfterStart, control.BuildCount);
        Assert.True(ime.GetCaretRect().Height > 0f);

        ime.Commit("你好世界");
        PumpUntil(platform, host, () => pty.Written.Contains("你好世界"));
        Assert.Equal(buildsAfterStart, control.BuildCount);

        // Capture real software-rendered bitmap snapshot to verify zero paint exceptions.
        using var snapshot = host.CaptureSnapshot();
        Assert.NotNull(snapshot);
        Assert.True(snapshot.Width > 0 && snapshot.Height > 0);

        await control.CloseAsync();
    }

    private static DrawingSurfaceElement? FindDrawingSurface(Component root)
    {
        foreach (var el in root.GetRootElements())
        {
            var found = Walk(el);
            if (found is not null) return found;
        }
        return null;
    }

    private static DrawingSurfaceElement? Walk(Element element)
    {
        if (element is DrawingSurfaceElement surface) return surface;
        foreach (var child in element.Children)
        {
            var found = Walk(child);
            if (found is not null) return found;
        }
        return null;
    }
}
