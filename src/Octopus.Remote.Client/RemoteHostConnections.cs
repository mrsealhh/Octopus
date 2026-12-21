using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Client;

public enum RemoteHostState
{
    Disconnected,
    Connecting,
    Connected,
}

/// <summary>
/// The device side of remote operation: the hosts this device is paired with, and one connection to each host that is
/// in use. A connection that drops is made again by itself, with growing pauses, for as long as the host is wanted
/// (design/12-远程操作.md §6.4). The desktop app and the phone app both use this.
/// </summary>
public partial class RemoteHostConnections : IDisposable
{
    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(10);
    /// <summary>Budget for normal desktop relay dials (tunnel alloc + WS connect + E2E handshake + hello).</summary>
    private static readonly TimeSpan DesktopRelayConnectLimit = TimeSpan.FromSeconds(15);
    /// <summary>Longer budget for Octopus Cloud relay dials so a hibernated cloud host has time to wake (design/cloud/01 §8.3).</summary>
    private static readonly TimeSpan CloudRelayConnectLimit = TimeSpan.FromSeconds(65);
    /// <summary>The scheme of "this host, through the relay": <c>octopus-relay://&lt;device id&gt;</c>.</summary>
    public const string RelayScheme = "octopus-relay";
    /// <summary>How long each further way to a host waits for the ones before it: the direct ones get a head start over the relay.</summary>
    private static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan[] RetryPauses = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private readonly Func<Task<DeviceIdentity>> _identity;
    private readonly Func<DeviceDescription> _description;
    private readonly HelloMessage _hello;
    private readonly IRelayGate? _relay;
    private readonly object _gate = new();
    private readonly Dictionary<string, Link> _links = new(StringComparer.Ordinal);
    private readonly Lazy<PairedPeerStore> _hosts;
    private CancellationTokenSource _retryWake = new();
    private bool _retriesPaused;
    private bool _disposed;
    private bool _followPairedHosts;

    private sealed class Link
    {
        public RemoteHostClient? Client;
        public Task<RemoteHostClient>? Connecting;
        public CancellationTokenSource? ConnectingCts;
        public string? Error;
        public IReadOnlyList<AgentMessage> Agents = [];
        public bool AgentsLoading;
        public bool AgentsRescanning;
        public bool AgentsRefreshDirty;
        public long AgentsRefreshGeneration;
        public DateTimeOffset AgentsRescannedAt;
        public Task<IReadOnlyList<AgentMessage>>? AgentsRefreshTask;
        /// <summary>Something shows this host: when the connection drops it is made again.</summary>
        public bool Wanted;
        public bool Retrying;
        public bool ThroughRelay;
        public Uri? ActiveEndpoint;
        public int? LanPort;
        public bool UsingLearnedLan;
        public WifiLink? ProbingWifi;
        /// <summary>The person disconnected: a connection still being made is closed when it arrives rather than kept.</summary>
        public bool Closed;
        /// <summary>True when this connection is an ephemeral team cloud host (never stored in PairedPeerStore, never auto-retried).</summary>
        public bool IsEphemeralTeam;
        /// <summary>True when team access was revoked or rejected (403 / NotAllowed); prevents any background retry.</summary>
        public bool AccessRevoked;
        /// <summary>Optional display name for ephemeral team hosts not stored in PairedPeerStore.</summary>
        public string? DisplayName;
    }

    /// <param name="identity">This device's key (read from its keystore on first use).</param>
    /// <param name="hosts">Where the paired hosts are kept; made on first use.</param>
    /// <param name="description">What this device calls itself to a host.</param>
    /// <param name="hello">What this app says about itself to a host.</param>
    /// <param name="relay">This device's sign-in at a relay, when it may use one.</param>
    public RemoteHostConnections(Func<Task<DeviceIdentity>> identity, Func<PairedPeerStore> hosts, Func<DeviceDescription> description, HelloMessage hello, IRelayGate? relay = null)
    {
        (_identity, _description, _hello, _relay) = (identity, description, hello, relay);
        Dial = DialAsync;
        _hosts = new Lazy<PairedPeerStore>(hosts);
    }

    /// <summary>The registry of transport providers used to dial non-relay addresses (<c>ws://</c>, <c>wss://</c>, <c>quic://</c>, etc.).</summary>
    public TransportRegistry Transports { get; } = TransportRegistry.CreateDefault();

    /// <summary>How a transport to an address is opened; replaced in tests.</summary>
    public Func<Uri, CancellationToken, Task<IMessageTransport>> Dial { get; set; }

    /// <summary>Optional controller-side reverse LLM API proxy handler attached automatically to every connected host.</summary>
    public RemoteLlmProxyHandler? LlmProxy { get; set; }

