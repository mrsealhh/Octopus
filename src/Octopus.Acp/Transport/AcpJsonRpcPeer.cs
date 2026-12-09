using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Octopus.Acp.Transport;

/// <summary>Context passed to an incoming Agent → Client JSON-RPC request handler.</summary>
public sealed record AcpRequestContext(string RawId, CancellationToken CancellationToken);

/// <summary>Callbacks for an <see cref="AcpJsonRpcPeer"/>.</summary>
public sealed class AcpPeerHandlers
{
    public Func<string, JsonElement?, AcpRequestContext, Task<JsonNode?>>? OnRequest { get; init; }
    public Action<string, JsonElement?>? OnNotification { get; init; }
    /// <summary>Invoked on the read loop with the request method when its reply arrives, before the caller resumes.</summary>
    public Action<string>? OnResponse { get; init; }
    public Action<string>? OnOtherLine { get; init; }
    public Action<string>? OnDiagnostic { get; init; }
    /// <summary>Optional opt-in raw wire observer: (direction "-->" or "<--", jsonLine).</summary>
    public Action<string, string>? OnWireTrace { get; init; }
    public Action<Exception>? OnClose { get; init; }
    public Func<CancellationToken, Task<string?>>? DescribeEofCloseAsync { get; init; }
    public TimeSpan EofDescriptionTimeout { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// Bidirectional JSON-RPC 2.0 peer over pluggable <see cref="IAcpTransport"/> (NDJSON stdio, WebSocket, or Streamable HTTP).
/// Uses a single serialized <see cref="Channel{T}"/> writer so concurrent responses and requests never interleave,
/// supports request cancellation via <c>$/cancel_request</c>, and handles graceful shutdown with notification drain.
/// </summary>
public sealed class AcpJsonRpcPeer : IAsyncDisposable
{
    private const int DefaultMaxPendingRequests = 128;
    private const int DefaultMaxIncomingRequests = 64;

    private readonly record struct WriteEntry(string Line, Action? OnWritten);

    private readonly IAcpTransport _transport;
    private readonly AcpPeerHandlers _handlers;
    private readonly Channel<WriteEntry> _writeQueue = Channel.CreateUnbounded<WriteEntry>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly ConcurrentDictionary<string, PendingCall> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _orphanedReplies = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _incoming = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifecycle = new();
    private readonly object _startGate = new();
    private Task? _readTask;
    private Task? _writeTask;
    private bool _started;
    private long _nextId;
    private volatile Exception? _closedError;
    private volatile bool _drainingNotifications;
    private int _closed;
    private int _eofObserved;

    public AcpJsonRpcPeer(Stream input, Stream output, AcpPeerHandlers? handlers = null, int maxLineBytes = NdjsonLineFramer.DefaultMaxLineBytes)
        : this(new AcpStreamTransport(input, output, maxLineBytes), handlers)
    {
    }

    public AcpJsonRpcPeer(IAcpTransport transport, AcpPeerHandlers? handlers = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _handlers = handlers ?? new AcpPeerHandlers();
    }

    public void Start()
    {
        lock (_startGate)
        {
            if (_started || Volatile.Read(ref _closed) != 0) return;
            _started = true;
            _writeTask = Task.Run(WriteLoopAsync);
            _readTask = Task.Run(ReadLoopAsync);
        }
    }

    public bool IsClosed => _closedError is not null;
    public Exception? ClosedError => _closedError;
    internal bool HasObservedEof => Volatile.Read(ref _eofObserved) != 0;
    public bool HasIncomingRequests => !_incoming.IsEmpty;

    /// <summary>Sends a JSON-RPC request and waits for the matching result.</summary>
    public Task<JsonElement> RequestAsync(
        string method,
        JsonNode? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SendRequestCore(method, parameters, timeout, trackServerSettlement: false, cancellationToken, onWritten: null).Response;

    /// <summary>
    /// Sends a JSON-RPC request and returns both the caller-cancellable response task and a server-settlement task
    /// that completes only when the remote peer actually sends the matching JSON-RPC reply (or the transport closes).
    /// </summary>
    public (Task<JsonElement> Response, Task ServerSettled) SendRequestWithSettlement(
        string method,
        JsonNode? parameters = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        Action? onWritten = null) =>
        SendRequestCore(method, parameters, timeout, trackServerSettlement: true, cancellationToken, onWritten);

    private (Task<JsonElement> Response, Task ServerSettled) SendRequestCore(
        string method,
        JsonNode? parameters,
        TimeSpan? timeout,
        bool trackServerSettlement,
        CancellationToken cancellationToken,
        Action? onWritten)
    {
        if (_closedError is { } closed)
        {
            return (Task.FromException<JsonElement>(closed), Task.CompletedTask);
        }
        Start();
        if (cancellationToken.IsCancellationRequested)
        {
            return (Task.FromCanceled<JsonElement>(cancellationToken), Task.CompletedTask);
        }
        if (_pending.Count >= DefaultMaxPendingRequests)
        {
            return (Task.FromException<JsonElement>(new AcpException("ACP pending request capacity exceeded.")), Task.CompletedTask);
        }

        var idNum = Interlocked.Increment(ref _nextId);
        var idKey = idNum.ToString();
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverSettled = trackServerSettlement
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;
        var call = new PendingCall(method, tcs, serverSettled);
        _pending[idKey] = call;

        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifecycle.Token);
        if (timeout is { } limit && limit > TimeSpan.Zero)
        {
            linkedCts.CancelAfter(limit);
        }

        var reg = linkedCts.Token.Register(() =>
        {
            if (!_pending.TryRemove(idKey, out var removed)) return;
            if (cancellationToken.IsCancellationRequested)
            {
                if (removed.ServerSettled is { } orphan)
                {
                    TrackOrphanedReply(idKey, orphan);
                }
                _ = TryNotifyCancelRequestAsync(idNum);
                tcs.TrySetCanceled(cancellationToken);
            }
            else if (_closedError is { } err)
            {
                removed.ServerSettled?.TrySetResult();
                tcs.TrySetException(err);
            }
            else if (timeout is { } expired)
            {
                if (removed.ServerSettled is { } orphan)
                {
                    TrackOrphanedReply(idKey, orphan);
                }
                _ = TryNotifyCancelRequestAsync(idNum);
                tcs.TrySetException(new AcpTimeoutException(method, expired));
            }
            else
            {
                removed.ServerSettled?.TrySetResult();
                tcs.TrySetException(new AcpConnectionClosedException());
            }
        });

        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idNum,
            ["method"] = method,
        };
        if (parameters is not null)
        {
            envelope["params"] = parameters;
        }

        try
        {
            EnqueueLine(envelope.ToJsonString(), onWritten);
        }
        catch (Exception ex)
        {
            if (_pending.TryRemove(idKey, out var removed))
            {
                removed.ServerSettled?.TrySetResult();
                tcs.TrySetException(ex);
            }
        }

        return (AwaitResponseAsync(tcs.Task, linkedCts, reg), serverSettled?.Task ?? Task.CompletedTask);
    }

    private static async Task<JsonElement> AwaitResponseAsync(
        Task<JsonElement> task,
        CancellationTokenSource linkedCts,
        CancellationTokenRegistration reg)
    {
        using (linkedCts)
        using (reg)
        {
            return await task.ConfigureAwait(false);
        }
    }

    private void TrackOrphanedReply(string idKey, TaskCompletionSource orphan)
    {
        if (_closedError is not null || _drainingNotifications)
        {
            orphan.TrySetResult();
            return;
        }
        if (_orphanedReplies.Count >= DefaultMaxPendingRequests)
        {
            foreach (var (oldKey, oldTcs) in _orphanedReplies)
            {
                if (_orphanedReplies.TryRemove(oldKey, out _))
                {
                    oldTcs.TrySetResult();
                }
            }
        }
        _orphanedReplies[idKey] = orphan;
        if (_closedError is not null || _drainingNotifications)
        {
            if (_orphanedReplies.TryRemove(idKey, out _))
            {
                orphan.TrySetResult();
            }
        }
    }

    /// <summary>Sends a one-way JSON-RPC notification.</summary>
    public Task NotifyAsync(string method, JsonNode? parameters = null, Action? onWritten = null)
    {
        if (_closedError is { } closed)
        {
            return Task.FromException(closed);
        }
        Start();
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
        };
        if (parameters is not null)
        {
            envelope["params"] = parameters;
        }
        EnqueueLine(envelope.ToJsonString(), onWritten);
        return Task.CompletedTask;
    }

