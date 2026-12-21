using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Xunit;

namespace Octopus.Remote.Tests;

/// <summary>This app's side of a relay (design/12-远程操作.md §8): the host's standing connection, the device's way in, and what the relay gets to see.</summary>
public class RelayTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly DeviceDescription Station = new("Studio-Secret-Name", DeviceKind.Desktop);
    private static readonly DeviceDescription Laptop = new("Laptop-Secret-Name", DeviceKind.Desktop);

    private static async Task Until(Func<bool> done, string what)
    {
        var end = Environment.TickCount64 + (long)Limit.TotalMilliseconds;
        bool ok;
        while (!(ok = done()) && Environment.TickCount64 < end) await Task.Delay(10);
        Assert.True(ok, what);
    }

    /// <summary>A host that lets one paired device in and answers each message with "echo: " and the same words.</summary>
    private static RelayHostLink EchoHost(RelayEndpoint relay, DeviceIdentity host, DeviceIdentity device) =>
        new(relay, host, () => Station.Name, async transport =>
        {
            await using var channel = await SecureChannel.AcceptAsync(transport, host, Station, new Door { Paired = { device.PublicKey } });
            while (await channel.ReceiveAsync() is { } message)
            {
                await channel.SendAsync(Encoding.UTF8.GetBytes("echo: " + Encoding.UTF8.GetString(message)));
            }
        })
        { RetryPause = TimeSpan.FromMilliseconds(50) };

    private static async Task<string> AskAsync(RelayEndpoint relay, DeviceIdentity host, DeviceIdentity device, string words)
    {
        var transport = await RelayDialer.ConnectAsync(relay, host.Id).WaitAsync(Limit);
        await using var channel = await SecureChannel.ConnectAsync(transport, device, Laptop, PeerExpectation.Paired(host.PublicKey)).WaitAsync(Limit);
        Assert.Equal(Station.Name, channel.PeerDescription.Name);
        await channel.SendAsync(Encoding.UTF8.GetBytes(words));
        return Encoding.UTF8.GetString((await channel.ReceiveAsync().AsTask().WaitAsync(Limit))!);
    }

    [Fact]
    public void A_relay_is_named_by_its_address_and_needs_a_token()
    {
        Assert.Equal("https://relay.example.com/", RelayEndpoint.TryCreate(" relay.example.com ", "t")!.Url.ToString());
        Assert.Equal("https://relay.example.com/octopus/", RelayEndpoint.TryCreate("wss://relay.example.com/octopus", "t")!.Url.ToString());
        var local = RelayEndpoint.TryCreate("http://127.0.0.1:8080/", " t ")!;
        Assert.Equal("ws://127.0.0.1:8080/v1/host", local.WebSocket("v1/host").ToString());
        Assert.Equal("http://127.0.0.1:8080/v1/tunnels", local.Http("v1/tunnels").ToString());
        Assert.Equal("t", local.Token);
        Assert.DoesNotContain("t", local.ToString().Replace("http", ""));
        Assert.Null(RelayEndpoint.TryCreate("relay.example.com", ""));
        Assert.Null(RelayEndpoint.TryCreate("", "t"));
        Assert.Null(RelayEndpoint.TryCreate("ftp://relay.example.com", "t"));
        Assert.Null(RelayEndpoint.TryCreate("two words", "t"));
    }

    [Fact]
    public void The_device_id_is_the_one_the_relay_derives_from_the_same_key()
    {
        // The vector of the relay's design (§3), also in the relay's own tests: 0x04 followed by 0x01…0x40.
        byte[] key = [0x04, .. Enumerable.Range(1, 64).Select(i => (byte)i)];
        Assert.Equal("b3j2nk4vp73plguwgcshhuy2pu", Base32.Encode(SHA256.HashData(key).AsSpan(0, 16)));
        using var identity = DeviceIdentity.Create();
        Assert.Equal(Base32.Encode(SHA256.HashData(identity.PublicKey.Bytes).AsSpan(0, 16)), identity.Id);
    }

    [Fact]
    public async Task A_device_reaches_a_host_through_a_relay_that_sees_only_ciphertext()
    {
        await using var relay = new FakeRelay();
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        await using var link = EchoHost(relay.Endpoint, host, device);
        link.Start();
        await Until(() => link.State == RelayLinkState.Online, "the host registers at the relay");
        Assert.Equal([host.Id], relay.Hosts);
        var (hostPlatform, hostVersion) = Assert.Single(relay.RegisterClients);
        Assert.Equal(RelayClientInfo.Platform, hostPlatform);
        Assert.Equal(RelayClientInfo.AppVersion, hostVersion);

        Assert.Equal("echo: the words nobody else may read", await AskAsync(relay.Endpoint, host, device, "the words nobody else may read"));
        // A second device connection gets a tunnel of its own.
        Assert.Equal("echo: again", await AskAsync(relay.Endpoint, host, device, "again"));

        // Everything the relay carried, searched for anything it should not be able to read: the words, either answer,
        // and the two computers' names (which travel inside the handshake's encrypted part).
        var carried = relay.Carried.ToArray();
        Assert.True(carried.Length >= 12, "two handshakes and two exchanges went through the relay");
        var everything = Encoding.Latin1.GetString(carried.SelectMany(message => message).ToArray());
        foreach (var secret in new[] { "the words nobody else may read", "echo", "again", Station.Name, Laptop.Name })
        {
            Assert.DoesNotContain(secret, everything);
        }
    }

    [Fact]
    public async Task A_device_the_host_does_not_know_gets_nowhere_through_the_relay()
    {
        await using var relay = new FakeRelay();
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        using var stranger = DeviceIdentity.Create();
        await using var link = EchoHost(relay.Endpoint, host, device);
        link.Start();
        await Until(() => link.State == RelayLinkState.Online, "the host registers at the relay");

        // Having the relay's token is not being paired: the host's own check refuses.
        var transport = await RelayDialer.ConnectAsync(relay.Endpoint, host.Id).WaitAsync(Limit);
        var refused = await Assert.ThrowsAsync<HandshakeException>(() => SecureChannel.ConnectAsync(transport, stranger, Laptop, PeerExpectation.Paired(host.PublicKey)).WaitAsync(Limit));
        Assert.Equal(HandshakeStatus.UnknownDevice, refused.Status);
    }

    [Fact]
    public async Task What_a_relay_refuses_is_said_as_what_it_is()
    {
        await using var relay = new FakeRelay();
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();

        var offline = await Assert.ThrowsAsync<RelayException>(() => RelayDialer.ConnectAsync(relay.Endpoint, host.Id));
        Assert.Equal(RelayFailure.HostOffline, offline.Failure);
        var wrongToken = relay.Endpoint with { Token = "wrong" };
        Assert.Equal(RelayFailure.Unauthorized, (await Assert.ThrowsAsync<RelayException>(() => RelayDialer.ConnectAsync(wrongToken, host.Id))).Failure);
        var nobody = RelayEndpoint.TryCreate("http://127.0.0.1:9", "t")!;
        Assert.Equal(RelayFailure.Unreachable, (await Assert.ThrowsAsync<RelayException>(() => RelayDialer.ConnectAsync(nobody, host.Id))).Failure);

        await using var link = EchoHost(wrongToken, host, device);
        link.Start();
        await Until(() => link.State == RelayLinkState.Failed, "the host's link says it failed");
        Assert.Contains("token", link.Error);
        Assert.Empty(relay.Hosts);
    }

    [Fact]
    public async Task The_hosts_link_comes_back_after_the_relay_dropped_it()
    {
        await using var relay = new FakeRelay();
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        var states = new ConcurrentQueue<RelayLinkState>();
        await using var link = EchoHost(relay.Endpoint, host, device);
        link.Changed += () => states.Enqueue(link.State);
        link.Start();
        await Until(() => link.State == RelayLinkState.Online, "the host registers at the relay");

        relay.DropHosts();

        await Until(() => relay.Registrations == 2 && link.State == RelayLinkState.Online, "the host registers again");
        Assert.Contains(RelayLinkState.Failed, states);
        Assert.Equal("echo: still here", await AskAsync(relay.Endpoint, host, device, "still here"));

        // Turned off: the host is gone from the relay.
        await link.DisposeAsync();
        await Until(() => relay.Hosts.Count == 0, $"the host left the relay (state {link.State}, error {link.Error}, registrations {relay.Registrations})");
    }

    /// <summary>A device signed in at the stand-in relay: started on the device, confirmed by the test in the browser's place.</summary>
    private static async Task<RelayTokens> SignInAsync(FakeRelay relay, DeviceIdentity device, string account = "ada")
    {
        var url = new Uri(relay.Url);
        var login = await RelayAccountClient.StartLoginAsync(url, device, "A device").WaitAsync(Limit);
        Assert.True(relay.Approve(login.UserCode, account));
        var (status, tokens) = await RelayAccountClient.PollLoginAsync(url, login, device).WaitAsync(Limit);
        Assert.Equal(RelayLoginStatus.SignedIn, status);
        return tokens!;
    }

    [Fact]
    public async Task A_device_signs_in_with_a_code_and_its_key_and_its_refresh_token_works_once()
    {
        await using var relay = new FakeRelay();
        var url = new Uri(relay.Url);
        using var device = DeviceIdentity.Create();
        using var thief = DeviceIdentity.Create();

        var login = await RelayAccountClient.StartLoginAsync(url, device, "Ada's Mac").WaitAsync(Limit);
        Assert.Matches("^[B-Z]{4}-[B-Z]{4}$", login.UserCode);
        Assert.Equal($"{relay.Url}/device?code={login.UserCode}", login.VerificationUriComplete.ToString());
        Assert.Equal(["Ada's Mac"], relay.LoginNames);
        // The device also says what it runs on and which version of the app it is: the account page lists that.
        var (platform, appVersion) = Assert.Single(relay.LoginClients);
        Assert.Equal(RelayClientInfo.Platform, platform);
        Assert.Contains(platform, new[] { "macOS", "Windows", "Linux" });
        Assert.Equal(RelayClientInfo.AppVersion, appVersion);
        Assert.Equal((RelayLoginStatus.Pending, null), await RelayAccountClient.PollLoginAsync(url, login, device).WaitAsync(Limit));
        // Who saw the device code but holds another key gets nothing, confirmed or not.
        Assert.True(relay.Approve(login.UserCode));
        var refused = await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.PollLoginAsync(url, login, thief));
        Assert.Equal(RelayFailure.Unauthorized, refused.Failure);

        var (status, tokens) = await RelayAccountClient.PollLoginAsync(url, login, device).WaitAsync(Limit);
        Assert.Equal(RelayLoginStatus.SignedIn, status);
        Assert.Equal(("id-ada", "Ada", "ada@example.com"), (tokens!.Account.Id, tokens.Account.Name, tokens.Account.Email));
        Assert.InRange(tokens.AccessExpiresAt, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
        Assert.DoesNotContain(tokens.RefreshToken, tokens.ToString());
        // The code is used up.
        Assert.Equal(RelayLoginStatus.Expired, (await RelayAccountClient.PollLoginAsync(url, login, device).WaitAsync(Limit)).Status);

        var next = await RelayAccountClient.RefreshAsync(url, tokens.RefreshToken).WaitAsync(Limit);
        Assert.NotEqual(tokens.RefreshToken, next!.RefreshToken);
        var (refreshPlatform, refreshVersion) = Assert.Single(relay.RefreshClients);
        Assert.Equal(RelayClientInfo.Platform, refreshPlatform);
        Assert.Equal(RelayClientInfo.AppVersion, refreshVersion);
        Assert.Null(await RelayAccountClient.RefreshAsync(url, tokens.RefreshToken).WaitAsync(Limit));
        await RelayAccountClient.RevokeAsync(url, next.RefreshToken).WaitAsync(Limit);
        Assert.Null(await RelayAccountClient.RefreshAsync(url, next.RefreshToken).WaitAsync(Limit));

        // A person who says no, and a relay that is not there (signing out there is then not waited for).
        var second = await RelayAccountClient.StartLoginAsync(url, device, "Ada's Mac").WaitAsync(Limit);
        Assert.True(relay.Deny(second.UserCode));
        Assert.Equal(RelayLoginStatus.Denied, (await RelayAccountClient.PollLoginAsync(url, second, device).WaitAsync(Limit)).Status);
        var nowhere = new Uri("http://127.0.0.1:9/");
        Assert.Equal(RelayFailure.Unreachable, (await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.StartLoginAsync(nowhere, device, "x"))).Failure);
        Assert.Equal(RelayFailure.Unreachable, (await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.RefreshAsync(nowhere, "or1.x"))).Failure);
        await RelayAccountClient.RevokeAsync(nowhere, "or1.x").WaitAsync(Limit);
    }

    [Fact]
    public void The_version_a_device_reports_is_the_apps_without_the_commit()
    {
        Assert.Equal("1.0.1128", RelayClientInfo.VersionOf("1.0.1128+3f9c2ab71d"));
        Assert.Equal("1.1.0-preview.2", RelayClientInfo.VersionOf(" 1.1.0-preview.2 "));
        // Nothing to say is said by leaving the field out, not by an empty or absurd one.
        Assert.Null(RelayClientInfo.VersionOf(null));
        Assert.Null(RelayClientInfo.VersionOf("+3f9c2ab71d"));
        Assert.Null(RelayClientInfo.VersionOf(new string('1', 65)));
    }

    [Fact]
    public void What_a_device_signs_to_sign_in_is_the_relays_own_hash()
    {
        // Put together here from the relay's text (03-账号与登录.md §4), not with the app's helper.
        var expected = SHA256.HashData(Encoding.ASCII.GetBytes("octopus-relay/1 login\nthe-device-code"));
        Assert.Equal(expected, RelayAccountClient.LoginHash("the-device-code"));

        byte[] challenge = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
        var expectedKeyHash = SHA256.HashData([.. Encoding.ASCII.GetBytes("octopus-relay/1 key-login\n"), .. challenge]);
        Assert.Equal(expectedKeyHash, RelayAccountClient.KeyLoginHash(challenge));
    }

    [Fact]
    public void Config_link_parses_url_and_optional_access_key()
    {
        var link = RelayConfigLink.TryParse("octopus://relay?v=1&url=https%3A%2F%2Frelay.example.com&key=ork_secret_12345678");
        Assert.NotNull(link);
        Assert.Equal("https://relay.example.com/", link!.Url.ToString());
        Assert.Equal("ork_secret_12345678", link.AccessKey);

        var urlOnly = RelayConfigLink.TryParse("octopus://relay?url=https%3A%2F%2Frelay.example.com");
        Assert.NotNull(urlOnly);
        Assert.Null(urlOnly!.AccessKey);

        Assert.Null(RelayConfigLink.TryParse("https://relay.example.com"));
        Assert.Null(RelayConfigLink.TryParse("octopus://pair?v=1&id=abc"));
        Assert.Null(RelayConfigLink.TryParse("octopus://relay?key=only-key"));
    }

    [Fact]
    public async Task A_device_signs_in_to_a_self_hosted_relay_using_its_access_key()
    {
        await using var relay = new FakeRelay();
        var url = new Uri(relay.Url);
        using var device = DeviceIdentity.Create();

        // Standard cloud server without /v1/info returns null gracefully.
        Assert.Null(await RelayAccountClient.GetInfoAsync(url).WaitAsync(Limit));

        relay.SelfHostedAccessKey = "ork_test_self_hosted_key_123456";
        relay.StunServers = ["stun:127.0.0.1:3478"];
        relay.QuicEndpoint = "quic://127.0.0.1:8443";
        var info = await RelayAccountClient.GetInfoAsync(url).WaitAsync(Limit);
        Assert.NotNull(info);
        Assert.Equal(2, info!.Protocol);
        Assert.Equal("self-hosted", info.Mode);
        Assert.True(info.SupportsAccessKey);
        Assert.True(info.SupportsDeviceCode);
        Assert.True(info.SupportsQuic);
        Assert.Equal(new Uri("quic://127.0.0.1:8443"), info.TryGetQuicUri());
        var stun = await info.ResolveStunEndPointAsync().WaitAsync(Limit);
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 3478), stun);

        var bad = await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.SignInWithKeyAsync(url, "ork_wrong_key", device, "Ada's Mac"));
        Assert.Equal(RelayFailure.Unauthorized, bad.Failure);

        var tokens = await RelayAccountClient.SignInWithKeyAsync(url, relay.SelfHostedAccessKey, device, "Ada's Mac").WaitAsync(Limit);
        Assert.StartsWith("oa1.", tokens.AccessToken);
        Assert.StartsWith("or1.", tokens.RefreshToken);
        Assert.Equal("Ada", tokens.Account.Name);

        await using var hostLink = new RelayHostLink(new RelayEndpoint(url, tokens.AccessToken), device, () => "Ada's Mac", _ => Task.CompletedTask)
        {
            Features = () => [RelayHostFeatures.ProtocolV2, RelayHostFeatures.P2p, RelayHostFeatures.PasswordAccess],
        };
        hostLink.Start();
        await Until(() => hostLink.State == RelayLinkState.Online, "the host registers at the self-hosted relay: " + hostLink.Error);
        Assert.NotNull(hostLink.ServerInfo);
        Assert.Equal(2, hostLink.ServerInfo!.Protocol);

        var listed = await RelayAccountClient.ListDevicesAsync(new RelayEndpoint(url, tokens.AccessToken)).WaitAsync(Limit);
        var self = Assert.Single(listed, d => d.Id == device.Id && d.Current);
        Assert.True(self.Online);
        Assert.True(self.PasswordAccess);
        Assert.NotNull(self.Features);
        Assert.Contains(RelayHostFeatures.ProtocolV2, self.Features!);
        Assert.Contains(RelayHostFeatures.P2p, self.Features!);
    }

    [Fact]
    public async Task The_relay_joins_only_devices_signed_in_to_the_same_account()
    {
        await using var relay = new FakeRelay();
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        using var outsider = DeviceIdentity.Create();
        var url = new Uri(relay.Url);
        var mine = new RelayEndpoint(url, (await SignInAsync(relay, device)).AccessToken);
        var theirs = new RelayEndpoint(url, (await SignInAsync(relay, outsider, "bob")).AccessToken);
        await using var link = EchoHost(new RelayEndpoint(url, (await SignInAsync(relay, host)).AccessToken), host, device);
        link.Start();
        await Until(() => link.State == RelayLinkState.Online, "the host registers at the relay: " + link.Error);

        Assert.Equal("echo: same account", await AskAsync(mine, host, device, "same account"));
        // To another account the host is not there at all.
        Assert.Equal(RelayFailure.HostOffline, (await Assert.ThrowsAsync<RelayException>(() => RelayDialer.ConnectAsync(theirs, host.Id))).Failure);
    }

    [Fact]
    public async Task The_hosts_link_asks_for_a_new_token_when_its_own_is_refused_and_stops_when_signed_out()
    {
        await using var relay = new FakeRelay();
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        var url = new Uri(relay.Url);
        var tokens = await SignInAsync(relay, host);
        var asked = new ConcurrentQueue<bool>();
        // What the app does: hand out the token at hand, and refresh when told the last one was refused.
        async Task<RelayEndpoint?> EndpointAsync(bool fresh, CancellationToken cancellationToken)
        {
            asked.Enqueue(fresh);
            if (fresh)
            {
                if (await RelayAccountClient.RefreshAsync(url, tokens.RefreshToken, cancellationToken) is not { } next) return null;
                tokens = next;
            }
            return new RelayEndpoint(url, tokens.AccessToken);
        }
        await using var link = new RelayHostLink(EndpointAsync, host, () => Station.Name, _ => Task.CompletedTask) { RetryPause = TimeSpan.FromMilliseconds(50) };
        link.Start();
        await Until(() => link.State == RelayLinkState.Online, "the host registers at the relay: " + link.Error);
        Assert.Equal([false], asked);

        // The token's time is up and the connection drops: refused once, then back with a new token.
        relay.ExpireAccessTokens();
        relay.DropHosts();
        await Until(() => relay.Registrations == 2 && link.State == RelayLinkState.Online, "the host registers again: " + link.Error);
        Assert.Equal([false, false, true], asked);
        Assert.Equal(1, relay.Refreshes);

        // Removed from the account: the relay says so, no new token is to be had, and the link says why it is down.
        relay.SignOut(host.Id);
        await Until(() => link.State == RelayLinkState.Failed && link.Error!.Contains("not signed in", StringComparison.Ordinal), "the link says this computer is signed out: " + link.Error);
        Assert.Empty(relay.Hosts);
        Assert.Equal(2, relay.Registrations);
    }

    /// <summary>
    /// The same exchange against a real relay service, when one is named: run OctopusServer with <c>--dev</c> and set
    /// OCTOPUS_RELAY_TEST_URL. The two devices sign in the way people do (a code, confirmed in a browser, played here
    /// by plain requests under the development sign-in). Without the variable the test has nothing to check.
    /// </summary>
    [Fact]
    public async Task A_real_relay_service_signs_devices_in_and_carries_the_same_exchange()
    {
        var url = RelayAccountClient.ParseUrl(Environment.GetEnvironmentVariable("OCTOPUS_RELAY_TEST_URL"));
        Assert.SkipWhen(url is null, "No relay service is named (OCTOPUS_RELAY_TEST_URL, a service started with --dev).");
        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();
        using var outsider = DeviceIdentity.Create();
        var account = "ada-" + Guid.NewGuid().ToString("N")[..8];

        var hostTokens = await SignInAtRealAsync(url!, host, account);
        var deviceTokens = await SignInAtRealAsync(url!, device, account);
        var outsiderTokens = await SignInAtRealAsync(url!, outsider, account + "-other");
        Assert.Equal(account, hostTokens.Account.Name);
        Assert.Equal(hostTokens.Account.Id, deviceTokens.Account.Id);
        Assert.NotEqual(hostTokens.Account.Id, outsiderTokens.Account.Id);

        var relay = new RelayEndpoint(url!, deviceTokens.AccessToken);
        await using var link = EchoHost(new RelayEndpoint(url!, hostTokens.AccessToken), host, device);
        link.Start();
        await Until(() => link.State == RelayLinkState.Online, "the host registers at the relay: " + link.Error);

        Assert.Equal("echo: through the real one", await AskAsync(relay, host, device, "through the real one"));
        var large = new string('x', 900_000);
        Assert.Equal("echo: " + large, await AskAsync(relay, host, device, large));
        using var unknown = DeviceIdentity.Create();
        Assert.Equal(RelayFailure.HostOffline, (await Assert.ThrowsAsync<RelayException>(() => RelayDialer.ConnectAsync(relay, unknown.Id))).Failure);
        Assert.Equal(RelayFailure.Unauthorized, (await Assert.ThrowsAsync<RelayException>(() => RelayDialer.ConnectAsync(relay with { Token = "not-the-token" }, host.Id))).Failure);
        // Another account does not get to the host, signed in though it is.
        Assert.Equal(RelayFailure.HostOffline, (await Assert.ThrowsAsync<RelayException>(() => RelayDialer.ConnectAsync(new RelayEndpoint(url!, outsiderTokens.AccessToken), host.Id))).Failure);

        // The account's devices as the phone lists them: the two of this account, the host online, the asker marked.
        var devices = await RelayAccountClient.ListDevicesAsync(relay).WaitAsync(Limit);
        Assert.Equal(new[] { host.Id, device.Id }.Order(), devices.Select(listed => listed.Id).Order());
        Assert.Equal((true, false, "desktop"), devices.Single(listed => listed.Id == host.Id) is var hostEntry ? (hostEntry.Online, hostEntry.Current, hostEntry.Kind) : default);
        Assert.Equal((false, true), devices.Single(listed => listed.Id == device.Id) is var own ? (own.Online, own.Current) : default);
        Assert.Equal(RelayFailure.Unauthorized, (await Assert.ThrowsAsync<RelayException>(() => RelayAccountClient.ListDevicesAsync(relay with { Token = "not-the-token" }))).Failure);

        // The refresh token works once; signing out ends the sign-in and the host's registration with it.
        var next = await RelayAccountClient.RefreshAsync(url!, hostTokens.RefreshToken).WaitAsync(Limit);
        Assert.NotNull(next);
        await RelayAccountClient.RevokeAsync(url!, next.RefreshToken).WaitAsync(Limit);
        Assert.Null(await RelayAccountClient.RefreshAsync(url!, next.RefreshToken).WaitAsync(Limit));
        await Until(() => link.State == RelayLinkState.Failed, "the host's link is down after signing out");
        Assert.Equal(RelayFailure.HostOffline, (await Assert.ThrowsAsync<RelayException>(() => RelayDialer.ConnectAsync(relay, host.Id))).Failure);
    }

    /// <summary>Signs a device in at a real service in development mode: the device's part with the app's client, the person's part by hand.</summary>
    private static async Task<RelayTokens> SignInAtRealAsync(Uri url, DeviceIdentity device, string account)
    {
        var login = await RelayAccountClient.StartLoginAsync(url, device, "Test device").WaitAsync(Limit);
        using var browser = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false }) { BaseAddress = url };
        // The person's part is the website's own API (Octopus-Server, design/server/05): sign in, then confirm the code.
        using (var signedIn = await browser.PostAsync("api/auth/dev", new StringContent($$"""{"name":"{{account}}"}""", Encoding.UTF8, "application/json")).WaitAsync(Limit))
        {
            Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        }
        using (var approved = await browser.PostAsync("api/device-login/approve", new StringContent($$"""{"code":"{{login.UserCode}}"}""", Encoding.UTF8, "application/json")).WaitAsync(Limit))
        {
            Assert.Equal(HttpStatusCode.NoContent, approved.StatusCode);
        }
        var (status, tokens) = await RelayAccountClient.PollLoginAsync(url, login, device).WaitAsync(Limit);
        Assert.Equal(RelayLoginStatus.SignedIn, status);
        return tokens!;
    }

    /// <summary>
    /// Live end-to-end check against a real self-hosted Octopus-Relay instance when OCTOPUS_SELF_HOST_RELAY_URL and
    /// OCTOPUS_SELF_HOST_RELAY_KEY are set: /v1/info, Access Key sign-in, encrypted tunnel (incl. 900 KB), live features,
    /// refresh rotation, and revoke.
    /// </summary>
    [Fact]
    public async Task A_real_self_hosted_relay_signs_devices_in_with_access_key_and_relays_encrypted_traffic()
    {
        var url = RelayAccountClient.ParseUrl(Environment.GetEnvironmentVariable("OCTOPUS_SELF_HOST_RELAY_URL"));
        var accessKey = Environment.GetEnvironmentVariable("OCTOPUS_SELF_HOST_RELAY_KEY");
        Assert.SkipWhen(url is null || string.IsNullOrWhiteSpace(accessKey), "No self-hosted relay is configured (OCTOPUS_SELF_HOST_RELAY_URL + OCTOPUS_SELF_HOST_RELAY_KEY).");

        var info = await RelayAccountClient.GetInfoAsync(url!).WaitAsync(Limit);
        Assert.NotNull(info);
        Assert.Equal("self-hosted", info!.Mode);
        Assert.True(info.SupportsAccessKey);

        using var host = DeviceIdentity.Create();
        using var device = DeviceIdentity.Create();

        var hostTokens = await RelayAccountClient.SignInWithKeyAsync(url!, accessKey!, host, "Studio Host").WaitAsync(Limit);
        var deviceTokens = await RelayAccountClient.SignInWithKeyAsync(url!, accessKey!, device, "Mobile Client", kind: "phone").WaitAsync(Limit);

        var relay = new RelayEndpoint(url!, deviceTokens.AccessToken);
        await using var link = new RelayHostLink(new RelayEndpoint(url!, hostTokens.AccessToken), host, () => Station.Name, async transport =>
        {
            await using var channel = await SecureChannel.AcceptAsync(transport, host, Station, new Door { Paired = { device.PublicKey } });
            while (await channel.ReceiveAsync() is { } message)
            {
                await channel.SendAsync(Encoding.UTF8.GetBytes("echo: " + Encoding.UTF8.GetString(message)));
            }
        })
        {
            RetryPause = TimeSpan.FromMilliseconds(50),
            Features = () => [RelayHostFeatures.PasswordAccess],
        };
        link.Start();
        await Until(() => link.State == RelayLinkState.Online, "the host registers at the self-hosted relay: " + link.Error);

        Assert.Equal("echo: through self-hosted relay", await AskAsync(relay, host, device, "through self-hosted relay"));
        var large = new string('z', 900_000);
        Assert.Equal("echo: " + large, await AskAsync(relay, host, device, large));

        var devices = await RelayAccountClient.ListDevicesAsync(relay).WaitAsync(Limit);
        var hostRow = Assert.Single(devices, d => d.Id == host.Id);
        Assert.True(hostRow.Online);
        Assert.True(hostRow.PasswordAccess);

        var refreshed = await RelayAccountClient.RefreshAsync(url!, hostTokens.RefreshToken).WaitAsync(Limit);
        Assert.NotNull(refreshed);
        await RelayAccountClient.RevokeAsync(url!, refreshed!.RefreshToken).WaitAsync(Limit);
        Assert.Null(await RelayAccountClient.RefreshAsync(url!, refreshed.RefreshToken).WaitAsync(Limit));
        await Until(() => link.State == RelayLinkState.Failed, "host link closes after revoke");
    }
}
