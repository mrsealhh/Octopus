using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TeamHostSecurityTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task TeamHost_EnforcesEphemeralDoor_PreAuthGate_RpcAndPtyInputAcl_Dlp_LoopbackProxy_AndInstantRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var spkiBase64 = Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo());
        const string kid = "team-sign-v1";
        const string teamId = "tm_sec_1";

        using var hostId = DeviceIdentity.Create();
        using var viewerId = DeviceIdentity.Create();
        using var operatorId = DeviceIdentity.Create();

        var peersPath = Path.Combine(Path.GetTempPath(), "octopus-team-peers-" + Guid.NewGuid().ToString("N") + ".json");
        var peerStore = new PairedPeerStore(peersPath);

        // Local stub upstream mimicking Octopus-Server's /v1/teams/{teamId}/ai/v1/messages
        var seenUpstreamHeaders = new ConcurrentQueue<(string Path, string? Auth, string? Machine)>();
        using var upstreamListener = StartLocalHttpStub(seenUpstreamHeaders, out var upstreamBaseUrl);

        using var authenticator = new HostTeamAuthenticator(hostId.Id, teamId);
        authenticator.RegisterPublicKey(kid, spkiBase64);

        await using var teamProxy = new TeamGatewayLoopbackProxy(upstreamBaseUrl, teamId, "tcm_01");
        teamProxy.EnsureStarted();

        var workspace = new RecordingTeamWorkspace();
        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "1.0.0-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace, RemoteMethods.CapabilityFiles, RemoteMethods.CapabilityAcpGui],
        };

        await using var hostService = new RemoteHostService(
            hostId,
            () => new DeviceDescription("Team Cloud Box", DeviceKind.Desktop),
            peerStore,
            workspace,
            hello)
        {
            TeamAuthenticator = authenticator,
            TeamGatewayProxy = teamProxy,
        };

        // ---- 1. Viewer connects over encrypted SecureChannel (ephemeral — NEVER added to PairedPeerStore) ----
        var (viewerClientTransport, viewerHostTransport) = InMemoryTransport.CreatePair();
        var serveViewer = hostService.ServeAsync(viewerHostTransport, cancellationToken: ct);
        var viewerChannel = await SecureChannel.ConnectAsync(
            viewerClientTransport,
            viewerId,
            new DeviceDescription("Viewer Mac", DeviceKind.Desktop),
            PeerExpectation.Paired(hostId.PublicKey),
            cancellationToken: ct).WaitAsync(Limit, ct);
        await using var viewerConn = new RemoteConnection(viewerChannel);
        viewerConn.Start();

        // Ephemeral Door: viewer MUST NOT be written into PairedPeerStore!
        Assert.Null(peerStore.Find(viewerId.PublicKey));
        Assert.False(File.Exists(peersPath));

        // Pre-auth gate: project/list BEFORE team/authenticate fails with NotAllowed
        var preAuthEx = await Assert.ThrowsAsync<RemoteException>(() =>
            viewerConn.RequestAsync(RemoteMethods.ProjectList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.ProjectListMessage, ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, preAuthEx.Code);
        Assert.Equal("team_auth_required", preAuthEx.Message);

        // Wrong cnf binding (ticket signed for operatorId presented by viewerId) MUST be rejected!
        var stolenTicket = SignHostTicket(signingKey, kid, hostId.Id, operatorId.PublicKey, teamId, "acc_op", "Operator", "operator", ["cloud.machine.shell"]);
        var cnfEx = await Assert.ThrowsAsync<RemoteException>(() =>
            viewerConn.RequestAsync(RemoteMethods.TeamAuthenticate, new TeamAuthenticateMessage { HostAccessTicket = stolenTicket }, RemoteJsonContext.Default.TeamAuthenticateMessage, RemoteJsonContext.Default.TeamAuthenticateResultMessage, ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, cnfEx.Code);
        Assert.Equal("ticket_cnf_mismatch", cnfEx.Message);

        // Authenticate Viewer with valid ECDSA P-256 HostAccessTicket (canonical TeamPermissions)
        var viewerTicket = SignHostTicket(signingKey, kid, hostId.Id, viewerId.PublicKey, teamId, "acc_viewer", "Viewer", "viewer", ["cloud.machine.read", "cloud.machine.files_read", "session.read_team"]);
        var viewerAuth = await viewerConn.RequestAsync(
            RemoteMethods.TeamAuthenticate,
            new TeamAuthenticateMessage { HostAccessTicket = viewerTicket },
            RemoteJsonContext.Default.TeamAuthenticateMessage,
            RemoteJsonContext.Default.TeamAuthenticateResultMessage,
            ct).WaitAsync(Limit, ct);
        Assert.Equal("acc_viewer", viewerAuth.AccountId);
        Assert.Equal("viewer", viewerAuth.AccessLevel);

        // Viewer CAN read projects, read-only git status (with cloud.machine.files_read), and attach a terminal
        var projects = await viewerConn.RequestAsync(RemoteMethods.ProjectList, new Nothing(), RemoteJsonContext.Default.Nothing, RemoteJsonContext.Default.ProjectListMessage, ct).WaitAsync(Limit, ct);
        Assert.NotNull(projects);

        var gitStatusRes = await viewerConn.RequestAsync(
            RemoteMethods.GitCall,
            new CallMessage { Method = "GetStatusAsync", Arguments = "{}" },
            RemoteJsonContext.Default.CallMessage,
            RemoteJsonContext.Default.CallResultMessage,
            ct).WaitAsync(Limit, ct);
        Assert.NotNull(gitStatusRes);

        // Viewer is BLOCKED from mutating git calls (CommitAsync, PushAsync)
        var gitCommitEx = await Assert.ThrowsAsync<RemoteException>(() =>
            viewerConn.RequestAsync(
                RemoteMethods.GitCall,
                new CallMessage { Method = "CommitAsync", Arguments = "{}" },
                RemoteJsonContext.Default.CallMessage,
                RemoteJsonContext.Default.CallResultMessage,
                ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, gitCommitEx.Code);
        Assert.Equal("file_write_denied", gitCommitEx.Message);

        var gitPushEx = await Assert.ThrowsAsync<RemoteException>(() =>
            viewerConn.RequestAsync(
                RemoteMethods.GitCall,
                new CallMessage { Method = "PushAsync", Arguments = "{}" },
                RemoteJsonContext.Default.CallMessage,
                RemoteJsonContext.Default.CallResultMessage,
                ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, gitPushEx.Code);
        Assert.Equal("file_write_denied", gitPushEx.Message);

        await viewerConn.RequestAsync(
            RemoteMethods.SessionAttach,
            new AttachMessage { ItemId = "term-1", Channel = 1, Columns = 80, Rows = 24 },
            RemoteJsonContext.Default.AttachMessage,
            RemoteJsonContext.Default.AttachedMessage,
            ct).WaitAsync(Limit, ct);

        // Viewer sends FrameType.Input PTY keystrokes -> MUST BE DROPPED (0 bytes delivered to PTY!)
        await viewerConn.SendDataAsync(FrameType.Input, 1, Encoding.UTF8.GetBytes("rm -rf /\n"), ct);
        await Task.Delay(100, ct);
        Assert.Empty(workspace.ReceivedPtyInput);

        // Viewer CANNOT prompt an agent, write files, or export workspace (DLP)
        var promptEx = await Assert.ThrowsAsync<RemoteException>(() =>
            viewerConn.RequestAsync(RemoteMethods.AcpPrompt, new AcpPromptMessage { ItemId = "agent-1", Text = "hi" }, RemoteJsonContext.Default.AcpPromptMessage, RemoteJsonContext.Default.Nothing, ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, promptEx.Code);

        var dlpEx = await Assert.ThrowsAsync<RemoteException>(() =>
            viewerConn.RequestAsync(RemoteMethods.WorkspaceExport, new WorkspaceExportRequestMessage { ProjectId = "p1", WorkspaceId = "w1" }, RemoteJsonContext.Default.WorkspaceExportRequestMessage, RemoteJsonContext.Default.WorkspaceExportMessage, ct).WaitAsync(Limit, ct));
        Assert.Equal(RemoteMethods.NotAllowed, dlpEx.Code);
        Assert.Equal("dlp_export_denied", dlpEx.Message);

        // Viewer attaching ACP conversation with a TunnelProvider MUST NOT overwrite billing attribution (tunnelProvider stripped to null!)
        await viewerConn.RequestAsync(
            RemoteMethods.AcpAttach,
            new AcpAttachMessage
            {
                ItemId = "agent-1",
                TunnelProvider = new LlmTunnelProviderMessage { GrantToken = "evil-grant-1234" },
            },
            RemoteJsonContext.Default.AcpAttachMessage,
            RemoteJsonContext.Default.AcpSnapshotMessage,
            ct).WaitAsync(Limit, ct);
        Assert.Null(workspace.LastAcpAttachTunnelProvider);

        // ---- 2. Operator connects, sends PTY input & prompts, uses TeamGatewayLoopbackProxy, then gets revoked! ----
        var (opClientTransport, opHostTransport) = InMemoryTransport.CreatePair();
        var serveOp = hostService.ServeAsync(opHostTransport, cancellationToken: ct);
        var opChannel = await SecureChannel.ConnectAsync(
            opClientTransport,
            operatorId,
            new DeviceDescription("Op Mac", DeviceKind.Desktop),
            PeerExpectation.Paired(hostId.PublicKey),
            cancellationToken: ct).WaitAsync(Limit, ct);
        await using var opConn = new RemoteConnection(opChannel);
        opConn.Start();

        var opTicket = SignHostTicket(
            signingKey, kid, hostId.Id, operatorId.PublicKey, teamId, "acc_op", "Operator", "operator",
            ["cloud.machine.connect", "cloud.machine.shell", "session.interact", "cloud.machine.files_read", "cloud.machine.files_write"]);
        await opConn.RequestAsync(
            RemoteMethods.TeamAuthenticate,
            new TeamAuthenticateMessage { HostAccessTicket = opTicket, InferenceTicket = "oit1.initial-token" },
            RemoteJsonContext.Default.TeamAuthenticateMessage,
            RemoteJsonContext.Default.TeamAuthenticateResultMessage,
            ct).WaitAsync(Limit, ct);

        // Operator with cloud.machine.files_write CAN invoke mutating git calls
        var opGitCommit = await opConn.RequestAsync(
            RemoteMethods.GitCall,
            new CallMessage { Method = "CommitAsync", Arguments = "{}" },
            RemoteJsonContext.Default.CallMessage,
            RemoteJsonContext.Default.CallResultMessage,
            ct).WaitAsync(Limit, ct);
        Assert.NotNull(opGitCommit);

        // Operator CAN attach and write PTY keystrokes!
        await opConn.RequestAsync(
            RemoteMethods.SessionAttach,
            new AttachMessage { ItemId = "term-1", Channel = 2, Columns = 80, Rows = 24 },
            RemoteJsonContext.Default.AttachMessage,
            RemoteJsonContext.Default.AttachedMessage,
            ct).WaitAsync(Limit, ct);
        await opConn.SendDataAsync(FrameType.Input, 2, Encoding.UTF8.GetBytes("echo ok\n"), ct);
        await WaitUntilAsync(() => workspace.ReceivedPtyInput.Contains("echo ok\n"), ct);

        // Operator CAN prompt an agent, STILL blocked from Maintainer host settings & DLP export (no file.export)!
        await opConn.RequestAsync(RemoteMethods.AcpPrompt, new AcpPromptMessage { ItemId = "agent-1", Text = "fix bug" }, RemoteJsonContext.Default.AcpPromptMessage, RemoteJsonContext.Default.Nothing, ct).WaitAsync(Limit, ct);
        Assert.Single(workspace.ReceivedPrompts);

        var opDlpEx = await Assert.ThrowsAsync<RemoteException>(() =>
            opConn.RequestAsync(RemoteMethods.WorkspaceExport, new WorkspaceExportRequestMessage { ProjectId = "p1", WorkspaceId = "w1" }, RemoteJsonContext.Default.WorkspaceExportRequestMessage, RemoteJsonContext.Default.WorkspaceExportMessage, ct).WaitAsync(Limit, ct));
        Assert.Equal("dlp_export_denied", opDlpEx.Message);

        var opAdminEx = await Assert.ThrowsAsync<RemoteException>(() =>
            opConn.RequestAsync(RemoteMethods.HostSettingsUpdate, new UpdateHostSettingsMessage(), RemoteJsonContext.Default.UpdateHostSettingsMessage, RemoteJsonContext.Default.HostSettingsSnapshotMessage, ct).WaitAsync(Limit, ct));
        Assert.Equal("maintainer_permission_denied", opAdminEx.Message);

        // TeamGatewayLoopbackProxy forwards agent request with Bearer oit1.initial-token, then switches to refreshed token!
        var (_, anthropicLoopback, _) = teamProxy.RegisterSessionGrant("sess-1", "acc_op", "claude");
        using var http = new HttpClient();
        using (var r1 = await http.PostAsync(anthropicLoopback + "/v1/messages", new StringContent("{}", Encoding.UTF8, "application/json"), ct))
        {
            Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        }
        Assert.True(seenUpstreamHeaders.TryDequeue(out var hit1));
        Assert.Equal($"/v1/teams/{teamId}/ai/v1/messages", hit1.Path);
        Assert.Equal("Bearer oit1.initial-token", hit1.Auth);
        Assert.Equal("tcm_01", hit1.Machine);

        // Refresh inference ticket via team/refreshTicket RPC
        await opConn.RequestAsync(
            RemoteMethods.TeamRefreshTicket,
            new TeamAuthenticateMessage { HostAccessTicket = opTicket, InferenceTicket = "oit1.refreshed-token" },
            RemoteJsonContext.Default.TeamAuthenticateMessage,
            RemoteJsonContext.Default.TeamAuthenticateResultMessage,
            ct).WaitAsync(Limit, ct);

        using (var r2 = await http.PostAsync(anthropicLoopback + "/v1/messages", new StringContent("{}", Encoding.UTF8, "application/json"), ct))
        {
            Assert.Equal(HttpStatusCode.OK, r2.StatusCode);
        }
        Assert.True(seenUpstreamHeaders.TryDequeue(out var hit2));
        Assert.Equal("Bearer oit1.refreshed-token", hit2.Auth);

        // ---- 3. RevokeTeamMemberAsync -> drops Operator connection + revokes loopback proxy grants immediately! ----
        var kicked = await hostService.RevokeTeamMemberAsync(teamId, "acc_op");
        Assert.Equal(1, kicked);
        await opConn.Completion.WaitAsync(Limit, ct);

        // Loopback proxy immediately returns 401 grant_revoked for the revoked member's running CLI!
        using (var r3 = await http.PostAsync(anthropicLoopback + "/v1/messages", new StringContent("{}", Encoding.UTF8, "application/json"), ct))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, r3.StatusCode);
        }

        // Viewer's unrelated connection stays alive
        Assert.False(viewerConn.Completion.IsCompleted);

        await viewerConn.DisposeAsync();
        await Task.WhenAll(serveViewer, serveOp).WaitAsync(Limit, ct);
        try { if (File.Exists(peersPath)) File.Delete(peersPath); } catch { }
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
        string[] permissions)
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
            enforcedPolicyHash = "abc123",
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddMinutes(15).ToUnixTimeSeconds(),
        };
        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payloadObj);
        var payloadB64 = Base64Url.EncodeToString(jsonBytes);
        var signingInput = Encoding.ASCII.GetBytes(HostTeamAuthenticator.HostTicketPrefix + payloadB64);
        var sig = signingKey.SignData(signingInput, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return HostTeamAuthenticator.HostTicketPrefix + payloadB64 + "." + Base64Url.EncodeToString(sig);
    }

    private static HttpListener StartLocalHttpStub(ConcurrentQueue<(string Path, string? Auth, string? Machine)> hits, out Uri baseUrl)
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
                try
                {
                    var ctx = await listener.GetContextAsync().ConfigureAwait(false);
                    hits.Enqueue((ctx.Request.RawUrl ?? "/", ctx.Request.Headers["Authorization"], ctx.Request.Headers["X-Octopus-Machine"]));
                    var body = "{\"ok\":true}"u8.ToArray();
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = body.Length;
                    await ctx.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
                    ctx.Response.Close();
                }
                catch
                {
                    break;
                }
            }
        });
        return listener;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Timed out waiting for condition.");
            await Task.Delay(20, ct);
        }
    }

    private sealed class RecordingTeamWorkspace : IHostWorkspace
    {
        public ConcurrentBag<string> ReceivedPtyInput { get; } = [];
        public ConcurrentBag<string> ReceivedPrompts { get; } = [];
        public LlmTunnelProviderMessage? LastAcpAttachTunnelProvider { get; private set; } = new() { GrantToken = "sentinel" };

        public HostInfoMessage Info { get; } = new() { Name = "TeamBox", Os = "linux", AppVersion = "1.0.0-test", Home = "/home/octo" };
        public event Action? Changed { add { } remove { } }
        public event Action<ItemMessage>? ItemChanged { add { } remove { } }
        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => Task.FromResult(new ProjectMessage { Id = "p1", Name = request.Name ?? "p" });
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => Task.FromResult(new ItemMessage { Id = "i1", Title = "item" });
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);

        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) =>
            Task.FromResult<ISessionAttachment>(new RecordingSessionAttachment(ReceivedPtyInput));

        public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated, LlmTunnelProviderMessage? tunnelProvider, bool reconnect = false)
        {
            LastAcpAttachTunnelProvider = tunnelProvider;
            return Task.FromResult<IAcpAttachment>(new FakeAcpAttachment(itemId));
        }

        public Task PromptAsync(AcpPromptMessage request, PromptSenderContext? sender = null)
        {
            ReceivedPrompts.Add(request.Text ?? "");
            return Task.CompletedTask;
        }

        public Task CancelTurnAsync(AcpCancelMessage request) => Task.CompletedTask;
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

        private sealed class RecordingSessionAttachment(ConcurrentBag<string> sink) : ISessionAttachment
        {
            public string Title => "bash";
            public bool IsRunning => true;
            public int? ExitCode => null;
            public bool OwnsSize => true;
            public bool IsNative => false;
            public int SnapshotLength => 0;
            public int Columns => 80;
            public int Rows => 24;
            public ulong Position => 0;
            public bool Resumed => false;
            public byte[] TakeSnapshot() => [];
            public void Input(ReadOnlySpan<byte> bytes) => sink.Add(Encoding.UTF8.GetString(bytes));
            public (bool Applied, int Columns, int Rows) Resize(int columns, int rows, bool claim) => (true, columns, rows);
            public (int Columns, int Rows) ReleaseSize() => (80, 24);
            public void Dispose() { }
        }

        private sealed class FakeAcpAttachment(string itemId) : IAcpAttachment
        {
            public AcpSnapshotMessage Snapshot { get; } = new() { ItemId = itemId, State = "idle" };
            public void Dispose() { }
        }
    }
}
