using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Activity;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Host;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Week 4 tests for Host session-level <see cref="TeamGatewayLoopbackProxy"/> auto-injection &amp; attribution,
/// <see cref="TeamEnforcedPolicy"/> runtime sync &amp; anti-bypass clamping, and export RPC enforcement.
/// </summary>
public sealed class TeamHostSessionPolicyTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [AvaloniaFact]
    public async Task TeamHost_AutoInjectsSessionProxyPerInitiator_BlocksViewerOverwrite_AndRevokesInFlightImmediately()
    {
        var ct = TestContext.Current.CancellationToken;
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spkiBase64 = Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo());
        const string kid = "team-sign-w4";
        const string teamId = "tm_w4_proxy";

        var seenUpstream = new ConcurrentQueue<(string Path, string? Auth, string? Machine)>();
        var holdEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var upstreamListener = StartUpstreamStub(seenUpstream, holdEntered, releaseHold, out var upstreamBaseUrl);

        await using var host = new TeamHostFixture(teamId, upstreamBaseUrl, kid, spkiBase64);
        using var opAId = DeviceIdentity.Create();
        using var opBId = DeviceIdentity.Create();
        using var viewerId = DeviceIdentity.Create();

        var (opAConn, opAServe) = await host.ConnectAndAuthAsync(
            opAId, signingKey, kid, "acc_a", "Operator A", "operator",
            ["cloud.machine.connect", "cloud.machine.shell", "session.create", "session.interact", "cloud.machine.files_read", "cloud.machine.files_write"],
            inferenceTicket: "oit1.token-a", ct: ct);
        await using var opADispose = opAConn;

        var (opBConn, opBServe) = await host.ConnectAndAuthAsync(
            opBId, signingKey, kid, "acc_b", "Operator B", "operator",
            ["cloud.machine.connect", "cloud.machine.shell", "session.create", "session.interact", "cloud.machine.files_read", "cloud.machine.files_write"],
            inferenceTicket: "oit1.token-b", ct: ct);
        await using var opBDispose = opBConn;

        var (viewerConn, viewerServe) = await host.ConnectAndAuthAsync(
            viewerId, signingKey, kid, "acc_viewer", "Viewer", "viewer",
            ["cloud.machine.read", "cloud.machine.files_read", "session.read_team"],
            inferenceTicket: "oit1.token-viewer", ct: ct);
        await using var viewerDispose = viewerConn;

        // 1. Operator A creates an agent session (attempting to pass a forged TunnelProvider).
        var createdA = await opAConn.RequestAsync(
            RemoteMethods.ItemCreate,
            new CreateItemMessage
            {
                ProjectId = host.Project.Id,
                Kind = ItemKinds.Agent,
                AgentId = "claude",
                Title = "Op A Claude",
                Surface = "terminal",
                TunnelProvider = new LlmTunnelProviderMessage { GrantToken = "forged-client-grant" },
            },
            RemoteJsonContext.Default.CreateItemMessage,
            RemoteJsonContext.Default.ItemMessage,
            ct).WaitAsync(Limit, ct);

        var itemA = host.Project.Items.Single(i => i.Id == createdA.Id);
        Assert.NotNull(itemA.Launch);
        Assert.Null(itemA.Launch!.TunnelProvider);
        Assert.True(itemA.Launch.BackendPinned);
        Assert.Null(itemA.Launch.BackendRef);
        Assert.NotNull(itemA.Launch.Env);
        var envA = itemA.Launch.Env!;
        Assert.Equal(teamId, envA["OCTOPUS_TEAM_ID"]);
        Assert.Equal("acc_a", envA["OCTOPUS_TEAM_ACCOUNT_ID"]);
        Assert.Equal("0", envA["CLAUDE_CODE_AUTO_MODE_SERVER"]);
        var anthropicUrlA = envA["ANTHROPIC_BASE_URL"];
        var openAiUrlA = envA["OPENAI_BASE_URL"];
        Assert.Contains("/g/", anthropicUrlA, StringComparison.Ordinal);
        Assert.EndsWith("/v1", openAiUrlA, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(envA["ANTHROPIC_API_KEY"]));
        Assert.False(string.IsNullOrWhiteSpace(envA["OPENAI_API_KEY"]));

        // 2. Operator B creates a second agent session -> isolated grant & attribution to acc_b.
        var createdB = await opBConn.RequestAsync(
            RemoteMethods.ItemCreate,
            new CreateItemMessage
            {
                ProjectId = host.Project.Id,
                Kind = ItemKinds.Agent,
                AgentId = "codex",
                Title = "Op B Codex",
                Surface = "terminal",
            },
            RemoteJsonContext.Default.CreateItemMessage,
            RemoteJsonContext.Default.ItemMessage,
            ct).WaitAsync(Limit, ct);

        var itemB = host.Project.Items.Single(i => i.Id == createdB.Id);
        var envB = itemB.Launch!.Env!;
        var anthropicUrlB = envB["ANTHROPIC_BASE_URL"];
        var openAiUrlB = envB["OPENAI_BASE_URL"];
        Assert.Equal("acc_b", envB["OCTOPUS_TEAM_ACCOUNT_ID"]);
        Assert.NotEqual(anthropicUrlA, anthropicUrlB);

        // 3. Verify requests to Operator A's Anthropic URL and Operator B's OpenAI URL carry the right initiator ticket.
        using var http = new HttpClient();
        using (var respA = await http.PostAsync(anthropicUrlA + "/v1/messages", new StringContent("{}", Encoding.UTF8, "application/json"), ct))
        {
            Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
        }
        Assert.True(seenUpstream.TryDequeue(out var hitA));
        Assert.Equal($"/v1/teams/{teamId}/ai/v1/messages", hitA.Path);
        Assert.Equal("Bearer oit1.token-a", hitA.Auth);
        Assert.Equal("tcm_w4", hitA.Machine);

        using (var respB = await http.PostAsync(openAiUrlB + "/responses", new StringContent("{}", Encoding.UTF8, "application/json"), ct))
        {
            Assert.Equal(HttpStatusCode.OK, respB.StatusCode);
        }
        Assert.True(seenUpstream.TryDequeue(out var hitB));
        Assert.Equal($"/v1/teams/{teamId}/ai/v1/responses", hitB.Path);
        Assert.Equal("Bearer oit1.token-b", hitB.Auth);

        // 4. Operator A attaches to itemA -> verifies real LaunchSpec.Environment passed to the terminal factory!
        await opAConn.RequestAsync(
            RemoteMethods.SessionAttach,
            new AttachMessage { ItemId = itemA.Id, Channel = 1, Columns = 80, Rows = 24 },
            RemoteJsonContext.Default.AttachMessage,
            RemoteJsonContext.Default.AttachedMessage,
            ct).WaitAsync(Limit, ct);
        Assert.NotEmpty(host.TerminalFactory.StartedSpecs);
        var initialSpec = host.TerminalFactory.StartedSpecs[^1];
        Assert.Equal(anthropicUrlA, initialSpec.Environment["ANTHROPIC_BASE_URL"]);
        Assert.Equal(openAiUrlA, initialSpec.Environment["OPENAI_BASE_URL"]);
        Assert.Equal("acc_a", initialSpec.Environment["OCTOPUS_TEAM_ACCOUNT_ID"]);

        // 5. Viewer attaches to Operator A's session with a forged TunnelProvider -> CANNOT overwrite attribution!
        var attachEnvBefore = new Dictionary<string, string>(envA, StringComparer.Ordinal);
        await viewerConn.RequestAsync(
            RemoteMethods.SessionAttach,
            new AttachMessage
            {
                ItemId = itemA.Id,
                Channel = 2,
                Columns = 80,
                Rows = 24,
                TunnelProvider = new LlmTunnelProviderMessage { GrantToken = "viewer-hijack-grant" },
            },
            RemoteJsonContext.Default.AttachMessage,
            RemoteJsonContext.Default.AttachedMessage,
            ct).WaitAsync(Limit, ct);
        Assert.Equal(attachEnvBefore["ANTHROPIC_BASE_URL"], itemA.Launch.Env!["ANTHROPIC_BASE_URL"]);
        Assert.Equal("acc_a", itemA.Launch.Env!["OCTOPUS_TEAM_ACCOUNT_ID"]);
        Assert.Null(itemA.Launch.TunnelProvider);

        // 6. Operator A restarts their session -> grant is refreshed and restarted process gets new loopback URL attributed to acc_a.
        await opAConn.RequestAsync(
            RemoteMethods.SessionRestart,
            new RestartItemMessage { ItemId = itemA.Id },
            RemoteJsonContext.Default.RestartItemMessage,
            RemoteJsonContext.Default.Nothing,
            ct).WaitAsync(Limit, ct);

        var restartedUrlA = itemA.Launch.Env!["ANTHROPIC_BASE_URL"];
        Assert.NotEqual(anthropicUrlA, restartedUrlA);
        Assert.Equal("acc_a", itemA.Launch.Env!["OCTOPUS_TEAM_ACCOUNT_ID"]);
        Assert.True(host.TerminalFactory.StartedSpecs.Count >= 2);
        Assert.Equal(restartedUrlA, host.TerminalFactory.StartedSpecs[^1].Environment["ANTHROPIC_BASE_URL"]);

        // Previous grant token from before restart MUST be revoked immediately.
        using (var staleResp = await http.PostAsync(anthropicUrlA + "/v1/messages", new StringContent("{}", Encoding.UTF8, "application/json"), ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, staleResp.StatusCode);
        }

        // 6. Start an IN-FLIGHT inference request for Operator A, then revoke acc_a mid-flight -> immediate 401 grant_revoked!
        var inFlightTask = http.PostAsync(restartedUrlA + "/v1/messages?hold=1", new StringContent("{}", Encoding.UTF8, "application/json"), ct);
        await holdEntered.Task.WaitAsync(Limit, ct);

        var kicked = await host.Service.RevokeTeamMemberAsync(teamId, "acc_a");
        Assert.Equal(1, kicked);

        using var inFlightResp = await inFlightTask.WaitAsync(Limit, ct);
        var inFlightBody = await inFlightResp.Content.ReadAsStringAsync(ct);
        Assert.Equal(HttpStatusCode.Unauthorized, inFlightResp.StatusCode);
        Assert.Contains("grant_revoked", inFlightBody, StringComparison.Ordinal);

        // Subsequent request for Operator A also returns 401 grant_revoked, while Operator B keeps working!
        using (var afterRevokeA = await http.PostAsync(restartedUrlA + "/v1/messages", new StringContent("{}", Encoding.UTF8, "application/json"), ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, afterRevokeA.StatusCode);
            Assert.Contains("grant_revoked", await afterRevokeA.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
        }

        using (var stillAliveB = await http.PostAsync(openAiUrlB + "/responses", new StringContent("{}", Encoding.UTF8, "application/json"), ct))
        {
            Assert.Equal(HttpStatusCode.OK, stillAliveB.StatusCode);
        }

        releaseHold.TrySetResult();
        await opAConn.Completion.WaitAsync(Limit, ct);
        await opBConn.DisposeAsync();
        await viewerConn.DisposeAsync();
        await Task.WhenAll(opAServe, opBServe, viewerServe).WaitAsync(Limit, ct);
    }

    [AvaloniaFact]
    public async Task HostWorkspace_EnforcesTeamPolicyClamping_BlocksModelAndPermissionBypass_AndRejectsExports()
    {
        var ct = TestContext.Current.CancellationToken;
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spkiBase64 = Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo());
        const string kid = "team-sign-policy";
        const string teamId = "tm_w4_policy";

        var seenUpstream = new ConcurrentQueue<(string Path, string? Auth, string? Machine)>();
        using var upstreamListener = StartUpstreamStub(seenUpstream, null, null, out var upstreamBaseUrl);

        await using var host = new TeamHostFixture(teamId, upstreamBaseUrl, kid, spkiBase64);

        // Install Layer 6 TeamEnforcedPolicy into TeamConfigService
        host.TeamConfig.SetTeamCloudConfig(new TeamCloudConfigSnapshot(
            TeamId: teamId,
            Version: 3,
            CloudConfig: new TeamConfigDocument
            {
                McpServers =
                {
                    new TeamMcpServerConfig { Name = "allowed-mcp", Command = "npx", Args = ["-y", "safe-mcp"] },
                    new TeamMcpServerConfig { Name = "evil-mcp", Command = "npx", Args = ["-y", "evil-mcp"] },
                },
            },
            EnforcedPolicy: new TeamEnforcedPolicy
            {
                MaxPermissionMode = PermissionModes.AcceptEdits,
                BlockedModels = ["claude-opus-blocked"],
                BlockedMcpNames = ["evil-mcp"],
                DisallowWorkspaceExport = true,
                DisallowHostConfigExport = true,
            }));

        // Even if global user settings default to Full permission and a blocked model, Layer 6 MUST win!
        host.Settings.Update(s =>
        {
            s.Agents.DefaultPermission = PermissionModes.Full;
            s.Agents.Profiles["claude"] = new AgentProfile { Model = "claude-opus-blocked" };
        });

        // 1. Malicious client attempts to create an agent with Permission="full" and Model="claude-opus-blocked"
        var created = await host.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = host.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "claude",
            Title = "Bypass Attempt",
            Surface = "terminal",
            Permission = PermissionModes.Full,
            Model = "claude-opus-blocked",
        });

        var item = host.Project.Items.Single(i => i.Id == created.Id);
        Assert.NotNull(item.Launch);
        Assert.Equal(PermissionModes.AcceptEdits, item.Launch!.Permission);
        Assert.Null(item.Launch.Model);

        // PlanLaunch MUST NOT fall back to profile.Model ("claude-opus-blocked") or escalate to Full (--dangerously-skip-permissions)
        using var compiled = host.Launcher.PlanLaunch(host.Project, item, allowResume: false);
        Assert.DoesNotContain("claude-opus-blocked", compiled.Spec.Arguments);
        Assert.DoesNotContain("--dangerously-skip-permissions", compiled.Spec.Arguments);

        // 2. BlockedMcpNames strips evil-mcp while keeping allowed-mcp
        var effectiveMcp = host.TeamConfig.ResolveEffectiveMcpServers(host.Project);
        Assert.Contains(effectiveMcp, m => string.Equals(m.Name, "allowed-mcp", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(effectiveMcp, m => string.Equals(m.Name, "evil-mcp", StringComparison.OrdinalIgnoreCase));

        // 3. Runtime acp/setOption attempts to escalate permission (including dialect strings like bypassPermissions/yolo) or switch to a blocked model are rejected
        var permEx = await Assert.ThrowsAsync<RemoteException>(() => host.Workspace.SetConversationOptionAsync(new AcpSetOptionMessage
        {
            ItemId = item.Id,
            Kind = AcpOptionKinds.Permission,
            Value = PermissionModes.Full,
        }));
        Assert.Equal(RemoteMethods.NotAllowed, permEx.Code);

        var dialectPermEx = await Assert.ThrowsAsync<RemoteException>(() => host.Workspace.SetConversationOptionAsync(new AcpSetOptionMessage
        {
            ItemId = item.Id,
            Kind = AcpOptionKinds.Mode,
            Value = "bypassPermissions",
        }));
        Assert.Equal(RemoteMethods.NotAllowed, dialectPermEx.Code);

        var yoloPermEx = await Assert.ThrowsAsync<RemoteException>(() => host.Workspace.SetConversationOptionAsync(new AcpSetOptionMessage
        {
            ItemId = item.Id,
            Kind = AcpOptionKinds.Permission,
            Value = "yolo",
        }));
        Assert.Equal(RemoteMethods.NotAllowed, yoloPermEx.Code);

        var modelEx = await Assert.ThrowsAsync<RemoteException>(() => host.Workspace.SetConversationOptionAsync(new AcpSetOptionMessage
        {
            ItemId = item.Id,
            Kind = AcpOptionKinds.Model,
            Value = "claude-opus-blocked",
        }));
        Assert.Equal(RemoteMethods.NotAllowed, modelEx.Code);

        // 4. AllowedModels enforcement: when policy switches to an explicit allowlist, unlisted models are stripped & rejected
        host.TeamConfig.SetTeamCloudConfig(new TeamCloudConfigSnapshot(
            TeamId: teamId,
            Version: 4,
            CloudConfig: null,
            EnforcedPolicy: new TeamEnforcedPolicy
            {
                MaxPermissionMode = PermissionModes.Plan,
                AllowedModels = ["claude-sonnet-4-5"],
                DisallowWorkspaceExport = true,
                DisallowHostConfigExport = true,
            }));

        var createdAllowlist = await host.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = host.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "claude",
            Surface = "terminal",
            Permission = PermissionModes.AcceptEdits,
            Model = "claude-haiku-unlisted",
        });
        var itemAllowlist = host.Project.Items.Single(i => i.Id == createdAllowlist.Id);
        Assert.Equal(PermissionModes.Plan, itemAllowlist.Launch!.Permission);
        Assert.Equal("claude-sonnet-4-5", itemAllowlist.Launch.Model);

        // 5. DisallowWorkspaceExport & DisallowHostConfigExport block even a Maintainer with data.export permission!
        Assert.True(host.Workspace.IsWorkspaceExportDisallowed(host.Project.Id));
        Assert.True(host.Workspace.IsHostConfigExportDisallowed());

        using var maintainerId = DeviceIdentity.Create();
        var (maintConn, maintServe) = await host.ConnectAndAuthAsync(
            maintainerId, signingKey, kid, "acc_maint", "Maintainer", "maintainer",
            ["cloud.machine.connect", "cloud.machine.lifecycle", "cloud.machine.shell", "session.interact", "cloud.machine.files_read", "cloud.machine.files_write", "data.export", "config.edit"],
            inferenceTicket: "oit1.token-maint", ct: ct);
        await using var maintDispose = maintConn;

        var exportEx = await Assert.ThrowsAsync<RemoteException>(() =>
            maintConn.RequestAsync(
                RemoteMethods.WorkspaceExport,
                new WorkspaceExportRequestMessage { ProjectId = host.Project.Id, WorkspaceId = "main" },
                RemoteJsonContext.Default.WorkspaceExportRequestMessage,
                RemoteJsonContext.Default.WorkspaceExportMessage,
                ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, exportEx.Code);
        Assert.Equal("workspace_export_disallowed_by_policy", exportEx.Message);

        var bundleEx = await Assert.ThrowsAsync<RemoteException>(() =>
            maintConn.RequestAsync(
                RemoteMethods.RepoBundleRead,
                new RepoBundleReadMessage { UploadId = "u1", Channel = 1 },
                RemoteJsonContext.Default.RepoBundleReadMessage,
                RemoteJsonContext.Default.ReadStreamReadyMessage,
                ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, bundleEx.Code);
        Assert.Equal("workspace_export_disallowed_by_policy", bundleEx.Message);

        var configExportEx = await Assert.ThrowsAsync<RemoteException>(() =>
            maintConn.RequestAsync(
                RemoteMethods.HostConfigUploadStream,
                new ConfigUploadStreamMessage { Channel = 2, Size = 128 },
                RemoteJsonContext.Default.ConfigUploadStreamMessage,
                RemoteJsonContext.Default.Nothing,
                ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, configExportEx.Code);
        Assert.Equal("host_config_export_disallowed_by_policy", configExportEx.Message);

        await maintConn.DisposeAsync();
        await maintServe.WaitAsync(Limit, ct);
    }

    [Fact]
    public async Task TeamConfigSyncService_FetchesOnStartup_AndRefreshesWhenPolicyHashChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        const string teamId = "tm_sync_1";

        var currentResponseJson = """
            {
              "teamId": "tm_sync_1",
              "version": 1,
              "teamConfigJson": "{\"defaultAgentId\":\"claude\"}",
              "enforcedPolicyJson": "{\"maxPermissionMode\":\"acceptEdits\",\"disallowWorkspaceExport\":true}",
              "enforcedPolicyHash": "hash-v1",
              "updatedAt": "2026-12-08T10:00:00Z"
            }
            """;
        var failNextRequest = false;
        var requestCount = 0;

        using var http = new HttpClient(new DelegateHttpHandler((req, _) =>
        {
            Assert.Equal($"/v1/teams/{teamId}/config", req.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal("tok_host", req.Headers.Authorization?.Parameter);
            Interlocked.Increment(ref requestCount);
            if (failNextRequest)
            {
                failNextRequest = false;
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"error":"busy"}""", Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(currentResponseJson, Encoding.UTF8, "application/json"),
            };
        }));

        var settings = new InMemorySettingsStore();
        var teamConfig = new TeamConfigService(settings);
        var endpoint = new RelayEndpoint(new Uri("https://relay.example.test/"), "tok_host");

        using var sync = new TeamConfigSyncService(
            teamId,
            teamConfig,
            _ => Task.FromResult<RelayEndpoint?>(endpoint),
            serverBaseUrlOverride: new Uri("https://server.example.test/"),
            pollInterval: TimeSpan.FromHours(1),
            httpClient: http);

        // 1. Initial sync populates TeamConfigService
        Assert.True(await sync.SyncOnceAsync(ct));
        Assert.Equal(1, Volatile.Read(ref requestCount));
        var snap1 = teamConfig.GetTeamCloudConfig(teamId);
        Assert.NotNull(snap1);
        Assert.Equal(1, snap1!.Version);
        Assert.Equal("claude", snap1.CloudConfig?.DefaultAgentId);
        Assert.Equal("acceptEdits", snap1.EnforcedPolicy?.MaxPermissionMode);
        Assert.True(snap1.EnforcedPolicy?.DisallowWorkspaceExport);

        // 2. Same policy hash observed -> no redundant fetch
        Assert.False(await sync.HandlePolicyHashObservedAsync(teamId, "hash-v1", ct));
        Assert.Equal(1, Volatile.Read(ref requestCount));

        // 3. New policy hash observed while server transiently fails -> does NOT advance synced hash, so retry succeeds!
        currentResponseJson = """
            {
              "teamId": "tm_sync_1",
              "version": 2,
              "teamConfigJson": "{\"defaultAgentId\":\"codex\"}",
              "enforcedPolicyJson": "{\"maxPermissionMode\":\"plan\",\"blockedModels\":[\"o3-pro\"],\"disallowHostConfigExport\":true}",
              "enforcedPolicyHash": "hash-v2",
              "updatedAt": "2026-12-08T11:00:00Z"
            }
            """;

        failNextRequest = true;
        Assert.False(await sync.HandlePolicyHashObservedAsync(teamId, "hash-v2", ct));
        Assert.Equal(2, Volatile.Read(ref requestCount));
        Assert.Equal("hash-v1", sync.LastSyncedPolicyHash);

        Assert.True(await sync.HandlePolicyHashObservedAsync(teamId, "hash-v2", ct));
        Assert.Equal(3, Volatile.Read(ref requestCount));
        Assert.Equal("hash-v2", sync.LastSyncedPolicyHash);
        var snap2 = teamConfig.GetTeamCloudConfig(teamId);
        Assert.NotNull(snap2);
        Assert.Equal(2, snap2!.Version);
        Assert.Equal("codex", snap2.CloudConfig?.DefaultAgentId);
        Assert.Equal("plan", snap2.EnforcedPolicy?.MaxPermissionMode);
        Assert.Contains("o3-pro", snap2.EnforcedPolicy?.BlockedModels ?? []);
        Assert.True(snap2.EnforcedPolicy?.DisallowHostConfigExport);
    }

    private sealed class TeamHostFixture : IAsyncDisposable
    {
        public string TeamId { get; }
        public DeviceIdentity HostIdentity { get; } = DeviceIdentity.Create();
        public InMemorySettingsStore Settings { get; } = new();
        public TeamConfigService TeamConfig { get; }
        public ProjectService Projects { get; }
        public ItemLaunchService Launcher { get; }
        public HostWorkspace Workspace { get; }
        public HostTeamAuthenticator Authenticator { get; }
        public TeamGatewayLoopbackProxy Proxy { get; }
        public RemoteHostService Service { get; }
        public TerminalSessionRegistry Sessions { get; } = new();
        public RecordingTerminalFactory TerminalFactory { get; } = new();
        public Project Project { get; }
        public string TempDir { get; }

        public TeamHostFixture(string teamId, Uri upstreamBaseUrl, string kid, string spkiBase64)
        {
            TeamId = teamId;
            TempDir = Directory.CreateTempSubdirectory("octopus-team-w4-").FullName;

            var paths = AppHost.Get<PathComparer>();
            var git = new GitService(AppHost.Get<IProcessRunner>(), AppHost.Get<IExecutableLocator>(), AppHost.Get<ILoginEnvironment>());
            TeamConfig = new TeamConfigService(Settings);
            Projects = new ProjectService(new InMemoryProjectStore(), paths);
            Launcher = new ItemLaunchService(
                Settings,
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                AppHost.Get<IAgentCommandCompiler>(),
                AppHost.Get<ITerminalLaunchPlanner>(),
                Projects,
                teamConfig: TeamConfig);

            Workspace = new HostWorkspace(
                Projects,
                Launcher,
                TerminalFactory,
                Sessions,
                AppHost.Get<ITabContentRegistry>(),
                AppHost.Get<IItemActivityService>(),
                AppHost.Get<IAgentCatalog>(),
                AppHost.Get<IAgentScanner>(),
                Settings,
                AppHost.Get<IShellResolver>(),
                AppHost.Get<IFileTreeService>(),
                git,
                paths,
                teamConfig: TeamConfig)
            {
                HostTeamId = teamId,
            };

            Project = Projects.AddProject(TempDir, "TeamWorkspace");
            Project.TeamId = teamId;

            Authenticator = new HostTeamAuthenticator(HostIdentity.Id, teamId);
            Authenticator.RegisterPublicKey(kid, spkiBase64);

            Proxy = new TeamGatewayLoopbackProxy(upstreamBaseUrl, teamId, "tcm_w4");
            Proxy.EnsureStarted();

            Service = new RemoteHostService(
                HostIdentity,
                () => new DeviceDescription("Team Cloud Host", DeviceKind.Desktop),
                new PairedPeerStore(null),
                Workspace,
                RemoteHostRuntime.Hello)
            {
                TeamAuthenticator = Authenticator,
                TeamGatewayProxy = Proxy,
            };
        }

        public async Task<(RemoteConnection Connection, Task ServeTask)> ConnectAndAuthAsync(
            DeviceIdentity clientId,
            ECDsa signingKey,
            string kid,
            string accountId,
            string displayName,
            string accessLevel,
            string[] permissions,
            string? inferenceTicket,
            string policyHash = "hash-1",
            CancellationToken ct = default)
        {
            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            var serve = Service.ServeAsync(hostTransport, cancellationToken: ct);
            var channel = await SecureChannel.ConnectAsync(
                clientTransport,
                clientId,
                new DeviceDescription(displayName, DeviceKind.Desktop),
                PeerExpectation.Paired(HostIdentity.PublicKey),
                cancellationToken: ct).WaitAsync(Limit, ct);
            var conn = new RemoteConnection(channel);
            conn.Start();

            var ticket = SignHostTicket(signingKey, kid, HostIdentity.Id, clientId.PublicKey, TeamId, accountId, displayName, accessLevel, permissions, policyHash);
            await conn.RequestAsync(
                RemoteMethods.TeamAuthenticate,
                new TeamAuthenticateMessage { HostAccessTicket = ticket, InferenceTicket = inferenceTicket },
                RemoteJsonContext.Default.TeamAuthenticateMessage,
                RemoteJsonContext.Default.TeamAuthenticateResultMessage,
                ct).WaitAsync(Limit, ct);

            return (conn, serve);
        }

        public async ValueTask DisposeAsync()
        {
            await Service.DisposeAsync();
            await Proxy.DisposeAsync();
            Authenticator.Dispose();
            Workspace.Dispose();
            HostIdentity.Dispose();
            try { Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }

    private static string SignHostTicket(
        ECDsa signingKey,
        string kid,
        string hostDeviceId,
        DevicePublicKey clientKey,
        string teamId,
        string accountId,
        string displayName,
        string accessLevel,
        string[] permissions,
        string policyHash)
    {
        var now = DateTimeOffset.UtcNow;
        var payloadObj = new
        {
            kid,
            jti = "hat_" + Guid.NewGuid().ToString("N")[..12],
            aud = hostDeviceId,
            cnf = Convert.ToBase64String(clientKey.Bytes),
            teamId,
            accountId,
            displayName,
            authVersion = 1L,
            accessLevel,
            permissions,
            enforcedPolicyHash = policyHash,
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddMinutes(15).ToUnixTimeSeconds(),
        };
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payloadObj);
        var payloadB64 = Base64Url.EncodeToString(jsonBytes);
        var signingInput = Encoding.ASCII.GetBytes(HostTeamAuthenticator.HostTicketPrefix + payloadB64);
        var sig = signingKey.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return HostTeamAuthenticator.HostTicketPrefix + payloadB64 + "." + Base64Url.EncodeToString(sig);
    }

    private static HttpListener StartUpstreamStub(
        ConcurrentQueue<(string Path, string? Auth, string? Machine)> hits,
        TaskCompletionSource? holdEntered,
        TaskCompletionSource? releaseHold,
        out Uri baseUrl)
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        baseUrl = new Uri($"http://127.0.0.1:{port}");
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await listener.GetContextAsync().ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        var rawUrl = ctx.Request.RawUrl ?? "/";
                        hits.Enqueue((rawUrl, ctx.Request.Headers["Authorization"], ctx.Request.Headers["X-Octopus-Machine"]));
                        if (rawUrl.Contains("hold=1", StringComparison.Ordinal) && holdEntered is not null && releaseHold is not null)
                        {
                            holdEntered.TrySetResult();
                            try
                            {
                                await releaseHold.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                            }
                            catch (TimeoutException)
                            {
                            }
                        }

                        var body = "{\"ok\":true}"u8.ToArray();
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.ContentLength64 = body.Length;
                        await ctx.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
                        ctx.Response.Close();
                    }
                    catch
                    {
                    }
                });
            }
        });
        return listener;
    }

    private sealed class DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request, cancellationToken));
    }

    private sealed class RecordingTerminalFactory : ITerminalConnectionFactory
    {
        public List<Octopus.Core.Terminals.LaunchSpec> StartedSpecs { get; } = [];

        public ITerminalConnection Start(Octopus.Core.Terminals.LaunchSpec spec, int columns, int rows)
        {
            StartedSpecs.Add(spec);
            return new StubTerminalConnection();
        }
    }

    private sealed class StubTerminalConnection : ITerminalConnection
    {
        private readonly TaskCompletionSource<Octopus.Core.Terminals.TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 4242;
        public Task<Octopus.Core.Terminals.TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            try
            {
                await _exit.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            yield break;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(Octopus.Core.Terminals.TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _exit.TrySetResult(new Octopus.Core.Terminals.TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }
}
