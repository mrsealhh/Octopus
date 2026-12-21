using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Protocol;

/// <summary>
/// The conversation inside a secure channel: method calls with answers, events, and the frames that carry terminal or
/// binary stream data (design/12-远程操作.md §6, design/remote/传输协议v2与多传输优化.md §3). Both sides use the same
/// class; which methods a side answers is what makes it a host or a device. Register the handlers, then call <see cref="Start"/>.
/// </summary>
public sealed class RemoteConnection : IAsyncDisposable
{
    private const int HighPriorityJsonMaxBytes = 4 * 1024;
    /// <summary>Maximum time a single frame send may block on a stalled/zombie socket before the connection is declared dead.</summary>
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(15);
    /// <summary>Default idle interval before sending an application-layer <see cref="FrameType.Ping"/>.</summary>
    public static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(15);
    /// <summary>Default maximum silence from the peer before declaring the connection dead.</summary>
    public static readonly TimeSpan DefaultReceiveIdleTimeout = TimeSpan.FromSeconds(40);
    private delegate Task<byte[]> RequestHandler(JsonElement parameters, CancellationToken cancellationToken);

    private SecureChannel _channel;
    private CancellationTokenSource _channelReceiveCts = new();
    private readonly Lock _transportGate = new();
    private TaskCompletionSource? _pendingMigration;
    private bool _receiveEnded;
    private readonly PrioritySendGate _sendGate = new();
    private readonly ConcurrentDictionary<string, RequestHandler> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Action<JsonElement>> _notifications = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<OwnedJsonDocument>> _pending = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<TimeSpan>> _pings = new();
    private readonly ConcurrentDictionary<uint, StreamCompressionTracker> _streamCompression = new();
    private readonly CancellationTokenSource _closed = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _nextId;
    private int _started;
    private volatile FrameCompressionKind _compression = FrameCompressionKind.None;
    private volatile int _compressThreshold = FrameCodec.DefaultThreshold;
    private volatile int _negotiatedVersion = RemoteProtocol.Version;
    private volatile int _maxChunkBytes = RemoteMethods.StreamChunkBytes;
    private volatile int _maxPayloadBytes = SecureChannel.MaxMessageLength;
    private long _lastRttTicks;
    private long _lastReceivedTick = Environment.TickCount64;
    private long _sendStartedTick;
    private int _pingInFlight;
    private int _migrationCount;

    public RemoteConnection(SecureChannel channel) => _channel = channel;

    /// <summary>
    /// How long the connection may remain silent before sending a <see cref="FrameType.Ping"/> keepalive.
    /// Set to <see cref="Timeout.InfiniteTimeSpan"/> or <see cref="TimeSpan.Zero"/> to disable the background watchdog.
    /// </summary>
    public TimeSpan HeartbeatInterval { get; set; } = DefaultHeartbeatInterval;

    /// <summary>
    /// Maximum time with zero incoming frames from the peer before the watchdog tears down the connection.
    /// Only active when <see cref="HeartbeatInterval"/> is positive and <see cref="ReceiveIdleTimeout"/> &gt; <see cref="HeartbeatInterval"/>.
    /// </summary>
    public TimeSpan ReceiveIdleTimeout { get; set; } = DefaultReceiveIdleTimeout;

    /// <summary>The device at the other end.</summary>
    public DevicePublicKey Peer => Volatile.Read(ref _channel).Peer;
    public DeviceDescription PeerDescription => Volatile.Read(ref _channel).PeerDescription;
    public bool HasPendingRequests => !_pending.IsEmpty;

    /// <summary>The negotiated protocol version after <see cref="RemoteHello"/> (1 for legacy peers, 2 for v2 peers).</summary>
    public int NegotiatedVersion => _negotiatedVersion;
    /// <summary>The active frame payload compression algorithm negotiated with the peer.</summary>
    public FrameCompressionKind Compression => _compression;
    /// <summary>The negotiated chunk size in bytes for snapshots and binary streams.</summary>
    public int MaxChunkBytes => _maxChunkBytes;
    /// <summary>The largest payload the peer accepts once decompressed (<see cref="TransportNegotiation.MaxPayloadBytes"/>).</summary>
    public int MaxPayloadBytes => _maxPayloadBytes;
    /// <summary>The most recently measured round-trip time from <see cref="PingAsync"/>, or null before the first pong.</summary>
    public TimeSpan? LastRtt => Interlocked.Read(ref _lastRttTicks) is > 0 and var ticks ? TimeSpan.FromTicks(ticks) : null;
    /// <summary>How many times this connection has migrated to a new underlying <see cref="SecureChannel"/>.</summary>
    public int MigrationCount => Volatile.Read(ref _migrationCount);
    /// <summary>Raised when the underlying transport channel is seamlessly replaced via <see cref="MigrateTransportAsync"/>.</summary>
    public event Action? TransportMigrated;

    /// <summary>A terminal or binary stream data frame arrived. Called on the receiving thread, in order: copy and return.</summary>
    public Action<FrameHeader, ReadOnlyMemory<byte>>? DataReceived { get; set; }

