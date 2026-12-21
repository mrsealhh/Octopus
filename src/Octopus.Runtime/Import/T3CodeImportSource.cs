using System.Text.Json;
using Octopus.App.Common;
using Octopus.Core.Import;
using Octopus.Git;
using Octopus.Platform;

namespace Octopus.Runtime.Import;

/// <summary>
/// Read-only importer for T3 Code (<c>pingdotgg/t3code</c>).
/// Supports both Orchestrator V2 (<c>statev2.sqlite</c>) and legacy V1 (<c>state.sqlite</c>) via defensive
/// table/column probing, plus repository <c>t3.json</c> scripts and <c>settings.json</c> provider binary paths.
/// </summary>
public sealed class T3CodeImportSource(
    IExternalToolPaths paths,
    IGitService? git = null,
    PathComparer? pathComparer = null,
    TimeProvider? timeProvider = null) : IExternalToolImportSource
{
    private readonly StringComparer _pathComparer = pathComparer is not null && pathComparer.Equals("a", "A")
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public ExternalImportSourceKind Kind => ExternalImportSourceKind.T3Code;

    public ExternalImportDetection Detect(string? customRootPath = null)
    {
        var resolved = ResolveLocation(customRootPath);
        if (resolved is null)
        {
            return new ExternalImportDetection(Kind, ExternalImportSourceKinds.DisplayName(Kind), false, null, []);
        }
        var profile = new ExternalImportProfileInfo(
            "default",
            Path.GetFileName(resolved.Value.DatabasePath ?? resolved.Value.UserDataDirectory),
            IsActive: true,
            resolved.Value.DatabasePath ?? resolved.Value.UserDataDirectory);
        return new ExternalImportDetection(
            Kind,
            ExternalImportSourceKinds.DisplayName(Kind),
            true,
            resolved.Value.UserDataDirectory,
            [profile]);
    }

    public Task<ExternalImportScanResult> ScanAsync(
        string? customRootPath = null,
        string? profileId = null,
        int sessionMaxAgeDays = ExternalImportDefaults.SessionMaxAgeDays,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => ScanCoreAsync(customRootPath, profileId, sessionMaxAgeDays, cancellationToken), cancellationToken);

    private async Task<ExternalImportScanResult> ScanCoreAsync(
        string? customRootPath,
        string? profileId,
        int sessionMaxAgeDays,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        var resolved = ResolveLocation(customRootPath);
        if (resolved is null)
        {
            return new ExternalImportScanResult(
                Kind,
                customRootPath ?? "",
                null,
                [],
                [],
                [],
                [],
                null,
                ["T3 Code data directory (~/.t3/userdata) was not found."],
                sessionMaxAgeDays);
        }

        var userDataDir = resolved.Value.UserDataDirectory;
        var dbPath = resolved.Value.DatabasePath;
        var profiles = new List<ExternalImportProfileInfo>
        {
            new("default", dbPath is not null ? Path.GetFileName(dbPath) : "default", true, dbPath ?? userDataDir),
        };

        var mutableProjects = new List<MutableProject>();
        var projectsById = new Dictionary<string, MutableProject>(StringComparer.Ordinal);
        var projectsByPath = new Dictionary<string, MutableProject>(_pathComparer);

        if (dbPath is not null && File.Exists(dbPath))
        {
            try
            {
                using var db = ExternalSqliteSnapshot.Open(dbPath);
                ReadProjects(db, mutableProjects, projectsById, projectsByPath, warnings);
                await ReadThreadsAndWorktreesAsync(
                    db,
                    sessionMaxAgeDays,
                    projectsById,
                    warnings,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                warnings.Add($"Failed to read T3 Code database '{Path.GetFileName(dbPath)}': {ex.Message}");
            }
        }
        else
        {
            warnings.Add("No T3 Code SQLite database (statev2.sqlite or state.sqlite) was found.");
        }

        var settings = ReadT3Settings(userDataDir, warnings);

        var finalProjects = mutableProjects.Select(p => p.ToCandidate()).ToList();
        return new ExternalImportScanResult(
            Kind,
            userDataDir,
            "default",
            profiles,
            [],
            finalProjects,
            [],
            settings,
            warnings,
            sessionMaxAgeDays);
    }

    private void ReadProjects(
        ExternalSqliteSnapshot db,
        List<MutableProject> mutableProjects,
        Dictionary<string, MutableProject> projectsById,
        Dictionary<string, MutableProject> projectsByPath,
        List<string> warnings)
    {
        var table = FirstExistingTable(db, "projection_projects", "orchestration_v2_projection_projects");
        if (table is null)
        {
            warnings.Add("T3 Code database does not contain a projects projection table.");
            return;
        }

        var idCol = FirstExistingColumn(db, table, "project_id", "id");
        var rootCol = FirstExistingColumn(db, table, "workspace_root", "path", "root_path");
        var titleCol = FirstExistingColumn(db, table, "title", "name");
        var scriptsCol = FirstExistingColumn(db, table, "scripts_json", "scripts");
        var deletedCol = FirstExistingColumn(db, table, "deleted_at");

        if (idCol is null || rootCol is null)
        {
            warnings.Add($"T3 Code table '{table}' is missing expected project_id / workspace_root columns.");
            return;
        }

        var selectCols = new List<string>
        {
            QuoteIdent(idCol),
            QuoteIdent(rootCol),
            titleCol is not null ? QuoteIdent(titleCol) : "NULL",
            scriptsCol is not null ? QuoteIdent(scriptsCol) : "NULL",
        };
        var whereClause = deletedCol is not null ? $" WHERE {QuoteIdent(deletedCol)} IS NULL" : "";

        using var cmd = db.Connection.CreateCommand();
        cmd.CommandText = $"SELECT {string.Join(", ", selectCols)} FROM {QuoteIdent(table)}{whereClause}";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var projectId = reader.IsDBNull(0) ? null : reader.GetString(0);
            var rawRoot = reader.IsDBNull(1) ? null : reader.GetString(1);
            var title = reader.IsDBNull(2) ? null : reader.GetString(2);
            var scriptsJson = reader.IsDBNull(3) ? null : reader.GetString(3);

            var path = ExternalImportHelpers.NormalizePath(rawRoot);
            if (string.IsNullOrWhiteSpace(projectId) || path is null)
            {
                continue;
            }
            if (projectsByPath.TryGetValue(path, out var existing))
            {
                projectsById[projectId] = existing;
                continue;
            }

            var exists = Directory.Exists(path);
            var displayName = !string.IsNullOrWhiteSpace(title)
                ? title.Trim()
                : ExternalImportHelpers.FallbackDirectoryName(path);

            var proj = new MutableProject(projectId, displayName, path, exists);

            if (!string.IsNullOrWhiteSpace(scriptsJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(scriptsJson);
                    foreach (var script in ExternalImportHelpers.ParseT3ScriptArray(doc.RootElement))
                    {
                        proj.AddRunConfig(script);
                    }
                }
                catch (JsonException)
                {
                    warnings.Add($"Skipped malformed scripts_json on T3 Code project '{displayName}'.");
                }
            }

            if (exists)
            {
                foreach (var script in ExternalImportHelpers.ReadT3JsonScripts(path))
                {
                    proj.AddRunConfig(script);
                }
            }

            mutableProjects.Add(proj);
            projectsById[projectId] = proj;
            projectsByPath[path] = proj;
        }
    }

    private async Task ReadThreadsAndWorktreesAsync(
        ExternalSqliteSnapshot db,
        int sessionMaxAgeDays,
        Dictionary<string, MutableProject> projectsById,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var threadsTable = FirstExistingTable(db, "projection_threads", "orchestration_v2_projection_threads");
        if (threadsTable is null)
        {
            return;
        }

        var threadIdCol = FirstExistingColumn(db, threadsTable, "thread_id", "id");
        var projectIdCol = FirstExistingColumn(db, threadsTable, "project_id");
        var titleCol = FirstExistingColumn(db, threadsTable, "title", "name");
        var branchCol = FirstExistingColumn(db, threadsTable, "branch");
        var worktreeCol = FirstExistingColumn(db, threadsTable, "worktree_path");
        var updatedCol = FirstExistingColumn(db, threadsTable, "updated_at", "last_activity_at", "created_at");
        var createdCol = FirstExistingColumn(db, threadsTable, "created_at");
        var modelCol = FirstExistingColumn(db, threadsTable, "model_selection_json", "model");
        var providerCol = FirstExistingColumn(db, threadsTable, "provider_name", "provider");
        var sessionIdCol = FirstExistingColumn(db, threadsTable, "provider_session_id", "session_id");
        var archivedCol = FirstExistingColumn(db, threadsTable, "archived_at");
        var deletedCol = FirstExistingColumn(db, threadsTable, "deleted_at");

        if (threadIdCol is null || projectIdCol is null)
        {
            return;
        }

        // Load optional provider session rows keyed by thread_id.
        var sessionMetaByThread = ReadThreadSessionMap(db);
        var branchCacheByRepo = new Dictionary<string, Dictionary<string, string>>(_pathComparer);
        var cutoff = _timeProvider.GetUtcNow().AddDays(-sessionMaxAgeDays);

        var whereParts = new List<string>();
        if (deletedCol is not null) whereParts.Add($"{QuoteIdent(deletedCol)} IS NULL");
        if (archivedCol is not null) whereParts.Add($"{QuoteIdent(archivedCol)} IS NULL");
        var whereSql = whereParts.Count > 0 ? " WHERE " + string.Join(" AND ", whereParts) : "";

        var cols = new[]
        {
            QuoteIdent(threadIdCol),
            QuoteIdent(projectIdCol),
            titleCol is not null ? QuoteIdent(titleCol) : "NULL",
            branchCol is not null ? QuoteIdent(branchCol) : "NULL",
            worktreeCol is not null ? QuoteIdent(worktreeCol) : "NULL",
            updatedCol is not null ? QuoteIdent(updatedCol) : "NULL",
            createdCol is not null ? QuoteIdent(createdCol) : "NULL",
            modelCol is not null ? QuoteIdent(modelCol) : "NULL",
            providerCol is not null ? QuoteIdent(providerCol) : "NULL",
            sessionIdCol is not null ? QuoteIdent(sessionIdCol) : "NULL",
        };

        var rawThreads = new List<RawThread>();
        using (var cmd = db.Connection.CreateCommand())
        {
            cmd.CommandText = $"SELECT {string.Join(", ", cols)} FROM {QuoteIdent(threadsTable)}{whereSql}";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var threadId = reader.IsDBNull(0) ? null : reader.GetString(0);
                var projectId = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(projectId))
                {
                    continue;
                }
                rawThreads.Add(new RawThread(
                    threadId,
                    projectId,
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    ExternalImportHelpers.ParseTimestamp(reader.IsDBNull(5) ? null : reader.GetValue(5)),
                    ExternalImportHelpers.ParseTimestamp(reader.IsDBNull(6) ? null : reader.GetValue(6)),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9)));
            }
        }

        foreach (var thread in rawThreads)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!projectsById.TryGetValue(thread.ProjectId, out var project))
            {
                continue;
            }

            sessionMetaByThread.TryGetValue(thread.ThreadId, out var sessionMeta);
            var updatedAt = sessionMeta?.UpdatedAt ?? thread.UpdatedAt ?? thread.CreatedAt;

            // 1. Worktree discovery.
            string? resolvedWorktreePath = null;
            var wtPath = ExternalImportHelpers.NormalizePath(thread.WorktreePath);
            if (wtPath is not null && !_pathComparer.Equals(wtPath, project.Path))
            {
                resolvedWorktreePath = wtPath;
                var exists = Directory.Exists(wtPath);
                var branch = !string.IsNullOrWhiteSpace(thread.Branch) ? thread.Branch.Trim() : null;
                if (branch is null && exists && project.ExistsOnDisk)
                {
                    if (!branchCacheByRepo.TryGetValue(project.Path, out var branchMap))
                    {
                        branchMap = await ExternalImportHelpers.ResolveGitWorktreeBranchesAsync(
                            git,
                            project.Path,
                            _pathComparer,
                            cancellationToken).ConfigureAwait(false);
                        branchCacheByRepo[project.Path] = branchMap;
                    }
                    branchMap.TryGetValue(wtPath, out branch);
                }

                var effectiveBranch = branch ?? ExternalImportHelpers.FallbackDirectoryName(wtPath);
                project.AddWorkspace(new ExternalImportWorkspaceCandidate(
                    thread.ThreadId,
                    project.SourceId,
                    effectiveBranch,
                    effectiveBranch,
                    wtPath,
                    exists,
                    AlreadyInOctopus: false,
                    LastActivityAt: updatedAt), _pathComparer);
            }

            // 2. Active recent Agent session discovery (past N days + native provider_session_id).
            if (sessionMaxAgeDays <= 0 || updatedAt is null || updatedAt.Value < cutoff)
            {
                continue;
            }

            var nativeSessionId = !string.IsNullOrWhiteSpace(sessionMeta?.ProviderSessionId)
                ? sessionMeta.ProviderSessionId.Trim()
                : !string.IsNullOrWhiteSpace(thread.ProviderSessionId)
                    ? thread.ProviderSessionId.Trim()
                    : null;
            if (string.IsNullOrWhiteSpace(nativeSessionId))
            {
                continue;
            }

            var (parsedProvider, parsedModel, parsedEffort) = ParseModelSelection(thread.ModelSelectionRaw);
            var agentId = ExternalImportHelpers.NormalizeAgentId(
                sessionMeta?.ProviderName ?? thread.ProviderName ?? parsedProvider);
            if (agentId is null)
            {
                continue;
            }

            var title = !string.IsNullOrWhiteSpace(thread.Title)
                ? thread.Title.Trim()
                : $"{agentId} ({updatedAt.Value.ToLocalTime():MM-dd HH:mm})";

            project.AddSession(new ExternalImportSessionCandidate(
                thread.ThreadId,
                project.SourceId,
                resolvedWorktreePath,
                agentId,
                nativeSessionId,
                title,
                parsedModel,
                parsedEffort,
                updatedAt.Value));
        }

        if (rawThreads.Count == 0 && projectsById.Count > 0 && warnings.Count == 0)
        {
            // No threads is valid; leave warnings clean.
        }
    }

    private static Dictionary<string, ThreadSessionMeta> ReadThreadSessionMap(ExternalSqliteSnapshot db)
    {
        var map = new Dictionary<string, ThreadSessionMeta>(StringComparer.Ordinal);
        foreach (var table in new[] { "projection_thread_sessions", "orchestration_v2_projection_thread_sessions", "provider_session_runtime" })
        {
            if (!db.TableExists(table))
            {
                continue;
            }
            var threadIdCol = FirstExistingColumn(db, table, "thread_id");
            var providerCol = FirstExistingColumn(db, table, "provider_name", "provider");
            var sessionIdCol = FirstExistingColumn(db, table, "provider_session_id", "session_id");
            var updatedCol = FirstExistingColumn(db, table, "updated_at", "created_at");
            if (threadIdCol is null || sessionIdCol is null)
            {
                continue;
            }

            using var cmd = db.Connection.CreateCommand();
            cmd.CommandText = $"""
                SELECT {QuoteIdent(threadIdCol)},
                       {(providerCol is not null ? QuoteIdent(providerCol) : "NULL")},
                       {QuoteIdent(sessionIdCol)},
                       {(updatedCol is not null ? QuoteIdent(updatedCol) : "NULL")}
                FROM {QuoteIdent(table)}
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var threadId = reader.IsDBNull(0) ? null : reader.GetString(0);
                var provider = reader.IsDBNull(1) ? null : reader.GetString(1);
                var sessionId = reader.IsDBNull(2) ? null : reader.GetString(2);
                var updated = ExternalImportHelpers.ParseTimestamp(reader.IsDBNull(3) ? null : reader.GetValue(3));
                if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(sessionId))
                {
                    continue;
                }
                if (!map.TryGetValue(threadId, out var prev) || (updated ?? DateTimeOffset.MinValue) >= (prev.UpdatedAt ?? DateTimeOffset.MinValue))
                {
                    map[threadId] = new ThreadSessionMeta(provider, sessionId, updated);
                }
            }
        }
        return map;
    }

    private static (string? Provider, string? Model, string? Effort) ParseModelSelection(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null, null);
        }
        var trimmed = raw.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return (null, trimmed, null);
        }
        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (null, null, null);
            }
            var provider = ExternalImportHelpers.GetOptionalString(root, "provider")
                ?? ExternalImportHelpers.GetOptionalString(root, "providerName");
            var model = ExternalImportHelpers.GetOptionalString(root, "model")
                ?? ExternalImportHelpers.GetOptionalString(root, "slug");
            string? effort = null;
            if (root.TryGetProperty("options", out var optEl) && optEl.ValueKind == JsonValueKind.Object)
            {
                effort = ExternalImportHelpers.GetOptionalString(optEl, "reasoningEffort")
                    ?? ExternalImportHelpers.GetOptionalString(optEl, "effort");
            }
            effort ??= ExternalImportHelpers.GetOptionalString(root, "reasoningEffort")
                ?? ExternalImportHelpers.GetOptionalString(root, "effort");
            return (provider, model, effort);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static ExternalImportSettingsCandidate? ReadT3Settings(string userDataDirectory, List<string> warnings)
    {
        var settingsPath = Path.Combine(userDataDirectory, "settings.json");
        if (!File.Exists(settingsPath))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            Dictionary<string, string>? binaryOverrides = null;
            if (root.TryGetProperty("providerInstances", out var instancesEl) && instancesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in instancesEl.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var driver = ExternalImportHelpers.GetOptionalString(prop.Value, "driver") ?? prop.Name;
                    var agentId = ExternalImportHelpers.NormalizeAgentId(driver);
                    if (agentId is null)
                    {
                        continue;
                    }
                    if (prop.Value.TryGetProperty("config", out var cfgEl) && cfgEl.ValueKind == JsonValueKind.Object)
                    {
                        var bin = ExternalImportHelpers.GetOptionalString(cfgEl, "binaryPath");
                        if (!string.IsNullOrWhiteSpace(bin))
                        {
                            binaryOverrides ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            binaryOverrides[agentId] = bin;
                        }
                    }
                }
            }

            if (binaryOverrides is null || binaryOverrides.Count == 0)
            {
                return null;
            }
            return new ExternalImportSettingsCandidate(AgentBinaryOverrides: binaryOverrides);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            warnings.Add($"Could not read T3 Code settings.json: {ex.Message}");
            return null;
        }
    }

    private (string UserDataDirectory, string? DatabasePath)? ResolveLocation(string? customRootPath)
    {
        if (!string.IsNullOrWhiteSpace(customRootPath))
        {
            var normalized = ExternalImportHelpers.NormalizePath(customRootPath);
            if (normalized is null)
            {
                return null;
            }
            if (File.Exists(normalized) && normalized.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase))
            {
                return (Path.GetDirectoryName(normalized) ?? normalized, normalized);
            }
            if (Directory.Exists(normalized))
            {
                var direct = ProbeDirectory(normalized);
                if (direct is not null)
                {
                    return direct;
                }
                var nested = Path.Combine(normalized, "userdata");
                if (Directory.Exists(nested))
                {
                    var nestedMatch = ProbeDirectory(nested);
                    if (nestedMatch is not null)
                    {
                        return nestedMatch;
                    }
                }
            }
            return null;
        }

        foreach (var candidate in paths.GetT3CodeDataDirectories())
        {
            var normalized = ExternalImportHelpers.NormalizePath(candidate);
            if (normalized is null || !Directory.Exists(normalized))
            {
                continue;
            }
            var found = ProbeDirectory(normalized);
            if (found is not null)
            {
                return found;
            }
        }
        return null;
    }

    private static (string UserDataDirectory, string? DatabasePath)? ProbeDirectory(string directory)
    {
        var v2 = Path.Combine(directory, "statev2.sqlite");
        if (File.Exists(v2))
        {
            return (directory, v2);
        }
        var v1 = Path.Combine(directory, "state.sqlite");
        if (File.Exists(v1))
        {
            return (directory, v1);
        }
        if (File.Exists(Path.Combine(directory, "settings.json")))
        {
            return (directory, null);
        }
        return null;
    }

    private static string? FirstExistingTable(ExternalSqliteSnapshot db, params string[] names)
    {
        foreach (var name in names)
        {
            if (db.TableExists(name))
            {
                return name;
            }
        }
        return null;
    }

    private static string? FirstExistingColumn(ExternalSqliteSnapshot db, string table, params string[] names)
    {
        foreach (var name in names)
        {
            if (db.ColumnExists(table, name))
            {
                return name;
            }
        }
        return null;
    }

    private static string QuoteIdent(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private sealed record ThreadSessionMeta(string? ProviderName, string ProviderSessionId, DateTimeOffset? UpdatedAt);

    private sealed record RawThread(
        string ThreadId,
        string ProjectId,
        string? Title,
        string? Branch,
        string? WorktreePath,
        DateTimeOffset? UpdatedAt,
        DateTimeOffset? CreatedAt,
        string? ModelSelectionRaw,
        string? ProviderName,
        string? ProviderSessionId);

    private sealed class MutableProject(string sourceId, string name, string path, bool existsOnDisk)
    {
        private readonly List<ExternalImportWorkspaceCandidate> _workspaces = [];
        private readonly List<ExternalImportRunConfigCandidate> _runConfigs = [];
        private readonly List<ExternalImportSessionCandidate> _sessions = [];

        public string SourceId => sourceId;
        public string Path => path;
        public bool ExistsOnDisk => existsOnDisk;

        public void AddWorkspace(ExternalImportWorkspaceCandidate workspace, StringComparer comparer)
        {
            if (_workspaces.Any(w => comparer.Equals(w.Path, workspace.Path)))
            {
                return;
            }
            _workspaces.Add(workspace);
        }

        public void AddRunConfig(ExternalImportRunConfigCandidate config)
        {
            if (_runConfigs.Any(c =>
                string.Equals(c.Name, config.Name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Command, config.Command, StringComparison.Ordinal)))
            {
                return;
            }
            _runConfigs.Add(config);
        }

        public void AddSession(ExternalImportSessionCandidate session)
        {
            if (_sessions.Any(s =>
                string.Equals(s.AgentId, session.AgentId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(s.NativeSessionId, session.NativeSessionId, StringComparison.Ordinal)))
            {
                return;
            }
            _sessions.Add(session);
        }

        public ExternalImportProjectCandidate ToCandidate() => new(
            sourceId,
            name,
            path,
            Color: null,
            GroupSourceId: null,
            GroupName: null,
            IsFolderWorkspace: false,
            existsOnDisk,
            _workspaces.OrderByDescending(w => w.LastActivityAt ?? DateTimeOffset.MinValue).ToList(),
            _runConfigs,
            _sessions.OrderByDescending(s => s.UpdatedAt).ToList());
    }
}
