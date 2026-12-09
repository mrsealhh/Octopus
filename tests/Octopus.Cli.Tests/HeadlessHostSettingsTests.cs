using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.Cli.Runtime;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.Linux;
using Octopus.Platform.MacOS;
using Octopus.Platform.Windows;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class HeadlessHostSettingsTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

    [Fact]
    public void BuildHello_advertises_host_settings_and_config_sync_capabilities()
    {
        var hello = HeadlessHostRuntime.BuildHello();
        Assert.Contains(RemoteMethods.CapabilityHostSettings, hello.Capabilities);
        Assert.Contains(RemoteMethods.CapabilityHostConfigSync, hello.Capabilities);
        Assert.Null(hello.TerminalBuild);
    }

    [Fact]
    public async Task Host_settings_get_update_flush_and_plan_item_launch_honor_agent_profile_and_permission()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await HostFixture.CreateAsync();

        var initial = await fixture.Workspace.GetHostSettingsAsync(ct);
        Assert.Empty(initial.Plugins);
        Assert.NotEmpty(initial.AvailableShells);
        Assert.Contains(initial.Agents, a => a.Id == "fake-agent" && a.Installed && a.Enabled);
        var providerSummary = Assert.Single(initial.Providers, p => p.Id == "prov-1");
        Assert.True(providerSummary.HasSecret);
        Assert.True(providerSummary.AllowRemoteTunnel);
        Assert.True(providerSummary.Enabled);

        var updated = await fixture.Workspace.UpdateHostSettingsAsync(new UpdateHostSettingsMessage
        {
            DefaultAgentId = "fake-agent",
            DefaultSurface = "terminal",
            DefaultPermission = PermissionModes.Full,
            UseSystemProxy = true,
            CollabEnabled = true,
            AllowRemoteHosts = true,
            LaunchAtLogin = true, // GUI auto-start is ignored cleanly on CLI daemon
            ToggleProviderId = "prov-1",
            ToggleProviderEnabled = false,
            TogglePluginId = "nonexistent-plugin",
            TogglePluginEnabled = false,
        }, ct);

        Assert.Equal("fake-agent", updated.DefaultAgentId);
        Assert.Equal("terminal", updated.DefaultSurface);
        Assert.Equal(PermissionModes.Full, updated.DefaultPermission);
        Assert.True(updated.UseSystemProxy);
        Assert.True(updated.CollabEnabled);
        Assert.True(updated.AllowRemoteHosts);
        Assert.False(Assert.Single(updated.Providers, p => p.Id == "prov-1").Enabled);
        Assert.Empty(updated.Plugins);

        // Verify _settings.Flush() persisted to disk by loading a fresh JsonSettingsStore.
        using var reloaded = new JsonSettingsStore(fixture.Paths);
        reloaded.Load();
        Assert.Equal("fake-agent", reloaded.Current.Agents.DefaultAgentId);
        Assert.Equal(AgentSurface.Terminal, reloaded.Current.Agents.DefaultSurface);
        Assert.Equal(PermissionModes.Full, reloaded.Current.Agents.DefaultPermission);
        Assert.True(reloaded.Current.Agents.UseSystemProxy);

        // Verify PlanItemLaunch reads ProfileOf(agent.Id) and GlobalPermission instead of hardcoding defaults.
        fixture.Settings.Update(s =>
        {
            s.Agents.Profiles["fake-agent"] = new AgentProfile
            {
                Model = "custom-pro-model",
                ExtraArgs = ["--verbose"],
            };
        });
        fixture.Settings.Flush();

        var item = await fixture.Workspace.CreateItemAsync(new CreateItemMessage
        {
            ProjectId = fixture.Project.Id,
            Kind = ItemKinds.Agent,
            AgentId = "fake-agent",
            Surface = ItemSurfaces.Terminal,
        });

        using var attachment = await fixture.Workspace.AttachAsync(item.Id, 80, 24, nativeSnapshot: false, claimSize: true, new NoopSink());
        Assert.NotNull(fixture.TerminalFactory.LastLaunchSpec);
        var args = fixture.TerminalFactory.LastLaunchSpec!.Arguments;
        var flat = fixture.TerminalFactory.LastLaunchSpec.FileName + " " + string.Join(" ", args);
        Assert.Contains("--model", flat, StringComparison.Ordinal);
        Assert.Contains("custom-pro-model", flat, StringComparison.Ordinal);
        Assert.Contains("--dangerously-skip-permissions", flat, StringComparison.Ordinal);
        Assert.Contains("--verbose", flat, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Remote_config_sync_roundtrip_uploads_previews_applies_preserves_host_identity_and_cleans_up_temp_files()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var hostFixture = await HostFixture.CreateAsync();
        hostFixture.Settings.Update(s =>
        {
            s.Remote.DeviceName = "Linux-CLI-Host";
            s.Remote.LanEnabled = true;
            s.Remote.LanPort = 48231;
            s.Remote.RelayHostEnabled = true;
            s.Remote.PasswordAccessEnabled = true;
            s.Workspaces.RootDirectory = "/srv/cli-workspaces";
            s.Terminal.Shell = "/bin/bash";
            s.Agents.DefaultAgentId = "initial-agent";
        });
        hostFixture.Settings.Flush();

        // Build a source desktop backup archive containing portable settings + a new provider + a secret that must be stripped.
        var sourceRoot = Directory.CreateTempSubdirectory("octopus-cli-src-").FullName;
        var archivePath = Path.Combine(sourceRoot, "desktop-push.zip");
        try
        {
            var sourcePaths = new FixedAppPaths(Path.Combine(sourceRoot, "data"));
            using var sourceSettings = new JsonSettingsStore(sourcePaths);
            sourceSettings.Load();
            sourceSettings.Update(s =>
            {
                s.Remote.DeviceName = "Desktop-Mac";
                s.Remote.LanEnabled = false;
                s.Remote.LanPort = 55555;
                s.Remote.RelayHostEnabled = false;
                s.Remote.PasswordAccessEnabled = false;
                s.Workspaces.RootDirectory = "/Users/dev/workspaces";
                s.Terminal.Shell = "/bin/zsh";
                s.Agents.DefaultAgentId = "pushed-agent";
                s.Agents.UseSystemProxy = true;
            });
            sourceSettings.Flush();

            var sourceProviders = new JsonProviderStore(sourcePaths);
            sourceProviders.Update(d => d.Providers.Add(new ModelProviderRecord
            {
                Id = "pushed-provider",
                Name = "Pushed Provider",
                Protocol = ProviderProtocol.OpenAIChat,
                BaseUrl = "https://pushed.example.test/v1",
                AllowRemoteTunnel = true,
                Models = [new ManagedModelSpec { Id = "gpt-5" }],
            }));

            var sourceBackup = new ConfigBackupService(sourcePaths, new JsonProjectStore(sourcePaths), sourceSettings, sourceProviders);
            var exported = await sourceBackup.ExportBackupAsync(archivePath, BackupSectionFilter.PortableDefaults, ct);
            Assert.True(exported.Success, exported.Error);

            // Connect RemoteHostClient -> RemoteHostService -> HeadlessHostWorkspace over InMemoryTransport.
            using var hostIdentity = DeviceIdentity.Create();
            using var clientIdentity = DeviceIdentity.Create();
            var pairedStore = new PairedPeerStore(Path.Combine(hostFixture.TempDir, "paired.json"));
            await using var hostService = new RemoteHostService(
                hostIdentity,
                () => new DeviceDescription("Linux-CLI-Host", DeviceKind.Desktop),
                pairedStore,
                hostFixture.Workspace,
                HeadlessHostRuntime.BuildHello())
            {
                AutoTrustPeer = (key, _, _) => Task.FromResult(key.Equals(clientIdentity.PublicKey)),
            };

            var (clientEnd, hostEnd) = InMemoryTransport.CreatePair();
            var serveTask = hostService.ServeAsync(hostEnd);
            var clientHello = new HelloMessage
            {
                Protocol = RemoteProtocol.Version,
                MinProtocol = 1,
                MaxProtocol = RemoteProtocol.Version,
                AppVersion = "1.0.test",
                Capabilities =
                [
                    RemoteMethods.CapabilityWorkspace,
                    RemoteMethods.CapabilityHostSettings,
                    RemoteMethods.CapabilityHostConfigSync,
                ],
            };

            await using var client = await RemoteHostClient.ConnectAsync(
                clientEnd,
                clientIdentity,
                new DeviceDescription("Desktop-Mac", DeviceKind.Desktop),
                PeerExpectation.Paired(hostIdentity.PublicKey),
                clientHello,
                cancellationToken: ct);

            Assert.True(client.SupportsHostSettings);
            Assert.True(client.SupportsHostConfigSync);

            // 1. Chunked upload
            double lastProgress = 0;
            var uploaded = await client.UploadConfigSnapshotAsync(archivePath, new Progress<double>(p => lastProgress = p), ct);
            Assert.False(string.IsNullOrWhiteSpace(uploaded.UploadId));
            Assert.Equal(new FileInfo(archivePath).Length, uploaded.Size);

            var expectedTempPath = Path.Combine(Path.GetTempPath(), "octopus-config-sync", uploaded.UploadId + ".zip");
            Assert.True(File.Exists(expectedTempPath));

            // 2. Preview
            var preview = await client.PreviewConfigImportAsync(uploaded.UploadId, ct);
            Assert.True(preview.IsValid, preview.ValidationError);
            Assert.True(preview.ChecksumValid);
            Assert.Equal(1, preview.Counts.Providers);
            Assert.Contains(preview.ReauthorizationItems, r => r.Id == "pushed-provider");

            // 3. Apply in Overwrite mode with PreserveHostIdentity = true
            var applied = await client.ApplyConfigImportAsync(new ConfigApplyRequestMessage
            {
                UploadId = uploaded.UploadId,
                Mode = "overwrite",
                Sections = new ConfigSectionFilterMessage
                {
                    Settings = true,
                    Providers = true,
                    AgentDefinitions = true,
                    Plugins = true,
                    Projects = false,
                },
                PreserveHostIdentity = true,
            }, ct);
            Assert.True(applied.Success, applied.Error);

            // Temp archive must be deleted after Apply.
            Assert.False(File.Exists(expectedTempPath));

            // Verify host settings updated AND host identity preserved!
            var hostSettings = await client.GetHostSettingsAsync(ct);
            Assert.Equal("pushed-agent", hostSettings.DefaultAgentId);
            Assert.True(hostSettings.UseSystemProxy);
            Assert.Contains(hostSettings.Providers, p => p.Id == "pushed-provider");
            Assert.Equal("Linux-CLI-Host", hostFixture.Settings.Current.Remote.DeviceName);
            Assert.True(hostFixture.Settings.Current.Remote.LanEnabled);
            Assert.Equal(48231, hostFixture.Settings.Current.Remote.LanPort);
            Assert.True(hostFixture.Settings.Current.Remote.RelayHostEnabled);
            Assert.True(hostFixture.Settings.Current.Remote.PasswordAccessEnabled);
            Assert.Equal("/srv/cli-workspaces", hostFixture.Settings.Current.Workspaces.RootDirectory);
            Assert.Equal("/bin/bash", hostFixture.Settings.Current.Terminal.Shell);

            // 4. Upload without applying, then disconnect -> HostConnection.Release() cleans up temp archive.
            var uploaded2 = await client.UploadConfigSnapshotAsync(archivePath, cancellationToken: ct);
            var orphanTempPath = Path.Combine(Path.GetTempPath(), "octopus-config-sync", uploaded2.UploadId + ".zip");
            Assert.True(File.Exists(orphanTempPath));

            await client.DisposeAsync();
            await hostService.DisposeAsync();
            await serveTask.WaitAsync(TestTimeout, ct);

            Assert.False(File.Exists(orphanTempPath));
        }
        finally
        {
            try { Directory.Delete(sourceRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Remote_config_upload_rejects_archives_larger_than_16_MiB()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var hostFixture = await HostFixture.CreateAsync();
        using var hostIdentity = DeviceIdentity.Create();
        using var clientIdentity = DeviceIdentity.Create();
        var pairedStore = new PairedPeerStore(Path.Combine(hostFixture.TempDir, "paired-size.json"));
        await using var hostService = new RemoteHostService(
            hostIdentity,
            () => new DeviceDescription("Host", DeviceKind.Desktop),
            pairedStore,
            hostFixture.Workspace,
            HeadlessHostRuntime.BuildHello())
        {
            AutoTrustPeer = (key, _, _) => Task.FromResult(key.Equals(clientIdentity.PublicKey)),
        };

        var (clientEnd, hostEnd) = InMemoryTransport.CreatePair();
        var serveTask = hostService.ServeAsync(hostEnd);
        await using var client = await RemoteHostClient.ConnectAsync(
            clientEnd,
            clientIdentity,
            new DeviceDescription("Client", DeviceKind.Desktop),
            PeerExpectation.Paired(hostIdentity.PublicKey),
            HeadlessHostRuntime.BuildHello(),
            cancellationToken: ct);

        var oversizedFile = Path.Combine(hostFixture.TempDir, "oversized.zip");
        await using (var fs = File.Create(oversizedFile))
        {
            fs.SetLength(RemoteMethods.ConfigSnapshotMaxBytes + 1);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => client.UploadConfigSnapshotAsync(oversizedFile, cancellationToken: ct));

        await hostService.DisposeAsync();
        await serveTask.WaitAsync(TestTimeout, ct);
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        public string TempDir { get; }
        public IAppPaths Paths { get; }
        public ISettingsStore Settings { get; }
        public Project Project { get; }
        public RecordingTerminalFactory TerminalFactory { get; }
        public HeadlessHostWorkspace Workspace { get; }

        private HostFixture(
            ServiceProvider services,
            string tempDir,
            IAppPaths paths,
            ISettingsStore settings,
            Project project,
            RecordingTerminalFactory terminalFactory,
            HeadlessHostWorkspace workspace)
        {
            _services = services;
            TempDir = tempDir;
            Paths = paths;
            Settings = settings;
            Project = project;
            TerminalFactory = terminalFactory;
            Workspace = workspace;
        }

        public static async Task<HostFixture> CreateAsync()
        {
            var tempDir = Directory.CreateTempSubdirectory("octopus-cli-settings-").FullName;
            var dataDir = Path.Combine(tempDir, "data");
            var projectDir = Path.Combine(tempDir, "repo");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(projectDir);

            var agentDef = new AgentDefinition
            {
                Id = "fake-agent",
                Name = "Fake Agent",
                Capabilities = new AgentCapabilities
                {
                    Model = new ModelCapability
                    {
                        Args = ["--model", "{value}"],
                        AllowCustom = true,
                    },
                    Permission = new PermissionCapability
                    {
                        Modes = new Dictionary<string, PermissionModeSpec>(StringComparer.OrdinalIgnoreCase)
                        {
                            [PermissionModes.Full] = new PermissionModeSpec { Args = ["--dangerously-skip-permissions"] },
                        },
                    },
                },
            };

            var services = new ServiceCollection();
            if (OperatingSystem.IsMacOS()) services.AddMacOSPlatform();
            else if (OperatingSystem.IsWindows()) services.AddWindowsPlatform();
            else services.AddLinuxPlatform();

            var paths = new FixedAppPaths(dataDir);
            var secretStore = new FileSecretStore(paths);
            var terminalFactory = new RecordingTerminalFactory();

            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(paths));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(secretStore));
            services.AddSingleton<IProjectStore, JsonProjectStore>();
            services.AddSingleton<ISettingsStore, JsonSettingsStore>();
            services.AddSingleton<IAccountStore, JsonAccountStore>();
            services.AddSingleton<IProviderStore, JsonProviderStore>();
            services.AddSingleton<IConfigBackupService, ConfigBackupService>();
            services.AddSingleton<IFileTreeService, FileTreeService>();
            services.AddSingleton<IGitService, GitService>();
            services.AddOctopusAgents();
            services.AddOctopusAcp();
            services.AddOctopusTerminal();
            services.Replace(ServiceDescriptor.Singleton<ITerminalConnectionFactory>(terminalFactory));
            services.Replace(ServiceDescriptor.Singleton<IAgentCatalog>(new SingleAgentCatalog(agentDef)));
            services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new FixedScanner(agentDef.Id)));
            services.AddSingleton<HeadlessAcpManager>();
            services.AddSingleton<HeadlessHostWorkspace>();

            var provider = services.BuildServiceProvider();
            var settings = provider.GetRequiredService<ISettingsStore>();
            settings.Load();

            var modelProviders = provider.GetRequiredService<IModelProviderService>();
            var createdProvider = new ModelProviderRecord
            {
                Id = "prov-1",
                Name = "Test Provider",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "https://api.test.local",
                AllowRemoteTunnel = true,
                Enabled = true,
                Models = [new ManagedModelSpec { Id = "m1" }],
            };
            await modelProviders.SaveAsync(createdProvider, newApiKey: "sk-test-secret");

            var project = new Project { Id = "proj-1", Name = "Repo", Path = projectDir };
            await provider.GetRequiredService<IProjectStore>().SaveAsync(new ProjectsDocument { Projects = [project] });

            var workspace = provider.GetRequiredService<HeadlessHostWorkspace>();
            await workspace.InitializeAsync();
            return new HostFixture(provider, tempDir, paths, settings, project, terminalFactory, workspace);
        }

        public async ValueTask DisposeAsync()
        {
            await Workspace.DisposeAsync();
            await _services.DisposeAsync();
            try { Directory.Delete(TempDir, recursive: true); } catch { }
        }
    }

    private sealed class SingleAgentCatalog(AgentDefinition def) : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => [def];
        public event EventHandler? Changed { add { } remove { } }
        public AgentDefinition? Find(string id) => string.Equals(id, def.Id, StringComparison.OrdinalIgnoreCase) ? def : null;
        public void Reload() { }
    }

    private sealed class FixedScanner(string agentId) : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            ScannedAt = DateTimeOffset.UtcNow,
            Installations = [new AgentInstallation { AgentId = agentId, Path = "/usr/local/bin/" + agentId, Version = "1.2.3" }],
        };
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string id) => Current.Installations.FirstOrDefault(i => string.Equals(i.AgentId, id, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class RecordingTerminalFactory : ITerminalConnectionFactory
    {
        public LaunchSpec? LastLaunchSpec { get; private set; }

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            LastLaunchSpec = spec;
            return new StubTerminalConnection();
        }
    }

    private sealed class StubTerminalConnection : ITerminalConnection
    {
        private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        private readonly TaskCompletionSource<TerminalExit> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ProcessId => 1234;
        public Task<TerminalExit> Exited => _exit.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight) => ValueTask.CompletedTask;
        public ValueTask SignalAsync(TerminalSignal signal) => ValueTask.CompletedTask;
        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exit.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NoopSink : ISessionSink
    {
        public void Output(ulong position, ReadOnlySpan<byte> bytes) { }
        public void Resized(ulong position, int columns, int rows) { }
        public void Reset(ulong position) { }
        public void Exited(int? exitCode) { }
    }
}
