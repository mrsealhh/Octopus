using System.Buffers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Octopus.Core.Terminals;
using Octopus.Sandbox.Serialization;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.OpenSandbox;

/// <summary>
/// <see cref="ITerminalConnection"/> backed by an OpenSandbox terminal WebSocket (<c>/v1/sandboxes/{id}/terminal</c>).
/// Sends JSON <c>{"type":"input","data":"..."}</c> and <c>{"type":"resize","cols":N,"rows":N}</c> frames.
/// </summary>
internal sealed class OpenSandboxPtyConnection : ITerminalConnection
{
    private static readonly byte[] CtrlC = [0x03];
    private readonly ClientWebSocket _socket;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly TaskCompletionSource<TerminalExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    public OpenSandboxPtyConnection(ClientWebSocket socket)
    {
        _socket = socket;
    }

    public int ProcessId => 0;

    public Task<TerminalExit> Exited => _exited.Task;

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (!cancellationToken.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                ValueWebSocketReceiveResult result;
                try
                {
                    result = await _socket.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (WebSocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (result.Count > 0)
                {
                    var chunk = new byte[result.Count];
                    Buffer.BlockCopy(buffer, 0, chunk, 0, result.Count);
                    yield return chunk;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            _exited.TrySetResult(new TerminalExit(0, null));
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || input.IsEmpty || _socket.State != WebSocketState.Open)
        {
            return;
        }

        var text = Encoding.UTF8.GetString(input.Span);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new OpenSandboxTerminalInputFrame { Type = "input", Data = text },
            SandboxJsonContext.Default.OpenSandboxTerminalInputFrame);
        await SendTextBytesAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight)
    {
        if (Volatile.Read(ref _disposed) != 0 || _socket.State != WebSocketState.Open)
        {
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new OpenSandboxTerminalResizeFrame { Type = "resize", Cols = Math.Max(1, columns), Rows = Math.Max(1, rows) },
            SandboxJsonContext.Default.OpenSandboxTerminalResizeFrame);
        await SendTextBytesAsync(bytes, CancellationToken.None).ConfigureAwait(false);
    }

    public ValueTask SignalAsync(TerminalSignal signal) => signal switch
    {
        TerminalSignal.Interrupt or TerminalSignal.Terminate => WriteAsync(CtrlC),
        _ => DisposeAsync(),
    };

    public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (_socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closed", cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            _socket.Dispose();
            _sendLock.Dispose();
            _exited.TrySetResult(new TerminalExit(0, null));
        }
    }

    private async ValueTask SendTextBytesAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) == 0 && _socket.State == WebSocketState.Open)
            {
                await _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (WebSocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _sendLock.Release();
        }
    }
}
