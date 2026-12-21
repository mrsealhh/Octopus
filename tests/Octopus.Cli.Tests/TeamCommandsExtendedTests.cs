using System.Net;
using System.Text;
using Octopus.Cli.Commands;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class TeamCommandsExtendedTests
{
    [Fact]
    public async Task TeamCommands_Hosts_Roles_Groups_Presence_Sessions_Approvals_Activity_JsonOutput()
    {
        var routes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GET /v1/teams/tm_1/hosts"] = """{"hosts":[{"id":"thost_1","teamId":"tm_1","deviceId":"dev_1","name":"gpu-01","os":"linux","arch":"x64","tags":["gpu"],"status":"active","effectiveAccessLevel":"operator","online":true,"createdAt":"2026-12-14T00:00:00Z"}]}""",
            ["GET /v1/teams/tm_1/roles"] = """{"roles":[{"id":"role_owner","name":"Owner","systemKey":"owner","permissions":["team.delete"],"isBuiltIn":true},{"id":"trole_1","teamId":"tm_1","name":"Auditor","permissions":["audit.read"],"isBuiltIn":false}]}""",
            ["GET /v1/teams/tm_1/groups"] = """{"groups":[{"id":"tgrp_1","name":"Backend","memberAccountIds":["acc_1","acc_2"],"createdAt":"2026-12-14T00:00:00Z"}]}""",
            ["GET /v1/teams/tm_1/presence"] = """{"members":[{"accountId":"acc_1","displayName":"Alice","status":"busy","activeHostName":"gpu-01","activeAgentId":"claude-code","updatedAt":"2026-12-14T00:00:00Z"}]}""",
            ["GET /v1/teams/tm_1/sessions"] = """{"sessions":[{"id":"tsess_1","teamId":"tm_1","hostKind":"self_hosted_host","hostId":"thost_1","hostDeviceId":"dev_1","sessionId":"s1","title":"Fix bug","ownerAccountId":"acc_1","activeDriverAccountId":"acc_1","visibility":"team_collaborative","status":"running","pendingApprovalCount":1,"handoffEpoch":0,"lastActivityAt":"2026-12-14T00:00:00Z","createdAt":"2026-12-14T00:00:00Z"}]}""",
            ["GET /v1/teams/tm_1/approvals?status=pending"] = """{"approvals":[{"id":"sappr_1","teamId":"tm_1","sharedSessionId":"tsess_1","hostDeviceId":"dev_1","sessionId":"s1","toolCallId":"tc_1","toolName":"bash","summary":"git push","riskLevel":"high","requestedByAccountId":"acc_1","status":"pending","createdAt":"2026-12-14T00:00:00Z"}]}""",
            ["POST /v1/teams/tm_1/approvals/sappr_1/resolve"] = """{"id":"sappr_1","teamId":"tm_1","sharedSessionId":"tsess_1","hostDeviceId":"dev_1","sessionId":"s1","toolCallId":"tc_1","toolName":"bash","summary":"git push","riskLevel":"high","requestedByAccountId":"acc_1","status":"approved","decidedByAccountId":"acc_lead","createdAt":"2026-12-14T00:00:00Z"}""",
            ["GET /v1/teams/tm_1/activity?limit=50&severity=high"] = """{"items":[{"source":"execution","id":"hev_1","occurredAt":"2026-12-14T00:00:00Z","actorAccountId":"acc_1","eventType":"git.push","severity":"high","outcome":"ok","summary":"git push origin main"}]}""",
        };

        using var handler = new MapHttpHandler(routes);
        using var http = new HttpClient(handler);
        var endpoint = new RelayEndpoint(new Uri("https://octoterm.test"), "oa1.test_token");

        Task<RelayEndpoint?> GetEndpoint(bool _, CancellationToken __) => Task.FromResult<RelayEndpoint?>(endpoint);

        foreach (var (cmd, expectedSubstring) in new[]
        {
            (new[] { "hosts", "tm_1" }, "gpu-01"),
            (new[] { "roles", "tm_1" }, "Auditor"),
            (new[] { "groups", "tm_1" }, "Backend"),
            (new[] { "presence", "tm_1" }, "Alice"),
            (new[] { "sessions", "tm_1" }, "Fix bug"),
            (new[] { "approvals", "tm_1" }, "sappr_1"),
            (new[] { "approvals", "tm_1", "--approve", "sappr_1", "--note", "LGTM" }, "approved"),
            (new[] { "activity", "tm_1", "--severity", "high" }, "git.push"),
        })
        {
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            var output = new CliOutput(new CliGlobalOptions(true, false, null, null, []), stdout, stderr);
            var code = await TeamCommands.RunTeamCoreAsync(output, GetEndpoint, cmd, http, TestContext.Current.CancellationToken);
            Assert.Equal(CliExitCodes.Success, code);
            Assert.Contains(expectedSubstring, stdout.ToString(), StringComparison.Ordinal);
        }
    }

    private sealed class MapHttpHandler(Dictionary<string, string> routes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = $"{request.Method.Method} {request.RequestUri!.PathAndQuery}";
            if (routes.TryGetValue(key, out var json))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent($"{{\"error\":\"not_found\",\"key\":\"{key}\"}}", Encoding.UTF8, "application/json"),
            });
        }
    }
}
