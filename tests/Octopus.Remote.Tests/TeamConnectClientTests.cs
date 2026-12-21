using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class TeamConnectClientTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TeamConnectClient_HttpApi_ParsesTeamsBootstrapMachinesAndConnectTicket()
    {
        var ct = TestContext.Current.CancellationToken;
        using var hostIdentity = DeviceIdentity.Create();
        var hostPubBase64 = Convert.ToBase64String(hostIdentity.PublicKey.Bytes);

        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var seenPaths = new List<string>();
        var seenClientPubKey = "";
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                seenPaths.Add($"{ctx.Request.HttpMethod} {ctx.Request.RawUrl}");
                Assert.Equal("Bearer oa1.test-token", ctx.Request.Headers["Authorization"]);

                string responseJson;
                if (ctx.Request.RawUrl == "/v1/teams")
                {
                    responseJson = """
                    {
                      "teams": [
                        {
                          "id": "tm_101",
                          "slug": "acme-eng",
                          "name": "Acme Engineering",
                          "avatarUrl": null,
                          "timezone": "Asia/Shanghai",
                          "authVersion": 7,
                          "roleId": "role_admin",
                          "roleKey": "admin",
                          "roleName": "Admin",
                          "memberStatus": "active",
                          "planId": "team-pro",
                          "subscriptionStatus": "active",
                          "seatLimit": 25
                        }
                      ]
                    }
                    """;
                }
                else if (ctx.Request.RawUrl == "/v1/teams/tm_101/bootstrap")
                {
                    responseJson = """
                    {
                      "id": "tm_101",
                      "slug": "acme-eng",
                      "name": "Acme Engineering",
                      "timezone": "Asia/Shanghai",
                      "authVersion": 7,
                      "memberStatus": "active",
                      "roleId": "role_admin",
                      "roleKey": "admin",
                      "roleName": "Admin",
                      "planId": "team-pro",
                      "subscriptionStatus": "active",
                      "subscriptionUsable": true,
                      "seatLimit": 25,
                      "effectivePermissions": ["cloud.machine.connect", "cloud.machine.shell"],
                      "providers": [
                        {
                          "id": "prov_1",
                          "kind": "anthropic",
                          "name": "Team Anthropic",
                          "isDefault": true,
                          "enabled": true,
                          "allowedModels": ["claude-sonnet-4-6"],
                          "blockedModels": ["legacy-model"],
                          "fallbackModel": "claude-sonnet-4-6",
                          "enforceForTeam": true
                        }
                      ],
                      "configVersion": 12,
                      "teamConfigJson": "{\"defaultAgentId\":\"claude\"}",
                      "enforcedPolicyJson": "{\"maxPermissionMode\":\"acceptEdits\",\"enforceTeamProvider\":true}"
                    }
                    """;
                }
                else if (ctx.Request.RawUrl == "/v1/teams/tm_101/cloud/machines")
                {
                    responseJson = $$"""
                    {
                      "machines": [
                        {
                          "id": "tcm_1",
                          "teamId": "tm_101",
                          "name": "Staging Cloud Box",
                          "planId": "c4-m8",
                          "state": "running",
                          "stage": "ready",
                          "deviceId": "{{hostIdentity.Id}}",
                          "sandboxId": "sbx_1",
                          "previewSlug": "staging-box",
                          "previewOriginTemplate": "https://{port}-{slug}.octo.run",
                          "createdByAccountId": "acc_owner",
                          "effectiveAccessLevel": "operator",
                          "online": true,
                          "createdAt": "2026-12-08T00:00:00Z",
                          "updatedAt": "2026-12-08T01:00:00Z"
                        }
                      ]
                    }
                    """;
                }
                else if (ctx.Request.RawUrl == "/v1/teams/tm_101/cloud/machines/tcm_1/connect-ticket")
                {
                    using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var reqText = await sr.ReadToEndAsync();
                    using var doc = JsonDocument.Parse(reqText);
                    seenClientPubKey = doc.RootElement.GetProperty("clientPublicKey").GetString() ?? "";

                    responseJson = $$"""
                    {
                      "machineId": "tcm_1",
                      "hostDeviceId": "{{hostIdentity.Id}}",
                      "hostPublicKey": "{{hostPubBase64}}",
                      "hostAccessTicket": "oht1.payload.sig",
                      "inferenceTicket": "oit1.inf-token",
                      "teamId": "tm_101",
                      "authVersion": 7,
                      "accessLevel": "operator",
                      "permissions": ["cloud.machine.connect", "cloud.machine.shell"],
                      "enforcedPolicyHash": "sha256:abc",
                      "expiresAt": "2026-12-08T12:30:00Z"
                    }
                    """;
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    continue;
                }

                var bytes = Encoding.UTF8.GetBytes(responseJson);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = bytes.Length;
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        });

        try
        {
            using var client = new TeamConnectClient();
            var serverUri = new Uri($"http://127.0.0.1:{port}");

            var teams = await client.ListTeamsAsync(serverUri, "oa1.test-token", ct);
            var team = Assert.Single(teams);
            Assert.Equal("tm_101", team.Id);
            Assert.Equal("Acme Engineering", team.Name);
            Assert.Equal("Admin", team.RoleName);
            Assert.Equal("active", team.SubscriptionStatus);
            Assert.Equal(25, team.SeatLimit);

            var bootstrap = await client.GetBootstrapAsync(serverUri, "oa1.test-token", "tm_101", ct);
            Assert.Equal("tm_101", bootstrap.TeamId);
            Assert.Equal("team-pro", bootstrap.SubscriptionPlanId);
            Assert.True(bootstrap.SubscriptionUsable);
            Assert.Equal(12, bootstrap.ConfigVersion);
            Assert.Contains("claude", bootstrap.TeamConfigJson);
            Assert.Contains("acceptEdits", bootstrap.EnforcedPolicyJson);
            var provider = Assert.Single(bootstrap.Providers);
            Assert.True(provider.EnforceForTeam);

            var machines = await client.ListCloudMachinesAsync(serverUri, "oa1.test-token", "tm_101", ct);
            var machine = Assert.Single(machines);
            Assert.Equal("tcm_1", machine.Id);
            Assert.Equal("operator", machine.EffectiveAccessLevel);
            Assert.True(machine.Online);

            var ticket = await client.RequestConnectTicketAsync(serverUri, "oa1.test-token", "tm_101", "tcm_1", "client-pub-b64", ct);
            Assert.Equal("client-pub-b64", seenClientPubKey);
            Assert.Equal(hostIdentity.Id, ticket.HostDeviceId);
            Assert.Equal(hostPubBase64, ticket.HostPublicKey);
            Assert.Equal("oht1.payload.sig", ticket.HostAccessTicket);
            Assert.Equal("oit1.inf-token", ticket.InferenceTicket);
            Assert.Equal("operator", ticket.AccessLevel);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task TeamConnectClient_EndToEnd_AuthenticatesInChannel_RenewsTicketAutomatically_AndStopsWithoutRetryOnRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spkiBase64 = Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo());
        const string kid = "team-k1";
        const string teamId = "tm_e2e";
        const string machineId = "tcm_e2e";

        using var hostIdentity = DeviceIdentity.Create();
        using var clientIdentity = DeviceIdentity.Create();
        var hostPubBase64 = Convert.ToBase64String(hostIdentity.PublicKey.Bytes);
        var clientPubBase64 = Convert.ToBase64String(clientIdentity.PublicKey.Bytes);

        var peersPath = Path.Combine(Path.GetTempPath(), "octopus-team-e2e-peers-" + Guid.NewGuid().ToString("N") + ".json");
        var peerStore = new PairedPeerStore(peersPath);

        using var authenticator = new HostTeamAuthenticator(hostIdentity.Id, teamId);
        authenticator.RegisterPublicKey(kid, spkiBase64);

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "1.0.0-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace],
        };

        await using var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("Team E2E Host", DeviceKind.Cloud),
            peerStore,
            new StubHostWorkspace(),
            hello)
        {
            TeamAuthenticator = authenticator,
        };

        // Ticket HTTP server:
        // Call 1 -> initial short-lived ticket (expires in 2s; with 1.8s lead time refresh fires in ~200ms)
        // Call 2 -> renewed ticket (expires in 2s; authVersion 2 -> refresh fires again in ~200ms)
        // Call 3+ -> 403 Forbidden (member_revoked) -> session transitions to Revoked and NEVER retries!
        var ticketCalls = 0;
        var port = FreePort();
        using var ticketServer = new HttpListener();
        ticketServer.Prefixes.Add($"http://127.0.0.1:{port}/");
        ticketServer.Start();

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await ticketServer.GetContextAsync(); }
                catch { break; }

                var call = Interlocked.Increment(ref ticketCalls);
                if (call >= 3)
                {
                    ctx.Response.StatusCode = 403;
                    ctx.Response.ContentType = "application/json";
                    var err = "{\"error\":\"member_revoked\",\"message\":\"Member removed from team.\"}"u8.ToArray();
                    ctx.Response.ContentLength64 = err.Length;
                    await ctx.Response.OutputStream.WriteAsync(err);
                    ctx.Response.Close();
                    continue;
                }

                var expiresAt = DateTimeOffset.UtcNow.AddSeconds(2);
                var oht = SignHostTicket(
                    signingKey,
                    kid,
                    hostIdentity.Id,
                    clientIdentity.PublicKey,
                    teamId,
                    "acc_member",
                    "Alice",
                    "operator",
                    ["cloud.machine.connect", "cloud.machine.shell"],
                    authVersion: call,
                    expiresAt: expiresAt);

                var json = $$"""
                {
                  "machineId": "{{machineId}}",
                  "hostDeviceId": "{{hostIdentity.Id}}",
                  "hostPublicKey": "{{hostPubBase64}}",
                  "hostAccessTicket": "{{oht}}",
                  "inferenceTicket": "oit1.tick-{{call}}",
                  "teamId": "{{teamId}}",
                  "authVersion": {{call}},
                  "accessLevel": "operator",
                  "permissions": ["cloud.machine.connect", "cloud.machine.shell"],
                  "expiresAt": "{{expiresAt:O}}"
                }
                """;
                var payload = Encoding.UTF8.GetBytes(json);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = payload.Length;
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
        });

        try
        {
            using var connectClient = new TeamConnectClient();
            var serverUri = new Uri($"http://127.0.0.1:{port}");
            var serveTasks = new List<Task>();

            await using var session = await connectClient.ConnectMachineAsync(
                teamId: teamId,
                machineId: machineId,
                clientIdentity: clientIdentity,
                clientDescription: new DeviceDescription("Alice Laptop", DeviceKind.Desktop),
                hello: hello,
                authSupplier: (_, _) => Task.FromResult<TeamAuthEndpoint?>(new TeamAuthEndpoint(serverUri, "oa1.member-tok")),
                dialTransport: (hostId, _) =>
                {
                    Assert.Equal(hostIdentity.Id, hostId);
                    var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
                    serveTasks.Add(hostService.ServeAsync(hostTransport, cancellationToken: ct));
                    return Task.FromResult<IMessageTransport>(clientTransport);
                },
                refreshLeadTime: TimeSpan.FromMilliseconds(1800),
                cancellationToken: ct).WaitAsync(Limit, ct);

            // Ephemeral Door: peer store was never touched
            Assert.Null(peerStore.Find(clientIdentity.PublicKey));
            Assert.Equal(TeamSessionState.Connected, session.State);
            Assert.Equal("operator", session.CurrentAuth.AccessLevel);
            Assert.Equal(1, session.CurrentAuth.AuthVersion);

            // Authenticated RPC works immediately over encrypted channel
            var projects = await session.Client.ListProjectsAsync(ct).WaitAsync(Limit, ct);
            Assert.NotNull(projects);

            // Wait for background renewal to run (call #2 -> team/refreshTicket) AND then revocation (call #3 -> 403)
            await WaitUntilAsync(() => session.RefreshCount >= 1, ct);
            await WaitUntilAsync(() => session.State == TeamSessionState.Revoked, ct);

            Assert.True(session.IsRevoked);
            Assert.Contains("Member removed", session.LastError ?? "", StringComparison.OrdinalIgnoreCase);

            // Verify NO infinite retries occur after revocation!
            var countAfterRevoke = Volatile.Read(ref ticketCalls);
            await Task.Delay(500, ct);
            Assert.Equal(countAfterRevoke, Volatile.Read(ref ticketCalls));
        }
        finally
        {
            serverCts.Cancel();
            ticketServer.Stop();
            await serverTask;
            try { if (File.Exists(peersPath)) File.Delete(peersPath); } catch { }
        }
    }

    [Fact]
    public async Task TeamConnectClient_Initial403_ThrowsTeamAccessRevokedException_AndConnectionsMarksRevokedWithoutRetry()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientIdentity = DeviceIdentity.Create();
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var calls = 0;
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                Interlocked.Increment(ref calls);
                ctx.Response.StatusCode = 403;
                ctx.Response.ContentType = "application/json";
                var body = "{\"error\":\"forbidden\",\"message\":\"Not a member of this team.\"}"u8.ToArray();
                ctx.Response.ContentLength64 = body.Length;
                await ctx.Response.OutputStream.WriteAsync(body);
                ctx.Response.Close();
            }
        });

        try
        {
            using var connectClient = new TeamConnectClient();
            var serverUri = new Uri($"http://127.0.0.1:{port}");

            var ex = await Assert.ThrowsAsync<TeamAccessRevokedException>(() =>
                connectClient.ConnectMachineAsync(
                    teamId: "tm_denied",
                    machineId: "tcm_1",
                    clientIdentity: clientIdentity,
                    clientDescription: new DeviceDescription("Test", DeviceKind.Desktop),
                    hello: new HelloMessage { Protocol = RemoteProtocol.Version },
                    authSupplier: (_, _) => Task.FromResult<TeamAuthEndpoint?>(new TeamAuthEndpoint(serverUri, "oa1.tok")),
                    dialTransport: (_, _) => throw new InvalidOperationException("Should never dial after 403"),
                    cancellationToken: ct));

            Assert.True(ex.IsAccessRevoked);
            Assert.Equal(1, calls);

            var peersPath = Path.Combine(Path.GetTempPath(), "octopus-team-revoke-" + Guid.NewGuid().ToString("N") + ".json");
            using var connections = new RemoteHostConnections(
                () => Task.FromResult(clientIdentity),
                () => new PairedPeerStore(peersPath),
                () => new DeviceDescription("Test", DeviceKind.Desktop),
                new HelloMessage { Protocol = RemoteProtocol.Version });
            connections.MarkTeamAccessRevoked("host-revoked", ex.Message);
            Assert.True(connections.IsTeamAccessRevoked("host-revoked"));
            Assert.Equal(RemoteHostState.Disconnected, connections.StateOf("host-revoked"));
            Assert.Contains("Not a member", connections.ErrorOf("host-revoked") ?? "", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            serverCts.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task RelayTeamClient_DeserializesNumericIds_BillingDay_RoleKey_AndAuditWireFields()
    {
        var ct = TestContext.Current.CancellationToken;
        using var http = new HttpClient(new InlineHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var json = path switch
            {
                "/v1/teams" => """
                    {
                      "teams": [
                        {
                          "id": "tm_wire",
                          "name": "Wire Team",
                          "slug": "wire",
                          "roleKey": "lead",
                          "roleName": "Lead",
                          "planId": "team-scale",
                          "memberCount": 11
                        }
                      ]
                    }
                    """,
                "/v1/teams/tm_wire/usage" => """
                    {
                      "fromDay": "2026-12-01",
                      "toDay": "2026-12-08",
                      "dailyRollups": [
                        {
                          "billingDay": "2026-12-08",
                          "accountId": "acc_1",
                          "displayName": "Alice",
                          "model": "claude-sonnet-4-6",
                          "requestCount": 4,
                          "inputTokens": 1000,
                          "outputTokens": 500,
                          "totalTokens": 1800,
                          "costUsd": 0.05
                        }
                      ],
                      "recentRequests": [
                        {
                          "id": 9876543210,
                          "accountId": "acc_1",
                          "displayName": "Alice",
                          "model": "claude-sonnet-4-6",
                          "inputTokens": 200,
                          "outputTokens": 100,
                          "costUsd": 0.01,
                          "status": "ok"
                        }
                      ]
                    }
                    """,
                "/v1/teams/tm_wire/audit" => """
                    {
                      "events": [
                        {
                          "id": 42001,
                          "action": "team.machine.connect",
                          "actorAccountId": "acc_1",
                          "actorDisplayName": "Alice Dev",
                          "resourceType": "cloud_machine",
                          "resourceId": "tcm_99",
                          "outcome": "allowed",
                          "createdAt": "2026-12-08T12:00:00Z"
                        }
                      ]
                    }
                    """,
                _ => "{}",
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }));

        var endpoint = new Octopus.Remote.Relay.RelayEndpoint(new Uri("https://server.example.test/"), "oa1.tok");

        var teams = await Octopus.Remote.Relay.RelayTeamClient.ListTeamsAsync(endpoint, ct, http);
        var team = Assert.Single(teams);
        Assert.Equal("lead", team.Role);
        Assert.Equal("team-scale", team.Plan);

        var usage = await Octopus.Remote.Relay.RelayTeamClient.GetUsageAsync(endpoint, "tm_wire", 7, ct, http);
        var rollup = Assert.Single(usage.DailyRollups);
        Assert.Equal("2026-12-08", rollup.Day);
        Assert.Equal(1800, rollup.TotalTokens);
        var reqItem = Assert.Single(usage.RecentRequests);
        Assert.Equal("9876543210", reqItem.Id);

        var events = await Octopus.Remote.Relay.RelayTeamClient.GetAuditEventsAsync(endpoint, "tm_wire", 20, ct, http);
        var ev = Assert.Single(events);
        Assert.Equal("42001", ev.Id);
        Assert.Equal("Alice Dev", ev.ActorName);
        Assert.Equal("cloud_machine", ev.TargetType);
        Assert.Equal("tcm_99", ev.TargetId);
        Assert.Equal("allowed", ev.Summary);
    }

    private sealed class InlineHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private static string SignHostTicket(
        ECDsa signingKey,
        string kid,
        string hostDeviceId,
        DevicePublicKey clientPublicKey,
        string teamId,
        string accountId,
        string displayName,
        string accessLevel,
        string[] permissions,
        long authVersion,
        DateTimeOffset expiresAt)
    {
        var now = DateTimeOffset.UtcNow;
        var payloadObj = new
        {
            kid,
            jti = Guid.NewGuid().ToString("N"),
            aud = hostDeviceId,
            cnf = Convert.ToBase64String(clientPublicKey.Bytes),
            teamId,
            accountId,
            displayName,
            authVersion,
            accessLevel,
            permissions,
            iat = now.ToUnixTimeSeconds(),
            exp = expiresAt.ToUnixTimeSeconds(),
        };
        var payloadBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObj));
        var payloadB64 = Base64Url.EncodeToString(payloadBytes);
        var signingInput = Encoding.ASCII.GetBytes(HostTeamAuthenticator.HostTicketPrefix + payloadB64);
        var sig = signingKey.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var sigB64 = Base64Url.EncodeToString(sig);
        return $"{HostTeamAuthenticator.HostTicketPrefix}{payloadB64}.{sigB64}";
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + Limit;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(25, ct);
        }
        Assert.True(predicate(), "Timed out waiting for condition.");
    }

    [Fact]
    public async Task TeamConnectClient_Timeout_ThrowsReadableRelayException_WhileCallerCancellationPropagates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var timeoutHttp = new HttpClient(new HangingHttpHandler())
        {
            Timeout = TimeSpan.FromMilliseconds(50),
        };
        using var client = new TeamConnectClient(timeoutHttp);

        var timeoutEx = await Assert.ThrowsAsync<RelayException>(() =>
            client.ListTeamsAsync(new Uri("https://octo.example.com"), "oa1.token", ct));
        Assert.Equal(RelayFailure.Unreachable, timeoutEx.Failure);
        Assert.Equal("The server did not answer in time.", timeoutEx.Message);

        using var cancelHttp = new HttpClient(new HangingHttpHandler())
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        using var cancelClient = new TeamConnectClient(cancelHttp);
        using var callerCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            cancelClient.ListTeamsAsync(new Uri("https://octo.example.com"), "oa1.token", callerCts.Token));
    }

    private sealed class HangingHttpHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable");
        }
    }

    private static int FreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private sealed class StubHostWorkspace : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new() { Name = "Team E2E Host", Os = "linux", AppVersion = "1.0.0-test", Home = "/home/octo" };
        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => Task.FromResult((Array.Empty<byte>(), 0L));
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new DummyDisposable());
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/home/octo");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class DummyDisposable : IDisposable { public void Dispose() { } }
    }
}
