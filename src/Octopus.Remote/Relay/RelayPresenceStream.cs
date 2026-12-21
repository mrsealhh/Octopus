using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Remote.Relay;

/// <summary>One host's real-time online state pushed over <c>GET /v1/presence</c>.</summary>
public sealed record RelayPresenceHost(string DeviceId, bool Online, bool PasswordAccess);

internal sealed class RelayPresenceDeviceDto
{
    public string? DeviceId { get; set; }
    public bool Online { get; set; }
    public bool PasswordAccess { get; set; }
}

internal sealed class RelayPresenceSnapshotDto
{
    public List<RelayPresenceDeviceDto>? Hosts { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RelayPresenceDeviceDto))]
[JsonSerializable(typeof(RelayPresenceSnapshotDto))]
internal sealed partial class RelayPresenceJsonContext : JsonSerializerContext;

/// <summary>
/// Long-lived Server-Sent Events client for <c>GET /v1/presence</c>. Pushes near-instant host online/offline
/// transitions so Mobile and Desktop do not wait for 10-second polling intervals, and gracefully disables itself
/// when talking to an older relay that returns 404.
/// </summary>
public sealed class RelayPresenceStream : IAsyncDisposable
{
    private static readonly TimeSpan[] Backoffs = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ReadIdleTimeout = TimeSpan.FromSeconds(45);
    private static readonly HttpClient Http = new(RelayHttp.CreateHandler()) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly IRelayGate _gate;
    private readonly Lock _stateGate = new();
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource _wake = new();
    private CancellationTokenSource? _activeStreamCts;
    private Task? _running;
    private bool _paused;
    private bool _unsupported;

    public RelayPresenceStream(IRelayGate gate) => _gate = gate;

    /// <summary>Raised when the server sends the initial online host snapshot on stream connect.</summary>
    public event Action<IReadOnlyList<RelayPresenceHost>>? SnapshotReceived;

    /// <summary>Raised whenever a host of the signed-in account comes online, goes offline, or updates capabilities.</summary>
    public event Action<RelayPresenceHost>? PresenceChanged;

    /// <summary>True when the relay returned 404/405 for <c>/v1/presence</c> (older relay server).</summary>
    public bool IsUnsupported => Volatile.Read(ref _unsupported);

    public void Start()
    {
        lock (_stateGate)
        {
            if (_stop.IsCancellationRequested || _running is not null) return;
            _running = Task.Run(RunAsync);
        }
    }

