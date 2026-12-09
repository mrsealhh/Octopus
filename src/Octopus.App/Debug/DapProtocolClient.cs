using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Octopus.App.Debug;

/// <summary>
/// NativeAOT-safe Debug Adapter Protocol (DAP) client over stdio streams using standard
/// <c>Content-Length: N\r\n\r\n&lt;json&gt;</c> framing, <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/>
/// (zero reflection serialization).
/// </summary>
public sealed class DapProtocolClient : IAsyncDisposable, IDisposable
{
    private const int DefaultMaxPayloadBytes = 16 * 1024 * 1024;
    private const int MaxHeaderLineBytes = 16 * 1024;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly bool _leaveOpen;
    private readonly int _maxPayloadBytes;
    private readonly Channel<byte[]> _writeQueue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly ConcurrentDictionary<int, PendingRequest> _pending = new();
    private readonly CancellationTokenSource _lifecycle = new();
    private readonly Task _readTask;
    private readonly Task _writeTask;
    private int _nextSeq;
    private int _closed;
    private volatile Exception? _closedError;

    public DapProtocolClient(Stream input, Stream output, bool leaveOpen = false, int maxPayloadBytes = DefaultMaxPayloadBytes)
    {
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _leaveOpen = leaveOpen;
        _maxPayloadBytes = maxPayloadBytes > 0 ? maxPayloadBytes : DefaultMaxPayloadBytes;
        _writeTask = Task.Run(WriteLoopAsync);
        _readTask = Task.Run(ReadLoopAsync);
    }

    public bool IsConnected => Volatile.Read(ref _closed) == 0;

    /// <summary>Raw DAP event callback for any event emitted by the adapter.</summary>
    public event Action<DapEvent>? EventReceived;

    /// <summary>Fired when the adapter emits <c>initialized</c>.</summary>
    public event Action? Initialized;

    /// <summary>Fired when the adapter emits <c>stopped</c>.</summary>
    public event Action<DapStoppedEvent>? Stopped;

    /// <summary>Fired when the adapter emits <c>continued</c>.</summary>
    public event Action<DapContinuedEvent>? Continued;

    /// <summary>Fired when the adapter emits <c>terminated</c>.</summary>
    public event Action<DapTerminatedEvent>? Terminated;

    /// <summary>Fired when the adapter emits <c>exited</c>.</summary>
    public event Action<DapExitedEvent>? Exited;

    /// <summary>Fired when the adapter emits <c>output</c>.</summary>
    public event Action<DapOutputEvent>? Output;

    /// <summary>Fired when the adapter emits <c>breakpoint</c>.</summary>
    public event Action<DapBreakpointEvent>? BreakpointChanged;

    /// <summary>Fired once when the transport closes or encounters a fatal error.</summary>
    public event Action<Exception?>? Disconnected;

    // ---- P0 DAP requests ---------------------------------------------------------------------------------------