    private async Task<IMessageTransport> DialAsync(Uri address, CancellationToken cancellationToken)
    {
        if (address.Scheme != RelayScheme) return await Transports.ConnectAsync(address, cancellationToken).ConfigureAwait(false);
        if (_relay is null) throw new IOException("No relay is set up on this computer.");
        var relay = await _relay.GetAsync(false, cancellationToken).ConfigureAwait(false) ?? throw new IOException("This computer is not signed in to a relay.");
        try
        {
            return await RelayDialer.ConnectAsync(relay, address.Host, progress => CloudHostWaking?.Invoke(address.Host, progress), cancellationToken).ConfigureAwait(false);
        }
        catch (RelayException e) when (e.Failure == RelayFailure.Unauthorized)
        {
            // The token may only have run out a moment ago: once more with one made anew. Refused again, this computer is signed out.
            relay = await _relay.GetAsync(true, relay.Token, cancellationToken).ConfigureAwait(false) ?? throw new IOException("This computer was signed out of the relay. Sign in again in the settings.", e);
            return await RelayDialer.ConnectAsync(relay, address.Host, progress => CloudHostWaking?.Invoke(address.Host, progress), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The address of a host through the relay this computer uses.</summary>
    public static Uri RelayAddress(string hostId) => new($"{RelayScheme}://{hostId}");

    /// <summary>True while the live connection to the host goes through the relay.</summary>
    public bool IsThroughRelay(string hostId)
    {
        lock (_gate) return _links.GetValueOrDefault(hostId) is { Client: not null, ThroughRelay: true };
    }

    /// <summary>
    /// Resolves the active relay's advertised STUN endpoint (if any) from <c>GET /v1/info</c>, for automatic
    /// internet WebRTC P2P upgrades via <see cref="RemoteHostClient.UpgradeToP2pAsync"/>.
    /// </summary>
    public async Task<System.Net.IPEndPoint?> ResolveRelayStunEndPointAsync(CancellationToken cancellationToken = default)
    {
        if (_relay is null) return null;
        try
        {
            var endpoint = await _relay.GetAsync(false, cancellationToken).ConfigureAwait(false);
            if (endpoint is null) return null;
            var info = await RelayCapabilitiesCache.GetAsync(endpoint.Url, cancellationToken).ConfigureAwait(false);
            return info is null ? null : await info.ResolveStunEndPointAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is RelayException or IOException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested) throw;
            return null;
        }
    }

    /// <summary>The hosts this computer is paired with.</summary>
    public PairedPeerStore Hosts => _hosts.Value;

    /// <summary>A host connected, disconnected or failed to connect; the argument is its id. Raised on any thread.</summary>
    public event Action<string>? StateChanged;
    /// <summary>A hibernated Octopus Cloud host is waking up in response to a tunnel request.</summary>
    public event Action<string, CloudWakeProgress>? CloudHostWaking;
    /// <summary>A connected host says its projects or items changed.</summary>
    public event Action<string>? WorkspaceChanged;
    /// <summary>The cached agent catalog changed. Raised on any thread, separately from workspace activity.</summary>
    public event Action<string>? AgentsChanged;
    /// <summary>A connected host says one item's title or activity changed.</summary>
    public event Action<string, ItemMessage>? ItemChanged;

    public RemoteHostState StateOf(string hostId)
    {
        lock (_gate)
        {
            return !_links.TryGetValue(hostId, out var link) ? RemoteHostState.Disconnected
                : link.Client is not null ? RemoteHostState.Connected
                : link.Connecting is not null || link.Retrying ? RemoteHostState.Connecting
                : RemoteHostState.Disconnected;
        }
    }

    /// <summary>Why the last attempt to reach the host failed; null when it worked or none was made.</summary>
    public string? ErrorOf(string hostId)
    {
        lock (_gate) return _links.GetValueOrDefault(hostId)?.Error;
    }

    /// <summary>The live connection to a host, or null.</summary>
    public RemoteHostClient? ClientOf(string hostId)
    {
        lock (_gate) return _links.GetValueOrDefault(hostId)?.Client;
    }

    /// <summary>Ids of hosts that currently have an active live connection.</summary>
    public IReadOnlyList<string> ConnectedHostIds()
    {
        lock (_gate)
        {
            return [.. _links.Where(kv => kv.Value.Client is not null).Select(kv => kv.Key)];
        }
    }

    /// <summary>The agents the host offers, as of the last connection or refresh.</summary>
    public IReadOnlyList<AgentMessage> AgentsOf(string hostId)
    {
        lock (_gate) return _links.GetValueOrDefault(hostId)?.Agents ?? [];
    }

    /// <summary>True while this host's agent catalog is currently being loaded or re-scanned.</summary>
    public bool IsRefreshingAgents(string hostId)
    {
        lock (_gate) return _links.GetValueOrDefault(hostId) is { Client: not null } link && (link.AgentsLoading || link.AgentsRescanning);
    }

    /// <summary>
    /// Reloads the agents offered by a connected host. When <paramref name="rescan"/> is true, asks the host to
    /// re-scan installed agents (including refreshing its login shell environment) before replying. Concurrent calls
    /// for the same host are coalesced; <paramref name="minInterval"/> skips redundant rescans within the cooldown.
    /// </summary>
    public Task<IReadOnlyList<AgentMessage>> RefreshAgentsAsync(
        string hostId,
        bool rescan = true,
        TimeSpan? minInterval = null,
        CancellationToken cancellationToken = default)
    {
        Task<IReadOnlyList<AgentMessage>> task;
        TaskCompletionSource<IReadOnlyList<AgentMessage>>? createdTcs = null;
        RemoteHostClient? targetClient = null;
        long generation = 0;
        lock (_gate)
        {
            if (!_links.TryGetValue(hostId, out var link) || link.Client is not { } client)
            {
                return Task.FromResult<IReadOnlyList<AgentMessage>>([]);
            }
            if (link.AgentsRefreshTask is { } active && (!rescan || link.AgentsRescanning))
            {
                task = active;
            }
            else if (rescan
                && minInterval is { } interval
                && link.AgentsRescannedAt != default
                && DateTimeOffset.UtcNow - link.AgentsRescannedAt < interval)
            {
                return Task.FromResult(link.Agents);
            }
            else
            {
                generation = ++link.AgentsRefreshGeneration;
                link.AgentsLoading = true;
                link.AgentsRescanning = rescan;
                createdTcs = new TaskCompletionSource<IReadOnlyList<AgentMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
                task = link.AgentsRefreshTask = createdTcs.Task;
                targetClient = client;
            }
        }
        if (createdTcs is not null && targetClient is not null)
        {
            AgentsChanged?.Invoke(hostId);
            _ = RunRefreshAgentsAsync(hostId, targetClient, rescan, generation, createdTcs);
        }
        return task.WaitAsync(cancellationToken);
    }

    public string HostName(string hostId)
    {
        if (Hosts.Find(hostId) is { Name: { Length: > 0 } pairedName }) return pairedName;
        lock (_gate)
        {
            if (_links.TryGetValue(hostId, out var link) && !string.IsNullOrWhiteSpace(link.DisplayName))
            {
                return link.DisplayName!;
            }
        }
        return hostId;
    }

    /// <summary>True when <paramref name="hostId"/> is an ephemeral team cloud host connection.</summary>
    public bool IsTeamHost(string hostId)
    {
        lock (_gate) return _links.TryGetValue(hostId, out var link) && link.IsEphemeralTeam;
    }

    /// <summary>True when team access to <paramref name="hostId"/> was explicitly revoked (403 / NotAllowed).</summary>
    public bool IsTeamAccessRevoked(string hostId)
    {
        lock (_gate) return _links.TryGetValue(hostId, out var link) && link.AccessRevoked;
    }

    /// <summary>Effective team access level (<c>viewer</c>, <c>operator</c>, <c>maintainer</c>) for a connected team host, or null.</summary>
    public string? TeamAccessLevelOf(string hostId)
    {
        lock (_gate) return _links.GetValueOrDefault(hostId)?.Client?.TeamAuth?.AccessLevel;
    }

    /// <summary>True when <paramref name="hostId"/> is currently connected as a read-only team <c>viewer</c>.</summary>
    public bool IsTeamReadOnlyViewer(string hostId)
    {
        lock (_gate) return _links.GetValueOrDefault(hostId)?.Client?.IsTeamReadOnlyViewer == true;
    }

    /// <summary>
    /// Adopts an already-authenticated ephemeral team cloud host <see cref="RemoteHostClient"/> without persisting it
    /// into <see cref="PairedPeerStore"/> and without enabling infinite background reconnects.
    /// </summary>
    public void AdoptEphemeralTeamClient(string hostId, RemoteHostClient client, string? displayName = null, bool throughRelay = true)
    {
        if (string.IsNullOrWhiteSpace(hostId)) throw new ArgumentException("Host id is required.", nameof(hostId));
        ArgumentNullException.ThrowIfNull(client);

        RemoteHostClient? previous = null;
        Link link;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_links.TryGetValue(hostId, out var existing))
            {
                previous = existing.Client;
                existing.Client = null;
                existing.Wanted = false;
                existing.Retrying = false;
                existing.Closed = true;
            }
            link = new Link
            {
                IsEphemeralTeam = true,
                AccessRevoked = false,
                Wanted = false,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? client.HostDescription.Name : displayName.Trim(),
            };
            _links[hostId] = link;
        }
        if (previous is not null && !ReferenceEquals(previous, client))
        {
            _ = previous.DisposeAsync().AsTask();
        }
        Adopt(hostId, link, client, throughRelay);
    }

