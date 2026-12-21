using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;

namespace Octopus.Remote.Client;

public partial class RemoteHostConnections
{
    private static readonly TimeSpan LanProbeLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LanDialLimit = TimeSpan.FromSeconds(1);
    private static readonly IPNetwork[] PrivateRanges =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16")];
    private volatile WifiLink? _wifi;

    private sealed record WifiLink(IPAddress Address, int PrefixLength, long NetworkHandle, Func<Task<bool>>? EnsureAccessAsync)
    {
        public Task<bool> CanUseAsync() => EnsureAccessAsync?.Invoke() ?? Task.FromResult(true);

        public bool IsLocalEndpoint(Uri? address) => address is not null && IPAddress.TryParse(address.Host, out var ip) && Contains(ip);

        public bool Contains(IPAddress candidate)
        {
            if (candidate.AddressFamily != AddressFamily.InterNetwork || candidate.Equals(Address)
                || !PrivateRanges.Any(range => range.Contains(candidate)))
            {
                return false;
            }
            var mask = uint.MaxValue << (32 - PrefixLength);
            var local = BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());
            var remote = BinaryPrimitives.ReadUInt32BigEndian(candidate.GetAddressBytes());
            return (local & mask) == (remote & mask) && (remote & ~mask) != 0 && (remote & ~mask) != ~mask;
        }
    }

    public async Task SetWifiNetworkAsync(IPAddress? address, int prefixLength, long networkHandle = 0, Func<Task<bool>>? ensureAccessAsync = null)
    {
        var wifi = address is { AddressFamily: AddressFamily.InterNetwork } && prefixLength is >= 8 and <= 30
            && PrivateRanges.Any(range => range.Contains(address)) ? new WifiLink(address, prefixLength, networkHandle, ensureAccessAsync) : null;
        List<(string HostId, RemoteHostClient Client)> active;
        lock (_gate)
        {
            if (_disposed || _wifi == wifi) return;
            _wifi = wifi;
            if (_retriesPaused) return;
            active = [];
            foreach (var (hostId, link) in _links)
            {
                if (link.Client is not { } client || link.IsEphemeralTeam) continue;
                if (link.UsingLearnedLan || (wifi is not null && !wifi.IsLocalEndpoint(link.ActiveEndpoint)
                    && client.SupportsSystemMetrics && client.SupportsHostSettings && GetLanPreference(hostId) == true))
                {
                    active.Add((hostId, client));
                }
            }
        }
        await Task.WhenAll(active.Select(item => ProbeOneAsync(item.HostId, item.Client, LanProbeLimit))).ConfigureAwait(false);
    }

    private static bool IsStandardEndpoint(Uri? route) =>
        route is { Scheme: "ws", IsLoopback: false, Port: > 0, AbsolutePath: "/" or WebSocketTransport.Path, UserInfo: "", Query: "", Fragment: "" };

    private static bool? LanPreference(PairedPeer? peer)
    {
        if (peer is not { Kind: DeviceKind.Desktop, Via: not PairedVia.Account }) return null;
        return peer.PreferLan ?? (peer.Via != PairedVia.Password && peer.Addresses.All(text => IsStandardEndpoint(ParseAddress(text))));
    }

    public bool? GetLanPreference(string hostId) => LanPreference(Hosts.Find(hostId));

    public async Task SetLanPreferenceAsync(string hostId, bool enabled)
    {
        if (GetLanPreference(hostId) is null) return;
        Hosts.SetPreferLan(hostId, enabled);
        if (enabled && ClientOf(hostId) is { } client) await PreferLanAsync(hostId, client).ConfigureAwait(false);
    }

    private static Uri? CachedLanRoute(PairedPeer peer, WifiLink? wifi)
    {
        if (wifi is null || LanPreference(peer) != true
            || !Uri.TryCreate(peer.LastLanAddress, UriKind.Absolute, out var route)
            || !IsStandardEndpoint(route) || !wifi.IsLocalEndpoint(route))
        {
            return null;
        }
        return route;
    }

    private async Task PreferLanAsync(string hostId, RemoteHostClient current)
    {
        if (_wifi is not { } wifi || !current.SupportsSystemMetrics || !current.SupportsHostSettings
            || current.HostDescription.Kind != DeviceKind.Desktop || GetLanPreference(hostId) != true)
        {
            return;
        }
        Link link;
        lock (_gate)
        {
            if (_disposed || _retriesPaused || !_links.TryGetValue(hostId, out var active) || !ReferenceEquals(active.Client, current)
                || active.IsEphemeralTeam || active.UsingLearnedLan || wifi.IsLocalEndpoint(active.ActiveEndpoint)
                || !ReferenceEquals(_wifi, wifi) || ReferenceEquals(active.ProbingWifi, wifi))
            {
                return;
            }
            link = active;
            link.ProbingWifi = wifi;
        }
        try
        {
            using var query = new CancellationTokenSource(LanProbeLimit);
            var snapshot = await current.GetSystemMetricsAsync(new SystemMetricsRequestMessage
            {
                IncludeNetwork = true,
                IncludeCpu = false,
                IncludeMemory = false,
                IncludeDisk = false,
                IncludeProcesses = false,
            }, query.Token).ConfigureAwait(false);
            if (snapshot.Network is null) return;
            var candidates = snapshot.Network.Select(adapter => IPAddress.TryParse(adapter.Ipv4, out var ip) ? ip : null)
                .OfType<IPAddress>().Where(wifi.Contains).Distinct().Take(2).ToArray();
            if (candidates.Length == 0 || !StillEligible() || !await wifi.CanUseAsync().ConfigureAwait(false) || !StillEligible())
            {
                return;
            }
            var port = await GetListenerPortAsync().ConfigureAwait(false);
            if (port is <= 0 or > 65535) return;
            using var budget = new CancellationTokenSource(LanProbeLimit);
            foreach (var ip in candidates)
            {
                if (!StillEligible() || budget.IsCancellationRequested) return;
                var route = new UriBuilder("ws", ip.ToString(), port).Uri;
                RemoteHostClient next;
                try
                {
                    using var dial = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                    dial.CancelAfter(LanDialLimit);
                    var identity = await _identity().ConfigureAwait(false);
                    var transport = await Dial(route, dial.Token).ConfigureAwait(false);
                    next = await RemoteHostClient.ConnectAsync(transport, identity, Description, PeerExpectation.Paired(current.Host),
                        _hello, cancellationToken: dial.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (IsRouteFailure(error))
                {
                    continue;
                }
                for (var attempt = 0; attempt < 10 && !current.CanChangeRoute && !budget.IsCancellationRequested; attempt++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
                }
                if (!StillEligible() || next.Completion.IsCompleted)
                {
                    await next.DisposeAsync().ConfigureAwait(false);
                    return;
                }
                var adopted = Adopt(hostId, link, next, endpoint: route, replacing: current, wifi: wifi);
                if (adopted)
                {
                    await current.DisposeAsync().ConfigureAwait(false);
                    Hosts.Touch(hostId, verifiedLanAddress: route.AbsoluteUri);
                }
                else if (StillEligible())
                {
                    // Only cache when deferred for active streams/RPCs, never after disconnect, Wi-Fi loss, or opt-out.
                    Hosts.Touch(hostId, verifiedLanAddress: route.AbsoluteUri);
                }
                return;
            }
        }
        catch (Exception error) when (IsRouteFailure(error))
        {
            return;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(link.ProbingWifi, wifi) && ReferenceEquals(link.Client, current)) link.ProbingWifi = null;
            }
        }

        async Task<int> GetListenerPortAsync()
        {
            lock (_gate)
            {
                if (link.LanPort is { } known && ReferenceEquals(link.Client, current)) return known;
            }
            using var limit = new CancellationTokenSource(LanProbeLimit);
            var settings = await current.GetHostSettingsAsync(limit.Token).ConfigureAwait(false);
            if (!settings.LanEnabled) return 0;
            lock (_gate)
            {
                if (ReferenceEquals(link.Client, current)) link.LanPort = settings.LanPort;
            }
            return settings.LanPort;
        }

        bool StillEligible()
        {
            lock (_gate)
            {
                return !_disposed && !_retriesPaused && !link.Closed && ReferenceEquals(_wifi, wifi) && !current.Completion.IsCompleted
                    && ReferenceEquals(link.Client, current) && GetLanPreference(hostId) == true;
            }
        }
    }

    private static bool IsRouteFailure(Exception error) => error is IOException or SocketException or WebSocketException
        or HandshakeException or RemoteException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException
        or System.Text.Json.JsonException or TimeoutException;
}
