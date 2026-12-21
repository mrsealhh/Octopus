using System.Text.Json;
using Microsoft.Data.Sqlite;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Cli.Commands;
using Octopus.Core.Agents;
using Octopus.Core.Import;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Runtime.Import;
using Octopus.Storage;
using Xunit;

namespace Octopus.Cli.Tests;

public sealed class ExternalImportTests : IDisposable
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempRoot;
    private readonly PathComparer _pathComparer = new(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
    private readonly FixedTimeProvider _clock = new(FixedNow);

    public ExternalImportTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"octopus-ext-import-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore transient file locks on temp cleanup.
        }
    }

    [Fact]
    public async Task OrcaImport_ScansPartsOverDocuments_Filters14DaySessions_ImportsBotsAndIsIdempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        var orcaRoot = CreateSubdir("orca");
        var orcaBotsRoot = CreateSubdir(".orca", "bots");
        var groupParent = CreateSubdir("code");
        var repoPath = CreateSubdir("code", "my-repo");
        var missingRepoPath = Path.Combine(_tempRoot, "code", "deleted-repo");
        var folderPath = CreateSubdir("notes");
        var worktreeFromParts = CreateSubdir("wt", "feat-login");
        var staleWorktreeFromLegacyDoc = CreateSubdir("wt", "stale-only-in-legacy");

        // Repository orca.yaml script.
        await File.WriteAllTextAsync(
            Path.Combine(repoPath, "orca.yaml"),
            """
            scripts:
              dev: npm run dev
            """,
            ct);

        // Orca bot home files.
        var botHome = CreateSubdir(".orca", "bots", "helper-bot");
        await File.WriteAllTextAsync(Path.Combine(botHome, "SOUL.md"), "# Helper Soul\nBe concise.\n", ct);
        await File.WriteAllTextAsync(Path.Combine(botHome, "MEMORY.md"), "# Memory\nRemembers builds.\n", ct);
        var botMemSub = CreateSubdir(".orca", "bots", "helper-bot", "memory");
        await File.WriteAllTextAsync(Path.Combine(botMemSub, "2026-12-01.md"), "Daily note", ct);

        CreateOrcaFixture(
            orcaRoot,
            orcaBotsRoot,
            groupParent,
            repoPath,
            missingRepoPath,
            folderPath,
            botHome,
            worktreeFromParts,
            staleWorktreeFromLegacyDoc);

        var env = CreateOctopusEnvironment();
        var toolPaths = new FixedExternalToolPaths([orcaRoot], orcaBotsRoot, []);
        var service = new ExternalImportService(
            env.Projects,
            env.Settings,
            toolPaths,
            _pathComparer,
            git: null,
            bots: env.Bots,
            timeProvider: _clock);

        var detections = service.DetectAll();
        var orcaDetection = Assert.Single(detections, d => d.Kind == ExternalImportSourceKind.Orca);
        Assert.True(orcaDetection.IsDetected);
        Assert.Single(orcaDetection.Profiles);
        Assert.Equal("local-default", orcaDetection.Profiles[0].Id);

        var scan = await service.ScanAsync(ExternalImportSourceKind.Orca, cancellationToken: ct);
        Assert.Equal(3, scan.Projects.Count);
        Assert.Equal(2, scan.ExistingOnDiskProjectCount);
        // Orca's internal ~/.orca/bots/* folderWorkspaces and synthetic Bots group must never leak into projects/groups.
        Assert.DoesNotContain(scan.Projects, p => _pathComparer.Equals(p.Path, botHome));
        Assert.Single(scan.Groups);
        Assert.Equal("Work", scan.Groups[0].Name);

        var repoCandidate = Assert.Single(scan.Projects, p => _pathComparer.Equals(p.Path, repoPath));
        Assert.Equal("Work", repoCandidate.GroupName);
        Assert.Equal("#10B981", repoCandidate.Color);

        // Higher-revision document_parts must win over legacy profile_state_documents.
        var importedWt = Assert.Single(repoCandidate.Workspaces);
        Assert.Equal(worktreeFromParts, importedWt.Path);
        Assert.Equal("feat/login", importedWt.Name);

        // Both hookSettings.scripts and orca.yaml scripts should be captured.
        Assert.Equal(2, repoCandidate.RunConfigurations.Count);
        Assert.Contains(repoCandidate.RunConfigurations, c => c.Command == "pnpm install");
        Assert.Contains(repoCandidate.RunConfigurations, c => c.Command == "npm run dev");

        // Only the 3-day-old session with a valid native id and non-Orca accountHome should survive the 14-day filter.
        var recentSession = Assert.Single(repoCandidate.Sessions);
        Assert.Equal("codex", recentSession.AgentId);
        Assert.Equal("thread-recent-123", recentSession.NativeSessionId);
        Assert.Equal("Fix OAuth callback", recentSession.Title);
        Assert.Equal(worktreeFromParts, recentSession.WorkspacePath);

        // Bot discovered with SOUL.md, MEMORY.md, and memory/ file count.
        var botCandidate = Assert.Single(scan.Bots);
        Assert.Equal("Helper", botCandidate.Name);
        Assert.Equal("claude", botCandidate.AgentId);
        Assert.Equal("claude-sonnet-4-5", botCandidate.Model);
        Assert.True(botCandidate.HasSoul);
        Assert.True(botCandidate.HasMemory);
        Assert.Equal(1, botCandidate.MemoryFileCount);

        // Settings discovered but opt-in disabled by default.
        Assert.NotNull(scan.Settings);
        Assert.Equal("JetBrains Mono", scan.Settings!.TerminalFontFamily);

        // Execute with default selection (settings OFF).
        var result = await service.ExecuteAsync(scan, ExternalImportSelection.Default, ct);
        Assert.Equal(2, result.ProjectsAdded);
        Assert.Equal(1, result.GroupsAdded);
        Assert.Equal(1, result.WorkspacesAdded);
        Assert.Equal(2, result.RunConfigurationsAdded);
        Assert.Equal(1, result.SessionsAdded);
        Assert.Equal(1, result.BotsAdded);
        Assert.Equal(0, result.SettingsApplied);

        // Verify persisted Octopus models.
        var importedProject = Assert.Single(env.Projects.Projects, p => _pathComparer.Equals(p.Path, repoPath));
        Assert.NotNull(importedProject.GroupId);
        var importedItem = Assert.Single(importedProject.Items);
        Assert.Equal(ProjectItemKind.Agent, importedItem.Kind);
        Assert.True(importedItem.TabClosed);
        Assert.Equal("codex", importedItem.AgentId);
        Assert.Equal("thread-recent-123", importedItem.AcpSessionId);
        Assert.Equal("thread-recent-123", importedItem.Launch?.SessionId);
        Assert.Equal(importedProject.Workspaces[0].Id, importedItem.WorkspaceId);

        // Verify Bot files were copied into Octopus bot home.
        var createdBot = Assert.Single(env.Bots.Bots);
        Assert.Contains("Be concise.", await File.ReadAllTextAsync(env.Bots.Home.GetSoulPath(createdBot), ct));
        Assert.Contains("Remembers builds.", await File.ReadAllTextAsync(env.Bots.Home.GetMemoryPath(createdBot), ct));
        Assert.True(File.Exists(Path.Combine(env.Bots.Home.GetHomePath(createdBot), "memory", "2026-12-01.md")));

        // Settings must remain untouched because IncludeSettings was false.
        Assert.Null(env.Settings.Current.Terminal.FontFamily);

        // Re-running import must be completely idempotent (0 new duplicates).
        var rescan = await service.ScanAsync(ExternalImportSourceKind.Orca, cancellationToken: ct);
        Assert.All(rescan.Projects.Where(p => p.ExistsOnDisk), p => Assert.True(p.AlreadyInOctopus));
        Assert.All(rescan.Bots, b => Assert.True(b.AlreadyInOctopus));

        var secondResult = await service.ExecuteAsync(
            rescan,
            new ExternalImportSelection { IncludeSettings = true },
            ct);
        Assert.Equal(0, secondResult.ProjectsAdded);
        Assert.Equal(2, secondResult.ProjectsMerged);
        Assert.Equal(0, secondResult.WorkspacesAdded);
        Assert.Equal(0, secondResult.RunConfigurationsAdded);
        Assert.Equal(0, secondResult.SessionsAdded);
        Assert.Equal(0, secondResult.BotsAdded);
        Assert.Equal(1, secondResult.BotsSkipped);
        Assert.True(secondResult.SettingsApplied > 0);
        Assert.Equal("JetBrains Mono", env.Settings.Current.Terminal.FontFamily);
    }

    [Theory]
    [InlineData("statev2.sqlite", "orchestration_v2_projection_projects", "orchestration_v2_projection_threads", "orchestration_v2_projection_thread_sessions")]
    [InlineData("state.sqlite", "projection_projects", "projection_threads", "projection_thread_sessions")]
    public async Task T3CodeImport_SupportsBothV2AndV1Schemas_WithT3JsonAndSettings(
        string dbFileName,
        string projectsTable,
        string threadsTable,
        string sessionsTable)
    {
        var ct = TestContext.Current.CancellationToken;
        var t3UserData = CreateSubdir(".t3", "userdata");
        var repoPath = CreateSubdir("repos", "web-app");
        var worktreePath = CreateSubdir("t3-wt", "fix-header");

        await File.WriteAllTextAsync(
            Path.Combine(repoPath, "t3.json"),
            """
            {
              "scripts": [
                { "name": "Setup Worktree", "command": "pnpm install", "runOnWorktreeCreate": true }
              ]
            }
            """,
            ct);

        await File.WriteAllTextAsync(
            Path.Combine(t3UserData, "settings.json"),
            """
            {
              "providerInstances": {
                "claudeAgent": {
                  "driver": "claudeAgent",
                  "config": { "binaryPath": "/opt/homebrew/bin/claude" }
                }
              }
            }
            """,
            ct);

        CreateT3Fixture(
            Path.Combine(t3UserData, dbFileName),
            projectsTable,
            threadsTable,
            sessionsTable,
            repoPath,
            worktreePath);

        var env = CreateOctopusEnvironment();
        var toolPaths = new FixedExternalToolPaths([], "", [t3UserData]);
        var service = new ExternalImportService(
            env.Projects,
            env.Settings,
            toolPaths,
            _pathComparer,
            git: null,
            bots: env.Bots,
            timeProvider: _clock);

        var detection = service.Detect(ExternalImportSourceKind.T3Code);
        Assert.True(detection.IsDetected);

        var scan = await service.ScanAsync(ExternalImportSourceKind.T3Code, cancellationToken: ct);
        var project = Assert.Single(scan.Projects);
        Assert.Equal("Web App", project.Name);
        Assert.Equal(2, project.RunConfigurations.Count);
        Assert.Contains(project.RunConfigurations, c => c.Name == "Dev" && c.Command == "vp run dev");
        Assert.Contains(project.RunConfigurations, c => c.Name == "Setup Worktree" && c.Command == "pnpm install");

        var wt = Assert.Single(project.Workspaces);
        Assert.Equal(worktreePath, wt.Path);
        Assert.Equal("fix/header", wt.Branch);

        // Archived, deleted, >14d, and missing provider_session_id threads must all be filtered out.
        var session = Assert.Single(project.Sessions);
        Assert.Equal("claude", session.AgentId);
        Assert.Equal("claude-sess-42", session.NativeSessionId);
        Assert.Equal("Refine header spacing", session.Title);
        Assert.Equal("claude-opus-4-6", session.Model);
        Assert.Equal("high", session.Effort);

        Assert.NotNull(scan.Settings?.AgentBinaryOverrides);
        Assert.Equal("/opt/homebrew/bin/claude", scan.Settings!.AgentBinaryOverrides!["claude"]);

        var result = await service.ExecuteAsync(
            scan,
            new ExternalImportSelection { IncludeSettings = true },
            ct);
        Assert.Equal(1, result.ProjectsAdded);
        Assert.Equal(1, result.WorkspacesAdded);
        Assert.Equal(2, result.RunConfigurationsAdded);
        Assert.Equal(1, result.SessionsAdded);
        Assert.Equal(1, result.SettingsApplied);
        Assert.Equal("/opt/homebrew/bin/claude", env.Settings.Current.Agents.Profiles["claude"].Command);
    }

    [Fact]
    public async Task CliImportCommand_DryRunAndExecute_ProducesValidJsonAndPersistsProjects()
    {
        var ct = TestContext.Current.CancellationToken;
        var t3UserData = CreateSubdir("cli-t3", "userdata");
        var repoPath = CreateSubdir("cli-repos", "service-api");
        var wtPath = CreateSubdir("cli-wt", "api-v2");
        var octopusDataDir = CreateSubdir("octopus-data");

        CreateT3Fixture(
            Path.Combine(t3UserData, "statev2.sqlite"),
            "projection_projects",
            "projection_threads",
            "projection_thread_sessions",
            repoPath,
            wtPath);

        // 1. Dry-run JSON output.
        var dryOut = new StringWriter();
        var dryErr = new StringWriter();
        var dryGlobal = new CliGlobalOptions(Json: true, Quiet: false, DataDirectory: octopusDataDir, ServerUrl: null, CommandArgs: []);
        await using (var ctx = CliContext.Build(dryGlobal, dryOut, dryErr))
        {
            var code = await ImportCommands.RunAsync(ctx, ["t3code", "--path", t3UserData, "--dry-run"], ct);
            Assert.Equal(CliExitCodes.Success, code);
        }

        using (var doc = JsonDocument.Parse(dryOut.ToString()))
        {
            Assert.Equal("t3code", doc.RootElement.GetProperty("source").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("projectsOnDisk").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("workspaces").GetInt32());
        }

        // 2. Real execute JSON output.
        var runOut = new StringWriter();
        var runErr = new StringWriter();
        var runGlobal = new CliGlobalOptions(Json: true, Quiet: false, DataDirectory: octopusDataDir, ServerUrl: null, CommandArgs: []);
        await using (var ctx = CliContext.Build(runGlobal, runOut, runErr))
        {
            var code = await ImportCommands.RunAsync(ctx, ["t3code", "--path", t3UserData], ct);
            Assert.Equal(CliExitCodes.Success, code);

            var savedDoc = await ctx.Projects.LoadAsync(ct);
            Assert.Single(savedDoc.Projects);
            Assert.Single(savedDoc.Projects[0].Workspaces);
        }

        using (var doc = JsonDocument.Parse(runOut.ToString()))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("projectsAdded").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("workspacesAdded").GetInt32());
        }
    }

    private void CreateOrcaFixture(
        string orcaRoot,
        string orcaBotsRoot,
        string groupParent,
        string repoPath,
        string missingRepoPath,
        string folderPath,
        string botHome,
        string worktreeFromParts,
        string staleWorktreeFromLegacyDoc)
    {
        var profileDir = Path.Combine(orcaRoot, "profiles", "local-default");
        Directory.CreateDirectory(profileDir);

        File.WriteAllText(
            Path.Combine(orcaRoot, "orca-profile-index.json"),
            """
            {
              "schemaVersion": 1,
              "activeProfileId": "local-default",
              "profiles": [
                { "id": "local-default", "name": "Personal", "kind": "local" }
              ]
            }
            """);

        var stateDbPath = Path.Combine(profileDir, "profile-state.db");
        using (var conn = OpenWritable(stateDbPath))
        {
            ExecuteNonQuery(conn, """
                CREATE TABLE profile_state_documents (
                    domain TEXT PRIMARY KEY NOT NULL,
                    payload TEXT NOT NULL,
                    domain_version INTEGER NOT NULL,
                    revision INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL,
                    content_hash TEXT NOT NULL
                );
                CREATE TABLE profile_state_document_parts_meta (
                    domain TEXT PRIMARY KEY NOT NULL,
                    domain_version INTEGER NOT NULL,
                    revision INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL,
                    content_hash TEXT NOT NULL,
                    legacy_revision INTEGER
                );
                CREATE TABLE profile_state_document_parts (
                    domain TEXT NOT NULL,
                    part_key TEXT NOT NULL,
                    ordinal INTEGER NOT NULL,
                    payload TEXT NOT NULL,
                    content_hash TEXT NOT NULL,
                    PRIMARY KEY (domain, part_key)
                );
                """);

            InsertDoc(conn, "projectGroups", JsonSerializer.Serialize(new object[]
            {
                new { id = "grp-1", name = "Work", parentPath = groupParent, connectionId = (string?)null, color = (string?)"#6366F1" },
                new { id = "grp-bots", name = "Bots", parentPath = orcaBotsRoot, connectionId = (string?)null, color = (string?)null },
            }), 10);

            InsertDoc(conn, "repos", JsonSerializer.Serialize(new object[]
            {
                new
                {
                    id = "repo-1",
                    path = repoPath,
                    displayName = "My Repo",
                    badgeColor = "#10B981",
                    kind = "git",
                    hookSettings = new { scripts = new { setup = "pnpm install" } },
                },
                new
                {
                    id = "repo-missing",
                    path = missingRepoPath,
                    displayName = "Deleted Repo",
                    badgeColor = "#EF4444",
                    kind = "git",
                },
            }), 10);

            InsertDoc(conn, "folderWorkspaces", JsonSerializer.Serialize(new object[]
            {
                new { id = "fw-1", name = "Notes", folderPath, connectionId = (string?)null, isArchived = false, projectGroupId = (string?)null },
                new { id = "fw-bot-backing", name = "Helper", folderPath = botHome, connectionId = (string?)null, isArchived = false, projectGroupId = "grp-bots" },
            }), 10);

            // Legacy worktreeMeta at revision 10 contains a stale worktree.
            InsertDoc(conn, "worktreeMeta", JsonSerializer.Serialize(new Dictionary<string, object>
            {
                [$"repo-1::{staleWorktreeFromLegacyDoc}"] = new { displayName = "stale", hostId = "local", lastActivityAt = FixedNow.AddDays(-1).ToUnixTimeMilliseconds() },
            }), 10);

            // Incremental document_parts at revision 20 replaces worktreeMeta with the newer worktree.
            ExecuteNonQuery(conn, """
                INSERT INTO profile_state_document_parts_meta (domain, domain_version, revision, updated_at, content_hash, legacy_revision)
                VALUES ('worktreeMeta', 1, 20, 1, 'h', 10);
                """);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO profile_state_document_parts (domain, part_key, ordinal, payload, content_hash)
                    VALUES ('worktreeMeta', $pk, 0, $pl, 'h')
                    """;
                cmd.Parameters.AddWithValue("$pk", JsonSerializer.Serialize(new[] { $"repo-1::{worktreeFromParts}" }));
                cmd.Parameters.AddWithValue("$pl", JsonSerializer.Serialize(new
                {
                    displayName = "feat/login",
                    hostId = "local",
                    lastActivityAt = FixedNow.AddDays(-2).ToUnixTimeMilliseconds(),
                }));
                cmd.ExecuteNonQuery();
            }

            InsertDoc(conn, "bots", JsonSerializer.Serialize(new object[]
            {
                new
                {
                    id = "bot-1",
                    name = "Helper",
                    hostId = "local",
                    folder = "helper-bot",
                    folderWorkspaceId = "fw-bot-backing",
                    agent = "claude",
                    paused = false,
                    launch = new { model = "claude-sonnet-4-5" },
                    notifications = new { needsPermission = true, taskComplete = false, couldNotFinish = true },
                },
                new
                {
                    id = "bot-remote",
                    name = "Remote Bot",
                    hostId = "ssh-prod",
                    folder = "remote-bot",
                    agent = "claude",
                },
            }), 10);

            InsertDoc(conn, "settings", JsonSerializer.Serialize(new
            {
                theme = "dark",
                uiLanguage = "zh-CN",
                terminalFontFamily = "JetBrains Mono",
                terminalFontSize = 14,
                terminalLineHeight = 1.2,
                defaultTuiAgent = "claude",
                workspaceCleanupPolicy = new
                {
                    merged = new { enabled = true },
                    unchanged = new { enabled = false },
                    inactive = new { enabled = true, afterDays = 21 },
                },
            }), 10);
        }

        // Sessions database (`agent-session-domain.db`).
        var sessionDbPath = Path.Combine(orcaRoot, "agent-session-domain.db");
        using (var conn = OpenWritable(sessionDbPath))
        {
            ExecuteNonQuery(conn, """
                CREATE TABLE agent_session_records (
                    session_id TEXT PRIMARY KEY,
                    record_json TEXT NOT NULL,
                    adopted_native_id TEXT
                );
                """);

            // 1. Recent (3 days old) -> should import.
            InsertSession(conn, "sess-recent", "thread-recent-123", new
            {
                provider = "codex",
                conversationName = "Fix OAuth callback",
                location = new { executionHostId = "local", workspaceId = $"repo-1::{worktreeFromParts}", workspaceKind = "git-worktree" },
                accountHome = new { variable = "CODEX_HOME", path = Path.Combine(_tempRoot, ".codex") },
                options = new { effort = "medium" },
                updatedAt = FixedNow.AddDays(-3).ToUnixTimeMilliseconds(),
            });

            // 2. Old (20 days old) -> filtered out by 14-day window.
            InsertSession(conn, "sess-old", "thread-old-999", new
            {
                provider = "codex",
                conversationName = "Ancient thread",
                location = new { executionHostId = "local", workspaceId = $"repo-1::{repoPath}", workspaceKind = "git-worktree" },
                accountHome = new { variable = "CODEX_HOME", path = Path.Combine(_tempRoot, ".codex") },
                updatedAt = FixedNow.AddDays(-20).ToUnixTimeMilliseconds(),
            });

            // 3. Bound to Orca's internal runtime home -> filtered out for safety.
            InsertSession(conn, "sess-internal", "thread-internal-111", new
            {
                provider = "codex",
                conversationName = "Internal runtime",
                location = new { executionHostId = "local", workspaceId = $"repo-1::{repoPath}", workspaceKind = "git-worktree" },
                accountHome = new { variable = "CODEX_HOME", path = Path.Combine(orcaRoot, "codex-runtime-home") },
                updatedAt = FixedNow.AddDays(-1).ToUnixTimeMilliseconds(),
            });

            // 4. Missing native session id -> filtered out.
            InsertSession(conn, "sess-no-native", null, new
            {
                provider = "claude",
                conversationName = "Empty session",
                location = new { executionHostId = "local", workspaceId = $"repo-1::{repoPath}", workspaceKind = "git-worktree" },
                updatedAt = FixedNow.AddDays(-1).ToUnixTimeMilliseconds(),
            });
        }
    }

    private static void CreateT3Fixture(
        string dbPath,
        string projectsTable,
        string threadsTable,
        string sessionsTable,
        string repoPath,
        string worktreePath)
    {
        using var conn = OpenWritable(dbPath);
        ExecuteNonQuery(conn, $"""
            CREATE TABLE "{projectsTable}" (
                project_id TEXT PRIMARY KEY,
                workspace_root TEXT NOT NULL,
                title TEXT,
                scripts_json TEXT,
                deleted_at TEXT
            );
            CREATE TABLE "{threadsTable}" (
                thread_id TEXT PRIMARY KEY,
                project_id TEXT NOT NULL,
                title TEXT,
                branch TEXT,
                worktree_path TEXT,
                model_selection_json TEXT,
                updated_at TEXT,
                created_at TEXT,
                archived_at TEXT,
                deleted_at TEXT
            );
            CREATE TABLE "{sessionsTable}" (
                thread_id TEXT PRIMARY KEY,
                provider_name TEXT,
                provider_session_id TEXT,
                updated_at TEXT
            );
            """);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                INSERT INTO "{projectsTable}" (project_id, workspace_root, title, scripts_json, deleted_at)
                VALUES ('proj-1', $root, 'Web App', $scripts, NULL),
                       ('proj-del', $root, 'Deleted', NULL, '2026-12-01T00:00:00Z')
                """;
            cmd.Parameters.AddWithValue("$root", repoPath);
            cmd.Parameters.AddWithValue("$scripts", """[{"name":"Dev","command":"vp run dev"}]""");
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                INSERT INTO "{threadsTable}" (thread_id, project_id, title, branch, worktree_path, model_selection_json, updated_at, created_at, archived_at, deleted_at)
                VALUES
                  ('th-active', 'proj-1', 'Refine header spacing', 'fix/header', $wt, $model, $recent, $recent, NULL, NULL),
                  ('th-old', 'proj-1', 'Old thread', NULL, NULL, $model, $old, $old, NULL, NULL),
                  ('th-archived', 'proj-1', 'Archived thread', NULL, NULL, $model, $recent, $recent, $recent, NULL),
                  ('th-nosess', 'proj-1', 'No native session', NULL, NULL, $model, $recent, $recent, NULL, NULL)
                """;
            cmd.Parameters.AddWithValue("$wt", worktreePath);
            cmd.Parameters.AddWithValue("$model", """{"provider":"claudeAgent","model":"claude-opus-4-6","options":{"reasoningEffort":"high"}}""");
            cmd.Parameters.AddWithValue("$recent", FixedNow.AddDays(-4).ToString("O"));
            cmd.Parameters.AddWithValue("$old", FixedNow.AddDays(-25).ToString("O"));
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                INSERT INTO "{sessionsTable}" (thread_id, provider_name, provider_session_id, updated_at)
                VALUES
                  ('th-active', 'claudeAgent', 'claude-sess-42', $recent),
                  ('th-old', 'claudeAgent', 'claude-sess-old', $old),
                  ('th-archived', 'claudeAgent', 'claude-sess-arch', $recent)
                """;
            cmd.Parameters.AddWithValue("$recent", FixedNow.AddDays(-4).ToString("O"));
            cmd.Parameters.AddWithValue("$old", FixedNow.AddDays(-25).ToString("O"));
            cmd.ExecuteNonQuery();
        }
    }

    private (ProjectService Projects, BotService Bots, JsonSettingsStore Settings) CreateOctopusEnvironment()
    {
        var dataDir = CreateSubdir("octo-data-" + Guid.NewGuid().ToString("N")[..8]);
        var homeDir = CreateSubdir("octo-home-" + Guid.NewGuid().ToString("N")[..8]);
        var appPaths = new FixedAppPaths(dataDir);
        var settings = new JsonSettingsStore(appPaths);
        settings.Load();
        var projectStore = new JsonProjectStore(appPaths);
        var projectService = new ProjectService(projectStore, _pathComparer, settings);
        var botStore = new JsonBotStore(appPaths);
        var catalog = new AgentCatalog(appPaths);
        var scanner = new EmptyAgentScanner();
        var botHome = new BotHomeManager(new BotRootOptions(homeDir));
        var botService = new BotService(botStore, catalog, scanner, settings, _pathComparer, botHome);
        return (projectService, botService, settings);
    }

    private string CreateSubdir(params string[] segments)
    {
        var path = Path.Combine([_tempRoot, .. segments]);
        Directory.CreateDirectory(path);
        return path;
    }

    private static SqliteConnection OpenWritable(string dbPath)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
        var conn = new SqliteConnection(cs);
        conn.Open();
        return conn;
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void InsertDoc(SqliteConnection conn, string domain, string payload, long revision)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO profile_state_documents (domain, payload, domain_version, revision, updated_at, content_hash)
            VALUES ($domain, $payload, 1, $rev, 1, 'hash')
            """;
        cmd.Parameters.AddWithValue("$domain", domain);
        cmd.Parameters.AddWithValue("$payload", payload);
        cmd.Parameters.AddWithValue("$rev", revision);
        cmd.ExecuteNonQuery();
    }

    private static void InsertSession(SqliteConnection conn, string sessionId, string? adoptedNativeId, object record)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO agent_session_records (session_id, record_json, adopted_native_id)
            VALUES ($id, $json, $native)
            """;
        cmd.Parameters.AddWithValue("$id", sessionId);
        cmd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(record));
        cmd.Parameters.AddWithValue("$native", (object?)adoptedNativeId ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class EmptyAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new() { Installations = [] };
        public bool IsScanning => false;
        public event EventHandler? Changed { add { } remove { } }
        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public AgentInstallation? Find(string agentId) => null;
    }
}