    /// <summary>Pauses streaming (e.g. when the mobile app enters background).</summary>
    public void Pause()
    {
        CancellationTokenSource? streamCts;
        lock (_stateGate)
        {
            if (_paused) return;
            _paused = true;
            streamCts = _activeStreamCts;
            _activeStreamCts = null;
        }
        try { streamCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Resumes streaming (e.g. on foreground resume) and immediately opens a fresh connection.</summary>
    public void Resume()
    {
        CancellationTokenSource oldWake;
        lock (_stateGate)
        {
            _paused = false;
            oldWake = _wake;
            _wake = new CancellationTokenSource();
        }
        try { oldWake.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { oldWake.Dispose(); }
    }

    /// <summary>Aborts any stalled stream and reconnects immediately (e.g. after OS network path change or account switch).</summary>
    public void Nudge(bool resetUnsupported = false)
    {
        CancellationTokenSource? streamCts;
        CancellationTokenSource oldWake;
        lock (_stateGate)
        {
            if (resetUnsupported) Volatile.Write(ref _unsupported, false);
            streamCts = _activeStreamCts;
            _activeStreamCts = null;
            oldWake = _wake;
            _wake = new CancellationTokenSource();
        }
        try { streamCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        try { oldWake.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { oldWake.Dispose(); }
    }

    private async Task RunAsync()
    {
        var failures = 0;
        string? failedToken = null;
        while (!_stop.IsCancellationRequested)
        {
            CancellationToken wakeToken;
            bool paused;
            lock (_stateGate)
            {
                paused = _paused;
                wakeToken = _wake.Token;
            }
            if (paused || Volatile.Read(ref _unsupported))
            {
                using var pauseWait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, wakeToken);
                try { await Task.Delay(Timeout.InfiniteTimeSpan, pauseWait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    if (_stop.IsCancellationRequested) return;
                    failures = 0;
                    continue;
                }
            }

            var pause = Backoffs[Math.Min(failures, Backoffs.Length - 1)];
            using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            lock (_stateGate)
            {
                if (_paused)
                {
                    streamCts.Cancel();
                }
                else
                {
                    _activeStreamCts = streamCts;
                }
            }

            try
            {
                var endpoint = await _gate.GetAsync(failedToken is not null, failedToken, streamCts.Token).ConfigureAwait(false);
                failedToken = null;
                if (endpoint is null)
                {
                    // Not signed in: wait until nudged (e.g. after sign-in).
                    using var idleWait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, wakeToken);
                    try { await Task.Delay(TimeSpan.FromSeconds(30), idleWait.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        if (_stop.IsCancellationRequested) return;
                    }
                    continue;
                }

                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(streamCts.Token);
                connectCts.CancelAfter(ConnectTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint.Http("v1/presence"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connectCts.Token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                {
                    Volatile.Write(ref _unsupported, true);
                    continue;
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    failedToken = endpoint.Token;
                    failures++;
                    pause = Backoffs[0];
                }
                else if (response.IsSuccessStatusCode)
                {
                    failures = 0;
                    await ReadEventsAsync(response, streamCts.Token).ConfigureAwait(false);
                }
                else
                {
                    failures++;
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or JsonException)
            {
                if (!streamCts.IsCancellationRequested) failures++;
            }
            finally
            {
                lock (_stateGate)
                {
                    if (ReferenceEquals(_activeStreamCts, streamCts)) _activeStreamCts = null;
                }
            }

            if (_stop.IsCancellationRequested) return;
            lock (_stateGate)
            {
                if (_paused) continue;
                wakeToken = _wake.Token;
            }
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, wakeToken);
            try { await Task.Delay(pause, waitCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (_stop.IsCancellationRequested) return;
                failures = 0;
            }
        }
    }

    private async Task ReadEventsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        string? eventName = null;
        string? data = null;

        while (!cancellationToken.IsCancellationRequested)
        {
            using var lineTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lineTimeout.CancelAfter(ReadIdleTimeout);
            var line = await reader.ReadLineAsync(lineTimeout.Token).ConfigureAwait(false);
            if (line is null) return;

            if (line.Length == 0)
            {
                if (eventName is not null && data is not null)
                {
                    DispatchEvent(eventName, data);
                }
                eventName = null;
                data = null;
                continue;
            }

            if (line.StartsWith(':'))
            {
                // Keepalive comment; read succeeded so the connection is healthy.
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line["event:".Length..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data = line["data:".Length..].Trim();
            }
        }
    }

    private void DispatchEvent(string eventName, string data)
    {
        try
        {
            if (string.Equals(eventName, "snapshot", StringComparison.Ordinal))
            {
                var snapshot = JsonSerializer.Deserialize(data, RelayPresenceJsonContext.Default.RelayPresenceSnapshotDto);
                if (snapshot?.Hosts is { } hosts)
                {
                    var items = hosts
                        .Where(h => !string.IsNullOrWhiteSpace(h.DeviceId))
                        .Select(h => new RelayPresenceHost(h.DeviceId!, h.Online, h.PasswordAccess))
                        .ToList();
                    SnapshotReceived?.Invoke(items);
                }
            }
            else if (string.Equals(eventName, "presence", StringComparison.Ordinal))
            {
                var item = JsonSerializer.Deserialize(data, RelayPresenceJsonContext.Default.RelayPresenceDeviceDto);
                if (item is { DeviceId.Length: > 0 })
                {
                    PresenceChanged?.Invoke(new RelayPresenceHost(item.DeviceId, item.Online, item.PasswordAccess));
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        CancellationTokenSource? streamCts;
        CancellationTokenSource wake;
        Task? running;
        lock (_stateGate)
        {
            streamCts = _activeStreamCts;
            _activeStreamCts = null;
            wake = _wake;
            running = _running;
        }
        try { streamCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        if (running is not null)
        {
            try { await running.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException) { }
        }
        wake.Dispose();
        _stop.Dispose();
    }
}
