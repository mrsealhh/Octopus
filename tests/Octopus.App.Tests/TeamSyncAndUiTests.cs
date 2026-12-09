using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Settings.Providers;
using Octopus.App.Sidebar;
using Octopus.App.Terminals;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.App.Tests;

public sealed class TeamSyncAndUiTests
{
    [Fact]
    public async Task TeamSyncService_SyncsProvidersSixLayerConfigAndMachines_AndCleansUpOnSwitchAndSignOut()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-team-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var providerStore = new InMemoryProviderStore();
            var secrets = new NoSecretStore();
            var providers = new ModelProviderService(providerStore, secrets);
            var settings = new InMemorySettingsStore();
            var teamConfig = new TeamConfigService(settings);

            var signedIn = true;
            var fakeApi = new FakeTeamApiClient
            {
                Teams =
                [
                    new TeamSummary("tm_alpha", "alpha", "Alpha Corp", null, "UTC", 3, "r1", "admin", "Admin", "active", "pro", "active", 20),
                    new TeamSummary("tm_beta", "beta", "Beta Labs", null, "UTC", 1, "r2", "member", "Member", "active", "starter", "trialing", 5),
                ],
                Bootstraps =
                {
                    ["tm_alpha"] = new TeamBootstrapInfo(
                        TeamId: "tm_alpha",
                        Slug: "alpha",
                        Name: "Alpha Corp",
                        Timezone: "UTC",
                        AuthVersion: 3,
                        MemberStatus: "active",
                        RoleId: "r1",
                        RoleKey: "admin",
                        RoleName: "Admin",
                        SubscriptionPlanId: "pro",
                        SubscriptionStatus: "active",
                        SubscriptionUsable: true,
                        SeatLimit: 20,
                        EffectivePermissions: ["cloud.machine.connect", "cloud.machine.shell"],
                        Providers:
                        [
                            new TeamProviderSummary("tp_1", "anthropic", "Alpha Anthropic", true, true, ["claude-sonnet-4-6"], ["gpt-legacy"], "claude-sonnet-4-6", true),
                        ],
                        ConfigVersion: 9,
                        TeamConfigJson: """{"defaultAgentId":"claude","agentDefaults":{"claude":{"model":"claude-sonnet-4-6"}}}""",
                        EnforcedPolicyJson: """{"maxPermissionMode":"acceptEdits","enforceTeamProvider":true,"blockedModels":["gpt-legacy"]}"""),
                    ["tm_beta"] = new TeamBootstrapInfo(
                        TeamId: "tm_beta",
                        Slug: "beta",
                        Name: "Beta Labs",
                        Timezone: "UTC",
                        AuthVersion: 1,
                        MemberStatus: "active",
                        RoleId: "r2",
                        RoleKey: "member",
                        RoleName: "Member",
                        SubscriptionPlanId: "starter",
                        SubscriptionStatus: "trialing",
                        SubscriptionUsable: true,
                        SeatLimit: 5,
                        EffectivePermissions: ["cloud.machine.read"],
                        Providers: [],
                        ConfigVersion: 2,
                        TeamConfigJson: null,
                        EnforcedPolicyJson: null),
                },
                Machines =
                {
                    ["tm_alpha"] =
                    [
                        new TeamCloudMachineInfo("m_view", "tm_alpha", "Prod Observer", "c4", "running", "ready", "dev_view", "sbx_1", null, null, "acc_1", "viewer", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                        new TeamCloudMachineInfo("m_ops", "tm_alpha", "Dev Shared Box", "c8", "running", "ready", "dev_ops", "sbx_2", null, null, "acc_1", "operator", true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                    ],
                },
            };

            // Add a personal provider to ensure team sync NEVER deletes personal providers
            await providers.SaveAsync(new ModelProviderRecord
            {
                Id = "personal_1",
                Name = "Personal Anthropic",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "https://api.anthropic.com",
                Enabled = true,
            }, null, ct);

            using var sync = new TeamSyncService(
                relay: null,
                providers: providers,
                teamConfig: teamConfig,
                settings: settings,
                apiClient: fakeApi,
                authSupplier: (_, _) => Task.FromResult<TeamAuthEndpoint?>(
                    signedIn ? new TeamAuthEndpoint(new Uri("https://octo.example.com"), "oa1.sync-token") : null),
                isSignedIn: () => signedIn);

            // 1. Initial refresh in Personal space: discovers teams, keeps Personal active
            await sync.RefreshAsync(ct);
            Assert.Equal(2, sync.Teams.Count);
            Assert.False(sync.IsTeamSpace);
            Assert.Single(providers.ListProviders());

            // 2. Switch to Team Alpha -> syncs 3 read-only Team Providers + 6-layer cloud config + machines
            await sync.SelectSpaceAsync("tm_alpha", ct);
            Assert.True(sync.IsTeamSpace);
            Assert.Equal("tm_alpha", sync.ActiveTeamId);
            Assert.Equal("tm_alpha", settings.Current.Remote.SelectedTeamId);

            var teamProviders = providers.ListProviders().Where(p => p.Source == TeamProviderIds.SourceTag).ToList();
            Assert.Equal(3, teamProviders.Count);
            Assert.Contains(teamProviders, p => p.Id == TeamProviderIds.Anthropic("tm_alpha"));
            Assert.Contains(teamProviders, p => p.Id == TeamProviderIds.OpenAIResponses("tm_alpha"));
            Assert.Contains(teamProviders, p => p.Id == TeamProviderIds.OpenAIChat("tm_alpha"));
            Assert.All(teamProviders, p => Assert.Equal("team", p.Source));

            var cloudSnap = teamConfig.GetTeamCloudConfig("tm_alpha");
            Assert.NotNull(cloudSnap);
            Assert.Equal(9, cloudSnap!.Version);
            Assert.Equal("claude", cloudSnap.CloudConfig?.DefaultAgentId);
            Assert.Equal("acceptEdits", cloudSnap.EnforcedPolicy?.MaxPermissionMode);
            Assert.True(cloudSnap.EnforcedPolicy?.EnforceTeamProvider);
            Assert.Contains("gpt-legacy", cloudSnap.EnforcedPolicy?.BlockedModels ?? []);
            Assert.Equal(2, sync.CloudMachines.Count);

            // 3. Verify TeamSpaceBarViewModel & ProvidersSettingsViewModel reflect Team UI states
            using var spaceBar = new TeamSpaceBarViewModel(sync);
            Assert.True(spaceBar.IsVisible);
            Assert.True(spaceBar.IsTeamSpace);
            Assert.Equal("Alpha Corp", spaceBar.CurrentSpaceLabel);
            Assert.Equal("Admin", spaceBar.RoleBadgeText);
            Assert.True(spaceBar.HasSubscriptionBadge);
            Assert.Equal(2, spaceBar.CloudMachines.Count);
            Assert.Equal("Viewer", spaceBar.CloudMachines[0].AccessLevelBadge);
            Assert.Equal("Operator", spaceBar.CloudMachines[1].AccessLevelBadge);

            // Verify read-only Team Provider cards disable editing & toggling, and TeamEnforcedPolicy banner is active
            var card = new ProviderCardViewModel(
                teamProviders[0],
                ["Claude Code"],
                hasSecret: false,
                configure: _ => throw new InvalidOperationException("Team provider must not open editor"),
                test: _ => Task.CompletedTask,
                setEnabled: (_, _) => throw new InvalidOperationException("Team provider must not toggle enabled"));
            Assert.True(card.IsTeamProvider);
            Assert.False(card.CanEdit);
            Assert.False(card.CanToggleEnabled);
            await card.ConfigureCommand.ExecuteAsync(null);
            card.IsEnabled = false; // guarded no-op

            var providersVm = new ProvidersSettingsViewModel(
                providers,
                new StubAgentCatalog(),
                new StubAgentScanner(),
                teamSync: sync,
                teamConfig: teamConfig);
            Assert.True(providersVm.HasTeamPolicyNotice);
            Assert.Contains("Alpha Corp", providersVm.TeamPolicyTitleText, StringComparison.Ordinal);
            Assert.Contains("acceptEdits", providersVm.TeamPolicySummaryText, StringComparison.Ordinal);
            Assert.Contains("gpt-legacy", providersVm.TeamPolicySummaryText, StringComparison.Ordinal);
            providersVm.Dispose();

            // 4. Switch back to Personal space -> cleans up Alpha providers & cloud config, keeps personal provider
            await sync.SelectSpaceAsync(null, ct);
            Assert.False(sync.IsTeamSpace);
            Assert.Null(teamConfig.GetTeamCloudConfig("tm_alpha"));
            Assert.DoesNotContain(providers.ListProviders(), p => p.Source == TeamProviderIds.SourceTag);
            Assert.Single(providers.ListProviders(), p => p.Id == "personal_1");

            // 5. Switch to Alpha again, then sign out -> clears all team cache
            await sync.SelectSpaceAsync("tm_alpha", ct);
            Assert.Equal(3, providers.ListProviders().Count(p => p.Source == TeamProviderIds.SourceTag));

            signedIn = false;
            await sync.RefreshAsync(ct);
            Assert.Empty(sync.Teams);
            Assert.Null(sync.ActiveBootstrap);
            Assert.Empty(sync.CloudMachines);
            Assert.Null(teamConfig.GetTeamCloudConfig("tm_alpha"));
            Assert.DoesNotContain(providers.ListProviders(), p => p.Source == TeamProviderIds.SourceTag);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TerminalTabViewModel_ShowsReadOnlyViewerBadge_WhenRemoteTeamHostIsViewer()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-viewer-badge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var spkiBase64 = Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo());
            using var hostIdentity = DeviceIdentity.Create();
            using var clientIdentity = DeviceIdentity.Create();

            using var authenticator = new HostTeamAuthenticator(hostIdentity.Id, "tm_view");
            authenticator.RegisterPublicKey("k1", spkiBase64);

            var peersPath = Path.Combine(tempDir, "host-peers.json");
            var hello = new HelloMessage { Protocol = RemoteProtocol.Version, AppVersion = "1.0.0-test" };
            await using var hostService = new RemoteHostService(
                hostIdentity,
                () => new DeviceDescription("Team Viewer Host", DeviceKind.Cloud),
                new PairedPeerStore(peersPath),
                new MinimalHostWorkspace(),
                hello)
            {
                TeamAuthenticator = authenticator,
            };

            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            var serve = hostService.ServeAsync(hostTransport, cancellationToken: ct);
            var viewerTicket = SignViewerTicket(signingKey, "k1", hostIdentity.Id, clientIdentity.PublicKey, "tm_view");

            await using var client = await RemoteHostClient.ConnectAsync(
                clientTransport,
                clientIdentity,
                new DeviceDescription("Viewer Desktop", DeviceKind.Desktop),
                PeerExpectation.Paired(hostIdentity.PublicKey),
                hello,
                initialTeamAuth: new TeamAuthenticateMessage { HostAccessTicket = viewerTicket },
                cancellationToken: ct);

            var settings = new InMemorySettingsStore();
            var identityProvider = new RemoteIdentityProvider(new TempAppPaths(tempDir), new NoSecretStore());
            using var runtime = new RemoteClientRuntime(identityProvider, settings);
            var project = new Project { Id = "p1", Name = "Team Repo", Path = "/repo", RemoteHost = hostIdentity.Id };
            var item = new ProjectItem { Id = "i1", Title = "Shell", Kind = ProjectItemKind.Terminal };

            using var vm = new TerminalTabViewModel(
                project,
                item,
                new StubItemLaunchService(),
                new StubTerminalFactory(),
                settings,
                remoteRuntime: runtime,
                remoteHostId: hostIdentity.Id)
            {
                IsMirror = true,
            };

            // Before connecting: not viewer
            Assert.False(vm.IsTeamReadOnlyViewer);
            Assert.False(vm.HasContextBar);

            // After adopting ephemeral Viewer team host: read-only Viewer badge activates!
            runtime.AdoptEphemeralTeamClient(hostIdentity.Id, client, "Team Viewer Host", throughRelay: true);
            vm.RefreshTeamReadOnlyContext();
            Assert.True(runtime.IsTeamReadOnlyViewer(hostIdentity.Id));
            Assert.True(vm.IsTeamReadOnlyViewer);
            Assert.True(vm.HasContextBar);
            Assert.Contains("Viewer", vm.TeamReadOnlyBadgeText, StringComparison.Ordinal);

            // Ephemeral Door: host was NOT added to client's PairedPeerStore
            Assert.Null(runtime.Hosts.Find(hostIdentity.Id));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static string SignViewerTicket(ECDsa signingKey, string kid, string hostDeviceId, DevicePublicKey clientKey, string teamId)
    {
        var now = DateTimeOffset.UtcNow;
        var payload = new
        {
            kid,
            jti = Guid.NewGuid().ToString("N"),
            aud = hostDeviceId,
            cnf = Convert.ToBase64String(clientKey.Bytes),
            teamId,
            accountId = "acc_viewer",
            displayName = "Viewer User",
            authVersion = 1L,
            accessLevel = "viewer",
            permissions = new[] { "cloud.machine.read", "cloud.machine.files_read", "session.read_team" },
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddMinutes(10).ToUnixTimeSeconds(),
        };
        var payloadB64 = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)));
        var input = Encoding.ASCII.GetBytes(HostTeamAuthenticator.HostTicketPrefix + payloadB64);
        var sig = signingKey.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{HostTeamAuthenticator.HostTicketPrefix}{payloadB64}.{Base64Url.EncodeToString(sig)}";
    }

    private sealed class MinimalHostWorkspace : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new() { Name = "Team Viewer Host", Os = "linux", AppVersion = "1.0.0-test", Home = "/home/octo" };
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

    private sealed class FakeTeamApiClient : ITeamApiClient
    {
        public IReadOnlyList<TeamSummary> Teams { get; set; } = [];
        public Dictionary<string, TeamBootstrapInfo> Bootstraps { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, IReadOnlyList<TeamCloudMachineInfo>> Machines { get; } = new(StringComparer.Ordinal);

        public Task<IReadOnlyList<TeamSummary>> ListTeamsAsync(Uri serverBaseUrl, string bearerToken, CancellationToken cancellationToken = default) =>
            Task.FromResult(Teams);

        public Task<TeamBootstrapInfo> GetBootstrapAsync(Uri serverBaseUrl, string bearerToken, string teamId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Bootstraps[teamId]);

        public Task<IReadOnlyList<TeamCloudMachineInfo>> ListCloudMachinesAsync(Uri serverBaseUrl, string bearerToken, string teamId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TeamCloudMachineInfo>>(Machines.TryGetValue(teamId, out var list) ? list : []);

        public Task<TeamConnectTicket> RequestConnectTicketAsync(Uri serverBaseUrl, string bearerToken, string teamId, string machineId, string clientPublicKeyBase64, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubAgentCatalog : IAgentCatalog
    {
        private static readonly IReadOnlyList<AgentDefinition> Builtins =
        [
            new AgentDefinition
            {
                Id = "claude",
                Name = "Claude Code",
                ProviderSupport = new AgentProviderCapability { Protocols = ["anthropic"] },
            },
        ];

        public IReadOnlyList<AgentDefinition> Definitions => Builtins;
        public AgentDefinition? Find(string id) => Builtins.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        public void Reload() { }
        public event EventHandler? Changed { add { } remove { } }
    }

    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class StubItemLaunchService : IItemLaunchService
    {
        public LaunchSpec Plan(Project project, ProjectItem item, bool allowResume = true) =>
            new("sh", [], project.Path, new Dictionary<string, string>());
        public bool Resumes(ProjectItem item) => false;
    }

    private sealed class StubTerminalFactory : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => throw new NotSupportedException();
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
