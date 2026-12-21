using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class RemoteReliabilityTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly DeviceDescription Laptop = new("Laptop", DeviceKind.Desktop);
    private static readonly DeviceDescription Station = new("Station", DeviceKind.Desktop);

    private static async Task<(RemoteConnection Device, RemoteConnection Host)> PairAsync(IMessageTransport deviceSide, IMessageTransport hostSide)
    {
        using var device = DeviceIdentity.Create();
        using var host = DeviceIdentity.Create();
        var accepting = SecureChannel.AcceptAsync(hostSide, host, Station, new Door { Paired = { device.PublicKey } });
        var channel = await SecureChannel.ConnectAsync(deviceSide, device, Laptop, PeerExpectation.Paired(host.PublicKey)).WaitAsync(Limit);
        return (new RemoteConnection(channel), new RemoteConnection(await accepting.WaitAsync(Limit)));
    }

    [Fact]
    public async Task RemoteConnection_HeartbeatWatchdog_ClosesSilentPeer()
    {
        var (deviceSide, hostSide) = InMemoryTransport.CreatePair();
        var (device, host) = await PairAsync(deviceSide, hostSide);
        await using var _ = device;
        await using var __ = host;

        // Host never starts receiving (simulates a half-open dead socket that drops all frames silently).
        device.HeartbeatInterval = TimeSpan.FromMilliseconds(80);
        device.ReceiveIdleTimeout = TimeSpan.FromMilliseconds(220);
        device.Start();

        await device.Completion.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RemoteConnection_HeartbeatWatchdog_KeepsResponsivePeerAlive()
    {
        var (deviceSide, hostSide) = InMemoryTransport.CreatePair();
        var (device, host) = await PairAsync(deviceSide, hostSide);
        await using var _ = device;
        await using var __ = host;

        device.HeartbeatInterval = TimeSpan.FromMilliseconds(80);
        device.ReceiveIdleTimeout = TimeSpan.FromMilliseconds(240);
        host.HeartbeatInterval = TimeSpan.FromMilliseconds(80);
        host.ReceiveIdleTimeout = TimeSpan.FromMilliseconds(240);
        device.Start();
        host.Start();

        await Task.Delay(TimeSpan.FromMilliseconds(450), TestContext.Current.CancellationToken);
        Assert.False(device.Completion.IsCompleted);
        Assert.False(host.Completion.IsCompleted);
        var rtt = await device.PingAsync(TestContext.Current.CancellationToken);
        Assert.True(rtt >= TimeSpan.Zero);
    }

    [Fact]
    public async Task RemoteConnection_CancellingPingDuringWrite_PreservesSecureChannelNonceSequence()
    {
        var (deviceSide, hostSide) = InMemoryTransport.CreatePair();
        var gated = new GatedWriteTransport(deviceSide);
        var (device, host) = await PairAsync(gated, hostSide);
        await using var _ = device;
        await using var __ = host;

        host.Handle("echo", TestJsonContext.Default.EchoMessage, TestJsonContext.Default.EchoMessage,
            (msg, _) => Task.FromResult(msg));
        device.Start();
        host.Start();

        // Hold the Ping write inside the transport, cancel PingAsync's caller token, then release the write.
        gated.HoldNextWrite();
        using var pingCts = new CancellationTokenSource();
        var pingTask = device.PingAsync(pingCts.Token);
        await gated.WriteEntered.Task.WaitAsync(Limit, TestContext.Current.CancellationToken);

        pingCts.Cancel();
        gated.ReleaseWrite();

        try { await pingTask; }
        catch (OperationCanceledException) { }

        // Subsequent encrypted RPC must still decrypt cleanly (AES-GCM counters stayed synchronized).
        var answer = await device.RequestAsync(
            "echo",
            new EchoMessage { Text = "still-in-sync", Times = 1 },
            TestJsonContext.Default.EchoMessage,
            TestJsonContext.Default.EchoMessage,
            TestContext.Current.CancellationToken);
        Assert.Equal("still-in-sync", answer.Text);
    }

    [Fact]
    public async Task RelaySession_LoadAsync_RetriesAfterTransientKeystoreFailure()
    {
        await using var relay = new FakeRelay();
        using var identity = DeviceIdentity.Create();
        var store = new FlakySessionStore { FailLoadCount = 1 };
        var seed = new RelaySessionData
        {
            Url = relay.Url,
            RefreshToken = "refresh-seed",
            AccountId = "acct-1",
            AccountName = "Ada",
            Generation = 1,
        };
        store.RawValue = JsonSerializer.Serialize(seed, RelaySessionJsonContext.Default.RelaySessionData);

        var session = new RelaySession(() => relay.Url, store, () => Task.FromResult(identity));

        // First LoadAsync hits a locked keychain (IOException) and must NOT latch _loaded = true permanently.
        await session.LoadAsync();
        Assert.Null(session.Account);

        // Once the keychain unlocks, the next LoadAsync succeeds.
        await session.LoadAsync();
        Assert.NotNull(session.Account);
        Assert.Equal("acct-1", session.Account.Id);
    }

    private static async Task SignInSessionAsync(FakeRelay relay, RelaySession session, CancellationToken ct)
    {
        var login = await session.BeginSignInAsync("Mac", ct);
        Assert.True(relay.Approve(login.UserCode, "ada"));
        var outcome = await session.CompleteSignInAsync(login, ct);
        Assert.Equal(RelaySignInResult.SignedIn, outcome);
    }

    [Fact]
    public async Task RelaySession_ConcurrentFreshWithSameFailedToken_RotatesOnlyOnce()
    {
        await using var relay = new FakeRelay();
        using var identity = DeviceIdentity.Create();
        var store = new FlakySessionStore();
        var session = new RelaySession(() => relay.Url, store, () => Task.FromResult(identity));

        await SignInSessionAsync(relay, session, TestContext.Current.CancellationToken);

        var initial = await session.GetAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(initial);
        var refreshesBefore = relay.Refreshes;

        // 5 concurrent callers all saw 401 on the same expired access token and request a fresh one.
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            session.GetAsync(fresh: true, failedAccessToken: initial.Token, TestContext.Current.CancellationToken)));

        Assert.All(results, endpoint => Assert.NotNull(endpoint));
        Assert.Equal(refreshesBefore + 1, relay.Refreshes);
        Assert.Single(results.Select(r => r!.Token).Distinct(StringComparer.Ordinal));
    }

    [Fact]
    public async Task RelaySession_FailedKeychainWrite_DoesNotRollBackToStaleStoredToken()
    {
        await using var relay = new FakeRelay();
        using var identity = DeviceIdentity.Create();
        var store = new FlakySessionStore();
        var session = new RelaySession(() => relay.Url, store, () => Task.FromResult(identity));

        await SignInSessionAsync(relay, session, TestContext.Current.CancellationToken);

        // Simulate Keychain locked during rotation #1: server rotates T0 -> T1, in-memory holds T1, storage still holds T0!
        store.FailSave = true;
        var first = await session.GetAsync(fresh: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(first);

        // Rotation #2 must use T1 (not roll back to stale T0 in storage, which would trigger server theft detection).
        store.FailSave = false;
        var second = await session.GetAsync(fresh: true, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(second);
        Assert.False(session.SignInEnded);
        Assert.NotEqual(first.Token, second.Token);
    }

    [Fact]
    public async Task RelayHostLink_NudgeReconnect_InterruptsLongBackoffImmediately()
    {
        await using var relay = new FakeRelay();
        using var identity = DeviceIdentity.Create();
        var allowEndpoint = 0;
        var attempts = 0;
        var online = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var link = new RelayHostLink(
            (_, _) =>
            {
                Interlocked.Increment(ref attempts);
                if (Volatile.Read(ref allowEndpoint) == 0)
                {
                    throw new RelayException(RelayFailure.Unreachable, "offline");
                }
                return Task.FromResult<RelayEndpoint?>(relay.Endpoint);
            },
            identity,
            () => "Studio Mac",
            transport => transport.DisposeAsync().AsTask())
        {
            RetryPause = TimeSpan.FromSeconds(30),
        };
        link.Changed += () =>
        {
            if (link.State == RelayLinkState.Online) online.TrySetResult();
        };

        link.Start();

        // Wait for the first attempt to fail and enter the 30s backoff delay.
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        while (Volatile.Read(ref attempts) < 1 || link.State != RelayLinkState.Failed)
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "First attempt did not fail in time.");
            await Task.Delay(15, TestContext.Current.CancellationToken);
        }

        // Network comes back and OS triggers NudgeReconnect(): must come online well before the 30s backoff!
        Volatile.Write(ref allowEndpoint, 1);
        link.NudgeReconnect();
        await online.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Equal(RelayLinkState.Online, link.State);
    }

    [Fact]
    public async Task RelayHostLink_ConnectTimeout_AbortsStalledUpgradeAndRetries()
    {
        // A raw TCP listener that accepts sockets and never replies to HTTP Upgrade (simulates a blackholed proxy/Wi-Fi).
        using var blackhole = new TcpListener(IPAddress.Loopback, 0);
        blackhole.Start();
        var port = ((IPEndPoint)blackhole.LocalEndpoint).Port;
        var acceptTask = Task.Run(async () =>
        {
            try
            {
                using var accepted = await blackhole.AcceptTcpClientAsync();
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
            catch { }
        });

        using var identity = DeviceIdentity.Create();
        var failed = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledEndpoint = RelayEndpoint.TryCreate($"http://127.0.0.1:{port}", FakeRelay.Token)!;
        await using var link = new RelayHostLink(
            stalledEndpoint,
            identity,
            () => "Studio Mac",
            transport => transport.DisposeAsync().AsTask())
        {
            ConnectTimeout = TimeSpan.FromMilliseconds(250),
            RetryPause = TimeSpan.FromSeconds(10),
        };
        link.Changed += () =>
        {
            if (link.State == RelayLinkState.Failed) failed.TrySetResult(link.Error);
        };

        link.Start();
        var error = await failed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.NotNull(error);
        blackhole.Stop();
        await acceptTask;
    }

    private sealed class FlakySessionStore : IRelaySessionStore
    {
        public string? RawValue { get; set; }
        public int FailLoadCount { get; set; }
        public bool FailSave { get; set; }

        public Task<string?> LoadAsync()
        {
            if (FailLoadCount > 0)
            {
                FailLoadCount--;
                throw new IOException("Keychain temporarily locked");
            }
            return Task.FromResult(RawValue);
        }

        public Task SaveAsync(string? value)
        {
            if (FailSave) throw new IOException("Keychain write rejected (locked)");
            RawValue = value;
            return Task.CompletedTask;
        }
    }

    private sealed class GatedWriteTransport(IMessageTransport inner) : IMessageTransport
    {
        private TaskCompletionSource? _gate;
        private TaskCompletionSource? _activeGate;

        public TaskCompletionSource WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void HoldNextWrite() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseWrite()
        {
            _activeGate?.TrySetResult();
            _gate?.TrySetResult();
        }

        public async ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default)
        {
            var gate = Interlocked.Exchange(ref _gate, null);
            if (gate is not null)
            {
                _activeGate = gate;
                WriteEntered.TrySetResult();
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            await inner.SendAsync(message, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<byte[]?> ReceiveAsync(int maxBytes, CancellationToken cancellationToken = default) =>
            inner.ReceiveAsync(maxBytes, cancellationToken);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