    /// <summary>
    /// Gracefully transitions a team host link to revoked/disconnected state and prevents any automatic retry.
    /// </summary>
    public void MarkTeamAccessRevoked(string hostId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(hostId)) return;
        RemoteHostClient? active = null;
        lock (_gate)
        {
            if (!_links.TryGetValue(hostId, out var link))
            {
                link = new Link { IsEphemeralTeam = true };
                _links[hostId] = link;
            }
            active = link.Client;
            link.Client = null;
            link.Connecting = null;
            link.Wanted = false;
            link.Retrying = false;
            link.Closed = true;
            link.AccessRevoked = true;
            link.Error = string.IsNullOrWhiteSpace(reason) ? "Team access was revoked." : reason.Trim();
        }
        if (active is not null)
        {
            _ = active.DisposeAsync().AsTask();
        }
        StateChanged?.Invoke(hostId);
    }

    /// <summary>What this device calls itself to a host.</summary>
    public DeviceDescription Description => _description();

    /// <summary>Starts following saved hosts once, and keeps newly paired connections wanted as well.
    /// Explicit disconnect still stops retries for that host.</summary>
    public void FollowPairedHosts()
    {
        lock (_gate)
        {
            if (_disposed || _followPairedHosts) return;
            _followPairedHosts = true;
        }
        foreach (var peer in Hosts.Peers) _ = StartFollowingAsync(peer.Id);
    }

    private async Task StartFollowingAsync(string hostId)
    {
        try { await ConnectAsync(hostId).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // ConnectCoreAsync already publishes the failure and schedules the next attempt.
        }
    }

    /// <summary>
    /// The connection to a paired host, made when there is none. From now on the host is wanted: a connection that
    /// drops is made again. Throws when the host cannot be reached now (it is still retried in the background).
    /// </summary>
    public Task<RemoteHostClient> ConnectAsync(string hostId)
    {
        Task<RemoteHostClient> connecting;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_links.TryGetValue(hostId, out var link)) _links[hostId] = link = new Link();
            link.Wanted = true;
            if (link.Client is { } client) return Task.FromResult(client);
            if (link.Connecting is { } pending) return pending;
            connecting = link.Connecting = ConnectCoreAsync(hostId, link);
        }
        StateChanged?.Invoke(hostId);
        return connecting;
    }

    /// <summary>
    /// Forces an immediate reconnect for a paired host: if an existing dial is stuck in flight it is cancelled, if a
    /// live client is unresponsive it is dropped, and a fresh dial starts immediately without waiting for backoff.
    /// </summary>
    public async Task<RemoteHostClient> ReconnectAsync(string hostId)
    {
        RemoteHostClient? activeClient = null;
        CancellationTokenSource? stuckCts = null;
        Task<RemoteHostClient>? oldConnecting = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_links.TryGetValue(hostId, out var existing))
            {
                activeClient = existing.Client;
                if (activeClient is null && existing.Connecting is not null)
                {
                    stuckCts = existing.ConnectingCts;
                    oldConnecting = existing.Connecting;
                    existing.Connecting = null;
                    existing.ConnectingCts = null;
                }
            }
        }

        if (activeClient is not null)
        {
            try
            {
                using var pingCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await activeClient.PingAsync(pingCts.Token).ConfigureAwait(false);
                return activeClient;
            }
            catch (Exception)
            {
                OnLost(hostId, activeClient);
                _ = Task.Run(() => activeClient.DisposeAsync().AsTask());
            }
        }

        if (stuckCts is not null)
        {
            try { stuckCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        if (oldConnecting is not null)
        {
            _ = oldConnecting.ContinueWith(static t =>
            {
                if (t.IsCompletedSuccessfully) _ = t.Result.DisposeAsync().AsTask();
                else _ = t.Exception;
            }, TaskScheduler.Default);
        }

        WakeRetries();
        return await ConnectAsync(hostId).ConfigureAwait(false);
    }

    /// <summary>Pauses background retry loops while the app is suspended/backgrounded on mobile.</summary>
    public void PauseRetries()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _retriesPaused = true;
        }
    }

    /// <summary>Resumes background retry loops and wakes any sleeping retry immediately.</summary>
    public void ResumeRetries()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _retriesPaused = false;
        }
        WakeRetries();
    }

    private void WakeRetries()
    {
        CancellationTokenSource oldWake;
        lock (_gate)
        {
            if (_disposed) return;
            oldWake = _retryWake;
            _retryWake = new CancellationTokenSource();
        }
        try { oldWake.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { oldWake.Dispose(); }
    }

    /// <summary>
    /// Pairs with a host: <paramref name="target"/> is where it listens (<c>192.168.1.5:47600</c>, <c>ws://…</c>), then
    /// <paramref name="onPending"/> gets the six digits to compare with the ones on the host; or a pairing link, which
    /// needs no comparing. Returns the host, now remembered. Throws <see cref="HandshakeException"/> when the host
    /// refuses, <see cref="FormatException"/> when <paramref name="target"/> is neither.
    /// </summary>
    public async Task<PairedPeer> PairAsync(string target, Action<string>? onPending, CancellationToken cancellationToken = default)
    {
        var link = PairingLink.TryParse(target);
        var addresses = link is not null
            ? link.Addresses.Select(ParseAddress).OfType<Uri>().ToList()
            : ParseAddress(target) is { } typed ? [typed] : [];
        if (addresses.Count == 0) throw new FormatException("Not an address or a pairing link.");
        var identity = await _identity().ConfigureAwait(false);
        var expected = link is null ? PeerExpectation.AnyForPairing : PeerExpectation.WithFingerprint(link.Fingerprint);
        var options = new ConnectOptions { RequestPairing = true, Token = link?.Token ?? default, OnPending = onPending };

        // Single address: dial directly without racing overhead.
        if (addresses.Count == 1)
        {
            var address = addresses[0];
            var transport = await Dial(address, cancellationToken).ConfigureAwait(false);
            var client = await RemoteHostClient.ConnectAsync(transport, identity, Description, expected, _hello, options, cancellationToken).ConfigureAwait(false);
            return CompletePairing(address, client);
        }

        // Multiple addresses (e.g. a QR pairing link carrying several LAN IPs + relay): stagger-race the dial step so
        // an unreachable virtual NIC never stalls pairing behind a long TCP timeout, then run the handshake on the
        // winning transport (keeping one-time token consumption strictly single-shot).
        using var race = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var dialStagger = TimeSpan.FromMilliseconds(350);
        var dialTasks = addresses.Select((address, index) => DialCandidateAsync(address, index, race.Token)).ToList();
        Exception? last = null;
        while (dialTasks.Count > 0)
        {
            var finished = await Task.WhenAny(dialTasks).ConfigureAwait(false);
            dialTasks.Remove(finished);
            if (!finished.IsCompletedSuccessfully)
            {
                var ex = finished.IsCanceled ? new OperationCanceledException(cancellationToken) : finished.Exception!.InnerException;
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw ex;
                last = ex;
                continue;
            }
            var (address, transport) = finished.Result;
            race.Cancel();
            foreach (var other in dialTasks)
            {
                _ = other.ContinueWith(static late =>
                {
                    if (late.IsCompletedSuccessfully) _ = late.Result.Transport.DisposeAsync().AsTask();
                    else _ = late.Exception;
                }, TaskScheduler.Default);
            }
            var client = await RemoteHostClient.ConnectAsync(transport, identity, Description, expected, _hello, options, cancellationToken).ConfigureAwait(false);
            return CompletePairing(address, client);
        }
        cancellationToken.ThrowIfCancellationRequested();
        throw new IOException(last?.Message ?? "The host cannot be reached.", last);

        async Task<(Uri Address, IMessageTransport Transport)> DialCandidateAsync(Uri address, int index, CancellationToken token)
        {
            if (index > 0) await Task.Delay(dialStagger * index, token).ConfigureAwait(false);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(ConnectLimit);
            var transport = await Dial(address, limit.Token).ConfigureAwait(false);
            return (address, transport);
        }

        PairedPeer CompletePairing(Uri address, RemoteHostClient client)
        {
            // The way through the relay is not an address of the host's: it is tried for every host while a relay is set up.
            var peer = Hosts.Add(client.Host, client.HostDescription, address.Scheme == RelayScheme ? [] : [address.ToString()]);
            Link hostLink;
            lock (_gate)
            {
                if (!_links.TryGetValue(peer.Id, out var existing)) _links[peer.Id] = hostLink = new Link();
                else hostLink = existing;
            }
            Adopt(peer.Id, hostLink, client, address.Scheme == RelayScheme, address);
            return peer;
        }
    }

    /// <summary>
    /// Gets into a computer of the same account with its access password (design/16-账号设备与访问密码.md): through
    /// the relay, to the device id the account's list named. The host is remembered as paired, so the password is
    /// asked only once. Throws <see cref="HandshakeException"/> with <see cref="HandshakeStatus.WrongPassword"/>,
    /// <see cref="HandshakeStatus.PasswordLocked"/> or <see cref="HandshakeStatus.PairingClosed"/> (password access is
    /// off there) when the host turns it away, <see cref="HandshakeFailure.WrongPeer"/> when what answered could not
    /// prove the password; <see cref="ArgumentException"/> when <paramref name="password"/> is not eight letters and
    /// digits; <see cref="IOException"/> when the host cannot be reached.
    /// </summary>
    public async Task<PairedPeer> AccessWithPasswordAsync(string hostId, string password, CancellationToken cancellationToken = default)
    {
        if (AccessPassword.Normalize(password) is null) throw new ArgumentException("An access password is eight letters and digits.", nameof(password));
        if (_relay is null || !await _relay.IsUsableAsync().ConfigureAwait(false)) throw new IOException("This device is not signed in: the computer can only be reached through the account's relay.");
        var identity = await _identity().ConfigureAwait(false);
        var address = RelayAddress(hostId);
        IMessageTransport transport;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            limit.CancelAfter(ConnectLimit);
            try { transport = await Dial(address, limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new IOException("The computer did not answer in time."); }
            catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException) { throw new IOException(e.Message, e); }
        }
        var options = new ConnectOptions { Password = password };
        RemoteHostClient client;
        try
        {
            // The key derivation of the password takes a moment on each side: no tight limit on top of the host's own.
            client = await RemoteHostClient.ConnectAsync(transport, identity, Description, PeerExpectation.WithDeviceId(hostId), _hello, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is RemoteException or System.Net.WebSockets.WebSocketException)
        {
            throw new IOException(e.Message, e);
        }
        var peer = Hosts.Add(client.Host, client.HostDescription, [], PairedVia.Password);
        Link hostLink;
        lock (_gate)
        {
            if (!_links.TryGetValue(peer.Id, out var existing)) _links[peer.Id] = hostLink = new Link();
            else hostLink = existing;
        }
        Adopt(peer.Id, hostLink, client, throughRelay: true);
        return peer;
    }

    /// <summary>
    /// Connects to an Octopus Cloud host belonging to the same account without requiring manual pairing or an access
    /// password (design/cloud/01 §7.2). When already remembered locally, delegates to <see cref="ConnectAsync"/>;
    /// otherwise dials through the relay (allowing up to 65s for a hibernated container to wake), completes the
    /// account-trusted handshake, and remembers the host with <see cref="PairedVia.Account"/>.
    /// </summary>
    public async Task<RemoteHostClient> ConnectCloudAsync(string hostId, CancellationToken cancellationToken = default)
    {
        if (Hosts.Find(hostId) is not null)
        {
            return await ConnectAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_relay is null || !await _relay.IsUsableAsync().ConfigureAwait(false))
        {
            throw new IOException("This device is not signed in: cloud hosts can only be reached through the account's relay.");
        }

        Task<RemoteHostClient> connecting;
        Link hostLink;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_links.TryGetValue(hostId, out hostLink!)) _links[hostId] = hostLink = new Link();
            hostLink.Wanted = true;
            if (hostLink.Client is { } existingClient) return existingClient;
            if (hostLink.Connecting is { } pending)
            {
                connecting = pending;
            }
            else
            {
                connecting = hostLink.Connecting = ConnectCloudCoreAsync(hostId, hostLink);
            }
        }
        StateChanged?.Invoke(hostId);
        return await connecting.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<RemoteHostClient> ConnectCloudCoreAsync(string hostId, Link link)
    {
        using var connectCts = new CancellationTokenSource(CloudRelayConnectLimit);
        lock (_gate)
        {
            if (link.Closed)
            {
                connectCts.Cancel();
            }
            else
            {
                link.ConnectingCts = connectCts;
            }
        }
        try
        {
            var identity = await _identity().ConfigureAwait(false);
            var address = RelayAddress(hostId);
            IMessageTransport transport;
            try
            {
                transport = await Dial(address, connectCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new IOException("The cloud host did not answer in time.");
            }
            catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException)
            {
                throw new IOException(e.Message, e);
            }

            RemoteHostClient client;
            try
            {
                client = await RemoteHostClient.ConnectAsync(
                    transport,
                    identity,
                    Description,
                    PeerExpectation.WithDeviceId(hostId),
                    _hello,
                    new ConnectOptions(),
                    connectCts.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is RemoteException or System.Net.WebSockets.WebSocketException)
            {
                throw new IOException(e.Message, e);
            }

            Hosts.Add(client.Host, client.HostDescription, [], PairedVia.Account);
            Adopt(hostId, link, client, throughRelay: true);
            return client;
        }
        catch (Exception e)
        {
            bool retry;
            lock (_gate)
            {
                if (ReferenceEquals(link.ConnectingCts, connectCts))
                {
                    link.Connecting = null;
                    link.ConnectingCts = null;
                }
                link.Error = e.Message;
                retry = link.Wanted && !link.Retrying && !link.Closed && !_disposed && _links.ContainsKey(hostId);
                if (retry) link.Retrying = true;
            }
            if (retry) _ = RetryAsync(hostId, link);
            StateChanged?.Invoke(hostId);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(link.ConnectingCts, connectCts)) link.ConnectingCts = null;
            }
        }
    }

    /// <summary>Ends every connection and stops asking for the hosts; who is paired is kept. Connecting again starts over.</summary>
    public async Task DisconnectAllAsync()
    {
        List<(string Id, RemoteHostClient? Client, Task<RemoteHostClient>? Connecting, CancellationTokenSource? ConnectingCts)> links;
        lock (_gate)
        {
            links = new List<(string, RemoteHostClient?, Task<RemoteHostClient>?, CancellationTokenSource?)>(_links.Count);
            foreach (var (id, link) in _links)
            {
                link.Wanted = false;
                link.Retrying = false;
                link.Closed = true;
                var client = link.Client;
                link.Client = null;
                var cts = link.ConnectingCts;
                link.ConnectingCts = null;
                links.Add((id, client, link.Connecting, cts));
            }
            _links.Clear();
        }
        foreach (var (id, _, _, cts) in links)
        {
            try { cts?.Cancel(); }
            catch (ObjectDisposedException) { }
            StateChanged?.Invoke(id);
        }
        foreach (var (_, initialClient, connecting, _) in links)
        {
            var client = initialClient;
            if (client is null && connecting is not null)
            {
                try { client = await connecting.ConfigureAwait(false); }
                catch (Exception e) when (e is IOException or HandshakeException or RemoteException
                                              or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException
                                              or OperationCanceledException or ObjectDisposedException)
                { }
            }
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ends the connection to one host and stops asking for it; who is paired is kept. Something that shows the host
    /// (a project, a terminal) connects it again when it is next needed.
    /// </summary>
    public async Task DisconnectAsync(string hostId)
    {
        Task<RemoteHostClient>? connecting;
        CancellationTokenSource? connectingCts;
        RemoteHostClient? client;
        lock (_gate)
        {
            if (!_links.Remove(hostId, out var link)) return;
            link.Wanted = false;
            link.Retrying = false;
            link.Closed = true;
            client = link.Client;
            link.Client = null;
            connecting = link.Connecting;
            connectingCts = link.ConnectingCts;
            link.ConnectingCts = null;
        }
        try { connectingCts?.Cancel(); }
        catch (ObjectDisposedException) { }
        StateChanged?.Invoke(hostId);
        // A connection being made is taken when it arrives, so that it can be closed too.
        if (client is null && connecting is not null)
        {
            try { client = await connecting.ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or HandshakeException or RemoteException
                                          or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException
                                          or OperationCanceledException or ObjectDisposedException)
            { }
        }
        if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Forgets a host and ends the connection to it.</summary>
    public async Task RemoveHostAsync(string hostId)
    {
        await DisconnectAsync(hostId).ConfigureAwait(false);
        Hosts.Remove(hostId);
        StateChanged?.Invoke(hostId);
    }

    /// <summary>
    /// An address as people type it: <c>host:port</c>, <c>ws://host:port</c>, <c>quic://host:port</c>, or a host alone (then the default port);
    /// or a host through the relay (<c>octopus-relay://id</c>, as a pairing link carries it). Null when it is none of these.
    /// </summary>
    public static Uri? ParseAddress(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0 || trimmed.Contains(' ')) return null;
        if (trimmed.StartsWith(RelayScheme + "://", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(trimmed, UriKind.Absolute, out var relay) && relay.Host.Length == 26 && relay.Host.All(char.IsAsciiLetterOrDigit) ? relay : null;
        }
        if (!trimmed.Contains("://", StringComparison.Ordinal)) trimmed = "ws://" + trimmed;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss" or QuicTransportProvider.SchemeName) || uri.Host.Length == 0) return null;
        return uri.IsDefaultPort && uri.Scheme is "ws" or QuicTransportProvider.SchemeName
            ? new UriBuilder(uri) { Port = Octopus.Core.Settings.RemoteSettings.DefaultLanPort }.Uri
            : uri;
    }

    /// <summary>
    /// Wakes sleeping retry loops, optionally cancels stuck in-flight dials, and probes every currently connected host
    /// with a short ping. Any connection that became half-open while suspended or changing networks is dropped right
    /// away so callers reconnect without waiting for OS TCP timeouts or long retry backoffs.
    /// </summary>
    public async Task ProbeAndReconnectAsync(TimeSpan? pingTimeout = null, bool cancelStuckConnecting = true)
    {
        List<(string HostId, RemoteHostClient Client)> active;
        List<CancellationTokenSource> stuckDials = [];
        CancellationTokenSource oldWake;
        lock (_gate)
        {
            if (_disposed) return;
            active = [.. _links
                .Where(pair => pair.Value.Client is not null)
                .Select(pair => (pair.Key, pair.Value.Client!))];
            if (cancelStuckConnecting)
            {
                foreach (var link in _links.Values)
                {
                    if (link.Client is null && link.ConnectingCts is { } cts)
                    {
                        stuckDials.Add(cts);
                    }
                }
            }
            oldWake = _retryWake;
            _retryWake = new CancellationTokenSource();
        }
        foreach (var cts in stuckDials)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        try { oldWake.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { oldWake.Dispose(); }

        if (active.Count == 0) return;
        var limit = pingTimeout ?? TimeSpan.FromSeconds(3);
        await Task.WhenAll(active.Select(item => ProbeOneAsync(item.HostId, item.Client, limit))).ConfigureAwait(false);
    }

    private async Task ProbeOneAsync(string hostId, RemoteHostClient client, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await client.PingAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Half-open or dead after backgrounding: mark lost right away and dispose in the background.
            OnLost(hostId, client);
            _ = Task.Run(() => client.DisposeAsync().AsTask());
            return;
        }
        await PreferLanAsync(hostId, client).ConfigureAwait(false);
    }

    public void Dispose()
    {
        List<RemoteHostClient> clients;
        List<CancellationTokenSource> connectingCts;
        CancellationTokenSource wake;
        lock (_gate)
        {
            _disposed = true;
            clients = [.. _links.Values.Select(link => link.Client).OfType<RemoteHostClient>()];
            connectingCts = [.. _links.Values.Select(link => link.ConnectingCts).OfType<CancellationTokenSource>()];
            _links.Clear();
            wake = _retryWake;
        }
        foreach (var cts in connectingCts)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        try { wake.Cancel(); }
        catch (ObjectDisposedException) { }
        finally { wake.Dispose(); }
        foreach (var client in clients) _ = client.DisposeAsync().AsTask();
    }

    private async Task<RemoteHostClient> ConnectCoreAsync(string hostId, Link link)
    {
        // Off the caller's thread: the first await may be the keystore.
        await Task.Yield();
        using var all = new CancellationTokenSource();
        lock (_gate)
        {
            if (link.Closed)
            {
                all.Cancel();
            }
            else
            {
                link.ConnectingCts = all;
            }
        }
        try
        {
            var host = Hosts.Find(hostId) ?? throw new IOException("This computer is not paired with that host.");
            var key = host.Key() ?? throw new IOException("The host's stored key is unreadable; pair with it again.");
            var isCloudPeer = string.Equals(host.Via, PairedVia.Account, StringComparison.Ordinal);
            var relayLimit = isCloudPeer ? CloudRelayConnectLimit : DesktopRelayConnectLimit;
            var identity = await _identity().ConfigureAwait(false);
            // Every way to the host: the addresses it was reached at before, then the relay when this computer uses one.
            // They are tried side by side, each a little after the one before it, and the first to answer is taken: a
            // laptop away from home does not sit out a dead local address before the relay gets its turn.
            var ways = host.Addresses.ToList().Select(text => (Text: (string?)text, Address: ParseAddress(text)))
                .Where(way => way.Address is { Scheme: not RelayScheme }).ToList();
            if (_relay is not null && await _relay.IsUsableAsync().ConfigureAwait(false)) ways.Add((null, RelayAddress(hostId)));
            var cachedWifi = _wifi;
            var cachedLan = ways.Count > 0 ? CachedLanRoute(host, cachedWifi) : null;
            if (cachedLan is not null && ways.Any(way => way.Address == cachedLan)) cachedLan = null;
            if (cachedLan is not null) ways.Insert(0, (null, cachedLan));
            var attempts = ways.Select((way, index) => AttemptAsync(way.Address!, way.Text, index)).ToList();
            Exception? last = null;
            while (attempts.Count > 0)
            {
                var done = await Task.WhenAny(attempts).ConfigureAwait(false);
                attempts.Remove(done);
                if (!done.IsCompletedSuccessfully)
                {
                    last = done.IsCanceled ? new OperationCanceledException() : done.Exception!.InnerException;
                    continue;
                }
                var (client, text, address) = done.Result;
                var learned = ReferenceEquals(address, cachedLan);
                if (learned && (!ReferenceEquals(cachedWifi, _wifi) || GetLanPreference(hostId) != true))
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    continue;
                }
                all.Cancel();
                // A slower way that still got through is not needed.
                foreach (var other in attempts)
                {
                    _ = other.ContinueWith(static late =>
                    {
                        if (late.IsCompletedSuccessfully) _ = late.Result.Client.DisposeAsync().AsTask();
                        else _ = late.Exception;
                    }, TaskScheduler.Default);
                }
                Hosts.Touch(hostId, client.HostDescription.Name, text);
                Adopt(hostId, link, client, address.Scheme == RelayScheme, address, wifi: learned ? cachedWifi : null);
                return client;
            }
            throw new IOException(last switch
            {
                OperationCanceledException => "The host did not answer in time.",
                null => "No address is known for this host.",
                _ => last.Message,
            }, last);

            async Task<(RemoteHostClient Client, string? Text, Uri Address)> AttemptAsync(Uri address, string? text, int index)
            {
                try
                {
                    if (index > 0)
                    {
                        // Cap relay stagger at one Stagger interval so multiple stale LAN IPs never delay off-LAN relay dials by seconds.
                        var originalIndex = cachedLan is null ? index : index - 1;
                        var delay = originalIndex == 0 ? Stagger / 2 : address.Scheme == RelayScheme ? Stagger : Stagger * originalIndex;
                        await Task.Delay(delay, all.Token).ConfigureAwait(false);
                    }
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(all.Token);
                    var learned = ReferenceEquals(address, cachedLan);
                    if (learned && (cachedWifi is null || !await cachedWifi.CanUseAsync().WaitAsync(all.Token).ConfigureAwait(false)
                        || !ReferenceEquals(cachedWifi, _wifi) || GetLanPreference(hostId) != true))
                    {
                        throw new IOException("Local network access is unavailable.");
                    }
                    limit.CancelAfter(learned ? LanDialLimit : address.Scheme == RelayScheme ? relayLimit : ConnectLimit);
                    var transport = await Dial(address, limit.Token).ConfigureAwait(false);
                    var client = await RemoteHostClient.ConnectAsync(transport, identity, Description, PeerExpectation.Paired(key), _hello, null, limit.Token).ConfigureAwait(false);
                    return (client, text, address);
                }
                catch (Exception e) when (e is HandshakeException or RemoteException or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException)
                {
                    // Told as one kind of failure to the loop above (which the callers of ConnectAsync expect).
                    throw new IOException(e.Message, e);
                }
            }
        }
        catch (Exception e)
        {
            bool retry;
            lock (_gate)
            {
                if (ReferenceEquals(link.ConnectingCts, all))
                {
                    link.Connecting = null;
                    link.ConnectingCts = null;
                }
                link.Error = e.Message;
                retry = link.Wanted && !link.Retrying && !link.Closed && !_disposed && _links.ContainsKey(hostId);
                if (retry) link.Retrying = true;
            }
            if (retry) _ = RetryAsync(hostId, link);
            StateChanged?.Invoke(hostId);
            throw;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(link.ConnectingCts, all)) link.ConnectingCts = null;
            }
        }
    }

    // A live client for a host: remembered, listened to, and replaced when it ends.
    private bool Adopt(string hostId, Link link, RemoteHostClient client, bool throughRelay = false, Uri? endpoint = null,
        RemoteHostClient? replacing = null, WifiLink? wifi = null)
    {
        long initialGeneration;
        var initialTcs = new TaskCompletionSource<IReadOnlyList<AgentMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            // The person disconnected while it was being made: it is closed rather than kept.
            if (link.Closed || !_links.TryGetValue(hostId, out var current) || !ReferenceEquals(current, link)
                || (replacing is not null && (_retriesPaused || GetLanPreference(hostId) != true
                    || !ReferenceEquals(link.Client, replacing) || !ReferenceEquals(wifi, _wifi)
                    || !replacing.CanChangeRoute || client.Completion.IsCompleted)))
            {
                _ = client.DisposeAsync().AsTask();
                return false;
            }
            link.Client = client;
            link.ActiveEndpoint = endpoint;
            link.LanPort = null;
            link.UsingLearnedLan = wifi is not null;
            link.ProbingWifi = null;
            link.Agents = [];
            if (!link.IsEphemeralTeam)
            {
                link.Wanted |= _followPairedHosts;
            }
            link.ThroughRelay = throughRelay;
            link.Connecting = null;
            link.Error = null;
            link.Retrying = false;
            initialGeneration = ++link.AgentsRefreshGeneration;
            link.AgentsLoading = true;
            link.AgentsRescanning = false;
            link.AgentsRescannedAt = default;
            link.AgentsRefreshTask = initialTcs.Task;
        }
        client.WorkspaceChanged += () => WorkspaceChanged?.Invoke(hostId);
        client.AgentCatalogChanged += () => InvalidateAgents(hostId, client);
        client.ItemChanged += item => ItemChanged?.Invoke(hostId, item);
        client.TeamAuthChanged += _ => StateChanged?.Invoke(hostId);
        LlmProxy?.Attach(hostId, client);
        _ = client.Completion.ContinueWith(_ => OnLost(hostId, client), TaskScheduler.Default);
        _ = RunRefreshAgentsAsync(hostId, client, rescan: false, initialGeneration, initialTcs);
        StateChanged?.Invoke(hostId);
        if (replacing is null) _ = PreferLanAsync(hostId, client);
        return true;
    }

    private static readonly TimeSpan AgentRefreshLimit = TimeSpan.FromSeconds(25);

    private async Task RunRefreshAgentsAsync(
        string hostId,
        RemoteHostClient client,
        bool rescan,
        long generation,
        TaskCompletionSource<IReadOnlyList<AgentMessage>> completion)
    {
        IReadOnlyList<AgentMessage> result = [];
        try
        {
            using var limit = new CancellationTokenSource(AgentRefreshLimit);
            var requestRescan = rescan;
            while (true)
            {
                lock (_gate)
                {
                    if (!_links.TryGetValue(hostId, out var link)
                        || !ReferenceEquals(link.Client, client)
                        || link.AgentsRefreshGeneration != generation)
                    {
                        return;
                    }
                    link.AgentsRefreshDirty = false;
                }
                var agents = await client.ListAgentsAsync(requestRescan, limit.Token).ConfigureAwait(false);
                // Only trigger a host-side rescan on the initial pass; a dirty retry only needs to read
                // the updated catalog, otherwise each rescan emits AgentCatalogChanged and loops until timeout.
                requestRescan = false;
                lock (_gate)
                {
                    if (!_links.TryGetValue(hostId, out var link)
                        || !ReferenceEquals(link.Client, client)
                        || link.AgentsRefreshGeneration != generation)
                    {
                        return;
                    }
                    // A change notification may precede the response to the request that started this read.
                    // Never publish a snapshot that is known stale; read once more and publish that instead.
                    if (link.AgentsRefreshDirty) continue;
                    link.Agents = agents;
                    if (rescan) link.AgentsRescannedAt = DateTimeOffset.UtcNow;
                    result = agents;
                }
                return;
            }
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            lock (_gate)
            {
                if (_links.TryGetValue(hostId, out var link) && ReferenceEquals(link.Client, client))
                {
                    result = link.Agents;
                }
            }
        }
        finally
        {
            var notify = false;
            lock (_gate)
            {
                if (_links.TryGetValue(hostId, out var link)
                    && ReferenceEquals(link.Client, client)
                    && link.AgentsRefreshGeneration == generation)
                {
                    link.AgentsLoading = false;
                    link.AgentsRescanning = false;
                    link.AgentsRefreshTask = null;
                    notify = true;
                }
            }
            try
            {
                if (notify) AgentsChanged?.Invoke(hostId);
            }
            finally
            {
                completion.TrySetResult(result);
            }
        }
    }

    /// <summary>
    /// The host says its agent catalog changed. When a read is in flight its result may predate the change,
    /// so it is marked dirty and reads once more instead of publishing; otherwise a silent refresh starts.
    /// Concurrent notifications coalesce into at most one extra read.
    /// </summary>
    private void InvalidateAgents(string hostId, RemoteHostClient client)
    {
        var start = false;
        lock (_gate)
        {
            if (_disposed || !_links.TryGetValue(hostId, out var link) || !ReferenceEquals(link.Client, client)) return;
            if (link.AgentsRefreshTask is not null)
            {
                link.AgentsRefreshDirty = true;
            }
            else
            {
                start = true;
            }
        }
        if (start) _ = RefreshAgentsAsync(hostId, rescan: false);
    }


    private void OnLost(string hostId, RemoteHostClient client)
    {
        bool retry;
        Link? link;
        lock (_gate)
        {
            if (!_links.TryGetValue(hostId, out link) || !ReferenceEquals(link.Client, client)) return;
            link.Client = null;
            link.AgentsLoading = false;
            link.AgentsRescanning = false;
            link.AgentsRescannedAt = default;
            link.AgentsRefreshTask = null;
            link.Error = link.AccessRevoked
                ? (link.Error ?? "Team access was revoked.")
                : "The connection to the host was lost.";
            retry = link.Wanted && !link.Retrying && !link.IsEphemeralTeam && !link.AccessRevoked && !_disposed;
            if (retry) link.Retrying = true;
        }
        StateChanged?.Invoke(hostId);
        if (retry) _ = RetryAsync(hostId, link);
    }

    // Again and again, with longer pauses, until it works or the host is no longer wanted: never gives up by itself.
    private async Task RetryAsync(string hostId, Link link)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                CancellationToken wakeToken;
                bool paused;
                lock (_gate)
                {
                    if (_disposed || !_links.TryGetValue(hostId, out var current) || !ReferenceEquals(current, link) || link.Client is not null || link.Closed)
                    {
                        return;
                    }
                    paused = _retriesPaused;
                    wakeToken = _retryWake.Token;
                }
                try
                {
                    var delay = paused ? Timeout.InfiniteTimeSpan : RetryPauses[Math.Min(attempt, RetryPauses.Length - 1)];
                    await Task.Delay(delay, wakeToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Woken by foreground resume, network change, user tap, or disposal: reset backoff and retry immediately.
                    attempt = 0;
                }
                Task<RemoteHostClient> connecting;
                lock (_gate)
                {
                    if (_disposed || !_links.TryGetValue(hostId, out var current) || !ReferenceEquals(current, link) || link.Client is not null || link.Closed)
                    {
                        return;
                    }
                    if (_retriesPaused) continue;
                    connecting = link.Connecting ??= ConnectCoreAsync(hostId, link);
                }
                try
                {
                    await connecting.ConfigureAwait(false);
                    return; // Adopt cleared Retrying
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or HttpRequestException or System.Security.Authentication.AuthenticationException or InvalidOperationException or UnauthorizedAccessException)
                {
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                link.Retrying = false;
            }
        }
    }
}
