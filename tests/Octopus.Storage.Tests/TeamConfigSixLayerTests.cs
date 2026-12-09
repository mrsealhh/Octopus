using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class TeamConfigSixLayerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-team-6layer-" + Guid.NewGuid().ToString("N"));

    public TeamConfigSixLayerTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void SixLayerPrecedence_CloudConfig_RepoTeamJson_LocalOverride_AndEnforcedPolicyCeiling()
    {
        var settings = new InMemorySettingsStore();
        settings.Update(s =>
        {
            // Layer 2: Global User defaults
            s.Agents.DefaultAgentId = "global-agent";
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.Profiles["claude"] = new AgentProfile { Model = "global-model", Effort = "low", Permission = PermissionModes.Default };
            s.Agents.McpServers.Add(new McpServerRecord { Name = "blocked-mcp", Scope = McpScopes.Project, ProjectPath = _root, Command = "npx", Enabled = true });
            s.Agents.McpServers.Add(new McpServerRecord { Name = "allowed-local-mcp", Scope = McpScopes.Project, ProjectPath = _root, Command = "npx", Enabled = true });
        });

        // Layer 4: .octopus/team.json in repository
        Directory.CreateDirectory(Path.Combine(_root, ".octopus"));
        File.WriteAllText(
            Path.Combine(_root, ".octopus", "team.json"),
            """
            {
              "schemaVersion": 1,
              "defaultAgentId": "repo-agent",
              "agentDefaults": {
                "claude": { "model": "repo-model", "effort": "medium", "permission": "acceptEdits" }
              }
            }
            """);

        var service = new TeamConfigService(settings);
        var project = new Project { Id = "p1", Name = "TeamApp", Path = _root, TeamId = "tm_acme" };

        // Layer 3 (Team Cloud Config) + Layer 6 (Team Enforced Policy)
        service.SetTeamCloudConfig(new TeamCloudConfigSnapshot(
            TeamId: "tm_acme",
            Version: 3,
            CloudConfig: new TeamConfigDocument
            {
                DefaultAgentId = "cloud-agent",
                AgentDefaults = new Dictionary<string, TeamAgentDefaults>(StringComparer.OrdinalIgnoreCase)
                {
                    ["claude"] = new TeamAgentDefaults { Model = "cloud-model", Effort = "high", Fast = true },
                    ["codex"] = new TeamAgentDefaults { Model = "gpt-5.3-codex", Effort = "high" },
                },
            },
            EnforcedPolicy: new TeamEnforcedPolicy
            {
                MaxPermissionMode = PermissionModes.AcceptEdits,
                BlockedModels = ["forbidden-frontier"],
                BlockedMcpNames = ["blocked-mcp"],
            }));

        // Default agent: Layer 4 (.octopus/team.json) > Layer 3 (Cloud) > Layer 2 (Global)
        Assert.Equal("repo-agent", service.ResolveEffectiveDefaultAgentId(project));
        // Local override (Layer 5) still overrides Layer 4
        Assert.Equal("local-agent", service.ResolveEffectiveDefaultAgentId(project, localOverride: "local-agent"));

        // For codex (absent in Layer 4): Layer 3 (Cloud) overrides Layer 2 (Global)
        var codexDefaults = service.ResolveEffectiveAgentDefaults(project, "codex");
        Assert.Equal("gpt-5.3-codex", codexDefaults.Model);
        Assert.Equal("high", codexDefaults.Effort);

        // For claude: Layer 4 (repo-model) beats Layer 3 (cloud-model), while Fast=true falls through from Layer 3
        var claudeDefaults = service.ResolveEffectiveAgentDefaults(project, "claude");
        Assert.Equal("repo-model", claudeDefaults.Model);
        Assert.Equal("medium", claudeDefaults.Effort);
        Assert.True(claudeDefaults.Fast);

        // Layer 6 (Enforced Policy) clamps Layer 5 local Full permission down to AcceptEdits AND strips blocked model!
        var clamped = service.ResolveEffectiveAgentDefaults(
            project,
            "claude",
            localOverride: new AgentLaunchOptions { Model = "forbidden-frontier", Permission = PermissionModes.Full });
        Assert.Equal(PermissionModes.AcceptEdits, clamped.Permission);
        Assert.Null(clamped.Model);

        // Layer 6 (Enforced Policy) removes BlockedMcpNames even if configured locally in Layer 5!
        var mcps = service.ResolveEffectiveMcpServers(project);
        Assert.DoesNotContain(mcps, m => m.Name == "blocked-mcp");
        Assert.Contains(mcps, m => m.Name == "allowed-local-mcp");
    }

    [Fact]
    public void AllowedModels_ClampsNullOrDefaultModel_ToFirstAllowedModel()
    {
        var settings = new InMemorySettingsStore();
        var service = new TeamConfigService(settings);
        var project = new Project { Id = "p2", Name = "StrictTeamApp", Path = _root, TeamId = "tm_strict" };

        service.SetTeamCloudConfig(new TeamCloudConfigSnapshot(
            TeamId: "tm_strict",
            Version: 1,
            CloudConfig: null,
            EnforcedPolicy: new TeamEnforcedPolicy
            {
                AllowedModels = ["claude-sonnet-4-6", "claude-haiku-4-5"],
            }));

        // When no model is specified in any layer (null/empty), AllowedModels MUST clamp to the first allowed model.
        var resolvedNull = service.ResolveEffectiveAgentDefaults(project, "claude");
        Assert.Equal("claude-sonnet-4-6", resolvedNull.Model);

        // When an explicit unlisted model is requested, AllowedModels clamps to the first allowed model.
        var resolvedUnlisted = service.ResolveEffectiveAgentDefaults(
            project,
            "claude",
            localOverride: new AgentLaunchOptions { Model = "gpt-unlisted" });
        Assert.Equal("claude-sonnet-4-6", resolvedUnlisted.Model);

        // When an allowed model is requested, it is preserved.
        var resolvedAllowed = service.ResolveEffectiveAgentDefaults(
            project,
            "claude",
            localOverride: new AgentLaunchOptions { Model = "claude-haiku-4-5" });
        Assert.Equal("claude-haiku-4-5", resolvedAllowed.Model);
    }
}