    /// <summary>Aborts cancellation tokens of all active incoming agent→client requests.</summary>
    public void CancelIncomingRequests()
    {
        foreach (var (_, cts) in _incoming)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Rejects pending calls immediately while still allowing trailing stdout notifications to drain briefly.</summary>
    public void DrainNotifications(Exception? error = null)
    {
        _drainingNotifications = true;
        FailPending(error ?? new AcpConnectionClosedException());
    }

    public void Close(Exception? error = null)
    {
        var terminal = error ?? new AcpConnectionClosedException();
        lock (_startGate)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }
            _closedError = terminal;
        }
        _writeQueue.Writer.TryComplete();
        CancelIncomingRequests();
        FailPending(terminal);
        try { _lifecycle.Cancel(); } catch (ObjectDisposedException) { }
        try { _handlers.OnClose?.Invoke(terminal); }
        catch (Exception ex) { Diagnose($"ACP onClose listener failed: {ex.Message}"); }
    }

    public async ValueTask DisposeAsync()
    {
        Close();
        try { await _transport.DisposeAsync().ConfigureAwait(false); } catch { }
        var readTask = _readTask;
        var writeTask = _writeTask;
        if (readTask is not null && writeTask is not null)
        {
            try { await Task.WhenAll(readTask, writeTask).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
            catch { /* Shutdown is best-effort. */ }
        }
        _lifecycle.Dispose();
    }

    private void EnqueueLine(string json, Action? onWritten = null)
    {
        var byteCount = Encoding.UTF8.GetByteCount(json) + 1;
        if (byteCount > _transport.MaxLineBytes)
        {
            throw new AcpException($"Outgoing ACP line exceeds max size ({byteCount} bytes).");
        }
        if (!_writeQueue.Writer.TryWrite(new WriteEntry(json, onWritten)))
        {
            throw _closedError ?? new AcpConnectionClosedException();
        }
        TraceWire("-->", json);
    }

    private void TraceWire(string direction, string json)
    {
        if (_handlers.OnWireTrace is not { } trace) return;
        try { trace(direction, json); }
        catch { /* Wire trace observers cannot break transport. */ }
    }

    private async Task TryNotifyCancelRequestAsync(long requestId)
    {
        try
        {
            if (_closedError is null)
            {
                await NotifyAsync("$/cancel_request", new JsonObject { ["requestId"] = requestId }).ConfigureAwait(false);
            }
        }
        catch { /* Best-effort cancellation. */ }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var entry in _writeQueue.Reader.ReadAllAsync(_lifecycle.Token).ConfigureAwait(false))
            {
                await _transport.SendAsync(entry.Line, _lifecycle.Token).ConfigureAwait(false);
                if (entry.OnWritten is { } written)
                {
                    try { written(); }
                    catch (Exception ex) { Diagnose($"ACP on-written listener failed: {ex.Message}"); }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Close(new AcpConnectionClosedException($"ACP write failed: {ex.Message}", ex));
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            await _transport.RunReceiveLoopAsync(DispatchMessage, OnOtherLine, OnOversizedLine, _lifecycle.Token).ConfigureAwait(false);
            Volatile.Write(ref _eofObserved, 1);
            string? closeDescription = null;
            if (_handlers.DescribeEofCloseAsync is { } describeEof)
            {
                closeDescription = await DescribeEofCloseSafelyAsync(describeEof).ConfigureAwait(false);
            }
            Close(new AcpConnectionClosedException(string.IsNullOrWhiteSpace(closeDescription) ? "ACP transport closed." : closeDescription));
        }
        catch (OperationCanceledException)
        {
            Close();
        }
        catch (Exception ex)
        {
            Close(new AcpConnectionClosedException($"ACP read failed: {ex.Message}", ex));
        }
    }


    private async Task<string?> DescribeEofCloseSafelyAsync(Func<CancellationToken, Task<string?>> describeEof)
    {
        var timeout = _handlers.EofDescriptionTimeout;
        if (timeout <= TimeSpan.Zero) timeout = TimeSpan.FromMilliseconds(250);
        var eofCancel = new EofDescriptionCancellation();

        Task<string?> descriptionTask;
        try
        {
            var token = eofCancel.Token;
            descriptionTask = Task.Run(() => describeEof(token), token);
        }
        catch (OperationCanceledException)
        {
            eofCancel.Release();
            return null;
        }
        catch (Exception ex)
        {
            eofCancel.Release();
            Diagnose($"ACP EOF description failed: {ex.Message}");
            return null;
        }

        _ = descriptionTask.ContinueWith(
            static (task, state) =>
            {
                _ = task.Exception;
                ((EofDescriptionCancellation)state!).Release();
            },
            eofCancel,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        try
        {
            return await descriptionTask.WaitAsync(timeout, _lifecycle.Token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Diagnose("ACP EOF description timed out; closing transport with the fallback reason.");
            CancelEofDescriptionOffReadLoop(eofCancel);
        }
        catch (OperationCanceledException)
        {
            CancelEofDescriptionOffReadLoop(eofCancel);
        }
        catch (Exception ex)
        {
            Diagnose($"ACP EOF description failed: {ex.Message}");
        }
        return null;
    }

    private static void CancelEofDescriptionOffReadLoop(EofDescriptionCancellation eofCancel)
    {
        if (!eofCancel.TryAddRef()) return;
        _ = Task.Run(() =>
        {
            try
            {
                eofCancel.Cancel();
            }
            finally
            {
                eofCancel.Release();
            }
        });
    }

    private sealed class EofDescriptionCancellation
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly object _gate = new();
        private int _references = 1;
        private bool _disposed;

        public CancellationToken Token => _cts.Token;

        public bool TryAddRef()
        {
            lock (_gate)
            {
                if (_disposed || _references <= 0) return false;
                _references++;
                return true;
            }
        }

        public void Cancel()
        {
            try { _cts.Cancel(); }
            catch { }
        }

        public void Release()
        {
            var shouldDispose = false;
            lock (_gate)
            {
                if (_disposed) return;
                if (--_references == 0)
                {
                    _disposed = true;
                    shouldDispose = true;
                }
            }
            if (shouldDispose)
            {
                try { _cts.Dispose(); } catch { }
            }
        }
    }

    private void OnOtherLine(string line)
    {
        try { _handlers.OnOtherLine?.Invoke(line); }
        catch (Exception ex) { Diagnose($"ACP onOtherLine listener failed: {ex.Message}"); }
    }

    private void OnOversizedLine(OversizedAcpLine oversized)
    {
        Diagnose($"Ignored oversized ACP line ({oversized.ByteCount} bytes).");
        OnOtherLine(oversized.Prefix);
        if (oversized.ExtractedRequestId is { } id)
        {
            if (_pending.TryRemove(id, out var pending))
            {
                pending.ServerSettled?.TrySetResult();
                pending.Tcs.TrySetException(new AcpException($"ACP response for '{pending.Method}' exceeded max line size ({oversized.ByteCount} bytes)."));
            }
            else if (_orphanedReplies.TryRemove(id, out var orphan))
            {
                orphan.TrySetResult();
            }
        }
    }

    private void DispatchMessage(JsonDocument doc)
    {
        using (doc)
        {
            if (IsClosed && !_drainingNotifications) return;
            if (_handlers.OnWireTrace is not null)
            {
                TraceWire("<--", doc.RootElement.GetRawText());
            }
            var root = doc.RootElement;
            var hasMethod = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String;
            var hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.Number or JsonValueKind.String;

            if (hasMethod)
            {
                var method = methodEl.GetString()!;
                var hasParams = root.TryGetProperty("params", out var pEl);

                if (hasId)
                {
                    if (_drainingNotifications) return;
                    // Incoming requests execute asynchronously after doc is disposed -> clone params & id.
                    HandleIncomingRequest(idEl.Clone(), method, hasParams ? pEl.Clone() : null);
                    return;
                }

                if (method == "$/cancel_request")
                {
                    HandleIncomingCancel(hasParams ? pEl : null);
                    return;
                }

                try
                {
                    // Notifications are parsed synchronously within this using(doc) scope: avoid cloning the entire payload.
                    _handlers.OnNotification?.Invoke(method, hasParams ? pEl : null);
                }
                catch (Exception ex)
                {
                    Diagnose($"ACP notification handler for '{method}' failed: {ex.Message}");
                }
                return;
            }

            if (_drainingNotifications || !hasId) return;

            var idKey = IdToKey(idEl);
            if (!_pending.TryRemove(idKey, out var pending))
            {
                if (_orphanedReplies.TryRemove(idKey, out var orphan))
                {
                    orphan.TrySetResult();
                }
                return;
            }
            pending.ServerSettled?.TrySetResult();
            try { _handlers.OnResponse?.Invoke(pending.Method); }
            catch { /* Observers cannot break reply dispatch. */ }

            if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
            {
                var code = errEl.TryGetProperty("code", out var cEl) && cEl.TryGetInt32(out var c) ? c : -32603;
                var msg = errEl.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String
                    ? mEl.GetString()! : "ACP RPC error";
                JsonElement? data = errEl.TryGetProperty("data", out var dEl) ? dEl.Clone() : null;
                pending.Tcs.TrySetException(code == -32000
                    ? new AcpAuthRequiredException(msg, null, data)
                    : new AcpRpcException(code, msg, data));
                return;
            }

            if (root.TryGetProperty("result", out var resEl))
            {
                pending.Tcs.TrySetResult(resEl.Clone());
                return;
            }

            pending.Tcs.TrySetException(new AcpException($"Malformed JSON-RPC reply for '{pending.Method}'."));
        }
    }

    private void HandleIncomingRequest(JsonElement idEl, string method, JsonElement? parameters)
    {
        var key = IdToKey(idEl);
        if (_incoming.Count >= DefaultMaxIncomingRequests)
        {
            SendErrorReply(idEl, -32001, "Too many concurrent incoming ACP requests.");
            return;
        }
        if (_handlers.OnRequest is null)
        {
            SendErrorReply(idEl, -32601, $"Unsupported ACP client method: {method}");
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycle.Token);
        _incoming[key] = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _handlers.OnRequest(method, parameters, new AcpRequestContext(key, cts.Token)).ConfigureAwait(false);
                SendResultReply(idEl, result ?? new JsonObject());
            }
            catch (AcpRpcException rpc)
            {
                SendErrorReply(idEl, rpc.Code, rpc.Message);
            }
            catch (OperationCanceledException)
            {
                SendErrorReply(idEl, -32800, "Request cancelled.");
            }
            catch (Exception ex)
            {
                Diagnose($"Incoming ACP request '{method}' failed: {ex.Message}");
                SendErrorReply(idEl, -32603, ex.Message);
            }
            finally
            {
                if (_incoming.TryRemove(key, out var owned))
                {
                    owned.Dispose();
                }
            }
        });
    }

    private void HandleIncomingCancel(JsonElement? parameters)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } obj) return;
        if (!obj.TryGetProperty("requestId", out var idEl) && !obj.TryGetProperty("id", out idEl)) return;
        var key = IdToKey(idEl);
        if (_incoming.TryGetValue(key, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void SendResultReply(JsonElement idEl, JsonNode result)
    {
        if (_closedError is not null) return;
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(idEl.GetRawText()),
            ["result"] = result,
        };
        try { EnqueueLine(envelope.ToJsonString()); }
        catch { /* Closing race. */ }
    }

    private void SendErrorReply(JsonElement idEl, int code, string message)
    {
        if (_closedError is not null) return;
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(idEl.GetRawText()),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
        try { EnqueueLine(envelope.ToJsonString()); }
        catch { /* Closing race. */ }
    }

    private void FailPending(Exception error)
    {
        foreach (var (key, call) in _pending)
        {
            if (_pending.TryRemove(key, out _))
            {
                call.ServerSettled?.TrySetResult();
                call.Tcs.TrySetException(error);
            }
        }
        foreach (var (key, orphan) in _orphanedReplies)
        {
            if (_orphanedReplies.TryRemove(key, out _))
            {
                orphan.TrySetResult();
            }
        }
    }

    private static string IdToKey(JsonElement id) =>
        id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : id.GetRawText();

    private void Diagnose(string message)
    {
        try { _handlers.OnDiagnostic?.Invoke(message); }
        catch { /* Diagnostics never break transport. */ }
    }

    private sealed record PendingCall(string Method, TaskCompletionSource<JsonElement> Tcs, TaskCompletionSource? ServerSettled = null);
}