    /// <summary>Optional pre-dispatch RPC authorizer invoked before every incoming request (used by Team Mode ACL).</summary>
    public Func<string, RemoteException?>? RequestAuthorizer { get; set; }

    /// <summary>Completes when the connection has ended, for whatever reason.</summary>
    public Task Completion => _completion.Task;

    /// <summary>Applies the protocol v2 parameters negotiated during <c>hello</c>.</summary>
    public void ConfigureNegotiatedProtocol(int version, FrameCompressionKind compression, int compressThreshold = FrameCodec.DefaultThreshold,
        int maxChunkBytes = RemoteMethods.StreamChunkBytes, int? maxPayloadBytes = null)
    {
        _negotiatedVersion = Math.Max(RemoteProtocol.Version, version);
        _compression = compression;
        _compressThreshold = Math.Max(64, compressThreshold);
        _maxChunkBytes = Math.Clamp(maxChunkBytes, 4 * 1024, 256 * 1024);
        _maxPayloadBytes = Math.Clamp(maxPayloadBytes ?? SecureChannel.MaxMessageLength, SecureChannel.MaxMessageLength, FrameCodec.MaxDecompressedLength);
    }

    /// <summary>Answers calls of <paramref name="method"/>. An exception from the handler goes back as an error; a <see cref="RemoteException"/> with its own code.</summary>
    public void Handle<TParams, TResult>(string method, JsonTypeInfo<TParams> parameters, JsonTypeInfo<TResult> result,
        Func<TParams, CancellationToken, Task<TResult>> handler)
    {
        _requests[method] = (json, cancellationToken) =>
        {
            if (json.ValueKind == JsonValueKind.Undefined) throw new RemoteException(RemoteProtocol.InvalidParams, "Parameters are missing.");
            TParams? value;
            try { value = json.Deserialize(parameters); }
            catch (JsonException e) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
            if (value is null) throw new RemoteException(RemoteProtocol.InvalidParams, "Parameters are missing.");
            return InvokeAsync(value, cancellationToken);

            async Task<byte[]> InvokeAsync(TParams parsed, CancellationToken ct) =>
                JsonSerializer.SerializeToUtf8Bytes(await handler(parsed, ct).ConfigureAwait(false), result);
        };
    }

    /// <summary>Listens to the event <paramref name="method"/>. Called on the receiving thread, in order.</summary>
    public void On<TParams>(string method, JsonTypeInfo<TParams> parameters, Action<TParams> handler)
    {
        _notifications[method] = json =>
        {
            if (json.Deserialize(parameters) is { } value) handler(value);
        };
    }

