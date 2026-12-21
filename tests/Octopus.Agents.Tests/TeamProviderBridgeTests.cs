using System.Net;
using System.Net.Sockets;
using System.Text;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class TeamProviderBridgeTests
{
    [Fact]
    public async Task TeamProviderBridge_ProxiesAnthropicAndOpenAi_TranslatesXApiKeyToBearer_StreamsSse_AndRetriesOn401()
    {
        var upstreamListener = StartUpstreamListener(out var upstreamPort);

        var receivedPaths = new List<string>();
        var receivedAuthHeaders = new List<string>();
        var receivedApiKeyHeaders = new List<string?>();
        var upstreamCalls = 0;

        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await upstreamListener.GetContextAsync(); }
                catch { break; }

                var call = Interlocked.Increment(ref upstreamCalls);
                receivedPaths.Add(ctx.Request.RawUrl ?? "");
                receivedAuthHeaders.Add(ctx.Request.Headers["Authorization"] ?? "");
                receivedApiKeyHeaders.Add(ctx.Request.Headers["x-api-key"]);

                if (call == 1)
                {
                    ctx.Response.StatusCode = 401;
                    var err = "{\"error\":{\"code\":\"token_expired\"}}"u8.ToArray();
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = err.Length;
                    await ctx.Response.OutputStream.WriteAsync(err);
                    ctx.Response.Close();
                    continue;
                }

                if ((ctx.Request.RawUrl ?? "").EndsWith("/v1/messages", StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "text/event-stream";
                    ctx.Response.SendChunked = true;
                    await ctx.Response.OutputStream.WriteAsync("data: {\"delta\":\"team-ok\"}\n\n"u8.ToArray());
                    await ctx.Response.OutputStream.FlushAsync();
                    await ctx.Response.OutputStream.WriteAsync("data: [DONE]\n\n"u8.ToArray());
                    await ctx.Response.OutputStream.FlushAsync();
                    ctx.Response.Close();
                    continue;
                }

                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                var okBody = "{\"id\":\"resp_1\",\"status\":\"completed\"}"u8.ToArray();
                ctx.Response.ContentLength64 = okBody.Length;
                await ctx.Response.OutputStream.WriteAsync(okBody);
                ctx.Response.Close();
            }
        });

        try
        {
            var tokenCalls = 0;
            var currentToken = "oa1.initial-token";
            using var bridge = new TeamProviderBridge((teamId, forceRefresh, _) =>
            {
                Interlocked.Increment(ref tokenCalls);
                if (forceRefresh) currentToken = "oa1.refreshed-token";
                var gatewayBase = new Uri($"http://127.0.0.1:{upstreamPort}/v1/teams/{Uri.EscapeDataString(teamId)}/ai");
                return Task.FromResult<TeamGatewayUpstream?>(
                    new TeamGatewayUpstream(gatewayBase, currentToken, DateTimeOffset.UtcNow.AddHours(1)));
            }, userAgent: "Octopus/TeamTest");

            var anthropicEndpoint = await bridge.ResolveRuntimeEndpointAsync("tm_bridge_1", ProviderProtocol.Anthropic);
            var openAiEndpoint = await bridge.ResolveRuntimeEndpointAsync("tm_bridge_1", ProviderProtocol.OpenAIResponses);

            Assert.NotNull(anthropicEndpoint);
            Assert.NotNull(openAiEndpoint);
            Assert.StartsWith("http://127.0.0.1:", anthropicEndpoint!.BaseUrl, StringComparison.Ordinal);
            Assert.Equal(anthropicEndpoint.BaseUrl + "/v1", openAiEndpoint!.BaseUrl);
            Assert.Equal(anthropicEndpoint.LocalApiKey, openAiEndpoint.LocalApiKey);
            Assert.StartsWith("oct-tm-", anthropicEndpoint.LocalApiKey, StringComparison.Ordinal);

            using var client = new HttpClient();

            // Wrong local key -> local 401 without hitting upstream
            using (var badReq = new HttpRequestMessage(HttpMethod.Post, anthropicEndpoint.BaseUrl + "/v1/messages"))
            {
                badReq.Headers.TryAddWithoutValidation("x-api-key", "wrong-key");
                badReq.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                using var badResp = await client.SendAsync(badReq);
                Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
                Assert.Equal(0, upstreamCalls);
            }

            // Valid Anthropic x-api-key -> hits /v1/teams/tm_bridge_1/ai/v1/messages, retries on 401 with refreshed oa1.*, streams SSE
            using (var req = new HttpRequestMessage(HttpMethod.Post, anthropicEndpoint.BaseUrl + "/v1/messages"))
            {
                req.Headers.TryAddWithoutValidation("x-api-key", anthropicEndpoint.LocalApiKey);
                req.Content = new StringContent("{\"model\":\"claude-sonnet-4-6\",\"stream\":true}", Encoding.UTF8, "application/json");
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var body = await resp.Content.ReadAsStringAsync();
                Assert.Contains("team-ok", body, StringComparison.Ordinal);
                Assert.Contains("[DONE]", body, StringComparison.Ordinal);
            }

            // Valid OpenAI Bearer -> hits /v1/teams/tm_bridge_1/ai/v1/responses
            using (var oaiReq = new HttpRequestMessage(HttpMethod.Post, openAiEndpoint.BaseUrl + "/responses"))
            {
                oaiReq.Headers.TryAddWithoutValidation("Authorization", "Bearer " + openAiEndpoint.LocalApiKey);
                oaiReq.Content = new StringContent("{\"model\":\"gpt-5\"}", Encoding.UTF8, "application/json");
                using var oaiResp = await client.SendAsync(oaiReq);
                Assert.Equal(HttpStatusCode.OK, oaiResp.StatusCode);
                var body = await oaiResp.Content.ReadAsStringAsync();
                Assert.Contains("resp_1", body, StringComparison.Ordinal);
            }

            Assert.Equal(3, upstreamCalls);
            Assert.Equal("/v1/teams/tm_bridge_1/ai/v1/messages", receivedPaths[0]);
            Assert.Equal("/v1/teams/tm_bridge_1/ai/v1/messages", receivedPaths[1]);
            Assert.Equal("/v1/teams/tm_bridge_1/ai/v1/responses", receivedPaths[2]);
            Assert.Equal("Bearer oa1.initial-token", receivedAuthHeaders[0]);
            Assert.Equal("Bearer oa1.refreshed-token", receivedAuthHeaders[1]);
            Assert.Equal("Bearer oa1.refreshed-token", receivedAuthHeaders[2]);
            Assert.All(receivedApiKeyHeaders, h => Assert.Null(h));

            bridge.InvalidateTeam("tm_bridge_1");
        }
        finally
        {
            serverCts.Cancel();
            CloseListenerSafely(upstreamListener);
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    [Fact]
    public async Task AgentBackendResolver_AndModelProviderService_ResolveTeamProvider_ViaTeamProviderBridge()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-tm-bridge-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var upstreamListener = StartUpstreamListener(out var upstreamPort);

        var seenModelAuth = "";
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await upstreamListener.GetContextAsync(); }
                catch { break; }

                seenModelAuth = ctx.Request.Headers["Authorization"] ?? "";
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                var payload = "{\"data\":[{\"id\":\"claude-sonnet-4-6\"}]}"u8.ToArray();
                ctx.Response.ContentLength64 = payload.Length;
                await ctx.Response.OutputStream.WriteAsync(payload);
                ctx.Response.Close();
            }
        });

        try
        {
            using var bridge = new TeamProviderBridge((teamId, _, _) =>
            {
                var gatewayBase = new Uri($"http://127.0.0.1:{upstreamPort}/v1/teams/{Uri.EscapeDataString(teamId)}/ai");
                return Task.FromResult<TeamGatewayUpstream?>(
                    new TeamGatewayUpstream(gatewayBase, "oa1.live-team-token", DateTimeOffset.UtcNow.AddHours(1)));
            });

            var store = new InMemoryProviderStore();
            var secrets = new NoSecretStore();
            var svc = new ModelProviderService(store, secrets, teamBridge: bridge);
            var records = TeamProviderRecordBuilder.BuildForTeam(
                "tm_42",
                "Acme Team",
                new Uri($"http://127.0.0.1:{upstreamPort}"),
                [new ManagedModelSpec { Id = "claude-sonnet-4-6", Enabled = true }]);

            foreach (var rec in records)
            {
                await svc.SaveAsync(rec);
            }

            var claudeDef = new AgentDefinition
            {
                Id = "claude",
                Name = "Claude Code",
                ProviderSupport = new AgentProviderCapability
                {
                    Protocols = ["anthropic"],
                    Strategy = ProviderMaterializeStrategies.Env,
                    BaseUrlEnv = "ANTHROPIC_BASE_URL",
                    ApiKeyEnv = "ANTHROPIC_API_KEY",
                    AltApiKeyEnv = "ANTHROPIC_AUTH_TOKEN",
                    ModelEnv = "ANTHROPIC_MODEL",
                },
            };
            var paths = new TempAppPaths(tempDir);
            var resolver = new AgentBackendResolver(svc, new ProviderMaterializer(paths, tempDir), accounts: null, cowork: null, teamBridge: bridge);
            var resolved = await resolver.ResolveAsync(
                claudeDef,
                new AgentProfile(),
                launch: new AgentLaunchOptions
                {
                    BackendRef = AgentBackendRefs.Provider(TeamProviderIds.Anthropic("tm_42")),
                    Model = "claude-sonnet-4-6",
                });

            Assert.True(resolved.IsProvider);
            Assert.NotNull(resolved.Environment);
            Assert.StartsWith("http://127.0.0.1:", resolved.Environment!["ANTHROPIC_BASE_URL"], StringComparison.Ordinal);
            var injectedSecret = resolved.Environment.TryGetValue("ANTHROPIC_AUTH_TOKEN", out var authTok)
                ? authTok
                : resolved.Environment["ANTHROPIC_API_KEY"];
            Assert.StartsWith("oct-tm-", injectedSecret, StringComparison.Ordinal);
            Assert.DoesNotContain("oa1.live-team-token", injectedSecret, StringComparison.Ordinal);

            // Also verify ModelProviderService.TestConnectionAsync routes through ITeamProviderBridge
            var testResult = await svc.TestConnectionAsync(records.Single(r => r.Protocol == ProviderProtocol.Anthropic));
            Assert.True(testResult.Succeeded, testResult.ErrorMessage);
            Assert.Equal("Bearer oa1.live-team-token", seenModelAuth);

            // Fail-closed: ModelProviderService with null TeamBridge must NOT fall through unauthenticated
            var noBridgeSvc = new ModelProviderService(store, secrets, teamBridge: null);
            var noBridgeTest = await noBridgeSvc.TestConnectionAsync(records.Single(r => r.Protocol == ProviderProtocol.Anthropic));
            Assert.False(noBridgeTest.Succeeded);
            Assert.Contains("unavailable", noBridgeTest.ErrorMessage ?? "", StringComparison.OrdinalIgnoreCase);

            // Fail-closed: TeamEnforcedPolicy.EnforceTeamProvider=true blocks personal/BYOK fallback when team provider is disabled
            var settings = new InMemorySettingsStore();
            var teamConfig = new TeamConfigService(settings);
            teamConfig.SetTeamCloudConfig(new Octopus.Core.Projects.TeamCloudConfigSnapshot(
                TeamId: "tm_42",
                Version: 1,
                CloudConfig: null,
                EnforcedPolicy: new Octopus.Core.Projects.TeamEnforcedPolicy { EnforceTeamProvider = true }));
            var teamProject = new Octopus.Core.Projects.Project { Id = "p1", Name = "TeamProj", Path = tempDir, TeamId = "tm_42" };
            svc.SetEnabled(TeamProviderIds.Anthropic("tm_42"), false);
            var enforcedResolver = new AgentBackendResolver(svc, new ProviderMaterializer(paths, tempDir), accounts: null, cowork: null, teamBridge: bridge, teamConfig: teamConfig);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                enforcedResolver.ResolveAsync(claudeDef, new AgentProfile(), project: teamProject));
        }
        finally
        {
            serverCts.Cancel();
            CloseListenerSafely(upstreamListener);
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static HttpListener StartUpstreamListener(out int port)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var candidatePort = FreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{candidatePort}/");
            try
            {
                listener.Start();
                port = candidatePort;
                return listener;
            }
            catch (HttpListenerException) when (attempt < 4)
            {
                CloseListenerSafely(listener);
            }
        }
        throw new InvalidOperationException("Exhausted attempts starting test HttpListener.");
    }

    private static void CloseListenerSafely(HttpListener listener)
    {
        try
        {
            // Close() unregisters prefixes once; calling both Stop() and Dispose() can trigger a second
            // RemovePrefixInternal/GetEPListener bind race on macOS managed HttpListener.
            listener.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
        }
    }

    private static int FreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private sealed class TempAppPaths(string root) : IAppPaths
    {
        public string ConfigDirectory => root;
        public string DataDirectory => root;
        public string CacheDirectory => root;
        public string StateDirectory => root;
        public string LogsDirectory => root;
    }
}
