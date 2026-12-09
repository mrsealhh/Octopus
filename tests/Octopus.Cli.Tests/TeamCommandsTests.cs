using System.Net;
using System.Text;
using System.Text.Json;
using Octopus.Cli.Commands;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class TeamCommandsTests
{
    private static readonly RelayEndpoint StubEndpoint = new(new Uri("https://team-api.example.test/"), "tok_test_123");

    [Fact]
    public async Task Team_list_renders_table_and_json_and_sends_bearer_token()
    {
        var ct = TestContext.Current.CancellationToken;
        var seen = new List<HttpRequestMessage>();
        using var http = CreateStubHttp((req, _) =>
        {
            seen.Add(req);
            return JsonResponse("""
                {
                  "teams": [
                    { "id": "tm_alpha", "name": "Alpha Labs", "slug": "alpha", "role": "owner", "plan": "team_pro", "memberCount": 8 },
                    { "id": "tm_beta", "name": "Beta Ops", "slug": "beta", "role": "member", "memberCount": 3 }
                  ]
                }
                """);
        });

        // Human table mode
        var (code, stdout, stderr) = await RunAsync(["list"], json: false, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal("", stderr);
        Assert.Contains("TEAM ID", stdout, StringComparison.Ordinal);
        Assert.Contains("tm_alpha", stdout, StringComparison.Ordinal);
        Assert.Contains("Alpha Labs", stdout, StringComparison.Ordinal);
        Assert.Contains("owner", stdout, StringComparison.Ordinal);
        Assert.Contains("tm_beta", stdout, StringComparison.Ordinal);

        Assert.Single(seen);
        Assert.Equal("/v1/teams", seen[0].RequestUri!.AbsolutePath);
        Assert.Equal("Bearer", seen[0].Headers.Authorization?.Scheme);
        Assert.Equal("tok_test_123", seen[0].Headers.Authorization?.Parameter);

        // JSON mode
        var (jsonCode, jsonOut, jsonErr) = await RunAsync(["list"], json: true, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, jsonCode);
        Assert.Equal("", jsonErr);
        using var doc = JsonDocument.Parse(jsonOut);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Equal("tm_alpha", doc.RootElement[0].GetProperty("id").GetString());
        Assert.Equal("owner", doc.RootElement[0].GetProperty("role").GetString());
        Assert.Equal(8, doc.RootElement[0].GetProperty("memberCount").GetInt32());
    }

    [Fact]
    public async Task Team_machines_renders_access_levels_and_json()
    {
        var ct = TestContext.Current.CancellationToken;
        string? requestedPath = null;
        using var http = CreateStubHttp((req, _) =>
        {
            requestedPath = req.RequestUri!.PathAndQuery;
            return JsonResponse("""
                {
                  "machines": [
                    {
                      "id": "tcm_01",
                      "teamId": "tm_alpha",
                      "name": "gpu-box-1",
                      "region": "us-east",
                      "state": "running",
                      "online": true,
                      "deviceId": "dev_1",
                      "accessLevel": "operator",
                      "planId": "team-xl"
                    },
                    {
                      "id": "tcm_02",
                      "teamId": "tm_alpha",
                      "name": "staging-ro",
                      "region": "eu-west",
                      "state": "stopped",
                      "online": false,
                      "myAccessLevel": "viewer"
                    }
                  ]
                }
                """);
        });

        var (code, stdout, stderr) = await RunAsync(["machines", "tm_alpha"], json: false, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal("", stderr);
        Assert.Equal("/v1/teams/tm_alpha/cloud/machines", requestedPath);
        Assert.Contains("ACCESS LEVEL", stdout, StringComparison.Ordinal);
        Assert.Contains("gpu-box-1", stdout, StringComparison.Ordinal);
        Assert.Contains("operator", stdout, StringComparison.Ordinal);
        Assert.Contains("staging-ro", stdout, StringComparison.Ordinal);
        Assert.Contains("viewer", stdout, StringComparison.Ordinal);

        var (jsonCode, jsonOut, _) = await RunAsync(["machines", "tm_alpha"], json: true, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, jsonCode);
        using var doc = JsonDocument.Parse(jsonOut);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Equal("operator", doc.RootElement[0].GetProperty("accessLevel").GetString());
        Assert.True(doc.RootElement[0].GetProperty("online").GetBoolean());
        Assert.Equal("viewer", doc.RootElement[1].GetProperty("accessLevel").GetString());
    }

    [Fact]
    public async Task Team_usage_supports_days_option_and_summarizes_spend()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new List<string>();
        using var http = CreateStubHttp((req, _) =>
        {
            paths.Add(req.RequestUri!.PathAndQuery);
            return JsonResponse("""
                {
                  "fromDay": "2026-12-01",
                  "toDay": "2026-12-08",
                  "dailyRollups": [
                    {
                      "day": "2026-12-07",
                      "accountId": "acc_alice",
                      "displayName": "Alice",
                      "model": "claude-sonnet-4-5",
                      "requestCount": 12,
                      "inputTokens": 40000,
                      "outputTokens": 10000,
                      "totalTokens": 50000,
                      "costUsd": 0.425
                    },
                    {
                      "day": "2026-12-08",
                      "accountId": "acc_bob",
                      "displayName": "Bob",
                      "model": "gpt-5.4",
                      "requestCount": 5,
                      "inputTokens": 12000,
                      "outputTokens": 3000,
                      "totalTokens": 15000,
                      "costUsd": 0.175
                    }
                  ],
                  "recentRequests": [
                    {
                      "id": "req_1",
                      "accountId": "acc_bob",
                      "displayName": "Bob",
                      "model": "gpt-5.4",
                      "inputTokens": 2000,
                      "outputTokens": 500,
                      "costUsd": 0.03,
                      "status": "ok"
                    }
                  ]
                }
                """);
        });

        // Default days = 7
        var (code1, stdout1, stderr1) = await RunAsync(["usage", "tm_alpha"], json: false, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, code1);
        Assert.Equal("", stderr1);
        Assert.Contains("17 requests", stdout1, StringComparison.Ordinal);
        Assert.Contains("$0.6000", stdout1, StringComparison.Ordinal);
        Assert.Contains("Alice", stdout1, StringComparison.Ordinal);
        Assert.Contains("Bob", stdout1, StringComparison.Ordinal);

        // Explicit --days 14 and --days=30 in JSON mode
        var (code2, jsonOut, _) = await RunAsync(["usage", "tm_alpha", "--days", "14"], json: true, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, code2);
        var (code3, _, _) = await RunAsync(["usage", "tm_alpha", "--days=30"], json: true, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, code3);

        Assert.Equal(
            ["/v1/teams/tm_alpha/usage?days=7", "/v1/teams/tm_alpha/usage?days=14", "/v1/teams/tm_alpha/usage?days=30"],
            paths);

        using var doc = JsonDocument.Parse(jsonOut);
        Assert.Equal("tm_alpha", doc.RootElement.GetProperty("teamId").GetString());
        Assert.Equal(17, doc.RootElement.GetProperty("totalRequests").GetInt64());
        Assert.Equal(52000, doc.RootElement.GetProperty("totalInputTokens").GetInt64());
        Assert.Equal(13000, doc.RootElement.GetProperty("totalOutputTokens").GetInt64());
        Assert.Equal(0.6, doc.RootElement.GetProperty("totalCostUsd").GetDouble(), 4);
        Assert.Equal(2, doc.RootElement.GetProperty("dailyRollups").GetArrayLength());
        Assert.Equal(1, doc.RootElement.GetProperty("recentRequests").GetArrayLength());
    }

    [Fact]
    public async Task Team_audit_supports_limit_option_and_renders_events()
    {
        var ct = TestContext.Current.CancellationToken;
        var paths = new List<string>();
        using var http = CreateStubHttp((req, _) =>
        {
            paths.Add(req.RequestUri!.PathAndQuery);
            return JsonResponse("""
                {
                  "events": [
                    {
                      "id": "aud_1",
                      "action": "team.policy.updated",
                      "actorAccountId": "acc_admin",
                      "actorName": "Admin",
                      "targetType": "team",
                      "targetId": "tm_alpha",
                      "summary": "Set maxPermissionMode=acceptEdits",
                      "createdAt": "2026-12-08T10:15:00Z"
                    }
                  ]
                }
                """);
        });

        var (code1, stdout1, stderr1) = await RunAsync(["audit", "tm_alpha"], json: false, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, code1);
        Assert.Equal("", stderr1);
        Assert.Contains("2026-12-08 10:15:00Z", stdout1, StringComparison.Ordinal);
        Assert.Contains("team.policy.updated", stdout1, StringComparison.Ordinal);
        Assert.Contains("Admin", stdout1, StringComparison.Ordinal);
        Assert.Contains("team:tm_alpha", stdout1, StringComparison.Ordinal);

        var (code2, jsonOut, _) = await RunAsync(["audit", "tm_alpha", "--limit", "5"], json: true, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, code2);
        var (code3, _, _) = await RunAsync(["audit", "tm_alpha", "--limit=50"], json: true, StubEndpoint, http, ct);
        Assert.Equal(CliExitCodes.Success, code3);

        Assert.Equal(
            ["/v1/teams/tm_alpha/audit?limit=20", "/v1/teams/tm_alpha/audit?limit=5", "/v1/teams/tm_alpha/audit?limit=50"],
            paths);

        using var doc = JsonDocument.Parse(jsonOut);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
        Assert.Equal("aud_1", doc.RootElement[0].GetProperty("id").GetString());
        Assert.Equal("team.policy.updated", doc.RootElement[0].GetProperty("action").GetString());
    }

    [Fact]
    public async Task Team_commands_validate_arguments_auth_and_server_errors()
    {
        var ct = TestContext.Current.CancellationToken;
        using var forbiddenHttp = CreateStubHttp((_, _) =>
            new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("""{"error":"forbidden","detail":"Not a member of this team."}""", Encoding.UTF8, "application/json"),
            });

        // Help returns success
        var (helpCode, helpOut, _) = await RunAsync([], json: false, StubEndpoint, forbiddenHttp, ct);
        Assert.Equal(CliExitCodes.Success, helpCode);
        Assert.Contains("octopus team", helpOut, StringComparison.Ordinal);

        // Usage errors
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["machines"], false, StubEndpoint, forbiddenHttp, ct)).Code);
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["usage"], false, StubEndpoint, forbiddenHttp, ct)).Code);
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["usage", "tm_1", "--days", "0"], false, StubEndpoint, forbiddenHttp, ct)).Code);
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["usage", "tm_1", "--days=400"], false, StubEndpoint, forbiddenHttp, ct)).Code);
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["usage", "tm_1", "--bogus"], false, StubEndpoint, forbiddenHttp, ct)).Code);
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["audit"], false, StubEndpoint, forbiddenHttp, ct)).Code);
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["audit", "tm_1", "--limit", "abc"], false, StubEndpoint, forbiddenHttp, ct)).Code);
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["audit", "tm_1", "--limit=999"], false, StubEndpoint, forbiddenHttp, ct)).Code);
        Assert.Equal(CliExitCodes.Usage, (await RunAsync(["unknown-sub"], false, StubEndpoint, forbiddenHttp, ct)).Code);

        // Not signed in
        var (noAuthCode, _, noAuthErr) = await RunAsync(["list"], false, endpoint: null, forbiddenHttp, ct);
        Assert.Equal(CliExitCodes.Error, noAuthCode);
        Assert.Contains("Not signed in", noAuthErr, StringComparison.Ordinal);

        // Server 403 surfaces detail cleanly
        var (serverErrCode, _, serverErr) = await RunAsync(["machines", "tm_secret"], false, StubEndpoint, forbiddenHttp, ct);
        Assert.Equal(CliExitCodes.Error, serverErrCode);
        Assert.Contains("Not a member of this team.", serverErr, StringComparison.Ordinal);

        // --help recognized anywhere in usage/audit options
        var (usageHelpCode, usageHelpOut, _) = await RunAsync(["usage", "tm_1", "--help"], false, StubEndpoint, forbiddenHttp, ct);
        Assert.Equal(CliExitCodes.Success, usageHelpCode);
        Assert.Contains("octopus team usage", usageHelpOut, StringComparison.Ordinal);

        var (auditHelpCode, auditHelpOut, _) = await RunAsync(["audit", "tm_1", "-h"], false, StubEndpoint, forbiddenHttp, ct);
        Assert.Equal(CliExitCodes.Success, auditHelpCode);
        Assert.Contains("octopus team audit", auditHelpOut, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Team_commands_retry_once_with_fresh_token_on_401_and_parse_numeric_ids()
    {
        var ct = TestContext.Current.CancellationToken;
        var seenTokens = new List<string>();
        using var http = CreateStubHttp((req, _) =>
        {
            var token = req.Headers.Authorization?.Parameter ?? "";
            seenTokens.Add(token);
            if (token == "tok_stale")
            {
                return JsonResponse("""{"error":"unauthorized","detail":"Token expired"}""", HttpStatusCode.Unauthorized);
            }
            return JsonResponse("""
                {
                  "fromDay": "2026-12-01",
                  "toDay": "2026-12-08",
                  "dailyRollups": [
                    {
                      "billingDay": "2026-12-08",
                      "accountId": "acc_1",
                      "displayName": "Alice",
                      "model": "claude-sonnet-4-6",
                      "requestCount": 2,
                      "inputTokens": 1000,
                      "outputTokens": 500,
                      "totalTokens": 2200,
                      "costUsd": 0.12
                    }
                  ],
                  "recentRequests": [
                    {
                      "id": 123456,
                      "accountId": "acc_1",
                      "displayName": "Alice",
                      "model": "claude-sonnet-4-6",
                      "inputTokens": 1000,
                      "outputTokens": 500,
                      "costUsd": 0.12,
                      "status": "ok"
                    }
                  ]
                }
                """);
        });

        var opts = new CliGlobalOptions(Json: false, Quiet: false, DataDirectory: null, ServerUrl: null, CommandArgs: ["usage", "tm_alpha"]);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(opts, stdout, stderr);
        var code = await TeamCommands.RunTeamCoreAsync(
            output,
            (fresh, _) => Task.FromResult<RelayEndpoint?>(new RelayEndpoint(
                new Uri("https://team-api.example.test/"),
                fresh ? "tok_fresh" : "tok_stale")),
            ["usage", "tm_alpha"],
            http,
            ct);

        Assert.Equal(CliExitCodes.Success, code);
        Assert.Equal(["tok_stale", "tok_fresh"], seenTokens);
        Assert.Contains("2200 tokens", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("2026-12-08", stdout.ToString(), StringComparison.Ordinal);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> RunAsync(
        string[] args,
        bool json,
        RelayEndpoint? endpoint,
        HttpClient http,
        CancellationToken ct)
    {
        var opts = new CliGlobalOptions(Json: json, Quiet: false, DataDirectory: null, ServerUrl: null, CommandArgs: args);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var output = new CliOutput(opts, stdout, stderr);
        var code = await TeamCommands.RunTeamCoreAsync(
            output,
            _ => Task.FromResult(endpoint),
            args,
            http,
            ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static HttpClient CreateStubHttp(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler) =>
        new(new StubHttpHandler(handler));

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request, cancellationToken));
    }
}