    public async Task<DapCapabilities> InitializeAsync(
        DapInitializeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var opts = options ?? new DapInitializeOptions();
        var body = await SendRequestAsync("initialize", w =>
        {
            w.WriteString("clientID", opts.ClientId);
            w.WriteString("clientName", opts.ClientName);
            w.WriteString("adapterID", opts.AdapterId);
            w.WriteString("locale", CultureInfo.CurrentUICulture.Name);
            w.WriteBoolean("linesStartAt1", opts.LinesStartAt1);
            w.WriteBoolean("columnsStartAt1", opts.ColumnsStartAt1);
            w.WriteString("pathFormat", opts.PathFormat);
            w.WriteBoolean("supportsVariableType", opts.SupportsVariableType);
            w.WriteBoolean("supportsRunInTerminalRequest", opts.SupportsRunInTerminalRequest);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        return ParseCapabilities(body);
    }

    public Task LaunchAsync(DapLaunchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendRequestAsync("launch", w =>
        {
            w.WriteString("type", request.AdapterType);
            w.WriteString("request", "launch");
            w.WriteString("name", string.IsNullOrWhiteSpace(request.Name) ? "Octopus Debug" : request.Name);
            w.WriteString("program", request.Program);
            if (request.Args is { Count: > 0 } args)
            {
                w.WriteStartArray("args");
                foreach (var arg in args) w.WriteStringValue(arg);
                w.WriteEndArray();
            }
            if (!string.IsNullOrWhiteSpace(request.Cwd))
            {
                w.WriteString("cwd", request.Cwd);
            }
            if (request.Env is { Count: > 0 } env)
            {
                w.WriteStartObject("env");
                foreach (var (k, v) in env)
                {
                    if (!string.IsNullOrWhiteSpace(k)) w.WriteString(k, v);
                }
                w.WriteEndObject();
            }
            w.WriteBoolean("stopAtEntry", request.StopAtEntry);
            if (!string.IsNullOrWhiteSpace(request.Console))
            {
                w.WriteString("console", request.Console);
            }
            if (request.JustMyCode is { } jmc)
            {
                w.WriteBoolean("justMyCode", jmc);
            }
            if (request.NoDebug)
            {
                w.WriteBoolean("noDebug", true);
            }
        }, cancellationToken: cancellationToken);
    }

    public Task AttachAsync(DapAttachRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return SendRequestAsync("attach", w =>
        {
            w.WriteString("type", request.AdapterType);
            w.WriteString("request", "attach");
            w.WriteString("name", string.IsNullOrWhiteSpace(request.Name) ? "Octopus Attach" : request.Name);
            if (request.ProcessId is { } pid)
            {
                w.WriteNumber("processId", pid);
            }
            if (request.ExtraStringArguments is { Count: > 0 } extras)
            {
                foreach (var (k, v) in extras)
                {
                    if (!string.IsNullOrWhiteSpace(k)) w.WriteString(k, v);
                }
            }
        }, cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<DapBreakpoint>> SetBreakpointsAsync(
        string sourcePath,
        IReadOnlyList<DapSourceBreakpoint> breakpoints,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentNullException.ThrowIfNull(breakpoints);
        var body = await SendRequestAsync("setBreakpoints", w =>
        {
            w.WriteStartObject("source");
            w.WriteString("name", Path.GetFileName(sourcePath));
            w.WriteString("path", sourcePath);
            w.WriteEndObject();

            w.WriteStartArray("breakpoints");
            foreach (var bp in breakpoints)
            {
                w.WriteStartObject();
                w.WriteNumber("line", bp.Line);
                if (!string.IsNullOrWhiteSpace(bp.Condition)) w.WriteString("condition", bp.Condition);
                if (!string.IsNullOrWhiteSpace(bp.HitCondition)) w.WriteString("hitCondition", bp.HitCondition);
                if (!string.IsNullOrWhiteSpace(bp.LogMessage)) w.WriteString("logMessage", bp.LogMessage);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteBoolean("sourceModified", false);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("breakpoints", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<DapBreakpoint>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            result.Add(ParseBreakpoint(el));
        }
        return result;
    }

    public Task ConfigurationDoneAsync(CancellationToken cancellationToken = default) =>
        SendRequestAsync("configurationDone", writeArguments: null, cancellationToken: cancellationToken);

    public async Task<bool> ContinueAsync(int threadId, CancellationToken cancellationToken = default)
    {
        var body = await SendRequestAsync("continue", w =>
        {
            w.WriteNumber("threadId", threadId);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        return body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("allThreadsContinued", out var el)
            || el.ValueKind != JsonValueKind.False;
    }

    public Task NextAsync(int threadId, CancellationToken cancellationToken = default) =>
        SendRequestAsync("next", w => w.WriteNumber("threadId", threadId), cancellationToken: cancellationToken);

    public Task StepInAsync(int threadId, CancellationToken cancellationToken = default) =>
        SendRequestAsync("stepIn", w => w.WriteNumber("threadId", threadId), cancellationToken: cancellationToken);

    public Task StepOutAsync(int threadId, CancellationToken cancellationToken = default) =>
        SendRequestAsync("stepOut", w => w.WriteNumber("threadId", threadId), cancellationToken: cancellationToken);

    public Task PauseAsync(int threadId, CancellationToken cancellationToken = default) =>
        SendRequestAsync("pause", w => w.WriteNumber("threadId", threadId), cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<DapThread>> ThreadsAsync(CancellationToken cancellationToken = default)
    {
        var body = await SendRequestAsync("threads", writeArguments: null, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("threads", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var threads = new List<DapThread>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = GetInt(el, "id") ?? 0;
            var name = GetString(el, "name") ?? $"Thread #{id}";
            threads.Add(new DapThread(id, name));
        }
        return threads;
    }

    public async Task<IReadOnlyList<DapStackFrame>> StackTraceAsync(
        int threadId,
        int startFrame = 0,
        int levels = 50,
        CancellationToken cancellationToken = default)
    {
        var body = await SendRequestAsync("stackTrace", w =>
        {
            w.WriteNumber("threadId", threadId);
            w.WriteNumber("startFrame", startFrame);
            w.WriteNumber("levels", levels);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("stackFrames", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var frames = new List<DapStackFrame>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var id = GetInt(el, "id") ?? 0;
            var name = GetString(el, "name") ?? "<frame>";
            var line = GetInt(el, "line") ?? 0;
            var column = GetInt(el, "column") ?? 0;
            var source = el.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.Object
                ? ParseSource(srcEl)
                : null;
            frames.Add(new DapStackFrame(id, name, source, line, column));
        }
        return frames;
    }

    public async Task<IReadOnlyList<DapScope>> ScopesAsync(int frameId, CancellationToken cancellationToken = default)
    {
        var body = await SendRequestAsync("scopes", w =>
        {
            w.WriteNumber("frameId", frameId);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("scopes", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var scopes = new List<DapScope>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            scopes.Add(new DapScope(
                Name: GetString(el, "name") ?? "Scope",
                VariablesReference: GetInt(el, "variablesReference") ?? 0,
                Expensive: GetBool(el, "expensive") ?? false,
                NamedVariables: GetInt(el, "namedVariables"),
                IndexedVariables: GetInt(el, "indexedVariables")));
        }
        return scopes;
    }

    public async Task<IReadOnlyList<DapVariable>> VariablesAsync(
        int variablesReference,
        int? start = null,
        int? count = null,
        CancellationToken cancellationToken = default)
    {
        if (variablesReference <= 0) return [];
        var body = await SendRequestAsync("variables", w =>
        {
            w.WriteNumber("variablesReference", variablesReference);
            if (start is { } s) w.WriteNumber("start", s);
            if (count is { } c) w.WriteNumber("count", c);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("variables", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var vars = new List<DapVariable>(arr.GetArrayLength());
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            vars.Add(new DapVariable(
                Name: GetString(el, "name") ?? "",
                Value: GetString(el, "value") ?? "",
                Type: GetString(el, "type"),
                VariablesReference: GetInt(el, "variablesReference") ?? 0,
                EvaluateName: GetString(el, "evaluateName")));
        }
        return vars;
    }

    public async Task<DapEvaluateResult> EvaluateAsync(
        string expression,
        int? frameId = null,
        string context = "repl",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expression);
        var body = await SendRequestAsync("evaluate", w =>
        {
            w.WriteString("expression", expression);
            if (frameId is { } fid) w.WriteNumber("frameId", fid);
            if (!string.IsNullOrWhiteSpace(context)) w.WriteString("context", context);
        }, cancellationToken: cancellationToken).ConfigureAwait(false);

        return new DapEvaluateResult(
            Result: GetString(body, "result") ?? "",
            Type: GetString(body, "type"),
            VariablesReference: GetInt(body, "variablesReference") ?? 0);
    }

    public Task DisconnectAsync(bool terminateDebuggee = true, CancellationToken cancellationToken = default) =>
        SendRequestAsync("disconnect", w =>
        {
            w.WriteBoolean("restart", false);
            w.WriteBoolean("terminateDebuggee", terminateDebuggee);
        }, timeout: TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);

    public Task TerminateAsync(bool restart = false, CancellationToken cancellationToken = default) =>
        SendRequestAsync("terminate", w =>
        {
            w.WriteBoolean("restart", restart);
        }, timeout: TimeSpan.FromSeconds(5), cancellationToken: cancellationToken);

    // ---- Low-level request/response framing --------------------------------------------------------------------

    public Task<JsonElement> SendRequestAsync(
        string command,
        Action<Utf8JsonWriter>? writeArguments = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (_closedError is { } closed)
        {
            return Task.FromException<JsonElement>(closed);
        }
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<JsonElement>(cancellationToken);
        }

        var seq = Interlocked.Increment(ref _nextSeq);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = new PendingRequest(command, tcs);

        var effectiveTimeout = timeout ?? DefaultRequestTimeout;
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifecycle.Token);
        if (effectiveTimeout > TimeSpan.Zero && effectiveTimeout != Timeout.InfiniteTimeSpan)
        {
            linkedCts.CancelAfter(effectiveTimeout);
        }

        var registration = linkedCts.Token.Register(() =>
        {
            if (!_pending.TryRemove(seq, out _)) return;
            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
            }
            else if (_closedError is { } err)
            {
                tcs.TrySetException(err);
            }
            else
            {
                tcs.TrySetException(new TimeoutException($"DAP request '{command}' timed out after {effectiveTimeout.TotalSeconds:0.#}s."));
            }
        });

        try
        {
            var frame = BuildRequestFrame(seq, command, writeArguments);
            if (!_writeQueue.Writer.TryWrite(frame))
            {
                if (_pending.TryRemove(seq, out _))
                {
                    tcs.TrySetException(_closedError ?? new DapDisconnectedException());
                }
            }
        }
        catch (Exception ex)
        {
            if (_pending.TryRemove(seq, out _))
            {
                tcs.TrySetException(ex);
            }
        }

        return AwaitPendingAsync(tcs.Task, linkedCts, registration);
    }

    private static async Task<JsonElement> AwaitPendingAsync(
        Task<JsonElement> task,
        CancellationTokenSource linkedCts,
        CancellationTokenRegistration registration)
    {
        using (linkedCts)
        using (registration)
        {
            return await task.ConfigureAwait(false);
        }
    }

    internal static byte[] BuildRequestFrame(int seq, string command, Action<Utf8JsonWriter>? writeArguments)
    {
        var jsonBuffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(jsonBuffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", seq);
            writer.WriteString("type", "request");
            writer.WriteString("command", command);
            if (writeArguments is not null)
            {
                writer.WriteStartObject("arguments");
                writeArguments(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return FramePayload(jsonBuffer.WrittenSpan);
    }

    internal static byte[] BuildResponseFrame(int seq, int requestSeq, string command, bool success, string? message = null, Action<Utf8JsonWriter>? writeBody = null)
    {
        var jsonBuffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(jsonBuffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", seq);
            writer.WriteString("type", "response");
            writer.WriteNumber("request_seq", requestSeq);
            writer.WriteBoolean("success", success);
            writer.WriteString("command", command);
            if (!string.IsNullOrEmpty(message)) writer.WriteString("message", message);
            if (writeBody is not null)
            {
                writer.WriteStartObject("body");
                writeBody(writer);
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }
        return FramePayload(jsonBuffer.WrittenSpan);
    }

    internal static byte[] FramePayload(ReadOnlySpan<byte> payloadUtf8)
    {
        var header = Encoding.ASCII.GetBytes($"Content-Length: {payloadUtf8.Length}\r\n\r\n");
        var frame = new byte[header.Length + payloadUtf8.Length];
        Buffer.BlockCopy(header, 0, frame, 0, header.Length);
        payloadUtf8.CopyTo(frame.AsSpan(header.Length));
        return frame;
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var frame in _writeQueue.Reader.ReadAllAsync(_lifecycle.Token).ConfigureAwait(false))
            {
                await _output.WriteAsync(frame, _lifecycle.Token).ConfigureAwait(false);
                await _output.FlushAsync(_lifecycle.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Close(new DapDisconnectedException($"DAP write failed: {ex.Message}", ex));
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            var reader = new FramedStreamReader(_input, _maxPayloadBytes);
            while (!_lifecycle.IsCancellationRequested)
            {
                var payload = await reader.ReadNextPayloadAsync(_lifecycle.Token).ConfigureAwait(false);
                if (payload is null)
                {
                    Close(new DapDisconnectedException("Debug adapter closed stdout."));
                    return;
                }
                DispatchPayload(payload);
            }
        }
        catch (OperationCanceledException)
        {
            Close(null);
        }
        catch (Exception ex)
        {
            Close(new DapDisconnectedException($"DAP read failed: {ex.Message}", ex));
        }
    }

    private void DispatchPayload(byte[] payload)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return;
        var type = GetString(root, "type");
        switch (type)
        {
            case "response":
                DispatchResponse(root);
                break;
            case "event":
                DispatchEvent(root);
                break;
            case "request":
                DispatchReverseRequest(root);
                break;
        }
    }

    private void DispatchResponse(JsonElement root)
    {
        if (GetInt(root, "request_seq") is not { } reqSeq) return;
        if (!_pending.TryRemove(reqSeq, out var pending)) return;

        var success = GetBool(root, "success") ?? false;
        var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.Clone() : EmptyObjectElement;
        if (!success)
        {
            var message = GetString(root, "message")
                ?? (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var errEl)
                    ? GetString(errEl, "format")
                    : null)
                ?? $"DAP command '{pending.Command}' failed.";
            pending.Tcs.TrySetException(new DapProtocolException(pending.Command, message, body));
            return;
        }

        pending.Tcs.TrySetResult(body);
    }

    private void DispatchEvent(JsonElement root)
    {
        var eventName = GetString(root, "event");
        if (string.IsNullOrWhiteSpace(eventName)) return;
        JsonElement? body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.Clone() : null;

        InvokeSafe(() => EventReceived?.Invoke(new DapEvent(eventName, body)));

        switch (eventName)
        {
            case "initialized":
                InvokeSafe(() => Initialized?.Invoke());
                break;
            case "stopped":
                InvokeSafe(() => Stopped?.Invoke(ParseStoppedEvent(body)));
                break;
            case "continued":
                InvokeSafe(() => Continued?.Invoke(ParseContinuedEvent(body)));
                break;
            case "terminated":
                InvokeSafe(() => Terminated?.Invoke(ParseTerminatedEvent(body)));
                break;
            case "exited":
                InvokeSafe(() => Exited?.Invoke(ParseExitedEvent(body)));
                break;
            case "output":
                InvokeSafe(() => Output?.Invoke(ParseOutputEvent(body)));
                break;
            case "breakpoint":
                if (ParseBreakpointEvent(body) is { } bpEvent)
                {
                    InvokeSafe(() => BreakpointChanged?.Invoke(bpEvent));
                }
                break;
        }
    }

    private void DispatchReverseRequest(JsonElement root)
    {
        var reqSeq = GetInt(root, "seq") ?? 0;
        var command = GetString(root, "command") ?? "unknown";
        var seq = Interlocked.Increment(ref _nextSeq);
        var frame = BuildResponseFrame(seq, reqSeq, command, success: false, message: $"Reverse request '{command}' is not supported.");
        _writeQueue.Writer.TryWrite(frame);
    }

    private void Close(Exception? error)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        var terminal = error ?? new DapDisconnectedException();
        _closedError = terminal;
        _writeQueue.Writer.TryComplete();
        foreach (var (seq, pending) in _pending)
        {
            if (_pending.TryRemove(seq, out _))
            {
                pending.Tcs.TrySetException(terminal);
            }
        }
        try { _lifecycle.Cancel(); } catch (ObjectDisposedException) { }
        InvokeSafe(() => Disconnected?.Invoke(error));
    }

    public async ValueTask DisposeAsync()
    {
        Close(null);
        if (!_leaveOpen)
        {
            try { await _output.DisposeAsync().ConfigureAwait(false); } catch { }
            try { await _input.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        try { await Task.WhenAll(_readTask, _writeTask).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); }
        catch { }
        _lifecycle.Dispose();
    }

    public void Dispose()
    {
        Close(null);
        if (!_leaveOpen)
        {
            try { _output.Dispose(); } catch { }
            try { _input.Dispose(); } catch { }
        }
        try { Task.WhenAll(_readTask, _writeTask).Wait(TimeSpan.FromMilliseconds(300)); }
        catch { }
        _lifecycle.Dispose();
    }

    private static void InvokeSafe(Action action)
    {
        try { action(); }
        catch (Exception) { /* Event listeners must never terminate the DAP reader loop. */ }
    }

    // ---- JSON parsing helpers (zero reflection) ----------------------------------------------------------------

    private static readonly JsonElement EmptyObjectElement = ParseEmptyObject();

    private static JsonElement ParseEmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    private static DapCapabilities ParseCapabilities(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return new DapCapabilities();
        return new DapCapabilities(
            SupportsConfigurationDoneRequest: GetBool(body, "supportsConfigurationDoneRequest") ?? false,
            SupportsTerminateRequest: GetBool(body, "supportsTerminateRequest") ?? false,
            SupportsEvaluateForHovers: GetBool(body, "supportsEvaluateForHovers") ?? false,
            SupportsSetVariable: GetBool(body, "supportsSetVariable") ?? false,
            SupportsRestartRequest: GetBool(body, "supportsRestartRequest") ?? false,
            SupportsConditionalBreakpoints: GetBool(body, "supportsConditionalBreakpoints") ?? false);
    }

    private static DapSource ParseSource(JsonElement el) => new(
        Name: GetString(el, "name"),
        Path: GetString(el, "path"),
        SourceReference: GetInt(el, "sourceReference"));

    private static DapBreakpoint ParseBreakpoint(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return new DapBreakpoint(null, false, null);
        var source = el.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.Object
            ? ParseSource(srcEl)
            : null;
        return new DapBreakpoint(
            Id: GetInt(el, "id"),
            Verified: GetBool(el, "verified") ?? false,
            Line: GetInt(el, "line"),
            Message: GetString(el, "message"),
            Source: source);
    }

    private static DapStoppedEvent ParseStoppedEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
        {
            return new DapStoppedEvent("pause", null, null, null, true, []);
        }
        var hitIds = new List<int>();
        if (obj.TryGetProperty("hitBreakpointIds", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var id)) hitIds.Add(id);
            }
        }
        return new DapStoppedEvent(
            Reason: GetString(obj, "reason") ?? "pause",
            ThreadId: GetInt(obj, "threadId"),
            Description: GetString(obj, "description"),
            Text: GetString(obj, "text"),
            AllThreadsStopped: GetBool(obj, "allThreadsStopped") ?? true,
            HitBreakpointIds: hitIds);
    }

    private static DapContinuedEvent ParseContinuedEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
        {
            return new DapContinuedEvent(0, true);
        }
        return new DapContinuedEvent(
            ThreadId: GetInt(obj, "threadId") ?? 0,
            AllThreadsContinued: GetBool(obj, "allThreadsContinued") ?? true);
    }

    private static DapTerminatedEvent ParseTerminatedEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
        {
            return new DapTerminatedEvent(false);
        }
        var restart = obj.TryGetProperty("restart", out var rEl) && rEl.ValueKind == JsonValueKind.True;
        return new DapTerminatedEvent(restart);
    }

    private static DapExitedEvent ParseExitedEvent(JsonElement? body)
    {
        var code = body is { ValueKind: JsonValueKind.Object } obj ? GetInt(obj, "exitCode") ?? 0 : 0;
        return new DapExitedEvent(code);
    }

    private static DapOutputEvent ParseOutputEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj)
        {
            return new DapOutputEvent("console", "", null, null);
        }
        var source = obj.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.Object
            ? ParseSource(srcEl)
            : null;
        return new DapOutputEvent(
            Category: GetString(obj, "category") ?? "console",
            Output: GetString(obj, "output") ?? "",
            Source: source,
            Line: GetInt(obj, "line"));
    }

    private static DapBreakpointEvent? ParseBreakpointEvent(JsonElement? body)
    {
        if (body is not { ValueKind: JsonValueKind.Object } obj) return null;
        if (!obj.TryGetProperty("breakpoint", out var bpEl) || bpEl.ValueKind != JsonValueKind.Object) return null;
        return new DapBreakpointEvent(
            Reason: GetString(obj, "reason") ?? "changed",
            Breakpoint: ParseBreakpoint(bpEl));
    }

    private static string? GetString(JsonElement el, string property) =>
        el.ValueKind == JsonValueKind.Object
        && el.TryGetProperty(property, out var p)
        && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int? GetInt(JsonElement el, string property) =>
        el.ValueKind == JsonValueKind.Object
        && el.TryGetProperty(property, out var p)
        && p.ValueKind == JsonValueKind.Number
        && p.TryGetInt32(out var value)
            ? value
            : null;

    private static bool? GetBool(JsonElement el, string property)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(property, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private sealed record PendingRequest(string Command, TaskCompletionSource<JsonElement> Tcs);

    /// <summary>
    /// Byte-exact buffered reader for <c>Content-Length: N\r\n\r\n</c> framed streams.
    /// Handles arbitrary partial reads, multi-byte UTF-8 payloads, and back-to-back coalesced frames.
    /// </summary>
    private sealed class FramedStreamReader(Stream stream, int maxPayloadBytes)
    {
        private readonly byte[] _buffer = new byte[8192];
        private int _offset;
        private int _count;

        public async Task<byte[]?> ReadNextPayloadAsync(CancellationToken cancellationToken)
        {
            int? contentLength = null;
            var sawAnyHeaderLine = false;

            while (true)
            {
                var line = await ReadHeaderLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    if (!sawAnyHeaderLine) return null;
                    throw new EndOfStreamException("Unexpected EOF while reading DAP headers.");
                }
                if (line.Length == 0)
                {
                    if (!sawAnyHeaderLine) continue;
                    break;
                }
                sawAnyHeaderLine = true;
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        || parsed < 0
                        || parsed > maxPayloadBytes)
                    {
                        throw new InvalidDataException($"Invalid DAP Content-Length header: '{value}'.");
                    }
                    contentLength = parsed;
                }
            }

            if (contentLength is not { } length)
            {
                throw new InvalidDataException("DAP message missing Content-Length header.");
            }

            var payload = new byte[length];
            var received = 0;
            while (received < length)
            {
                if (_count == 0)
                {
                    var n = await FillAsync(cancellationToken).ConfigureAwait(false);
                    if (n == 0) throw new EndOfStreamException("Unexpected EOF while reading DAP body.");
                }
                var copy = Math.Min(length - received, _count);
                Buffer.BlockCopy(_buffer, _offset, payload, received, copy);
                _offset += copy;
                _count -= copy;
                received += copy;
            }
            return payload;
        }

        private async Task<string?> ReadHeaderLineAsync(CancellationToken cancellationToken)
        {
            using var lineBytes = new MemoryStream(64);
            while (true)
            {
                if (_count == 0)
                {
                    var n = await FillAsync(cancellationToken).ConfigureAwait(false);
                    if (n == 0)
                    {
                        if (lineBytes.Length == 0) return null;
                        break;
                    }
                }
                var b = _buffer[_offset++];
                _count--;
                if (b == (byte)'\n')
                {
                    break;
                }
                if (b == (byte)'\r')
                {
                    continue;
                }
                if (lineBytes.Length >= MaxHeaderLineBytes)
                {
                    throw new InvalidDataException("DAP header line exceeded maximum length.");
                }
                lineBytes.WriteByte(b);
            }
            return Encoding.ASCII.GetString(lineBytes.GetBuffer(), 0, (int)lineBytes.Length);
        }

        private async Task<int> FillAsync(CancellationToken cancellationToken)
        {
            _offset = 0;
            _count = await stream.ReadAsync(_buffer.AsMemory(0, _buffer.Length), cancellationToken).ConfigureAwait(false);
            return _count;
        }
    }
}