    /// <summary>Begins receiving. Everything registered before this is in place for the first message.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            Volatile.Write(ref _lastReceivedTick, Environment.TickCount64);
            _ = Task.Run(ReceiveLoopAsync);
            if (HeartbeatInterval > TimeSpan.Zero && HeartbeatInterval != Timeout.InfiniteTimeSpan)
            {
                _ = Task.Run(HeartbeatLoopAsync);
            }
        }
    }

    /// <summary>
    /// Calls a method on the other side and waits for its answer. Throws <see cref="RemoteException"/> for an error answer
    /// (<see cref="RemoteProtocol.MessageTooLarge"/> when the request or its answer does not fit in a frame) and
    /// <see cref="IOException"/> when the connection ends first.
    /// </summary>
    public async Task<TResult> RequestAsync<TParams, TResult>(string method, TParams parameters, JsonTypeInfo<TParams> parametersType,
        JsonTypeInfo<TResult> resultType, CancellationToken cancellationToken = default)
    {
        var id = Interlocked.Increment(ref _nextId);
        var answer = new TaskCompletionSource<OwnedJsonDocument>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        using var registration = cancellationToken.UnsafeRegister(static (state, token) =>
            ((TaskCompletionSource<OwnedJsonDocument>)state!).TrySetCanceled(token), answer);
        OwnedJsonDocument? responseDoc = null;
        try
        {
            if (cancellationToken.CanBeCanceled)
            {
                await AwaitSendCancelableAsync(SendJsonAsync(FrameType.Request, WriteRequest, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SendJsonAsync(FrameType.Request, WriteRequest, cancellationToken).ConfigureAwait(false);
            }

            if (_closed.IsCancellationRequested) throw new IOException("The connection ended.");
            responseDoc = await answer.Task.ConfigureAwait(false);
            var resultElement = responseDoc.Value.Document.RootElement.GetProperty("result");
            return resultElement.Deserialize(resultType) ?? throw new RemoteException(RemoteProtocol.InternalError, "The answer is empty.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
            if (responseDoc is { } owned)
            {
                owned.Dispose();
            }
            else if (!answer.TrySetCanceled() && answer.Task.IsCompletedSuccessfully)
            {
                answer.Task.Result.Dispose();
            }
        }

        void WriteRequest(Utf8JsonWriter writer)
        {
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            JsonSerializer.Serialize(writer, parameters, parametersType);
        }
    }

    private static async Task AwaitSendCancelableAsync(ValueTask sendValueTask, CancellationToken cancellationToken)
    {
        var sendTask = sendValueTask.AsTask();
        try
        {
            await sendTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = sendTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw;
        }
    }

    /// <summary>Sends an event: nothing comes back.</summary>
    public ValueTask NotifyAsync<TParams>(string method, TParams parameters, JsonTypeInfo<TParams> parametersType, CancellationToken cancellationToken = default) =>
        SendJsonAsync(FrameType.Notification, writer =>
        {
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            JsonSerializer.Serialize(writer, parameters, parametersType);
        }, cancellationToken);

    /// <summary>Sends a terminal or stream data frame on a channel.</summary>
    public ValueTask SendDataAsync(FrameType type, uint channel, ReadOnlySpan<byte> payload, CancellationToken cancellationToken = default) =>
        SendFrameAsync(new FrameHeader(type, DefaultFlags(type), channel), payload.ToArray(), cancellationToken);

    /// <summary>Sends a terminal or stream data frame on a channel (async-friendly overload avoiding temporary array copies at call sites).</summary>
    public ValueTask SendDataAsync(FrameType type, uint channel, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
        SendFrameAsync(new FrameHeader(type, DefaultFlags(type), channel), payload, cancellationToken);

    /// <summary>
    /// Sends a high-priority droppable <see cref="FrameType.Ping"/> frame and awaits the peer's <see cref="FrameType.Pong"/>,
    /// updating <see cref="LastRtt"/> and returning the measured round-trip time.
    /// </summary>
    public async Task<TimeSpan> PingAsync(CancellationToken cancellationToken = default)
    {
        var stamp = Stopwatch.GetTimestamp();
        var waiter = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        while (!_pings.TryAdd(stamp, waiter))
        {
            stamp++;
        }
        try
        {
            var payload = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(payload, stamp);
            var header = new FrameHeader(FrameType.Ping, FrameFlags.Droppable | FrameFlags.HighPriority, 0);
            await SendFrameAsync(header, payload, cancellationToken).ConfigureAwait(false);
            if (_closed.IsCancellationRequested) throw new IOException("The connection ended.");
            return await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pings.TryRemove(stamp, out _);
        }
    }

    /// <summary>
    /// Opens a replacement channel while the current transport is still live. If the peer switches first and
    /// closes the current transport, the receive loop waits for this handshake before ending the connection.
    /// </summary>
    public async Task MigrateAfterHandshakeAsync(Func<CancellationToken, Task<SecureChannel>> handshake, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handshake);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _closed.Token);
        var migration = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_transportGate)
        {
            if (_receiveEnded) throw new IOException("The connection is closed.");
            if (_pendingMigration is not null) throw new InvalidOperationException("A transport migration is already in progress.");
            _pendingMigration = migration;
        }

        try
        {
            var newChannel = await handshake(deadline.Token).ConfigureAwait(false);
            await MigrateTransportAsync(newChannel, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_transportGate) _pendingMigration = null;
            migration.SetResult();
        }
    }

    /// <summary>
    /// Seamlessly migrates this connection to <paramref name="newChannel"/> (e.g. upgrading from a relay tunnel to a
    /// direct QUIC or WebRTC P2P transport) without dropping pending requests or attached terminal/conversation channels.
    /// Both ends must have authenticated the same <see cref="Peer"/> device key.
    /// </summary>
    public async Task MigrateTransportAsync(SecureChannel newChannel, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(newChannel);
        SecureChannel oldChannel;
        CancellationTokenSource oldCts;
        try
        {
            if (!newChannel.Peer.Equals(Peer))
            {
                throw new HandshakeException(HandshakeFailure.WrongPeer, "Cannot migrate to a channel authenticated with a different device key.");
            }

            await _sendGate.WaitAsync(highPriority: true, cancellationToken).ConfigureAwait(false);
            try
            {
                lock (_transportGate)
                {
                    if (_receiveEnded) throw new IOException("The connection is closed.");
                    oldChannel = _channel;
                    oldCts = _channelReceiveCts;
                    _channelReceiveCts = new CancellationTokenSource();
                    Volatile.Write(ref _channel, newChannel);
                    Interlocked.Increment(ref _migrationCount);
                }
            }
            finally
            {
                _sendGate.Release();
            }
        }
        catch
        {
            await newChannel.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        try
        {
            await oldCts.CancelAsync().ConfigureAwait(false);
        }
        finally
        {
            oldCts.Dispose();
        }
        _ = Task.Run(async () =>
        {
            try { await oldChannel.DisposeAsync().ConfigureAwait(false); }
            catch { }
        });
        TransportMigrated?.Invoke();
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var channel = EndReceiving();
        try { await _closed.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        CancelActiveSend();
        try { await _channelReceiveCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
        // Unblock pending requests and completion listeners immediately before waiting on network close handshake.
        Finish(new IOException("The connection was closed."));
        await channel.DisposeAsync().ConfigureAwait(false);
        DisposeSendCts();
        try { _channelReceiveCts.Dispose(); } catch (ObjectDisposedException) { }
        try { _closed.Dispose(); } catch (ObjectDisposedException) { }
    }

    private static FrameFlags DefaultFlags(FrameType type) =>
        type is FrameType.Input or FrameType.Ack or FrameType.StreamWindow ? FrameFlags.HighPriority
        : type is FrameType.Ping or FrameType.Pong ? FrameFlags.Droppable | FrameFlags.HighPriority
        : FrameFlags.None;

    private readonly Lock _sendCtsGate = new();
    private CancellationTokenSource? _reusableSendCts;
    private bool _sendCtsDisposed;

    private async ValueTask SendJsonAsync(FrameType type, Action<Utf8JsonWriter> write, CancellationToken cancellationToken)
    {
        using var buffer = new PooledBufferWriter(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        var written = buffer.WrittenMemory;
        var flags = written.Length <= HighPriorityJsonMaxBytes ? FrameFlags.HighPriority : FrameFlags.None;
        await SendFrameAsync(new FrameHeader(type, flags, 0), written, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask SendFrameAsync(FrameHeader header, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var compression = _compression;
        var threshold = _compressThreshold;
        StreamCompressionTracker? streamTracker = null;
        var trackCompressionOutcome = false;

        if (header.Type == FrameType.StreamEnd)
        {
            _streamCompression.TryRemove(header.Channel, out _);
        }
        else if (header.Type == FrameType.StreamData
            && compression != FrameCompressionKind.None
            && payload.Length >= Math.Max(64, threshold)
            && FrameHeader.Length + payload.Length <= SecureChannel.MaxMessageLength)
        {
            streamTracker = _streamCompression.GetOrAdd(header.Channel, static _ => new StreamCompressionTracker());
            if (!streamTracker.ShouldCompress())
            {
                compression = FrameCompressionKind.None;
            }
            else
            {
                trackCompressionOutcome = true;
            }
        }

        // Pack and compress before acquiring _sendGate so CPU compression never stalls high-priority frames behind bulk traffic.
        // Reserve 4B prefix headroom (FramedStreamTransport) and 16B suffix tailroom (AES-GCM tag) for single-buffer in-place encryption.
        const int prefixHeadroom = FramedStreamTransport.FrameHeaderBytes;
        if (!FrameCodec.TryPackPooledWithEnvelope(
            header,
            payload.Span,
            compression,
            threshold,
            _maxPayloadBytes,
            prefixHeadroom,
            CryptoPrimitives.TagLength,
            out var buffer,
            out var length,
            out var wasCompressed))
        {
            throw new RemoteException(RemoteProtocol.MessageTooLarge,
                $"A message of {payload.Length:N0} bytes is too large for the remote link (at most {_maxPayloadBytes:N0} bytes, compressed into {SecureChannel.MaxMessageLength:N0}).");
        }
        if (trackCompressionOutcome)
        {
            streamTracker!.RecordOutcome(wasCompressed);
        }
        try
        {
            await _sendGate.WaitAsync(header.IsHighPriority, cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Never pass a caller's CancellationToken into SecureChannel.SendInPlaceAsync: once AES-GCM Seal()
                // increments the outgoing record counter, cancelling mid-write would desynchronize both sides' nonces.
                CancellationToken sendToken;
                lock (_sendCtsGate)
                {
                    if (_sendCtsDisposed || _closed.IsCancellationRequested)
                    {
                        throw new IOException("The connection was closed.");
                    }
                    if (_reusableSendCts is null || _reusableSendCts.IsCancellationRequested)
                    {
                        _reusableSendCts?.Dispose();
                        _reusableSendCts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                    }
                    sendToken = _reusableSendCts.Token;
                }
                var startedTick = Environment.TickCount64;
                Volatile.Write(ref _sendStartedTick, startedTick == 0 ? 1 : startedTick);
                try
                {
                    await Volatile.Read(ref _channel).SendInPlaceAsync(buffer, prefixHeadroom, length, sendToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_closed.IsCancellationRequested)
                {
                    // Stalled/half-open socket (e.g. after mobile backgrounding): tear down the dead connection so callers reconnect.
                    _ = Task.Run(() => DisposeAsync().AsTask());
                    throw new IOException("The connection timed out while sending.");
                }
                finally
                {
                    Volatile.Write(ref _sendStartedTick, 0);
                }
            }
            finally
            {
                _sendGate.Release();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void CancelActiveSend()
    {
        CancellationTokenSource? cts;
        lock (_sendCtsGate)
        {
            if (_sendCtsDisposed) return;
            cts = _reusableSendCts;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private void DisposeSendCts()
    {
        CancellationTokenSource? cts;
        lock (_sendCtsGate)
        {
            _sendCtsDisposed = true;
            cts = _reusableSendCts;
            _reusableSendCts = null;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            try { cts.Dispose(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task ReceiveLoopAsync()
    {
        Exception end = new IOException("The other side closed the connection.");
        CancellationTokenSource? linked = null;
        CancellationTokenSource? linkedForCts = null;
        try
        {
            while (!_closed.IsCancellationRequested)
            {
                SecureChannel currentChannel;
                lock (_transportGate)
                {
                    currentChannel = _channel;
                    if (!ReferenceEquals(_channelReceiveCts, linkedForCts) || linked is null)
                    {
                        linked?.Dispose();
                        linkedForCts = _channelReceiveCts;
                        linked = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token, linkedForCts.Token);
                    }
                }
                RentedBuffer message;
                try
                {
                    message = await currentChannel.ReceivePooledAsync(linked.Token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    if (await WaitForReplacementAsync(currentChannel).ConfigureAwait(false)) continue;
                    end = e is OperationCanceledException ? new IOException("The connection was closed.") : e;
                    break;
                }

                if (!message.HasValue)
                {
                    if (await WaitForReplacementAsync(currentChannel).ConfigureAwait(false)) continue;
                    break;
                }

                var frameBuffer = message;
                try
                {
                    Volatile.Write(ref _lastReceivedTick, Environment.TickCount64);
                    if (!FrameHeader.TryRead(frameBuffer.Span, out var header)) throw new IOException("A frame is too short.");
                    ReadOnlyMemory<byte> payload;
                    if (header.Flags.HasFlag(FrameFlags.Compressed))
                    {
                        var decompressed = FrameCodec.DecompressPooled(frameBuffer.Span[FrameHeader.Length..]);
                        // Immediately return the incoming ciphertext buffer once decompressed.
                        frameBuffer.Dispose();
                        frameBuffer = decompressed;
                        payload = frameBuffer.Memory;
                    }
                    else
                    {
                        payload = frameBuffer.Memory[FrameHeader.Length..];
                    }

                    switch (header.Type)
                    {
                        case FrameType.Request:
                            DispatchRequest(payload, ref frameBuffer);
                            break;
                        case FrameType.Response:
                            CompleteResponse(payload, ref frameBuffer);
                            break;
                        case FrameType.Notification:
                            DispatchNotification(payload);
                            break;
                        case FrameType.Ping:
                            if (payload.Length >= 8)
                            {
                                var echo = payload.Slice(0, 8).ToArray();
                                _ = SendFrameAsync(new FrameHeader(FrameType.Pong, FrameFlags.Droppable | FrameFlags.HighPriority, 0), echo, _closed.Token).AsTask();
                            }
                            break;
                        case FrameType.Pong:
                            if (payload.Length >= 8)
                            {
                                var sentStamp = BinaryPrimitives.ReadInt64LittleEndian(payload.Span);
                                if (_pings.TryRemove(sentStamp, out var waiter))
                                {
                                    var rtt = Stopwatch.GetElapsedTime(sentStamp);
                                    Interlocked.Exchange(ref _lastRttTicks, Math.Max(1, rtt.Ticks));
                                    waiter.TrySetResult(rtt);
                                }
                            }
                            break;
                        case FrameType.Output or FrameType.Record or FrameType.Input or FrameType.Ack or FrameType.Snapshot
                            or FrameType.StreamData or FrameType.StreamEnd or FrameType.StreamWindow:
                            DataReceived?.Invoke(header, payload);
                            break;
                        default:
                            // A newer peer may send what this one does not know; only what it marked as optional may be skipped.
                            if (!header.Flags.HasFlag(FrameFlags.Droppable)) throw new IOException($"Unknown frame type 0x{(byte)header.Type:X2}.");
                            break;
                    }
                }
                finally
                {
                    frameBuffer.Dispose();
                }
            }
        }
        catch (Exception e)
        {
            end = e is OperationCanceledException ? new IOException("The connection was closed.") : e;
        }
        finally
        {
            linked?.Dispose();
        }
        try { await EndReceiving().DisposeAsync().ConfigureAwait(false); }
        catch { }
        Finish(end);
    }

    private async Task HeartbeatLoopAsync()
    {
        var interval = HeartbeatInterval;
        var idleTimeout = ReceiveIdleTimeout;
        if (interval <= TimeSpan.Zero || interval == Timeout.InfiniteTimeSpan) return;

        // Tick frequently enough to catch stalled sends promptly without per-frame TimerQueue churn.
        var tickPeriod = interval > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : interval;
        using var timer = new PeriodicTimer(tickPeriod);
        try
        {
            while (await timer.WaitForNextTickAsync(_closed.Token).ConfigureAwait(false))
            {
                var now = Environment.TickCount64;
                var sendStarted = Volatile.Read(ref _sendStartedTick);
                if (sendStarted != 0 && now - sendStarted >= (long)SendTimeout.TotalMilliseconds)
                {
                    CancelActiveSend();
                    await DisposeAsync().ConfigureAwait(false);
                    return;
                }

                var silentMs = now - Volatile.Read(ref _lastReceivedTick);
                if (idleTimeout > interval && silentMs >= idleTimeout.TotalMilliseconds)
                {
                    await DisposeAsync().ConfigureAwait(false);
                    return;
                }

                if (sendStarted == 0
                    && silentMs >= interval.TotalMilliseconds * 0.75
                    && Interlocked.Exchange(ref _pingInFlight, 1) == 0)
                {
                    _ = SendKeepalivePingAsync();
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or RemoteException)
        {
            // Connection closed or send timed out (SendFrameAsync already initiates disposal on timeout).
        }
    }

    private async Task SendKeepalivePingAsync()
    {
        try
        {
            var payload = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(payload, Stopwatch.GetTimestamp());
            var header = new FrameHeader(FrameType.Ping, FrameFlags.Droppable | FrameFlags.HighPriority, 0);
            await SendFrameAsync(header, payload, _closed.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or RemoteException)
        {
        }
        finally
        {
            Volatile.Write(ref _pingInFlight, 0);
        }
    }

    private async Task<bool> WaitForReplacementAsync(SecureChannel previous)
    {
        while (true)
        {
            Task migration;
            lock (_transportGate)
            {
                if (_receiveEnded) return false;
                if (!ReferenceEquals(previous, _channel)) return true;
                if (_pendingMigration is null)
                {
                    _receiveEnded = true;
                    return false;
                }
                migration = _pendingMigration.Task;
            }
            await migration.WaitAsync(_closed.Token).ConfigureAwait(false);
        }
    }

    private SecureChannel EndReceiving()
    {
        lock (_transportGate)
        {
            _receiveEnded = true;
            return _channel;
        }
    }

    private void DispatchRequest(ReadOnlyMemory<byte> payload, ref RentedBuffer frameBuffer)
    {
        var document = JsonDocument.Parse(payload);
        var transferred = false;
        try
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new JsonException("A message is not an object.");
            if (!root.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var id)) return;
            var method = root.TryGetProperty("method", out var name) ? name.GetString() ?? "" : "";
            var parameters = root.TryGetProperty("params", out var p) ? p : default;
            var owned = new OwnedJsonDocument(document, frameBuffer);
            frameBuffer = default;
            transferred = true;
            _ = AnswerAsync(id, method, parameters, owned);
        }
        finally
        {
            if (!transferred) document.Dispose();
        }
    }

    private void DispatchNotification(ReadOnlyMemory<byte> payload)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("A message is not an object.");
        if (root.TryGetProperty("method", out var name)
            && _notifications.TryGetValue(name.GetString() ?? "", out var listener)
            && root.TryGetProperty("params", out var noteParams))
        {
            listener(noteParams);
        }
    }

    private void CompleteResponse(ReadOnlyMemory<byte> payload, ref RentedBuffer frameBuffer)
    {
        var document = JsonDocument.Parse(payload);
        var transferred = false;
        try
        {
            var response = document.RootElement;
            if (response.ValueKind != JsonValueKind.Object) throw new JsonException("A message is not an object.");
            if (!response.TryGetProperty("id", out var idElement) || !idElement.TryGetInt64(out var id) || !_pending.TryGetValue(id, out var answer)) return;
            if (response.TryGetProperty("error", out var error))
            {
                var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var number) ? number : RemoteProtocol.InternalError;
                answer.TrySetException(new RemoteException(code, error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : ""));
            }
            else if (response.TryGetProperty("result", out _))
            {
                var owned = new OwnedJsonDocument(document, frameBuffer);
                if (answer.TrySetResult(owned))
                {
                    frameBuffer = default;
                    transferred = true;
                }
            }
        }
        finally
        {
            if (!transferred) document.Dispose();
        }
    }

    private async Task AnswerAsync(long id, string method, JsonElement parameters, OwnedJsonDocument document)
    {
        byte[]? result = null;
        (int Code, string Message)? error = null;
        try
        {
            Task<byte[]> execution;
            try
            {
                if (RequestAuthorizer is { } authorizer && authorizer(method) is { } denied) throw denied;
                if (!_requests.TryGetValue(method, out var handler)) throw new RemoteException(RemoteProtocol.MethodNotFound, $"Unknown method '{method}'.");
                execution = handler(parameters, _closed.Token);
            }
            finally
            {
                document.Dispose();
            }
            result = await execution.ConfigureAwait(false);
        }
        catch (RemoteException e) { error = (e.Code, e.Message); }
        catch (OperationCanceledException) { return; }
        catch (Exception e) { error = (RemoteProtocol.InternalError, e.Message); }
        try
        {
            try
            {
                await SendAnswerAsync(id, result, error).ConfigureAwait(false);
            }
            catch (RemoteException e) when (e.Code == RemoteProtocol.MessageTooLarge && error is null)
            {
                // The answer does not fit in a frame: say so, or the caller would wait for it forever.
                await SendAnswerAsync(id, null, (RemoteProtocol.MessageTooLarge,
                    $"The answer to '{method}' is {result!.Length:N0} bytes, too large for the remote link.")).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or RemoteException) { }
    }

    private readonly struct OwnedJsonDocument(JsonDocument document, RentedBuffer buffer) : IDisposable
    {
        public JsonDocument Document => document;

        public void Dispose()
        {
            document.Dispose();
            buffer.Dispose();
        }
    }

    private ValueTask SendAnswerAsync(long id, byte[]? result, (int Code, string Message)? error) =>
        SendJsonAsync(FrameType.Response, writer =>
        {
            writer.WriteNumber("id", id);
            if (error is { } failure)
            {
                writer.WriteStartObject("error");
                writer.WriteNumber("code", failure.Code);
                writer.WriteString("message", failure.Message);
                writer.WriteEndObject();
            }
            else
            {
                writer.WritePropertyName("result");
                writer.WriteRawValue(result!, skipInputValidation: true);
            }
        }, _closed.Token);

    private void Finish(Exception reason)
    {
        try { _closed.Cancel(); } catch (ObjectDisposedException) { }
        foreach (var answer in _pending.Values) answer.TrySetException(new IOException("The connection ended before the answer arrived.", reason));
        foreach (var ping in _pings.Values) ping.TrySetException(new IOException("The connection ended before the pong arrived.", reason));
        _requests.Clear();
        _notifications.Clear();
        _streamCompression.Clear();
        DataReceived = null;
        RequestAuthorizer = null;
        TransportMigrated = null;
        _completion.TrySetResult();
    }

    /// <summary>
    /// Serializes outgoing frames while letting high-priority frames (keystrokes, ACKs, Ping/Pong, small control RPCs)
    /// jump ahead of waiting bulk data frames when the wire is busy. When uncontended, acquires synchronously with zero allocation.
    /// </summary>
    private sealed class PrioritySendGate
    {
        private readonly Lock _lock = new();
        private readonly Queue<Waiter> _high = new();
        private readonly Queue<Waiter> _normal = new();
        private bool _busy;

        private sealed class Waiter : TaskCompletionSource
        {
            public CancellationTokenRegistration Registration;
            public Waiter() : base(TaskCreationOptions.RunContinuationsAsynchronously) { }
        }

        public ValueTask WaitAsync(bool highPriority, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled(cancellationToken);
            lock (_lock)
            {
                if (!_busy)
                {
                    _busy = true;
                    return ValueTask.CompletedTask;
                }
                var waiter = new Waiter();
                (highPriority ? _high : _normal).Enqueue(waiter);
                if (cancellationToken.CanBeCanceled)
                {
                    waiter.Registration = cancellationToken.Register(static state =>
                    {
                        var (gate, w, ct) = ((PrioritySendGate, Waiter, CancellationToken))state!;
                        lock (gate._lock)
                        {
                            w.TrySetCanceled(ct);
                        }
                    }, (this, waiter, cancellationToken));
                }
                return new ValueTask(waiter.Task);
            }
        }

        public void Release()
        {
            while (true)
            {
                Waiter? next = null;
                lock (_lock)
                {
                    if (_high.Count > 0)
                    {
                        next = _high.Dequeue();
                    }
                    else if (_normal.Count > 0)
                    {
                        next = _normal.Dequeue();
                    }
                    else
                    {
                        _busy = false;
                        return;
                    }
                }
                next.Registration.Dispose();
                if (next.TrySetResult()) return;
            }
        }
    }

    /// <summary>
    /// Tracks per-channel compressibility of <see cref="FrameType.StreamData"/> chunks: after 2 consecutive chunks fail
    /// to shrink, skips compression for the next 16 chunks before probing again (avoids wasting CPU on PNG/ZIP/video).
    /// </summary>
    private sealed class StreamCompressionTracker
    {
        private const int IncompressibleThreshold = 2;
        private const int SkipChunks = 16;

        private readonly Lock _gate = new();
        private int _consecutiveIncompressible;
        private int _skipRemaining;

        public bool ShouldCompress()
        {
            lock (_gate)
            {
                if (_skipRemaining > 0)
                {
                    _skipRemaining--;
                    return false;
                }
                return true;
            }
        }

        public void RecordOutcome(bool compressed)
        {
            lock (_gate)
            {
                if (compressed)
                {
                    _consecutiveIncompressible = 0;
                    _skipRemaining = 0;
                }
                else
                {
                    _consecutiveIncompressible++;
                    if (_consecutiveIncompressible >= IncompressibleThreshold)
                    {
                        _skipRemaining = SkipChunks;
                        _consecutiveIncompressible = 0;
                    }
                }
            }
        }
    }

    /// <summary>An <see cref="IBufferWriter{T}"/> backed by <see cref="ArrayPool{T}.Shared"/> for allocation-free JSON writing.</summary>
    private sealed class PooledBufferWriter(int initialCapacity) : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        private int _index;

        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, _index);

        public void Advance(int count) => _index += count;

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsMemory(_index);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            return _buffer.AsSpan(_index);
        }

        private void EnsureCapacity(int sizeHint)
        {
            var needed = Math.Max(sizeHint, 256);
            if (_buffer.Length - _index >= needed) return;
            var next = ArrayPool<byte>.Shared.Rent(Math.Max(_buffer.Length * 2, _index + needed));
            _buffer.AsSpan(0, _index).CopyTo(next);
            ArrayPool<byte>.Shared.Return(_buffer);
            _buffer = next;
        }

        public void Dispose()
        {
            var buf = _buffer;
            _buffer = [];
            if (buf.Length > 0) ArrayPool<byte>.Shared.Return(buf);
        }
    }
}

/// <summary>The first exchange on a connection: both sides say what they speak and can do.</summary>
public static class RemoteHello
{
    /// <summary>
    /// Host side: answers <c>hello</c> with <paramref name="own"/>, negotiating the highest common protocol version in
    /// <c>[MinProtocol..MaxProtocol]</c> and configuring frame compression when both sides speak v2; refuses a device
    /// with a non-overlapping version range.
    /// </summary>
    public static void Answer(RemoteConnection connection, HelloMessage own, Action<HelloMessage>? received = null) =>
        connection.Handle(RemoteProtocol.Hello, RemoteJsonContext.Default.HelloMessage, RemoteJsonContext.Default.HelloMessage, (theirs, _) =>
        {
            var (ownMin, ownMax) = VersionRange(own);
            var (theirMin, theirMax) = VersionRange(theirs);
            if (theirMax < ownMin || theirMin > ownMax)
            {
                throw new RemoteException(RemoteProtocol.VersionMismatch, theirMax < ownMin
                    ? $"The device speaks protocol {theirMax}, the host {ownMin}: update Octopus on the device."
                    : $"The device speaks protocol {theirMin}, the host {ownMax}: update Octopus on the host.");
            }

            var negotiated = Math.Min(ownMax, theirMax);
            TransportNegotiation? negotiatedTransport = null;
            if (negotiated >= 2 && (own.Transport is not null || theirs.Transport is not null))
            {
                var chosenCompression = NegotiateCompression(own.Transport?.Compression, theirs.Transport?.Compression);
                var threshold = Math.Max(own.Transport?.CompressThreshold ?? FrameCodec.DefaultThreshold, theirs.Transport?.CompressThreshold ?? FrameCodec.DefaultThreshold);
                var maxChunk = Math.Min(own.Transport?.MaxChunkBytes ?? RemoteMethods.StreamChunkBytes, theirs.Transport?.MaxChunkBytes ?? RemoteMethods.StreamChunkBytes);
                // Larger payloads only when both sides say they take them: an earlier build stops at one secure-channel message.
                int? maxPayload = own.Transport?.MaxPayloadBytes is { } ownPayload && theirs.Transport?.MaxPayloadBytes is { } theirPayload
                    ? Math.Min(ownPayload, theirPayload)
                    : null;
                negotiatedTransport = new TransportNegotiation
                {
                    FrameVersion = negotiated,
                    Compression = chosenCompression is not null ? [chosenCompression] : null,
                    CompressThreshold = threshold,
                    MaxChunkBytes = maxChunk,
                    Transports = own.Transport?.Transports,
                    MaxPayloadBytes = maxPayload,
                };
                connection.ConfigureNegotiatedProtocol(negotiated, FrameCodec.ParseKind(chosenCompression), threshold, maxChunk, maxPayload);
            }

            received?.Invoke(theirs);
            return Task.FromResult(new HelloMessage
            {
                Protocol = theirs.Protocol,
                MinProtocol = own.MinProtocol,
                MaxProtocol = own.MaxProtocol,
                AppVersion = own.AppVersion,
                Capabilities = own.Capabilities,
                TerminalBuild = own.TerminalBuild,
                Transport = negotiatedTransport,
                HostInfo = own.HostInfo,
            });
        });

    /// <summary>Device side: sends <paramref name="own"/>, applies any v2 transport negotiation from the host's answer, and returns the host's message.</summary>
    public static async Task<HelloMessage> SendAsync(RemoteConnection connection, HelloMessage own, CancellationToken cancellationToken = default)
    {
        var answer = await connection.RequestAsync(RemoteProtocol.Hello, own, RemoteJsonContext.Default.HelloMessage, RemoteJsonContext.Default.HelloMessage, cancellationToken).ConfigureAwait(false);
        if (answer.Transport is { FrameVersion: >= 2 } transport)
        {
            var chosen = transport.Compression?.FirstOrDefault();
            connection.ConfigureNegotiatedProtocol(
                transport.FrameVersion,
                FrameCodec.ParseKind(chosen),
                transport.CompressThreshold ?? FrameCodec.DefaultThreshold,
                transport.MaxChunkBytes ?? RemoteMethods.StreamChunkBytes,
                transport.MaxPayloadBytes);
        }
        return answer;
    }

    /// <summary>The features both sides have.</summary>
    public static IReadOnlySet<string> Shared(HelloMessage a, HelloMessage b) =>
        a.Capabilities.Intersect(b.Capabilities, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

    /// <summary>The highest protocol version both sides support, or 0 when their ranges do not overlap.</summary>
    public static int NegotiatedVersion(HelloMessage a, HelloMessage b)
    {
        var (aMin, aMax) = VersionRange(a);
        var (bMin, bMax) = VersionRange(b);
        return aMax < bMin || bMax < aMin ? 0 : Math.Min(aMax, bMax);
    }

    private static (int Min, int Max) VersionRange(HelloMessage message)
    {
        var min = message.MinProtocol ?? message.Protocol;
        var max = message.MaxProtocol ?? (message.Transport is { FrameVersion: > 1 } t && message.Protocol == RemoteProtocol.Version ? Math.Max(message.Protocol, t.FrameVersion) : message.Protocol);
        return (min, Math.Max(min, max));
    }

    private static string? NegotiateCompression(IReadOnlyList<string>? hostList, IReadOnlyList<string>? deviceList)
    {
        if (hostList is not { Count: > 0 } || deviceList is not { Count: > 0 }) return null;
        foreach (var preferred in hostList)
        {
            if (deviceList.Any(c => string.Equals(c, preferred, StringComparison.OrdinalIgnoreCase))
                && FrameCodec.ParseKind(preferred) != FrameCompressionKind.None)
            {
                return FrameCodec.NameOf(FrameCodec.ParseKind(preferred));
            }
        }
        return null;
    }
}
