using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Mcp;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Settings.General;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using Xunit;

namespace Octopus.App.Tests.Projects;

public sealed class TeamConfigIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-team-app-test-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private sealed class TestPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string LogDirectory => Path.Combine(root, "logs");
    }

    private sealed class StubAutoStartService : IAutoStartService
    {
        public bool IsSupported => false;
        public bool IsEnabled() => false;
        public bool SetEnabled(bool enabled) => true;
    }

    private sealed class StubItemOpener : IItemOpener
    {
        public ProjectRunConfiguration? LastOpenedRunConfig { get; private set; }
        public IReadOnlyDictionary<string, string>? LastResolvedEnv { get; private set; }

        public ProjectItem? OpenTerminal(string? workspaceId = null, string? workingDirectory = null) => null;
        public ProjectItem? OpenRunConfiguration(ProjectRunConfiguration configuration, string? workspaceId = null, IReadOnlyDictionary<string, string>? resolvedEnvironment = null)
        {
            LastOpenedRunConfig = configuration;
            LastResolvedEnv = resolvedEnvironment;
            return new ProjectItem { Kind = ProjectItemKind.Terminal, Title = configuration.Name, RunCommand = configuration.Command };
        }
        public ProjectItem? OpenAgent(string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null) => null;
        public ProjectItem? OpenFile(string path) => null;
        public ProjectItem? OpenFile(string path, int? line, int? column = null) => null;
        public ProjectItem? OpenView(string viewId, string title, PluginViewState? state = null) => null;
        public Task<ProjectItem?> OpenRemoteFileAsync(string remotePath) => Task.FromResult<ProjectItem?>(null);
        public Task<ProjectItem?> PickAndOpenFileAsync(string? workspaceId = null) => Task.FromResult<ProjectItem?>(null);
        public Task<Project?> PickAndAddProjectAsync() => Task.FromResult<Project?>(null);
        public Task<ProjectRelocateResult?> PickAndRelocateProjectAsync(string projectId) => Task.FromResult<ProjectRelocateResult?>(null);
        public ProjectItem? OpenDefaultAgent(string? workspaceId = null, AgentLaunchOptions? launch = null) => null;
    }

    [Fact]
    public void McpConfigInjector_ResolveForAgent_enforces_LocalProjectUser_over_Team_over_GlobalUser_regardless_of_input_order()
    {
        var projectPath = Path.Combine(_root, "repo");
        Directory.CreateDirectory(projectPath);

        // Intentionally pass Global first, then Team, then Local Project Override last to verify deterministic ordering.
        var servers = new List<McpServerRecord>
        {
            new()
            {
                Id = "global-docs",
                Name = "docs",
                Scope = McpScopes.Global,
                Transport = McpTransportKinds.Http,
                Url = "https://global.example/docs",
            },
            new()
            {
                Id = "global-shared",
                Name = "shared",
                Scope = McpScopes.Global,
                Transport = McpTransportKinds.Http,
                Url = "https://global.example/shared",
            },
            new()
            {
                Id = "team:docs",
                Name = "docs",
                Scope = McpScopes.Project,
                ProjectPath = projectPath,
                Transport = McpTransportKinds.Http,
                Url = "https://team.example/docs",
                Origin = ConfigOrigins.Team,
            },
            new()
            {
                Id = "team:shared",
                Name = "shared",
                Scope = McpScopes.Project,
                ProjectPath = projectPath,
                Transport = McpTransportKinds.Http,
                Url = "https://team.example/shared",
                Origin = ConfigOrigins.Team,
            },
            new()
            {
                Id = "local-docs",
                Name = "docs",
                Scope = McpScopes.Project,
                ProjectPath = projectPath,
                Transport = McpTransportKinds.Http,
                Url = "https://local.example/docs",
            },
        };

        var resolved = new McpConfigInjector().ResolveForAgent(servers, "claude", projectPath);
        Assert.Equal(2, resolved.Count);
        var docs = Assert.Single(resolved, s => s.Name == "docs");
        Assert.Equal("https://local.example/docs", docs.Url);
        var shared = Assert.Single(resolved, s => s.Name == "shared");
        Assert.Equal("https://team.example/shared", shared.Url);
    }

    [AvaloniaFact]
    public void ItemLaunchService_applies_team_agent_defaults_before_trust_and_gates_team_mcp_on_workspace_trust()
    {
        var projectDir = Path.Combine(_root, "repo-launch");
        Directory.CreateDirectory(Path.Combine(projectDir, ".octopus"));
        File.WriteAllText(Path.Combine(projectDir, ".octopus", "team.json"), """
        {
          "schemaVersion": 1,
          "defaultAgentId": "claude",
          "agentDefaults": {
            "claude": { "model": "claude-opus-team", "permission": "plan" }
          },
          "mcpServers": [
            { "name": "team-docs", "transport": "stdio", "command": "npx", "args": ["-y", "team-docs-mcp"] }
          ]
        }
        """);

        var appPaths = new TestPaths(Path.Combine(_root, "app"));
        var settings = new InMemorySettingsStore();
        var secrets = new MemorySecretStore();
        var teamConfig = new TeamConfigService(settings, secrets);
        var catalog = new AgentCatalog(appPaths);
        var scanner = new InMemoryScanner();
        var compiler = AppHost.Get<IAgentCommandCompiler>();
        var planner = AppHost.Get<ITerminalLaunchPlanner>();
        var projectStore = new InMemoryProjectStore();
        var projectService = new ProjectService(projectStore, new PathComparer(false), settings, secrets);
        var project = projectService.AddProject(projectDir, "RepoLaunch");

        var launchService = new ItemLaunchService(
            settings,
            catalog,
            scanner,
            compiler,
            planner,
            projectService,
            mcpInjector: new McpConfigInjector(),
            appPaths: appPaths,
            teamConfig: teamConfig);

        var item = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Claude" };

        // Before Workspace Trust: team agent defaults apply, but team MCP is NOT injected.
        var untrustedSpec = launchService.Plan(project, item, allowResume: false);
        var untrustedCmdLine = string.Join(' ', untrustedSpec.Arguments);
        Assert.Contains("claude-opus-team", untrustedCmdLine);
        Assert.DoesNotContain("--mcp-config", untrustedCmdLine);

        // After Workspace Trust: team MCP IS injected into Claude CLI args.
        var loaded = teamConfig.Load(project);
        Assert.True(loaded.RequiresTrust);
        teamConfig.ApproveTrust(project, loaded.ExecutableHash!);

        var trustedSpec = launchService.Plan(project, item, allowResume: false);
        var trustedCmdLine = string.Join(' ', trustedSpec.Arguments);
        Assert.Contains("--mcp-config", trustedCmdLine);
    }

    [Fact]
    public async Task RunConfigurationService_gates_team_run_configs_on_trust_and_resolves_local_secrets()
    {
        var ct = TestContext.Current.CancellationToken;
        var projectDir = Path.Combine(_root, "repo-rc");
        Directory.CreateDirectory(Path.Combine(projectDir, ".octopus"));
        File.WriteAllText(Path.Combine(projectDir, ".octopus", "team.json"), """
        {
          "schemaVersion": 1,
          "runConfigurations": [
            {
              "id": "team-dev",
              "name": "Team Dev",
              "command": "npm run dev",
              "env": { "PORT": "4000" },
              "secretEnvKeys": ["API_SECRET"]
            }
          ]
        }
        """);

        var settings = new InMemorySettingsStore();
        var secrets = new MemorySecretStore();
        var teamConfig = new TeamConfigService(settings, secrets);
        var projectService = new ProjectService(new InMemoryProjectStore(), new PathComparer(false), settings, secrets);
        var project = projectService.AddProject(projectDir, "RepoRc");
        var opener = new StubItemOpener();
        var rcService = new RunConfigurationService(projectService, opener, secrets, teamConfig);

        // Before trust: team run config is not listed and direct launch is rejected.
        Assert.Empty(rcService.GetEffectiveConfigurations(project));
        var loaded = teamConfig.Load(project);
        var teamRc = Assert.Single(loaded.AllRunConfigurations);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rcService.LaunchAsync(project, teamRc, cancellationToken: ct));

        // Approve trust + store teammate's local secret in ISecretStore -> lists and launches cleanly.
        teamConfig.ApproveTrust(project, loaded.ExecutableHash!);
        await secrets.SetAsync(RunConfigSecrets.SecretServiceName, RunConfigSecrets.SecretName(project.Id, teamRc.Id, "API_SECRET"), "local-teammate-secret", ct);

        var effective = rcService.GetEffectiveConfigurations(project);
        var visible = Assert.Single(effective);
        Assert.True(visible.IsTeamSourced);

        var launched = await rcService.LaunchAsync(project, visible, cancellationToken: ct);
        Assert.NotNull(launched);
        Assert.Equal("Team Dev", opener.LastOpenedRunConfig?.Name);
        Assert.Equal("4000", opener.LastResolvedEnv?["PORT"]);
        Assert.Equal("local-teammate-secret", opener.LastResolvedEnv?["API_SECRET"]);
    }

    [Fact]
    public async Task GeneralSettingsViewModel_previews_and_confirms_team_config_export()
    {
        var projectDir = Path.Combine(_root, "repo-export-ui");
        Directory.CreateDirectory(projectDir);

        var settings = new InMemorySettingsStore();
        settings.Update(s => s.Agents.DefaultAgentId = "codex");
        var secrets = new MemorySecretStore();
        var teamConfig = new TeamConfigService(settings, secrets);
        var projectService = new ProjectService(new InMemoryProjectStore(), new PathComparer(false), settings, secrets);
        var project = projectService.AddProject(projectDir, "ExportUiRepo");
        project.RunConfigurations.Add(new ProjectRunConfiguration
        {
            Id = "rc-build",
            Name = "Build",
            Command = "dotnet build",
            Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["SECRET_TOKEN"] = "ghp_1234567890abcdef1234" },
        });

        var vm = new GeneralSettingsViewModel(
            settings,
            new StubAutoStartService(),
            teamConfig: teamConfig,
            projects: projectService);

        Assert.True(vm.CanExportTeamConfig);
        await vm.PreviewTeamConfigExportAsync();
        Assert.True(vm.HasPendingTeamExport);
        Assert.True(vm.HasPendingTeamExportWarnings);
        Assert.DoesNotContain("ghp_1234567890abcdef1234", vm.PendingTeamExportJson);

        await vm.ConfirmTeamConfigExportAsync();
        Assert.False(vm.HasPendingTeamExport);
        Assert.True(File.Exists(Path.Combine(projectDir, ".octopus", "team.json")));
    }

    [AvaloniaFact]
    public void ShellViewModel_shows_workspace_trust_banner_and_handles_dismiss_invalidation_and_trust()
    {
        var projectDir = Path.Combine(_root, "repo-shell-trust");
        Directory.CreateDirectory(Path.Combine(projectDir, ".octopus"));
        var teamJsonPath = Path.Combine(projectDir, ".octopus", "team.json");
        File.WriteAllText(teamJsonPath, """
        {
          "schemaVersion": 1,
          "mcpServers": [
            { "name": "docs", "transport": "stdio", "command": "npx", "args": ["-y", "docs-mcp"] }
          ],
          "runConfigurations": [
            { "id": "test", "name": "Tests", "command": "dotnet test" }
          ]
        }
        """);

        var projects = AppHost.Get<IProjectService>();
        var teamConfig = AppHost.Get<ITeamConfigService>();
        var shell = AppHost.Get<ShellViewModel>();

        var added = projects.AddProject(projectDir, "ShellTrustRepo");
        Dispatcher.UIThread.RunJobs();

        try
        {
            Assert.True(shell.ShowTeamConfigBanner);
            Assert.True(shell.ShowTeamConfigTrustAction);
            Assert.Contains("1", shell.TeamConfigBannerText);

            // Dismiss hides banner for this hash
            shell.DismissTeamConfigBannerCommand.Execute(null);
            Assert.False(shell.ShowTeamConfigBanner);

            // Changing the executable command invalidates the dismissed hash -> banner reappears
            File.WriteAllText(teamJsonPath, """
            {
              "schemaVersion": 1,
              "mcpServers": [
                { "name": "docs", "transport": "stdio", "command": "npx", "args": ["-y", "docs-mcp-v2"] }
              ],
              "runConfigurations": [
                { "id": "test", "name": "Tests", "command": "dotnet test" }
              ]
            }
            """);
            shell.RefreshTeamConfigBanner();
            Assert.True(shell.ShowTeamConfigBanner);
            Assert.True(shell.ShowTeamConfigTrustAction);

            // Trust & Enable approves the hash and clears the banner
            shell.TrustTeamConfigCommand.Execute(null);
            Assert.False(shell.ShowTeamConfigBanner);
            Assert.True(teamConfig.Load(added).IsTrusted);
        }
        finally
        {
            teamConfig.RevokeTrust(added);
            projects.RemoveProject(added.Id);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class InMemoryScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new()
        {
            Installations = [new AgentInstallation { AgentId = "claude", Path = "/usr/bin/claude", Version = "1.0.0" }],
        };
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public AgentInstallation? Find(string agentId) =>
            Current.Installations.FirstOrDefault(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
    }
}
