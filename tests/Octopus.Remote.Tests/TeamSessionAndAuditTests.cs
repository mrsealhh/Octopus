using System.Net;
using System.Text;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class TeamSessionAndAuditTests
{
    private static TeamConnectionPrincipal MakePrincipal(
        string accountId,
        string displayName,
        string accessLevel,
        params string[] permissions) => new(
        TeamId: "tm_test",
        AccountId: accountId,
        DisplayName: displayName,
        AccessLevel: accessLevel,
        AuthVersion: 1,
        Permissions: new HashSet<string>(permissions, StringComparer.Ordinal),
        EnforcedPolicyHash: null,
        IssuedAt: DateTimeOffset.UtcNow,
        ExpiresAt: DateTimeOffset.UtcNow.AddMinutes(15));

    [Fact]
    public void SessionApprovalPolicy_StrictlySeparatesApproveOwnFromApproveTeam()
    {
        var owner = MakePrincipal("acc_alice", "Alice", "operator", "session.approve_own", "session.interact");
        var peer = MakePrincipal("acc_bob", "Bob", "operator", "session.approve_own", "session.interact");
        var lead = MakePrincipal("acc_carol", "Carol", "maintainer", "session.approve_own", "session.approve_team", "session.interact");
        var viewer = MakePrincipal("acc_dave", "Dave", "viewer", "session.approve_team");

        var (ownOk, _, ownIsTeam) = HostRpcAccessPolicy.CheckSessionApproval(owner, "acc_alice", "acc_alice");
        Assert.True(ownOk);
        Assert.False(ownIsTeam);

        // Peer with only approve_own MUST NOT approve Alice's session
        var (peerOk, peerReason, _) = HostRpcAccessPolicy.CheckSessionApproval(peer, "acc_alice", "acc_alice");
        Assert.False(peerOk);
        Assert.Equal("session_approve_team_denied", peerReason);

        // Lead with approve_team CAN approve Alice's session
        var (leadOk, _, leadIsTeam) = HostRpcAccessPolicy.CheckSessionApproval(lead, "acc_alice", "acc_alice");
        Assert.True(leadOk);
        Assert.True(leadIsTeam);

        // Viewer access level cannot approve even if role has permission
        var (viewerOk, viewerReason, _) = HostRpcAccessPolicy.CheckSessionApproval(viewer, "acc_alice", "acc_alice");
        Assert.False(viewerOk);
        Assert.Equal("access_level_denied", viewerReason);
    }

    [Fact]
    public void SessionCoordinator_TracksSpectators_EnforcesSingleDriver_AndHandlesHandoff()
    {
        var coord = new TeamSessionCoordinator();
        var alice = MakePrincipal("acc_alice", "Alice", "operator", "session.interact", "session.share_team");
        var bob = MakePrincipal("acc_bob", "Bob", "operator", "session.interact");
        var lead = MakePrincipal("acc_carol", "Carol", "maintainer", "session.interact", "session.approve_team");

        TeamSessionMetaMessage? lastBroadcast = null;
        using var sub = coord.Subscribe("item_1", m => lastBroadcast = m);

        coord.RegisterSession("item_1", alice, "team_collaborative");
        coord.JoinSpectator("item_1", "conn_alice", alice);
        coord.JoinSpectator("item_1", "conn_bob", bob);

        Assert.NotNull(lastBroadcast);
        Assert.Equal(2, lastBroadcast!.Spectators.Count);
        Assert.Equal("acc_alice", lastBroadcast.ActiveDriverAccountId);

        // Bob is a spectator -> driver write denied
        var (_, driverId, vis) = coord.GetOwnership("item_1");
        Assert.False(HostRpcAccessPolicy.CheckSessionDriverWrite(bob, driverId, vis).Allowed);
        Assert.True(HostRpcAccessPolicy.CheckSessionDriverWrite(alice, driverId, vis).Allowed);

        // Bob requests handoff -> Alice approves -> epoch increments & Bob becomes driver
        var req = coord.RequestHandoff("item_1", bob, "Taking over debugging", force: false);
        Assert.True(req.Allowed);
        Assert.Equal("acc_bob", req.Snapshot!.PendingHandoffRequesterId);

        var resp = coord.RespondHandoff("item_1", alice, "acc_bob", approve: true);
        Assert.True(resp.Allowed);
        Assert.Equal("acc_bob", resp.Snapshot!.ActiveDriverAccountId);
        Assert.Equal(1, resp.Snapshot.HandoffEpoch);
        Assert.True(HostRpcAccessPolicy.CheckSessionDriverWrite(bob, resp.Snapshot.ActiveDriverAccountId, vis).Allowed);
        Assert.False(HostRpcAccessPolicy.CheckSessionDriverWrite(alice, resp.Snapshot.ActiveDriverAccountId, vis).Allowed);

        // Maintainer/Lead can force handoff
        var forced = coord.RequestHandoff("item_1", lead, "Incident takeover", force: true);
        Assert.True(forced.Allowed);
        Assert.Equal("acc_carol", forced.Snapshot!.ActiveDriverAccountId);
        Assert.Equal(2, forced.Snapshot.HandoffEpoch);
    }

    [Fact]
    public async Task HostAuditCollector_RedactsSecrets_PersistsSpool_AndFlushesBatch()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-audit-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var spoolPath = Path.Combine(tempDir, "audit-spool.jsonl");
        string? capturedPayload = null;
        string? capturedDeviceHeader = null;

        try
        {
            var principal = MakePrincipal("acc_alice", "Alice", "operator");

            // Record while offline (no server) -> persists to spool with secrets redacted
            using (var offlineCollector = new HostAuditCollector(null, "dev_host_1", null, spoolPath, enableBackgroundTimer: false))
            {
                offlineCollector.Record(
                    principal,
                    "shell.exec",
                    "high",
                    "curl -H 'Authorization: Bearer oa1.supersecretvalue12345' https://example.com",
                    sessionId: "sess_1");
                Assert.Equal(1, offlineCollector.PendingCount);
            }

            Assert.True(File.Exists(spoolPath));
            var spoolText = await File.ReadAllTextAsync(spoolPath, TestContext.Current.CancellationToken);
            Assert.DoesNotContain("oa1.supersecretvalue12345", spoolText, StringComparison.Ordinal);

            // Restart collector with HTTP handler -> loads spool and flushes batch
            using var handler = new StubHttpHandler(async req =>
            {
                capturedDeviceHeader = req.Headers.GetValues("X-Octopus-Host-Device-Id").FirstOrDefault();
                capturedPayload = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"inserted\":1}", Encoding.UTF8, "application/json"),
                };
            });
            using var http = new HttpClient(handler);
            using var onlineCollector = new HostAuditCollector(
                new Uri("https://octoterm.test"),
                "dev_host_1",
                "ohc1.host_cred_secret",
                spoolPath,
                http,
                enableBackgroundTimer: false);

            Assert.Equal(1, onlineCollector.PendingCount);
            var flushed = await onlineCollector.FlushAsync(TestContext.Current.CancellationToken);
            Assert.Equal(1, flushed);
            Assert.Equal(0, onlineCollector.PendingCount);
            Assert.Equal("dev_host_1", capturedDeviceHeader);
            Assert.Contains("shell.exec", capturedPayload, StringComparison.Ordinal);
            Assert.DoesNotContain("oa1.supersecretvalue12345", capturedPayload, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
