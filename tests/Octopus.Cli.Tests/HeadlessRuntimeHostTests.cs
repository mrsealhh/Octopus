using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class HeadlessRuntimeHostTests
{
    [Fact]
    public async Task AddOctopusHeadlessRuntime_BootsWithoutAvalonia_AndEnforcesTeamPolicy()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-runtime-host-").FullName;
        var projectDir = Path.Combine(tempDir, "workspace");
        Directory.CreateDirectory(projectDir);
        try
        {
            var services = new ServiceCollection();
            if (OperatingSystem.IsMacOS()) Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
            else if (OperatingSystem.IsWindows()) Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
            else Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);

            services.AddOctopusHeadlessRuntime();
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(new FixedAppPaths(tempDir)));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp => new FileSecretStore(sp.GetRequiredService<IAppPaths>())));

            await using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<ISettingsStore>().Load();

            var workspace = provider.GetRequiredService<HeadlessHostWorkspace>();
            var hostRuntime = provider.GetRequiredService<RemoteHostRuntime>();
            var projects = provider.GetRequiredService<IProjectService>();
            var teamConfig = provider.GetRequiredService<ITeamConfigService>();

            Assert.NotNull(provider.GetRequiredService<CoWorkIntegrationService>());
            Assert.NotNull(provider.GetRequiredService<ITunnelService>());
            Assert.NotNull(provider.GetRequiredService<IItemLaunchService>());
            Assert.False(workspace.HasActiveAgentTurns);
            Assert.False(hostRuntime.HasActiveAgentTurns);

            var hello = HeadlessHostHello.Build();
            Assert.Null(hello.TerminalBuild);
            Assert.DoesNotContain(RemoteMethods.CapabilityNativeSnapshot, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilityGit, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilityAcpGui, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilitySystemMetrics, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilityProcessRun, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilitySshTunnels, hello.Capabilities);
            Assert.Contains(RemoteMethods.CapabilityLlmTunnel, hello.Capabilities);

            await workspace.InitializeAsync();
            var createdProject = await workspace.CreateProjectAsync(new CreateProjectMessage
            {
                Path = projectDir,
                Name = "workspace",
            });
            Assert.Single(projects.Projects);
            Assert.Equal(createdProject.Id, projects.Projects[0].Id);

            // Team Mode policy clamping + export guardrails + loopback proxy env injection
            const string teamId = "team-headless-1";
            workspace.HostTeamId = teamId;
            teamConfig.SetTeamCloudConfig(new TeamCloudConfigSnapshot(
                TeamId: teamId,
                Version: 1,
                CloudConfig: null,
                EnforcedPolicy: new TeamEnforcedPolicy
                {
                    MaxPermissionMode = PermissionModes.Default,
                    ForcedModel = "claude-sonnet-4-5",
                    DisallowWorkspaceExport = true,
                    DisallowHostConfigExport = true,
                }));

            Assert.True(workspace.IsWorkspaceExportDisallowed(createdProject.Id));
            Assert.True(workspace.IsHostConfigExportDisallowed());

            var proxy = new TeamSessionProxyContext(
                TeamId: teamId,
                AccountId: "acct-1",
                GrantToken: "grant-xyz",
                AnthropicBaseUrl: "http://127.0.0.1:41001/anthropic",
                OpenAiBaseUrl: "http://127.0.0.1:41001/openai");

            var itemMsg = await workspace.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = createdProject.Id,
                Kind = ItemKinds.Agent,
                AgentId = "claude",
                Surface = ItemSurfaces.Gui,
                Permission = PermissionModes.Full,
                Model = "opus-unauthorized",
            }, proxy);

            var storedItem = projects.Projects[0].Items.Single(i => i.Id == itemMsg.Id);
            Assert.Equal(PermissionModes.Default, storedItem.Launch?.Permission);
            Assert.Equal("claude-sonnet-4-5", storedItem.Launch?.Model);
            Assert.Equal("http://127.0.0.1:41001/anthropic", storedItem.Launch?.Env?["ANTHROPIC_BASE_URL"]);
            Assert.Equal("oct-team-grant-xyz", storedItem.Launch?.Env?["ANTHROPIC_API_KEY"]);
            Assert.Equal(teamId, storedItem.Launch?.Env?["OCTOPUS_TEAM_ID"]);

            await Assert.ThrowsAsync<RemoteException>(() => workspace.SetConversationOptionAsync(new AcpSetOptionMessage
            {
                ItemId = itemMsg.Id,
                Kind = AcpOptionKinds.Permission,
                Value = PermissionModes.Full,
            }));

            await Assert.ThrowsAsync<RemoteException>(() => workspace.SetConversationOptionAsync(new AcpSetOptionMessage
            {
                ItemId = itemMsg.Id,
                Kind = AcpOptionKinds.Model,
                Value = "unauthorized-model",
            }));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void HeadlessHostHello_HasFullNonUiCapabilityParityWithDesktop()
    {
        var uiOnlyCapabilities = new HashSet<string>(StringComparer.Ordinal)
        {
            RemoteMethods.CapabilityNativeSnapshot,
        };

        var desktop = RemoteHostRuntime.Hello.Capabilities;
        var headless = new HashSet<string>(HeadlessHostHello.Build().Capabilities, StringComparer.Ordinal);

        Assert.DoesNotContain(RemoteMethods.CapabilityNativeSnapshot, headless);
        var missing = desktop.Where(cap => !uiOnlyCapabilities.Contains(cap) && !headless.Contains(cap)).ToList();
        Assert.True(missing.Count == 0, $"HeadlessHostHello is missing non-UI capabilities: {string.Join(", ", missing)}");
    }

    [Fact]
    public async Task HeadlessRuntime_SupportsBotsBotGroupsFilesAndPersistenceAcrossRestarts()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-runtime-bots-").FullName;
        try
        {
            static ServiceProvider BuildContainer(string dataDir)
            {
                var services = new ServiceCollection();
                if (OperatingSystem.IsMacOS()) Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
                else if (OperatingSystem.IsWindows()) Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
                else Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);

                services.AddOctopusHeadlessRuntime();
                services.Replace(ServiceDescriptor.Singleton<IAppPaths>(new FixedAppPaths(dataDir)));
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp => new FileSecretStore(sp.GetRequiredService<IAppPaths>())));
                var sp = services.BuildServiceProvider();
                sp.GetRequiredService<ISettingsStore>().Load();
                sp.GetRequiredService<IPluginStateStore>().Load();
                return sp;
            }

            string botId;
            string groupId;
            await using (var provider = BuildContainer(tempDir))
            {
                var workspace = provider.GetRequiredService<HeadlessHostWorkspace>();
                var bootstrapper = provider.GetRequiredService<HeadlessRuntimeBootstrapper>();

                Assert.NotNull(provider.GetRequiredService<Octopus.App.Bots.IBotService>());
                Assert.NotNull(provider.GetRequiredService<Octopus.App.Bots.Groups.IBotGroupService>());
                Assert.NotNull(provider.GetRequiredService<Octopus.App.Bots.BotScheduler>());
                Assert.NotNull(provider.GetRequiredService<Octopus.App.Bots.Channels.BotChannelRuntime>());
                Assert.NotNull(provider.GetRequiredService<Octopus.App.Bots.BotScheduleMcpServer>());
                Assert.NotNull(provider.GetRequiredService<Octopus.App.Collab.CollabMcpServer>());
                Assert.NotNull(provider.GetRequiredService<HeadlessCollabHandler>());
                Assert.NotNull(provider.GetRequiredService<HeadlessProjectScheduler>());
                Assert.NotNull(provider.GetRequiredService<Octopus.Plugins.Runtime.PluginManager>());
                Assert.NotNull(provider.GetRequiredService<Octopus.App.Plugins.PluginMcpServer>());
                Assert.NotNull(provider.GetRequiredService<Octopus.Plugins.Usage.UsageRegistry>());
                Assert.NotNull(provider.GetRequiredService<Octopus.Runtime.IRuntimeSessionHost>());

                await workspace.InitializeAsync(deferAgentScan: true);
                bootstrapper.StartCoreServices();

                var created = await workspace.CreateBotAsync(new CreateBotMessage
                {
                    Name = "Capy",
                    AgentId = "claude",
                    Model = "claude-sonnet-4-5",
                });
                botId = created.Id;
                Assert.Equal("Capy", created.Name);

                var listed = await workspace.ListBotsAsync();
                Assert.Contains(listed, b => b.Id == botId && b.Name == "Capy");

                var chat = await workspace.CreateBotChatAsync(new CreateBotChatMessage { BotId = botId, Title = "Daily Check" });
                Assert.Equal("Daily Check", chat.Title);

                var botsService = provider.GetRequiredService<Octopus.App.Bots.IBotService>();
                var botDef = botsService.Bots.Single(b => b.Id == botId);
                var memoryPath = Path.Combine(botsService.GetHomePath(botDef), "MEMORY.md");
                var initialBytes = File.Exists(memoryPath) ? await File.ReadAllBytesAsync(memoryPath) : [];
                var initialSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(initialBytes));

                await workspace.WriteBotFileAsync(new WriteBotFileMessage
                {
                    BotId = botId,
                    FileName = "MEMORY.md",
                    ExpectedSha256 = initialSha,
                    Content = "# Capy Memory\n- Online in cloud host",
                });
                Assert.Contains("Online in cloud host", await File.ReadAllTextAsync(memoryPath));

                // Conditional write rejects stale SHA-256
                await Assert.ThrowsAsync<RemoteException>(() => workspace.WriteBotFileAsync(new WriteBotFileMessage
                {
                    BotId = botId,
                    FileName = "MEMORY.md",
                    ExpectedSha256 = new string('0', 64),
                    Content = "stale overwrite",
                }));

                var group = await workspace.CreateBotGroupAsync(new CreateBotGroupMessage
                {
                    Name = "Ops Crew",
                    BotIds = [botId],
                });
                groupId = group.Id;
                Assert.Equal("Ops Crew", group.Name);

                await bootstrapper.ShutdownAsync();
            }

            // Fresh container reading the same DataDirectory must load persisted bots.json and bot-groups.json
            await using (var reloaded = BuildContainer(tempDir))
            {
                var workspace = reloaded.GetRequiredService<HeadlessHostWorkspace>();
                await workspace.InitializeAsync(deferAgentScan: true);

                var bots = await workspace.ListBotsAsync();
                Assert.Contains(bots, b => b.Id == botId && b.Name == "Capy");

                var groups = await workspace.ListBotGroupsAsync();
                Assert.Contains(groups, g => g.Id == groupId && g.Name == "Ops Crew");
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task HeadlessRuntime_SupportsWorkspacesMentionsCollabUsageAndIcons()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-runtime-features-").FullName;
        var projectDir = Path.Combine(tempDir, "repo");
        Directory.CreateDirectory(projectDir);
        await File.WriteAllTextAsync(Path.Combine(projectDir, "README.md"), "# Hello Headless");
        try
        {
            var services = new ServiceCollection();
            if (OperatingSystem.IsMacOS()) Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
            else if (OperatingSystem.IsWindows()) Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
            else Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);

            services.AddOctopusHeadlessRuntime();
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(new FixedAppPaths(tempDir)));
            services.Replace(ServiceDescriptor.Singleton<ISecretStore>(sp => new FileSecretStore(sp.GetRequiredService<IAppPaths>())));

            await using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<ISettingsStore>().Load();
            provider.GetRequiredService<IPluginStateStore>().Load();

            var workspace = provider.GetRequiredService<HeadlessHostWorkspace>();
            await workspace.InitializeAsync(deferAgentScan: true);

            var project = await workspace.CreateProjectAsync(new CreateProjectMessage
            {
                Path = projectDir,
                Name = "repo",
            });

            var item = await workspace.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = project.Id,
                Kind = ItemKinds.Agent,
                AgentId = "claude",
                Surface = ItemSurfaces.Gui,
            });
            var peer = await workspace.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = project.Id,
                Kind = ItemKinds.Agent,
                AgentId = "codex",
                Surface = ItemSurfaces.Gui,
                Title = "Reviewer",
            });

            var options = await workspace.GetWorkspaceOptionsAsync(project.Id);
            Assert.NotNull(options);

            var mentions = await workspace.ListMentionTargetsAsync(new AcpMentionTargetsRequestMessage
            {
                ItemId = item.Id,
                Query = "Reviewer",
            });
            Assert.Contains(mentions.Targets, t => t.TargetId == peer.Id);

            var usage = await workspace.GetUsageSummaryAsync(new UsageSummaryRequestMessage());
            Assert.NotNull(usage);

            var collab = provider.GetRequiredService<HeadlessCollabHandler>();
            var caps = await collab.CallToolAsync("item-1", "orchestrator_capabilities", null, CancellationToken.None);
            Assert.Equal(false, caps["isError"]?.GetValue<bool>());
            Assert.NotNull(collab.ListTools());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
