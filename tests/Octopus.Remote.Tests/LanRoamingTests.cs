using System.Collections.Concurrent;
using System.Net;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class LanRoamingTests
{
    private const string Original = "vpn.example.test";
    private const string Local = "192.168.42.80";
    private const int Port = 47701;
    private const int LanPort = 48731;
    private static readonly string LanEndpoint = $"ws://{Local}:{LanPort}/";
    private static readonly IPAddress Phone = IPAddress.Parse("192.168.41.19");
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task Wifi_arrival_upgrades_a_live_connection_and_caches_only_the_verified_address()
    {
        await using var fixture = new Network();
        var original = await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.Equal([Original, Local], fixture.Dials.ToArray());
        Assert.Equal(LanEndpoint, fixture.Peer.LastLanAddress);
        Assert.Equal($"ws://{Original}:{Port}/", Assert.Single(fixture.Peer.Addresses));
        Assert.NotSame(original, fixture.Current);
        await original.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await fixture.Current.PingAsync(TestContext.Current.CancellationToken);
        var request = Assert.Single(fixture.Queries);
        Assert.True(request.IncludeNetwork);
        Assert.False(request.IncludeMemory || request.IncludeCpu || request.IncludeProcesses || request.IncludeDisk);

        await fixture.Connections.DisconnectAsync(fixture.Peer.Id);
        fixture.Dials.Clear();
        await fixture.ConnectAsync();
        Assert.Equal([Local], fixture.Dials.ToArray());
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.41.19")]
    [InlineData("192.168.40.0")]
    [InlineData("192.168.43.255")]
    [InlineData("192.168.44.1")]
    [InlineData("100.77.1.2")]
    [InlineData("8.8.8.8")]
    [InlineData("::ffff:192.168.42.17")]
    [InlineData("other.local")]
    public async Task Unusable_or_off_link_addresses_are_never_dialled(string advertised)
    {
        await using var fixture = new Network { Advertised = advertised };
        var original = await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.Same(original, fixture.Current);
        Assert.Equal([Original], fixture.Dials.ToArray());
        Assert.Null(fixture.Peer.LastLanAddress);
    }

    [Fact]
    public async Task A_reused_DHCP_address_with_another_identity_cannot_displace_a_good_connection()
    {
        await using var fixture = new Network { WrongKey = true };
        var original = await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.Equal([Original, Local], fixture.Dials.ToArray());
        Assert.Null(fixture.Peer.LastLanAddress);
        Assert.Same(original, fixture.Current);
        await original.PingAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_stalled_LAN_dial_keeps_the_original_route_open()
    {
        await using var fixture = new Network { BlockLan = true };
        var original = await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22).WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Same(original, fixture.Current);
        Assert.Null(fixture.Peer.LastLanAddress);
        await original.PingAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_verified_but_stale_address_falls_back_to_the_original_route_and_learns_the_new_network()
    {
        await using var fixture = new Network { Advertised = "10.32.8.9" };
        fixture.Peer.LastLanAddress = LanEndpoint;
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        var original = await fixture.ConnectAsync();
        Assert.Equal([Local, Original], fixture.Dials.ToArray());
        await fixture.Connections.SetWifiNetworkAsync(IPAddress.Parse("10.32.8.19"), 24);
        Assert.Equal([Local, Original, fixture.Advertised], fixture.Dials.ToArray());
        Assert.NotSame(original, fixture.Current);
        Assert.Equal($"ws://{fixture.Advertised}:{LanPort}/", fixture.Peer.LastLanAddress);
        await fixture.Connections.DisconnectAsync(fixture.Peer.Id);
        await fixture.Connections.SetWifiNetworkAsync(null, 0);
        fixture.Dials.Clear();
        await fixture.ConnectAsync();
        Assert.Equal([Original], fixture.Dials.ToArray());
    }

    [Fact]
    public async Task Late_results_cannot_switch_routes_after_wifi_loss()
    {
        await using var fixture = new Network { HoldLan = true };
        var original = await fixture.ConnectAsync();
        var probing = fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        await fixture.DialStarted.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await fixture.Connections.SetWifiNetworkAsync(null, 0);
        fixture.Release.TrySetResult();
        await probing.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Same(original, fixture.Current);
        Assert.Null(fixture.Peer.LastLanAddress);
    }

    [Fact]
    public async Task An_older_host_is_not_asked_for_unsupported_metrics()
    {
        await using var fixture = new Network { SupportsMetrics = false };
        var original = await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.Same(original, fixture.Current);
        Assert.Empty(fixture.Queries);
        Assert.Equal([Original], fixture.Dials.ToArray());
    }

    [Fact]
    public async Task Wifi_at_startup_upgrades_then_restores_the_original_route_when_the_LAN_drops()
    {
        await using var fixture = new Network();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        var original = await fixture.ConnectAsync();
        await original.Completion.WaitAsync(Limit, TestContext.Current.CancellationToken);
        var lan = fixture.Current;
        Assert.NotSame(original, lan);
        Assert.Equal([Original, Local], fixture.Dials.ToArray());
        await fixture.Connections.SetWifiNetworkAsync(null, 0);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Connections.StateChanged += _ =>
        {
            if (fixture.Current is { } client && !ReferenceEquals(client, lan)) recovered.TrySetResult();
        };
        await lan.DisposeAsync();
        await recovered.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Equal([Original, Local, Original], fixture.Dials.ToArray());
        await fixture.Current.PingAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Denied_permission_blocks_both_cached_and_discovered_LAN_connections()
    {
        await using var fixture = new Network();
        fixture.Peer.LastLanAddress = LanEndpoint;
        var requests = 0;
        var denied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22, ensureAccessAsync: () =>
        {
            if (Interlocked.Increment(ref requests) == 2) denied.TrySetResult();
            return Task.FromResult(false);
        });
        var original = await fixture.ConnectAsync();
        await denied.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Same(original, fixture.Current);
        Assert.Equal([Original], fixture.Dials.ToArray());
    }

    [Fact]
    public async Task Same_subnet_on_a_different_wifi_is_rechecked_but_duplicate_events_are_ignored()
    {
        await using var fixture = new Network { Advertised = "10.0.0.2" };
        await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22, 100);
        fixture.Advertised = Local;
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22, 100);
        Assert.Single(fixture.Queries);
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22, 101);
        Assert.Equal([Original, Local], fixture.Dials.ToArray());
        Assert.Equal(LanEndpoint, fixture.Peer.LastLanAddress);
    }

    [Fact]
    public async Task Disconnect_during_discovery_does_not_resurrect_the_host()
    {
        await using var fixture = new Network { HoldLan = true };
        await fixture.ConnectAsync();
        var probing = fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        await fixture.DialStarted.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await fixture.Connections.DisconnectAsync(fixture.Peer.Id);
        fixture.Release.TrySetResult();
        await probing.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Null(fixture.Connections.ClientOf(fixture.Peer.Id));
        Assert.Null(fixture.Peer.LastLanAddress);
    }

    [Fact]
    public async Task An_in_flight_request_is_not_interrupted_by_a_faster_route()
    {
        await using var fixture = new Network();
        var original = await fixture.ConnectAsync();
        var request = original.ListProjectsAsync(TestContext.Current.CancellationToken);
        await fixture.RequestStarted.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.Same(original, fixture.Current);
        Assert.Equal(LanEndpoint, fixture.Peer.LastLanAddress);
        fixture.Release.TrySetResult();
        Assert.Empty(await request.WaitAsync(Limit, TestContext.Current.CancellationToken));
        await fixture.Connections.ProbeAndReconnectAsync();
        Assert.NotSame(original, fixture.Current);
    }

    [Fact]
    public void Restart_preserves_the_verified_address_and_original_endpoint_separately()
    {
        using var identity = DeviceIdentity.Create();
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "hosts.json");
            var store = new PairedPeerStore(path);
            var endpoint = $"ws://{Original}:{Port}/";
            var host = store.Add(identity.PublicKey, new DeviceDescription("Test host", DeviceKind.Desktop), [endpoint]);
            Assert.Null(new PairedPeerStore(path).Find(host.Id)?.LastLanAddress);
            store.Touch(host.Id, verifiedLanAddress: LanEndpoint);
            var loaded = new PairedPeerStore(path).Find(host.Id);
            Assert.NotNull(loaded);
            Assert.Equal(LanEndpoint, loaded.LastLanAddress);
            store.SetPreferLan(host.Id, false);
            var disabled = new PairedPeerStore(path).Find(host.Id);
            Assert.NotNull(disabled);
            Assert.False(disabled.PreferLan);
            Assert.Null(disabled.LastLanAddress);
            Assert.Equal(endpoint, Assert.Single(loaded.Addresses));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task A_relay_that_wins_the_race_can_also_discover_the_paired_desktop_on_wifi()
    {
        await using var fixture = new Network { UseRelay = true };
        await fixture.ConnectAsync();
        Assert.True(fixture.Connections.IsThroughRelay(fixture.Peer.Id));
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.False(fixture.Connections.IsThroughRelay(fixture.Peer.Id));
        Assert.Equal([Original, RemoteHostConnections.RelayScheme, Local], fixture.Dials.ToArray());
        Assert.Equal(LanEndpoint, fixture.Peer.LastLanAddress);
        await fixture.Current.PingAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("ws://127.0.0.1:47701/")]
    [InlineData("wss://100.88.12.7:47701/")]
    [InlineData("ws://100.88.12.7:47701/custom")]
    [InlineData("ws://100.88.12.7:47701/?custom=1")]
    public async Task Protected_endpoints_are_not_bypassed_by_default(string endpoint)
    {
        await using var fixture = new Network();
        fixture.Peer.Addresses = [endpoint];
        fixture.Peer.LastLanAddress = LanEndpoint;
        Assert.False(fixture.Connections.GetLanPreference(fixture.Peer.Id));
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        var original = await fixture.ConnectAsync();
        await fixture.Connections.ProbeAndReconnectAsync();
        Assert.Same(original, fixture.Current);
        Assert.Empty(fixture.Queries);
        Assert.Equal(new Uri(endpoint), Assert.Single(fixture.Routes));
    }

    [Theory]
    [InlineData("ws://10.44.2.31:47701/")]
    [InlineData("ws://172.23.5.6:50010/octopus/v1")]
    [InlineData("ws://100.94.21.7:47701/")]
    [InlineData("ws://203.0.113.18:49900/")]
    [InlineData("ws://desktop.example.test:47701/")]
    public async Task Any_standard_endpoint_can_upgrade_and_is_preserved_on_fallback(string endpoint)
    {
        await using var fixture = new Network();
        fixture.Peer.Addresses = [endpoint];
        var original = await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.NotSame(original, fixture.Current);
        Assert.Equal(LanEndpoint, fixture.Peer.LastLanAddress);
        Assert.Equal(endpoint, Assert.Single(fixture.Peer.Addresses));
        await fixture.Connections.DisconnectAsync(fixture.Peer.Id);
        await fixture.Connections.SetWifiNetworkAsync(null, 0);
        await fixture.ConnectAsync();
        Assert.Equal([new Uri(endpoint), new Uri(LanEndpoint), new Uri(endpoint)], fixture.Routes.ToArray());
    }

    [Fact]
    public async Task A_relay_only_pairing_returns_to_the_same_relay_when_a_cached_address_stalls()
    {
        await using var fixture = new Network { UseRelay = true };
        fixture.Peer.Addresses = [];
        await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.False(fixture.Connections.IsThroughRelay(fixture.Peer.Id));
        Assert.Empty(fixture.Peer.Addresses);
        Assert.Equal(LanEndpoint, fixture.Peer.LastLanAddress);
        await fixture.Connections.DisconnectAsync(fixture.Peer.Id);
        fixture.BlockLan = true;
        await fixture.ConnectAsync();
        Assert.True(fixture.Connections.IsThroughRelay(fixture.Peer.Id));
        Assert.Empty(fixture.Peer.Addresses);
        var relay = RemoteHostConnections.RelayAddress(fixture.Peer.Id);
        Assert.Equal([relay, new Uri(LanEndpoint), new Uri(LanEndpoint), relay], fixture.Routes.Take(4).ToArray());
        await fixture.Current.PingAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_relay_only_cache_cannot_grant_access_without_a_configured_route()
    {
        await using var fixture = new Network();
        fixture.Peer.Addresses = [];
        fixture.Peer.LastLanAddress = LanEndpoint;
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        await Assert.ThrowsAsync<IOException>(fixture.ConnectAsync);
        await fixture.Connections.DisconnectAsync(fixture.Peer.Id);
        Assert.Empty(fixture.Routes);
    }

    [Fact]
    public async Task A_bad_cached_identity_cannot_replace_the_original_route_on_reconnect()
    {
        await using var fixture = new Network { WrongKey = true };
        fixture.Peer.LastLanAddress = LanEndpoint;
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        var original = await fixture.ConnectAsync();
        Assert.Equal([Local, Original], fixture.Dials.Take(2).ToArray());
        Assert.Same(original, fixture.Current);
        await original.PingAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task The_original_route_only_preference_blocks_both_discovery_and_the_cache()
    {
        await using var fixture = new Network();
        fixture.Peer.LastLanAddress = LanEndpoint;
        await fixture.Connections.SetLanPreferenceAsync(fixture.Peer.Id, false);
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22, 123);
        await fixture.Connections.ProbeAndReconnectAsync();
        Assert.Empty(fixture.Queries);
        Assert.Null(fixture.Peer.LastLanAddress);
        Assert.Equal(Original, Assert.Single(fixture.Dials));
    }

    [Fact]
    public async Task Proxy_opt_in_uses_the_host_listener_not_the_proxy_port_and_falls_back_to_the_exact_URL()
    {
        const string proxy = "wss://gateway.example.test:8443/octopus/team?route=desktop";
        await using var fixture = new Network();
        fixture.Peer.Addresses = [proxy];
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        var original = await fixture.ConnectAsync();
        Assert.Empty(fixture.Queries);
        await fixture.Connections.SetLanPreferenceAsync(fixture.Peer.Id, true);
        Assert.NotSame(original, fixture.Current);
        Assert.Equal(LanEndpoint, fixture.Peer.LastLanAddress);
        await fixture.Connections.DisconnectAsync(fixture.Peer.Id);
        await fixture.Connections.SetLanPreferenceAsync(fixture.Peer.Id, false);
        await fixture.ConnectAsync();
        Assert.Null(fixture.Peer.LastLanAddress);
        Assert.Equal([new Uri(proxy), new Uri(LanEndpoint), new Uri(proxy)], fixture.Routes.ToArray());
        Assert.Equal(proxy, Assert.Single(fixture.Peer.Addresses));
    }

    [Fact]
    public async Task An_existing_direct_connection_on_the_same_subnet_is_left_alone()
    {
        await using var fixture = new Network();
        fixture.Peer.Addresses = [LanEndpoint];
        fixture.Peer.LastLanAddress = LanEndpoint;
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        var direct = await fixture.ConnectAsync();
        await fixture.Connections.ProbeAndReconnectAsync();
        Assert.Same(direct, fixture.Current);
        Assert.Empty(fixture.Queries);
        Assert.Equal(new Uri(LanEndpoint), Assert.Single(fixture.Routes));
    }

    [Theory]
    [InlineData(false, 47600)]
    [InlineData(true, 0)]
    [InlineData(true, 65536)]
    public async Task Disabled_or_invalid_host_listener_never_causes_a_guessed_dial(bool enabled, int port)
    {
        await using var fixture = new Network { LanEnabled = enabled, AdvertisedPort = port };
        var original = await fixture.ConnectAsync();
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        Assert.Same(original, fixture.Current);
        Assert.Equal(Original, Assert.Single(fixture.Dials));
        Assert.Null(fixture.Peer.LastLanAddress);
    }

    [Fact]
    public async Task Disabling_during_a_probe_blocks_the_late_result_and_forgets_the_cache()
    {
        await using var fixture = new Network { HoldLan = true };
        var original = await fixture.ConnectAsync();
        var probing = fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        await fixture.DialStarted.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);
        await fixture.Connections.SetLanPreferenceAsync(fixture.Peer.Id, false);
        fixture.Release.TrySetResult();
        await probing.WaitAsync(Limit, TestContext.Current.CancellationToken);
        Assert.Same(original, fixture.Current);
        Assert.Null(fixture.Peer.LastLanAddress);
        await fixture.Connections.ProbeAndReconnectAsync();
        Assert.Single(fixture.Queries);
    }

    [Theory]
    [InlineData(DeviceKind.Cloud, null)]
    [InlineData(DeviceKind.Desktop, PairedVia.Account)]
    [InlineData(DeviceKind.Phone, null)]
    public async Task Non_desktop_or_account_only_hosts_are_excluded_even_with_a_cache(DeviceKind kind, string? via)
    {
        await using var fixture = new Network();
        fixture.Peer.Kind = kind;
        fixture.Peer.Via = via;
        fixture.Peer.PreferLan = true;
        fixture.Peer.LastLanAddress = LanEndpoint;
        Assert.Null(fixture.Connections.GetLanPreference(fixture.Peer.Id));
        await fixture.Connections.SetWifiNetworkAsync(Phone, 22);
        await fixture.ConnectAsync();
        await fixture.Connections.ProbeAndReconnectAsync();
        Assert.Equal(Original, Assert.Single(fixture.Dials));
        Assert.Empty(fixture.Queries);
    }

    private sealed class Network : IAsyncDisposable, IRelayGate
    {
        private readonly DeviceIdentity _phone = DeviceIdentity.Create();
        private readonly DeviceIdentity _host = DeviceIdentity.Create();
        private readonly DeviceIdentity _other = DeviceIdentity.Create();
        private readonly ConcurrentBag<Task> _servers = [];
        private readonly CancellationTokenSource _stop = new();
        private static readonly DeviceDescription Desktop = new("Test host", DeviceKind.Desktop);

        public Network()
        {
            var store = new PairedPeerStore(null);
            Peer = store.Add(_host.PublicKey, Desktop, [$"ws://{Original}:{Port}/"]);
            Connections = new RemoteHostConnections(() => Task.FromResult(_phone), () => store,
                () => new DeviceDescription("Test phone", DeviceKind.Phone),
                new HelloMessage { Capabilities = [RemoteMethods.CapabilitySystemMetrics, RemoteMethods.CapabilityHostSettings] }, this)
            {
                Dial = DialAsync,
            };
        }

        public string Advertised { get; set; } = Local;
        public bool WrongKey { get; init; }
        public bool BlockLan { get; set; }
        public bool HoldLan { get; init; }
        public bool SupportsMetrics { get; init; } = true;
        public bool UseRelay { get; init; }
        public bool LanEnabled { get; init; } = true;
        public int AdvertisedPort { get; init; } = LanPort;
        public ConcurrentQueue<Uri> Routes { get; } = new();
        public PairedPeer Peer { get; }
        public RemoteHostConnections Connections { get; }
        public RemoteHostClient Current => Connections.ClientOf(Peer.Id)!;
        public ConcurrentQueue<string> Dials { get; } = new();
        public ConcurrentQueue<SystemMetricsRequestMessage> Queries { get; } = new();
        public TaskCompletionSource DialStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RequestStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RemoteHostClient> ConnectAsync() => Connections.ConnectAsync(Peer.Id).WaitAsync(Limit, TestContext.Current.CancellationToken);

        public Task<bool> IsUsableAsync() => Task.FromResult(UseRelay);

        public Task<RelayEndpoint?> GetAsync(bool fresh = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        private async Task<IMessageTransport> DialAsync(Uri route, CancellationToken cancellationToken)
        {
            var relay = route.Scheme == RemoteHostConnections.RelayScheme;
            Routes.Enqueue(route);
            var original = Peer.Addresses.Any(text => new Uri(text) == route);
            Dials.Enqueue(relay ? route.Scheme : route.Host);
            if (original && UseRelay) throw new IOException("Original address unavailable");
            if (!relay && !original)
            {
                Assert.Equal(LanPort, route.Port);
                DialStarted.TrySetResult();
                if (route.Host != Advertised) throw new IOException("Stale address");
                if (BlockLan || HoldLan) await Release.Task.WaitAsync(cancellationToken);
            }
            var (device, host) = InMemoryTransport.CreatePair();
            _servers.Add(ServeAsync(host, original || relay || !WrongKey ? _host : _other, _stop.Token));
            return device;
        }

        private async Task ServeAsync(IMessageTransport transport, DeviceIdentity identity, CancellationToken cancellationToken)
        {
            try
            {
                var policy = new Door { Paired = { _phone.PublicKey } };
                var channel = await SecureChannel.AcceptAsync(transport, identity, Desktop, policy, cancellationToken);
                await using var connection = new RemoteConnection(channel);
                RemoteHello.Answer(connection, new HelloMessage
                {
                    HostInfo = new HostInfoMessage { Name = Desktop.Name },
                    Capabilities = SupportsMetrics ? [RemoteMethods.CapabilitySystemMetrics, RemoteMethods.CapabilityHostSettings] : [],
                });
                var json = RemoteJsonContext.Default;
                connection.Handle(RemoteMethods.AgentCatalog, json.AgentCatalogRequestMessage, json.AgentListMessage,
                    (_, _) => Task.FromResult(new AgentListMessage()));
                connection.Handle(RemoteMethods.ProjectList, json.Nothing, json.ProjectListMessage, async (_, token) =>
                {
                    RequestStarted.TrySetResult();
                    await Release.Task.WaitAsync(token);
                    return new ProjectListMessage();
                });
                connection.Handle(RemoteMethods.HostSettingsGet, json.Nothing, json.HostSettingsSnapshotMessage, (_, _) =>
                    Task.FromResult(new HostSettingsSnapshotMessage { LanEnabled = LanEnabled, LanPort = AdvertisedPort }));
                connection.Handle(RemoteMethods.SystemMetrics, json.SystemMetricsRequestMessage, json.SystemMetricsSnapshotMessage,
                    (request, _) =>
                    {
                        Queries.Enqueue(request);
                        return Task.FromResult(new SystemMetricsSnapshotMessage { Network = [new NetworkInterfaceMessage { Ipv4 = Advertised }] });
                    });
                connection.Start();
                await connection.Completion.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            catch (HandshakeException) when (WrongKey) { }
        }

        public async ValueTask DisposeAsync()
        {
            Connections.Dispose();
            await _stop.CancelAsync();
            await Task.WhenAll(_servers).WaitAsync(Limit, TestContext.Current.CancellationToken);
            _stop.Dispose();
            _phone.Dispose();
            _host.Dispose();
            _other.Dispose();
        }
    }
}
