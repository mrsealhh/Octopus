using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class ConfigBackupServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-backup-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestAppPaths _sourcePaths;
    private readonly TestAppPaths _targetPaths;

    public ConfigBackupServiceTests()
    {
        _sourcePaths = new TestAppPaths(Path.Combine(_root, "source"));
        _targetPaths = new TestAppPaths(Path.Combine(_root, "target"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Export_produces_sha256_verified_archive_without_secrets_or_session_histories()
    {
        var ct = TestContext.Current.CancellationToken;
        var secrets = new MemorySecretStore();
        await secrets.SetAsync("Octopus/providers", "provider:p1", "sk-provider-secret-999", ct);
        await secrets.SetAsync("Octopus/sandboxes", SandboxProfile.SecretKeyFor("sb1"), "sandbox-secret-token", ct);
        await secrets.SetAsync("Octopus/bot-connectors", "bot1:conn1", "bot-connector-bearer-secret", ct);

        using var settingsStore = new JsonSettingsStore(_sourcePaths, secrets);
        settingsStore.Load();
        settingsStore.Update(s =>
        {
            s.Appearance.Theme = "dark";
            s.Appearance.Language = "en-US";
            s.Workspaces.RootDirectory = "/Users/alice/custom-workspaces";
            s.Terminal.Shell = "/bin/zsh";
            s.Remote.DeviceName = "alice-macbook";
            s.Remote.RelayUrl = "https://relay.example.com";
            s.Remote.RelayHostEnabled = true;
            s.Agents.DefaultAgentId = "claude";
            s.Agents.Profiles["claude"] = new AgentProfile
            {
                Command = "/opt/homebrew/bin/claude",
                Model = "opus",
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ANTHROPIC_API_KEY"] = "sk-ant-profile-secret",
                    ["OTEL_LOG_LEVEL"] = "info",
                },
            };
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Id = "mcp-1",
                Name = "github",
                Transport = McpTransportKinds.Stdio,
                Command = "npx",
                Args = ["-y", "github-mcp"],
                ProjectPath = "/Users/alice/repo",
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["GITHUB_TOKEN"] = "ghp_super_secret_mcp",
                },
                Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Authorization"] = "Bearer mcp-header-secret",
                },
            });
        });
        settingsStore.Flush();

        var projectStore = new JsonProjectStore(_sourcePaths);
        await projectStore.SaveAsync(new ProjectsDocument
        {
            ActiveProjectId = "proj-1",
            ActiveDeviceKey = "remote:peer-99",
            Groups = [new ProjectGroup { Id = "grp-1", Name = "Core" }],
            Projects =
            [
                new Project
                {
                    Id = "proj-1",
                    Name = "Octopus",
                    Path = "/Users/alice/code/octopus",
                    GroupId = "grp-1",
                    Workspaces =
                    [
                        new ProjectWorkspace
                        {
                            Id = "ws-1",
                            Name = "feat-backup",
                            Branch = "feat/backup",
                            Path = "/Users/alice/.octopus/workspaces/octopus/feat-backup",
                            Sandbox = new WorkspaceSandboxBinding
                            {
                                InstanceId = "container-runtime-id-should-strip",
                                State = SandboxInstanceState.Running,
                            },
                        },
                    ],
                    Items =
                    [
                        new ProjectItem
                        {
                            Id = "item-1",
                            Kind = ProjectItemKind.Agent,
                            Title = "Claude",
                            AgentId = "claude",
                            WorkingDirectory = "/Users/alice/code/octopus",
                            AcpSessionId = "secret-acp-session-id",
                            ViewState = "{\"cached\":\"state\"}",
                            Launch = new AgentLaunchOptions
                            {
                                Model = "opus",
                                SessionId = "secret-launch-session-id",
                                Env = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "/Users/alice/.claude", ["API_KEY"] = "secret-launch-env" },
                            },
                        },
                        new ProjectItem
                        {
                            Kind = ProjectItemKind.Plugin,
                            ViewId = "test.backup.view",
                            PluginViewState = new PluginViewState("test.backup", """{"marker":"plugin-view-state-marker"}"""),
                        },
                    ],
                },
                new Project
                {
                    Id = "proj-ssh",
                    Name = "ProdApp",
                    Path = "/srv/prod-app",
                    SshHost = "prod-bastion",
                    Tunnels = [new TunnelSpec { Id = "tun-1", Name = "Web", ListenPort = 8080, TargetPort = 80 }],
                },
            ],
        }, ct);

        var providerStore = new JsonProviderStore(_sourcePaths);
        providerStore.Update(d =>
        {
            d.Providers.Add(new ModelProviderRecord
            {
                Id = "p1",
                Name = "Anthropic Gateway",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "https://gw.example.com",
                Headers = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer header-secret-should-strip",
                    ["X-Client"] = "octopus-desktop",
                },
                Models = [new ManagedModelSpec { Id = "claude-sonnet-4", DisplayName = "Sonnet 4" }],
            });
            d.PinnedPresets.Add(new PinnedLaunchPreset
            {
                Id = "preset-1",
                AgentId = "claude",
                BackendRef = "provider:p1",
                ModelId = "claude-sonnet-4",
            });
        });

        var accountStore = new JsonAccountStore(_sourcePaths);
        accountStore.Update(d =>
        {
            d.Accounts.Add(new AgentAccountRecord
            {
                Id = "work",
                AgentId = "claude",
                Label = "Work Account",
                Origin = AccountOrigin.Managed,
                Directory = "/Users/alice/.octopus/accounts/claude/work",
                Identity = "alice@example.com",
            });
        });

        using var botStore = new JsonBotStore(_sourcePaths);
        botStore.Update(d =>
        {
            d.Bots.Add(new BotDefinition
            {
                Id = "bot-1",
                Name = "Review Bot",
                Slug = "review-bot",
                AgentId = "claude",
                HostDeviceKey = "remote:peer-99",
                HomeChatId = "chat-home",
                ActiveChatId = "chat-home",
                Chats =
                [
                    new BotChat
                    {
                        Id = "chat-home",
                        Kind = BotChatKind.Home,
                        Title = "Secret bot chat transcript",
                        SessionId = "bot-secret-session-id",
                        AcpSessionId = "bot-secret-acp-id",
                    },
                ],
                Connectors =
                [
                    new BotConnectorBinding
                    {
                        Id = "conn-1",
                        AppId = "github",
                        DisplayName = "GitHub",
                        AuthMode = "bearer",
                        HasSecret = true,
                    },
                ],
                Schedules =
                [
                    new BotSchedule
                    {
                        Id = "sch-1",
                        Title = "Daily check",
                        Prompt = "Summarize PRs",
                        Cron = "0 9 * * *",
                        ChatId = "chat-home",
                        RunCount = 7,
                    },
                ],
            });
        });
        botStore.Flush();

        using var botGroupStore = new JsonBotGroupStore(_sourcePaths);
        botGroupStore.Update(d =>
        {
            d.Groups.Add(new BotGroupDefinition
            {
                Id = "bg-1",
                Name = "Engineering",
                HostDeviceKey = "remote:peer-99",
                Latest = new BotGroupLatestPreview { AuthorName = "Review Bot", Text = "Secret group latest preview" },
                Members = [new BotGroupMember { BotId = "bot-1", ChatId = "chat-gm-1", StoppedThroughSequence = 42 }],
            });
        });
        botGroupStore.UpdateRoom("bg-1", r =>
        {
            r.Messages.Add(new BotGroupMessage { Id = "msg-1", GroupId = "bg-1", Sequence = 1, Text = "Secret group room message" });
        });
        botGroupStore.Flush();

        var pluginStore = new JsonPluginStateStore(_sourcePaths);
        pluginStore.Update(d =>
        {
            d.Plugins["org.example.git"] = new PluginRecord
            {
                Enabled = true,
                Version = "1.2.0",
                Source = PluginSource.File,
                PathGrants = [new PluginPathGrant("picked", "/Users/alice/notes", FileAccessKind.Read)],
                Crashes = [DateTimeOffset.UtcNow],
            };
        });

        var sandboxStore = new JsonSandboxStore(_sourcePaths);
        sandboxStore.Update(d =>
        {
            d.DefaultProfileId = "sb1";
            d.Profiles.Add(new SandboxProfile
            {
                Id = "sb1",
                Name = "Cloud Sandbox",
                ProviderKind = SandboxProviderKind.OpenSandbox,
                Endpoint = "https://sandbox.example.com",
                HasSecret = true,
                MountPolicy = new SandboxMountPolicy
                {
                    ReadOnlyExtraMounts = new Dictionary<string, string> { ["/Users/alice/certs"] = "/certs" },
                },
                ExtraEnv = new Dictionary<string, string>
                {
                    ["SANDBOX_TOKEN"] = "sandbox-extra-env-secret",
                    ["NODE_ENV"] = "production",
                },
            });
        });

        // Custom agent definition with a secret ACP header
        var agentsDir = Path.Combine(_sourcePaths.DataDirectory, "agents");
        Directory.CreateDirectory(agentsDir);
        await File.WriteAllTextAsync(Path.Combine(agentsDir, "custom-ai.json"), """
            {
              "schema": 1,
              "id": "custom-ai",
              "name": "Custom AI",
              "detect": { "executables": ["custom-ai"], "extraDirs": ["/Users/alice/.local/bin"] },
              "acp": {
                "transport": "http",
                "endpoint": "https://acp.example.com",
                "headers": {
                  "Authorization": "Bearer acp-secret-token",
                  "X-Custom": "safe-value"
                }
              }
            }
            """, ct);

        // Device key & cache artifacts that must NEVER be exported
        var remoteDir = Path.Combine(_sourcePaths.DataDirectory, "remote");
        Directory.CreateDirectory(remoteDir);
        await File.WriteAllTextAsync(Path.Combine(remoteDir, "device.key"), "DEVICE-PRIVATE-KEY-CONTENT", ct);

        var backupPath = Path.Combine(_root, "export.zip");
        var service = CreateService(_sourcePaths, projectStore, settingsStore, providerStore, accountStore, botStore, botGroupStore, sandboxStore, pluginStore);

        var export = await service.ExportBackupAsync(backupPath, ct);

        Assert.True(export.Success, export.Error);
        Assert.NotNull(export.Manifest);
        Assert.False(export.Manifest!.IncludesSecrets);
        Assert.Equal(BackupManifest.CurrentSchemaVersion, export.Manifest.SchemaVersion);

        // Inspect raw ZIP entries to verify zero secrets or session histories are present anywhere.
        using var zip = ZipFile.OpenRead(backupPath);
        Assert.NotNull(zip.GetEntry("manifest.json"));
        Assert.NotNull(zip.GetEntry("manifest.sha256"));

        var allText = new StringBuilder();
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            allText.AppendLine(await reader.ReadToEndAsync(ct));
        }

        var archiveDump = allText.ToString();
        Assert.DoesNotContain("sk-provider-secret-999", archiveDump);
        Assert.DoesNotContain("sandbox-secret-token", archiveDump);
        Assert.DoesNotContain("bot-connector-bearer-secret", archiveDump);
        Assert.DoesNotContain("sk-ant-profile-secret", archiveDump);
        Assert.DoesNotContain("ghp_super_secret_mcp", archiveDump);
        Assert.DoesNotContain("mcp-header-secret", archiveDump);
        Assert.DoesNotContain("header-secret-should-strip", archiveDump);
        Assert.DoesNotContain("sandbox-extra-env-secret", archiveDump);
        Assert.DoesNotContain("acp-secret-token", archiveDump);
        Assert.DoesNotContain("secret-launch-env", archiveDump);
        Assert.DoesNotContain("octo-secret://", archiveDump);
        Assert.DoesNotContain("DEVICE-PRIVATE-KEY-CONTENT", archiveDump);
        Assert.DoesNotContain("secret-acp-session-id", archiveDump);
        Assert.DoesNotContain("secret-launch-session-id", archiveDump);
        Assert.DoesNotContain("plugin-view-state-marker", archiveDump);
        Assert.DoesNotContain("Secret bot chat transcript", archiveDump);
        Assert.DoesNotContain("bot-secret-session-id", archiveDump);
        Assert.DoesNotContain("Secret group room message", archiveDump);
        Assert.DoesNotContain("Secret group latest preview", archiveDump);

        // Non-secret data IS preserved.
        Assert.Contains("Anthropic Gateway", archiveDump);
        Assert.Contains("OTEL_LOG_LEVEL", archiveDump);
        Assert.Contains("octopus-desktop", archiveDump);
        Assert.Contains("NODE_ENV", archiveDump);
        Assert.Contains("safe-value", archiveDump);
    }

    [Fact]
    public async Task Inspect_and_restore_into_clean_directory_preserve_structure_and_flag_reauth_without_running_commands()
    {
        var ct = TestContext.Current.CancellationToken;
        var sentinelPath = Path.Combine(_root, "command-executed-sentinel.txt");

        using var srcSettings = new JsonSettingsStore(_sourcePaths, new MemorySecretStore());
        srcSettings.Load();
        srcSettings.Update(s =>
        {
            s.Appearance.Theme = "dark";
            s.Workspaces.RootDirectory = "/Users/bob/ws";
            s.Remote.RelayHostEnabled = true;
            s.Remote.RelayUrl = "https://relay.octoterm.si";
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Id = "m1",
                Name = "linear",
                Transport = McpTransportKinds.Http,
                Url = "https://mcp.linear.app",
                Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer linear-secret" },
            });
        });
        srcSettings.Flush();

        var srcProjects = new JsonProjectStore(_sourcePaths);
        await srcProjects.SaveAsync(new ProjectsDocument
        {
            ActiveProjectId = "p1",
            Groups = [new ProjectGroup { Id = "g1", Name = "Work" }],
            Projects =
            [
                new Project { Id = "p1", Name = "Api", Path = "/Users/bob/code/api", GroupId = "g1" },
                new Project { Id = "p2", Name = "RemoteBox", Path = "/srv/box", SshHost = "box-ssh", RemoteHost = "host-42" },
            ],
        }, ct);

        var srcProviders = new JsonProviderStore(_sourcePaths);
        srcProviders.Update(d => d.Providers.Add(new ModelProviderRecord
        {
            Id = "prov1",
            Name = "OpenAI Custom",
            Protocol = ProviderProtocol.OpenAIResponses,
            BaseUrl = "https://api.example.com/v1",
        }));

        var srcAccounts = new JsonAccountStore(_sourcePaths);
        srcAccounts.Update(d => d.Accounts.Add(new AgentAccountRecord
        {
            Id = "acc1",
            AgentId = "codex",
            Label = "Personal",
            Origin = AccountOrigin.Managed,
            Directory = "/Users/bob/.octopus/accounts/codex/acc1",
            Identity = "bob@example.com",
        }));

        using var srcBots = new JsonBotStore(_sourcePaths);
        srcBots.Update(d => d.Bots.Add(new BotDefinition
        {
            Id = "b1",
            Name = "CI Watcher",
            Slug = "ci-watcher",
            HostDeviceKey = "remote:host-42",
            Connectors = [new BotConnectorBinding { Id = "c1", AppId = "slack", DisplayName = "Slack", AuthMode = "oauth", HasSecret = true }],
        }));
        srcBots.Flush();

        using var srcBotGroups = new JsonBotGroupStore(_sourcePaths);
        srcBotGroups.Update(d => d.Groups.Add(new BotGroupDefinition
        {
            Id = "bg1",
            Name = "Ops",
            Members = [new BotGroupMember { BotId = "b1", ChatId = "gm1" }],
        }));
        srcBotGroups.Flush();

        var srcPlugins = new JsonPluginStateStore(_sourcePaths);
        srcPlugins.Update(d => d.Plugins["plugin.demo"] = new PluginRecord { Enabled = true, Version = "0.1.0", Source = PluginSource.Builtin });

        var srcSandboxes = new JsonSandboxStore(_sourcePaths);
        srcSandboxes.Update(d => d.Profiles.Add(new SandboxProfile
        {
            Id = "sb-cmd",
            Name = "Docker Sandbox",
            ProviderKind = SandboxProviderKind.OpenSandbox,
            Endpoint = "https://sb.example.com",
            HasSecret = true,
            InitCommands = [$"touch {sentinelPath}"],
        }));

        var backupPath = Path.Combine(_root, "clean-restore.zip");
        var srcService = CreateService(_sourcePaths, srcProjects, srcSettings, srcProviders, srcAccounts, srcBots, srcBotGroups, srcSandboxes, srcPlugins);
        var export = await srcService.ExportBackupAsync(backupPath, ct);
        Assert.True(export.Success);

        // Inspect before restoring into clean target.
        using var dstSettings = new JsonSettingsStore(_targetPaths, new MemorySecretStore());
        dstSettings.Load();
        var dstProjects = new JsonProjectStore(_targetPaths);
        var dstProviders = new JsonProviderStore(_targetPaths);
        var dstAccounts = new JsonAccountStore(_targetPaths);
        using var dstBots = new JsonBotStore(_targetPaths);
        using var dstBotGroups = new JsonBotGroupStore(_targetPaths);
        var dstPlugins = new JsonPluginStateStore(_targetPaths);
        var dstSandboxes = new JsonSandboxStore(_targetPaths);
        var dstService = CreateService(_targetPaths, dstProjects, dstSettings, dstProviders, dstAccounts, dstBots, dstBotGroups, dstSandboxes, dstPlugins);

        var inspection = await dstService.InspectBackupAsync(backupPath, ct);
        Assert.True(inspection.IsValid);
        Assert.True(inspection.ChecksumValid);
        Assert.Equal(1, inspection.SchemaVersion);
        Assert.Equal(2, inspection.Counts.Projects);
        Assert.Equal(1, inspection.Counts.ProjectGroups);
        Assert.Equal(1, inspection.Counts.Providers);
        Assert.Equal(1, inspection.Counts.Accounts);
        Assert.Equal(1, inspection.Counts.Bots);
        Assert.Equal(1, inspection.Counts.BotGroups);
        Assert.Equal(1, inspection.Counts.Plugins);
        Assert.Equal(1, inspection.Counts.Sandboxes);
        Assert.Equal(1, inspection.Counts.McpServers);

        Assert.Contains(inspection.MachineLocalPaths, p => p.Path == "/Users/bob/code/api");
        Assert.Contains(inspection.MachineLocalPaths, p => p.Path == "/Users/bob/ws");
        Assert.Contains(inspection.MachineLocalPaths, p => p.Path == "/Users/bob/.octopus/accounts/codex/acc1");
        Assert.Contains(inspection.DeviceIds, d => d.DeviceKey == "ssh:box-ssh");
        Assert.Contains(inspection.DeviceIds, d => d.DeviceKey == "remote:host-42");

        Assert.Contains(inspection.ReauthorizationItems, r => r.Category == "Provider" && r.Id == "prov1");
        Assert.Contains(inspection.ReauthorizationItems, r => r.Category == "Account" && r.Id == "codex:acc1");
        Assert.Contains(inspection.ReauthorizationItems, r => r.Category == "Host" && r.Id == "ssh:box-ssh");
        Assert.Contains(inspection.ReauthorizationItems, r => r.Category == "Host" && r.Id == "remote:host-42");
        Assert.Contains(inspection.ReauthorizationItems, r => r.Category == "Connector" && r.Id == "b1:c1");
        Assert.Contains(inspection.ReauthorizationItems, r => r.Category == "Sandbox" && r.Id == "sb-cmd");
        Assert.Contains(inspection.ReauthorizationItems, r => r.Category == "McpServer" && r.Id == "m1");

        // Restore into clean target directory.
        var restore = await dstService.RestoreBackupAsync(backupPath, BackupRestoreMode.Overwrite, ct);
        Assert.True(restore.Success, restore.Error);
        Assert.False(File.Exists(sentinelPath));

        // Verify restored data on fresh store instances reading from disk.
        var reloadedProjects = await new JsonProjectStore(_targetPaths).LoadAsync(ct);
        Assert.Equal(2, reloadedProjects.Projects.Count);
        Assert.Single(reloadedProjects.Groups);

        using var reloadedSettings = new JsonSettingsStore(_targetPaths, new MemorySecretStore());
        reloadedSettings.Load();
        Assert.Equal("dark", reloadedSettings.Current.Appearance.Theme);
        Assert.Single(reloadedSettings.Current.Agents.McpServers);
        Assert.Empty(reloadedSettings.Current.Agents.McpServers[0].Headers);

        var reloadedProviders = new JsonProviderStore(_targetPaths);
        Assert.Single(reloadedProviders.Current.Providers);
        Assert.Equal("OpenAI Custom", reloadedProviders.Current.Providers[0].Name);

        var reloadedBots = new JsonBotStore(_targetPaths);
        Assert.Single(reloadedBots.Current.Bots);
        Assert.False(reloadedBots.Current.Bots[0].Connectors[0].HasSecret);
        Assert.Empty(reloadedBots.Current.Bots[0].Chats);

        var reloadedSandboxes = new JsonSandboxStore(_targetPaths);
        Assert.Single(reloadedSandboxes.Current.Profiles);
        Assert.False(reloadedSandboxes.Current.Profiles[0].HasSecret);

        var reloadedPlugins = new JsonPluginStateStore(_targetPaths);
        reloadedPlugins.Load();
        Assert.True(reloadedPlugins.Current.Plugins["plugin.demo"].Enabled);
    }

    [Fact]
    public async Task Restore_merge_preserves_existing_and_adds_missing_while_overwrite_replaces_all()
    {
        var ct = TestContext.Current.CancellationToken;

        // Seed source backup with item-B.
        using var srcSettings = new JsonSettingsStore(_sourcePaths, new MemorySecretStore());
        srcSettings.Load();
        srcSettings.Update(s =>
        {
            s.Appearance.Theme = "dark";
            s.Agents.Profiles["codex"] = new AgentProfile { Model = "gpt-5" };
            s.Agents.McpServers.Add(new McpServerRecord { Id = "mcp-b", Name = "server-b", Transport = McpTransportKinds.Stdio, Command = "uvx" });
        });
        srcSettings.Flush();

        var srcProjects = new JsonProjectStore(_sourcePaths);
        await srcProjects.SaveAsync(new ProjectsDocument
        {
            Projects = [new Project { Id = "proj-b", Name = "BackupProj", Path = "/tmp/backup" }],
        }, ct);
        var srcProviders = new JsonProviderStore(_sourcePaths);
        srcProviders.Update(d => d.Providers.Add(new ModelProviderRecord { Id = "prov-b", Name = "BackupProvider" }));
        var srcAccounts = new JsonAccountStore(_sourcePaths);
        srcAccounts.Update(d => d.Accounts.Add(new AgentAccountRecord { Id = "acc-b", AgentId = "codex", Label = "BackupAcct" }));
        using var srcBots = new JsonBotStore(_sourcePaths);
        srcBots.Update(d => d.Bots.Add(new BotDefinition { Id = "bot-b", Name = "BackupBot", Slug = "shared-slug" }));
        srcBots.Flush();
        using var srcBotGroups = new JsonBotGroupStore(_sourcePaths);
        var srcPlugins = new JsonPluginStateStore(_sourcePaths);
        srcPlugins.Update(d => d.Plugins["plugin.b"] = new PluginRecord { Enabled = true });
        var srcSandboxes = new JsonSandboxStore(_sourcePaths);
        srcSandboxes.Update(d => d.Profiles.Add(new SandboxProfile { Id = "sb-b", Name = "BackupSandbox" }));

        var srcAgentsDir = Path.Combine(_sourcePaths.DataDirectory, "agents");
        Directory.CreateDirectory(srcAgentsDir);
        await File.WriteAllTextAsync(Path.Combine(srcAgentsDir, "agent-b.json"), """{"id":"agent-b","name":"Agent B"}""", ct);

        var backupPath = Path.Combine(_root, "merge-overwrite.zip");
        var srcService = CreateService(_sourcePaths, srcProjects, srcSettings, srcProviders, srcAccounts, srcBots, srcBotGroups, srcSandboxes, srcPlugins);
        Assert.True((await srcService.ExportBackupAsync(backupPath, ct)).Success);

        // Seed target with item-A.
        using var dstSettings = new JsonSettingsStore(_targetPaths, new MemorySecretStore());
        dstSettings.Load();
        dstSettings.Update(s =>
        {
            s.Appearance.Theme = "light";
            s.Agents.Profiles["claude"] = new AgentProfile { Model = "sonnet" };
            s.Agents.McpServers.Add(new McpServerRecord { Id = "mcp-a", Name = "server-a", Transport = McpTransportKinds.Stdio, Command = "npx" });
        });
        dstSettings.Flush();

        var dstProjects = new JsonProjectStore(_targetPaths);
        await dstProjects.SaveAsync(new ProjectsDocument
        {
            Projects = [new Project { Id = "proj-a", Name = "ExistingProj", Path = "/tmp/existing" }],
        }, ct);
        var dstProviders = new JsonProviderStore(_targetPaths);
        dstProviders.Update(d => d.Providers.Add(new ModelProviderRecord { Id = "prov-a", Name = "ExistingProvider" }));
        var dstAccounts = new JsonAccountStore(_targetPaths);
        dstAccounts.Update(d => d.Accounts.Add(new AgentAccountRecord { Id = "acc-a", AgentId = "claude", Label = "ExistingAcct" }));
        using var dstBots = new JsonBotStore(_targetPaths);
        dstBots.Update(d => d.Bots.Add(new BotDefinition { Id = "bot-a", Name = "ExistingBot", Slug = "shared-slug" }));
        dstBots.Flush();
        using var dstBotGroups = new JsonBotGroupStore(_targetPaths);
        var dstPlugins = new JsonPluginStateStore(_targetPaths);
        dstPlugins.Update(d => d.Plugins["plugin.a"] = new PluginRecord { Enabled = true });
        var dstSandboxes = new JsonSandboxStore(_targetPaths);
        dstSandboxes.Update(d => d.Profiles.Add(new SandboxProfile { Id = "sb-a", Name = "ExistingSandbox" }));

        var dstAgentsDir = Path.Combine(_targetPaths.DataDirectory, "agents");
        Directory.CreateDirectory(dstAgentsDir);
        await File.WriteAllTextAsync(Path.Combine(dstAgentsDir, "agent-a.json"), """{"id":"agent-a","name":"Agent A"}""", ct);

        var dstService = CreateService(_targetPaths, dstProjects, dstSettings, dstProviders, dstAccounts, dstBots, dstBotGroups, dstSandboxes, dstPlugins);

        // 1. Merge keeps A and adds B.
        var mergeResult = await dstService.RestoreBackupAsync(backupPath, BackupRestoreMode.Merge, ct);
        Assert.True(mergeResult.Success, mergeResult.Error);

        Assert.Equal("light", dstSettings.Current.Appearance.Theme);
        Assert.True(dstSettings.Current.Agents.Profiles.ContainsKey("claude"));
        Assert.True(dstSettings.Current.Agents.Profiles.ContainsKey("codex"));
        Assert.Equal(2, dstSettings.Current.Agents.McpServers.Count);
        Assert.Equal(2, (await dstProjects.LoadAsync(ct)).Projects.Count);
        Assert.Equal(2, dstProviders.Current.Providers.Count);
        Assert.Equal(2, dstAccounts.Current.Accounts.Count);
        Assert.Equal(2, dstBots.Current.Bots.Count);
        Assert.NotEqual(dstBots.Current.Bots[0].Slug, dstBots.Current.Bots[1].Slug);
        Assert.Equal(2, dstPlugins.Current.Plugins.Count);
        Assert.Equal(2, dstSandboxes.Current.Profiles.Count);
        Assert.True(File.Exists(Path.Combine(dstAgentsDir, "agent-a.json")));
        Assert.True(File.Exists(Path.Combine(dstAgentsDir, "agent-b.json")));

        // 2. Overwrite replaces everything with backup B only.
        var overwriteResult = await dstService.RestoreBackupAsync(backupPath, BackupRestoreMode.Overwrite, ct);
        Assert.True(overwriteResult.Success, overwriteResult.Error);

        Assert.Equal("dark", dstSettings.Current.Appearance.Theme);
        Assert.False(dstSettings.Current.Agents.Profiles.ContainsKey("claude"));
        Assert.True(dstSettings.Current.Agents.Profiles.ContainsKey("codex"));
        Assert.Single(dstSettings.Current.Agents.McpServers);
        Assert.Equal("mcp-b", dstSettings.Current.Agents.McpServers[0].Id);
        var overwrittenProjects = await dstProjects.LoadAsync(ct);
        Assert.Single(overwrittenProjects.Projects);
        Assert.Equal("proj-b", overwrittenProjects.Projects[0].Id);
        Assert.Single(dstProviders.Current.Providers);
        Assert.Equal("prov-b", dstProviders.Current.Providers[0].Id);
        Assert.Single(dstBots.Current.Bots);
        Assert.Equal("bot-b", dstBots.Current.Bots[0].Id);
        Assert.Single(dstPlugins.Current.Plugins);
        Assert.True(dstPlugins.Current.Plugins.ContainsKey("plugin.b"));
        Assert.Single(dstSandboxes.Current.Profiles);
        Assert.Equal("sb-b", dstSandboxes.Current.Profiles[0].Id);
        Assert.False(File.Exists(Path.Combine(dstAgentsDir, "agent-a.json")));
        Assert.True(File.Exists(Path.Combine(dstAgentsDir, "agent-b.json")));
    }

    [Fact]
    public async Task Corrupt_or_tampered_checksum_archives_are_rejected_without_mutating_existing_data()
    {
        var ct = TestContext.Current.CancellationToken;

        using var srcSettings = new JsonSettingsStore(_sourcePaths, new MemorySecretStore());
        srcSettings.Load();
        srcSettings.Update(s => s.Appearance.Theme = "dark");
        srcSettings.Flush();
        var srcProjects = new JsonProjectStore(_sourcePaths);
        await srcProjects.SaveAsync(new ProjectsDocument { Projects = [new Project { Id = "p-backup", Name = "Backup", Path = "/tmp/b" }] }, ct);

        var srcService = CreateService(
            _sourcePaths,
            srcProjects,
            srcSettings,
            new JsonProviderStore(_sourcePaths),
            new JsonAccountStore(_sourcePaths),
            new JsonBotStore(_sourcePaths),
            new JsonBotGroupStore(_sourcePaths),
            new JsonSandboxStore(_sourcePaths),
            new JsonPluginStateStore(_sourcePaths));

        var validZip = Path.Combine(_root, "valid.zip");
        Assert.True((await srcService.ExportBackupAsync(validZip, ct)).Success);

        // Seed existing target data that MUST remain completely untouched.
        using var dstSettings = new JsonSettingsStore(_targetPaths, new MemorySecretStore());
        dstSettings.Load();
        dstSettings.Update(s => s.Appearance.Theme = "light");
        dstSettings.Flush();
        var dstProjects = new JsonProjectStore(_targetPaths);
        await dstProjects.SaveAsync(new ProjectsDocument { Projects = [new Project { Id = "p-live", Name = "Live", Path = "/tmp/live" }] }, ct);
        var dstProviders = new JsonProviderStore(_targetPaths);
        dstProviders.Update(d => d.Providers.Add(new ModelProviderRecord { Id = "live-prov", Name = "LiveProv" }));
        var dstService = CreateService(
            _targetPaths,
            dstProjects,
            dstSettings,
            dstProviders,
            new JsonAccountStore(_targetPaths),
            new JsonBotStore(_targetPaths),
            new JsonBotGroupStore(_targetPaths),
            new JsonSandboxStore(_targetPaths),
            new JsonPluginStateStore(_targetPaths));

        var originalSettingsJson = await File.ReadAllTextAsync(Path.Combine(_targetPaths.DataDirectory, "settings.json"), ct);
        var originalProjectsJson = await File.ReadAllTextAsync(Path.Combine(_targetPaths.DataDirectory, "projects.json"), ct);

        // Tamper 1: mutate payload/settings.json inside ZIP without updating checksums.
        var tamperedPayloadZip = Path.Combine(_root, "tampered-payload.zip");
        File.Copy(validZip, tamperedPayloadZip, overwrite: true);
        using (var zip = ZipFile.Open(tamperedPayloadZip, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("payload/settings.json")!;
            string content;
            using (var r = new StreamReader(entry.Open(), Encoding.UTF8)) content = await r.ReadToEndAsync(ct);
            entry.Delete();
            var replacement = zip.CreateEntry("payload/settings.json");
            await using var w = new StreamWriter(replacement.Open(), Encoding.UTF8);
            await w.WriteAsync(content.Replace("\"dark\"", "\"tampered\"", StringComparison.Ordinal));
        }

        var inspect1 = await dstService.InspectBackupAsync(tamperedPayloadZip, ct);
        Assert.False(inspect1.IsValid);
        Assert.False(inspect1.ChecksumValid);
        Assert.Contains("Checksum mismatch", inspect1.ValidationError, StringComparison.OrdinalIgnoreCase);

        var restore1 = await dstService.RestoreBackupAsync(tamperedPayloadZip, BackupRestoreMode.Overwrite, ct);
        Assert.False(restore1.Success);

        // Tamper 2: modify manifest.json without updating manifest.sha256.
        var tamperedManifestZip = Path.Combine(_root, "tampered-manifest.zip");
        File.Copy(validZip, tamperedManifestZip, overwrite: true);
        using (var zip = ZipFile.Open(tamperedManifestZip, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            string content;
            using (var r = new StreamReader(entry.Open(), Encoding.UTF8)) content = await r.ReadToEndAsync(ct);
            entry.Delete();
            var replacement = zip.CreateEntry("manifest.json");
            await using var w = new StreamWriter(replacement.Open(), Encoding.UTF8);
            await w.WriteAsync(content.Replace("Octopus", "TamperedApp", StringComparison.Ordinal));
        }

        var inspect2 = await dstService.InspectBackupAsync(tamperedManifestZip, ct);
        Assert.False(inspect2.IsValid);
        Assert.False(inspect2.ChecksumValid);

        var restore2 = await dstService.RestoreBackupAsync(tamperedManifestZip, BackupRestoreMode.Merge, ct);
        Assert.False(restore2.Success);

        // Tamper 3: completely corrupt non-ZIP file.
        var corruptZip = Path.Combine(_root, "corrupt.zip");
        await File.WriteAllTextAsync(corruptZip, "not-a-zip-archive", ct);
        var restore3 = await dstService.RestoreBackupAsync(corruptZip, BackupRestoreMode.Overwrite, ct);
        Assert.False(restore3.Success);

        // Verify live stores and on-disk files are 100% untouched.
        Assert.Equal("light", dstSettings.Current.Appearance.Theme);
        var liveProjects = await dstProjects.LoadAsync(ct);
        Assert.Single(liveProjects.Projects);
        Assert.Equal("p-live", liveProjects.Projects[0].Id);
        Assert.Single(dstProviders.Current.Providers);
        Assert.Equal("live-prov", dstProviders.Current.Providers[0].Id);
        Assert.Equal(originalSettingsJson, await File.ReadAllTextAsync(Path.Combine(_targetPaths.DataDirectory, "settings.json"), ct));
        Assert.Equal(originalProjectsJson, await File.ReadAllTextAsync(Path.Combine(_targetPaths.DataDirectory, "projects.json"), ct));
    }

    [Fact]
    public async Task Cancelling_restore_at_the_project_write_preserves_the_original_configuration()
    {
        var ct = TestContext.Current.CancellationToken;
        using var settings = new JsonSettingsStore(_targetPaths, new MemorySecretStore());
        var projects = new JsonProjectStore(_targetPaths);
        var service = CreateRestoreService(settings, projects);
        settings.Update(s => s.Appearance.Theme = "dark");
        var backupPath = Path.Combine(_root, "before-changes.zip");
        var export = await service.ExportBackupAsync(backupPath, ct);
        Assert.True(export.Success, export.Error);

        settings.Update(s => s.Appearance.Theme = "light");
        settings.Flush();
        await projects.SaveAsync(new ProjectsDocument { Projects = [new Project { Id = "local", Name = "Local" }] }, ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        settings.Changed += (_, _) => cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RestoreBackupAsync(backupPath, BackupRestoreMode.Overwrite, cancel.Token));

        Assert.Equal("light", settings.Current.Appearance.Theme);
        using var reloaded = new JsonSettingsStore(_targetPaths, new MemorySecretStore());
        reloaded.Load();
        Assert.Equal("light", reloaded.Current.Appearance.Theme);
        Assert.Equal("local", Assert.Single((await projects.LoadAsync(ct)).Projects).Id);
    }

    [Fact]
    public async Task Incomplete_v1_backup_is_rejected_during_inspection_and_restore()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = new InMemorySettingsStore();
        var projects = new JsonProjectStore(_targetPaths);
        var service = CreateRestoreService(settings, projects);
        var archivePath = Path.Combine(_root, "partial.zip");
        var export = await service.ExportBackupAsync(archivePath, ct);
        Assert.True(export.Success, export.Error);
        var manifest = Assert.IsType<BackupManifest>(export.Manifest);
        const string missingSection = "payload/projects.json";
        Assert.True(manifest.Entries.Remove(missingSection));
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, OctopusJsonContext.FileTypeInfo<BackupManifest>());
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Update))
        {
            archive.GetEntry(missingSection)!.Delete();
            ReplaceEntry("manifest.json", manifestBytes);
            ReplaceEntry("manifest.sha256", Encoding.UTF8.GetBytes(Convert.ToHexStringLower(SHA256.HashData(manifestBytes))));

            void ReplaceEntry(string name, byte[] bytes)
            {
                archive.GetEntry(name)!.Delete();
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }

        await projects.SaveAsync(new ProjectsDocument { Projects = [new Project { Id = "local", Name = "Local" }] }, ct);
        settings.Update(s => s.Appearance.Theme = "light");
        var inspection = await service.InspectBackupAsync(archivePath, ct);
        var result = await service.RestoreBackupAsync(archivePath, BackupRestoreMode.Overwrite, ct);

        Assert.Equal("local", Assert.Single((await projects.LoadAsync(ct)).Projects).Id);
        Assert.Equal("light", settings.Current.Appearance.Theme);
        Assert.False(inspection.IsValid);
        Assert.Contains(missingSection, inspection.ValidationError, StringComparison.Ordinal);
        Assert.False(result.Success);
    }

    [Fact]
    public async Task Selective_export_and_restore_respects_BackupSectionFilter_and_excludes_secrets()
    {
        var ct = TestContext.Current.CancellationToken;
        var sourceSecrets = new MemorySecretStore();
        await sourceSecrets.SetAsync("Octopus/providers", "provider:p1", "sk-secret-key-must-never-export", ct);

        using var sourceSettings = new JsonSettingsStore(_sourcePaths, sourceSecrets);
        sourceSettings.Load();
        sourceSettings.Update(s =>
        {
            s.Agents.DefaultAgentId = "claude";
            s.Agents.DefaultSurface = AgentSurface.Terminal;
            s.Agents.DefaultPermission = PermissionModes.AcceptEdits;
            s.Agents.Collab.Enabled = true;
            s.Agents.Profiles["claude"] = new AgentProfile
            {
                Model = "sonnet",
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ANTHROPIC_API_KEY"] = "sk-ant-should-be-stripped",
                    ["SAFE_FLAG"] = "1",
                },
            };
        });
        sourceSettings.Flush();

        var sourceProjects = new JsonProjectStore(_sourcePaths);
        await sourceProjects.SaveAsync(new ProjectsDocument
        {
            Projects = [new Project { Id = "src-proj", Name = "SourceProj", Path = "/Users/alice/src" }],
        }, ct);

        var sourceProviders = new JsonProviderStore(_sourcePaths);
        sourceProviders.Update(d => d.Providers.Add(new ModelProviderRecord
        {
            Id = "p1",
            Name = "Custom Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.example.test",
            Headers = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Authorization"] = "Bearer sk-header-secret",
                ["X-Custom"] = "ok",
            },
            Models = [new ManagedModelSpec { Id = "claude-4" }],
        }));

        var sourceAccounts = new JsonAccountStore(_sourcePaths);
        sourceAccounts.Update(d => d.Accounts.Add(new AgentAccountRecord { Id = "acc-1", AgentId = "claude", Label = "Work" }));

        using var sourceBots = new JsonBotStore(_sourcePaths);
        sourceBots.Update(d => d.Bots.Add(new BotDefinition { Id = "bot-1", Name = "SourceBot", Slug = "sourcebot" }));
        sourceBots.Flush();

        var sourceService = CreateService(
            _sourcePaths,
            sourceProjects,
            sourceSettings,
            sourceProviders,
            sourceAccounts,
            sourceBots,
            new InMemoryBotGroupStore(),
            new InMemorySandboxStore(),
            new JsonPluginStateStore(_sourcePaths));

        var archivePath = Path.Combine(_root, "portable.zip");
        var exported = await sourceService.ExportBackupAsync(archivePath, BackupSectionFilter.PortableDefaults, ct);
        Assert.True(exported.Success, exported.Error);
        Assert.NotNull(exported.Manifest);
        Assert.False(exported.Manifest!.IncludesSecrets);
        Assert.Equal(1, exported.Manifest.Counts.Providers);
        Assert.Equal(0, exported.Manifest.Counts.Projects);
        Assert.Equal(0, exported.Manifest.Counts.Accounts);
        Assert.Equal(0, exported.Manifest.Counts.Bots);

        // Verify zero secret strings appear anywhere inside the archive bytes.
        using (var zip = ZipFile.OpenRead(archivePath))
        {
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                var content = await reader.ReadToEndAsync(ct);
                Assert.DoesNotContain("sk-secret-key-must-never-export", content, StringComparison.Ordinal);
                Assert.DoesNotContain("sk-ant-should-be-stripped", content, StringComparison.Ordinal);
                Assert.DoesNotContain("sk-header-secret", content, StringComparison.Ordinal);
            }
        }

        // Prepare target with existing projects, accounts, bots that MUST remain untouched when restoring PortableDefaults in Overwrite mode.
        using var targetSettings = new JsonSettingsStore(_targetPaths);
        targetSettings.Load();
        var targetProjects = new JsonProjectStore(_targetPaths);
        await targetProjects.SaveAsync(new ProjectsDocument
        {
            Projects = [new Project { Id = "host-proj", Name = "CloudWorkspace", Path = "/home/octo/workspace" }],
        }, ct);
        var targetProviders = new JsonProviderStore(_targetPaths);
        var targetAccounts = new JsonAccountStore(_targetPaths);
        targetAccounts.Update(d => d.Accounts.Add(new AgentAccountRecord { Id = "host-acc", AgentId = "codex", Label = "HostAcc" }));
        using var targetBots = new JsonBotStore(_targetPaths);
        targetBots.Update(d => d.Bots.Add(new BotDefinition { Id = "host-bot", Name = "HostBot", Slug = "hostbot" }));
        targetBots.Flush();

        var targetService = CreateService(
            _targetPaths,
            targetProjects,
            targetSettings,
            targetProviders,
            targetAccounts,
            targetBots,
            new InMemoryBotGroupStore(),
            new InMemorySandboxStore(),
            new JsonPluginStateStore(_targetPaths));

        var restored = await targetService.RestoreBackupAsync(
            archivePath,
            new BackupRestoreOptions(BackupRestoreMode.Overwrite, BackupSectionFilter.PortableDefaults, PreserveHostIdentity: true),
            ct);
        Assert.True(restored.Success, restored.Error);

        // Portable sections applied:
        Assert.Equal("claude", targetSettings.Current.Agents.DefaultAgentId);
        Assert.Equal(AgentSurface.Terminal, targetSettings.Current.Agents.DefaultSurface);
        Assert.Equal(PermissionModes.AcceptEdits, targetSettings.Current.Agents.DefaultPermission);
        Assert.Single(targetProviders.Current.Providers, p => p.Id == "p1");
        Assert.DoesNotContain("Authorization", targetProviders.Current.Providers[0].Headers.Keys);
        Assert.Equal("ok", targetProviders.Current.Providers[0].Headers["X-Custom"]);

        // Excluded sections untouched despite Overwrite mode:
        Assert.Equal("host-proj", Assert.Single((await targetProjects.LoadAsync(ct)).Projects).Id);
        Assert.Equal("host-acc", Assert.Single(targetAccounts.Current.Accounts).Id);
        Assert.Equal("host-bot", Assert.Single(targetBots.Current.Bots).Id);
    }

    [Fact]
    public async Task Restore_with_PreserveHostIdentity_never_overwrites_remote_identity_workspace_root_or_shell_in_Overwrite_mode()
    {
        var ct = TestContext.Current.CancellationToken;
        using var sourceSettings = new JsonSettingsStore(_sourcePaths);
        sourceSettings.Load();
        sourceSettings.Update(s =>
        {
            s.Remote.DeviceName = "MacBook-Pro";
            s.Remote.LanEnabled = false;
            s.Remote.LanPort = 49999;
            s.Remote.RelayHostEnabled = false;
            s.Remote.PasswordAccessEnabled = false;
            s.Workspaces.RootDirectory = "/Users/token/workspaces";
            s.Terminal.Shell = "/bin/zsh";
            s.Agents.DefaultAgentId = "codex";
            s.Agents.UseSystemProxy = true;
            s.Agents.Collab.Enabled = true;
        });
        sourceSettings.Flush();

        var sourceService = new ConfigBackupService(
            _sourcePaths,
            new JsonProjectStore(_sourcePaths),
            sourceSettings,
            new JsonProviderStore(_sourcePaths));
        var archivePath = Path.Combine(_root, "identity-test.zip");
        var exported = await sourceService.ExportBackupAsync(archivePath, BackupSectionFilter.PortableDefaults, ct);
        Assert.True(exported.Success, exported.Error);

        // Target is a headless cloud/Linux host with its own identity, LAN/relay config, workspace root, and bash shell.
        using var targetSettings = new JsonSettingsStore(_targetPaths);
        targetSettings.Load();
        targetSettings.Update(s =>
        {
            s.Remote.DeviceName = "Octopus-Cloud-01";
            s.Remote.LanEnabled = true;
            s.Remote.LanPort = 48231;
            s.Remote.RelayHostEnabled = true;
            s.Remote.PasswordAccessEnabled = true;
            s.Workspaces.RootDirectory = "/home/octo/worktrees";
            s.Terminal.Shell = "/bin/bash";
            s.Agents.DefaultAgentId = "claude";
            s.Agents.UseSystemProxy = false;
        });
        targetSettings.Flush();

        // Also verifies ConfigBackupService works cleanly when optional Desktop-only stores are null (as in Octopus.Cli).
        var targetService = new ConfigBackupService(
            _targetPaths,
            new JsonProjectStore(_targetPaths),
            targetSettings,
            new JsonProviderStore(_targetPaths));

        var restored = await targetService.RestoreBackupAsync(
            archivePath,
            new BackupRestoreOptions(BackupRestoreMode.Overwrite, BackupSectionFilter.PortableDefaults, PreserveHostIdentity: true),
            ct);
        Assert.True(restored.Success, restored.Error);

        // Host identity fields are strictly preserved:
        Assert.Equal("Octopus-Cloud-01", targetSettings.Current.Remote.DeviceName);
        Assert.True(targetSettings.Current.Remote.LanEnabled);
        Assert.Equal(48231, targetSettings.Current.Remote.LanPort);
        Assert.True(targetSettings.Current.Remote.RelayHostEnabled);
        Assert.True(targetSettings.Current.Remote.PasswordAccessEnabled);
        Assert.Equal("/home/octo/worktrees", targetSettings.Current.Workspaces.RootDirectory);
        Assert.Equal("/bin/bash", targetSettings.Current.Terminal.Shell);

        // Portable settings were applied:
        Assert.Equal("codex", targetSettings.Current.Agents.DefaultAgentId);
        Assert.True(targetSettings.Current.Agents.UseSystemProxy);
        Assert.True(targetSettings.Current.Agents.Collab.Enabled);
    }

    private ConfigBackupService CreateRestoreService(ISettingsStore settings, IProjectStore projects) =>
        new(_targetPaths, projects, settings, new InMemoryProviderStore(), new InMemoryAccountStore(),
            new InMemoryBotStore(), new InMemoryBotGroupStore(), new InMemorySandboxStore());

    private static ConfigBackupService CreateService(
        IAppPaths paths,
        IProjectStore projects,
        ISettingsStore settings,
        IProviderStore providers,
        IAccountStore accounts,
        IBotStore bots,
        IBotGroupStore botGroups,
        ISandboxStore sandboxes,
        IPluginStateStore plugins) =>
        new(paths, projects, settings, providers, accounts, bots, botGroups, sandboxes, plugins);

    private sealed class TestAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string ProjectsFile => Path.Combine(DataDirectory, "projects.json");
        public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    }
}
