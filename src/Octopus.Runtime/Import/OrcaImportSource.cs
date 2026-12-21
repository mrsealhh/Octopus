using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.App.Common;
using Octopus.Core.Import;
using Octopus.Git;
using Octopus.Platform;

namespace Octopus.Runtime.Import;

/// <summary>
/// Read-only importer for Orca (<c>com.stablyai.orca</c>).
/// Reads <c>orca-profile-index.json</c>, <c>profiles/&lt;id&gt;/profile-state.db</c> (preferring the higher-revision
/// incremental <c>profile_state_document_parts</c> table over legacy <c>profile_state_documents</c>),
/// <c>agent-session-domain.db</c>, repository <c>orca.yaml</c> scripts, and <c>~/.orca/bots/</c>.
/// Never reads secrets, keypairs, cookies, or OAuth tokens.
/// </summary>
public sealed class OrcaImportSource(
    IExternalToolPaths paths,
    IGitService? git = null,
    PathComparer? pathComparer = null,
    TimeProvider? timeProvider = null) : IExternalToolImportSource
{
    private readonly StringComparer _pathComparer = pathComparer is not null && pathComparer.Equals("a", "A")
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public ExternalImportSourceKind Kind => ExternalImportSourceKind.Orca;

    public ExternalImportDetection Detect(string? customRootPath = null)
    {
        var resolved = ResolveRoot(customRootPath);
        if (resolved is null)
        {
            return new ExternalImportDetection(Kind, ExternalImportSourceKinds.DisplayName(Kind), false, null, []);
        }
        var profiles = DiscoverProfiles(resolved.Value.RootDirectory, resolved.Value.DirectProfileDbPath);
        return new ExternalImportDetection(
            Kind,
            ExternalImportSourceKinds.DisplayName(Kind),
            profiles.Count > 0,
            resolved.Value.RootDirectory,
            profiles);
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
        var resolved = ResolveRoot(customRootPath);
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
                ["Orca data directory was not found."],
                sessionMaxAgeDays);
        }

        var rootDir = resolved.Value.RootDirectory;
        var profiles = DiscoverProfiles(rootDir, resolved.Value.DirectProfileDbPath);
        var selectedProfile = SelectProfile(profiles, profileId);
        if (selectedProfile is null)
        {
            return new ExternalImportScanResult(
                Kind,
                rootDir,
                null,
                profiles,
                [],
                [],
                [],
                null,
                ["No Orca profile database (profile-state.db) was found."],
                sessionMaxAgeDays);
        }

        var groups = new List<ExternalImportGroupCandidate>();
        var groupsById = new Dictionary<string, ExternalImportGroupCandidate>(StringComparer.Ordinal);
        var mutableProjects = new List<MutableProject>();
        var projectsBySourceId = new Dictionary<string, MutableProject>(StringComparer.Ordinal);
        var projectsByPath = new Dictionary<string, MutableProject>(_pathComparer);
        var bots = new List<ExternalImportBotCandidate>();
        ExternalImportSettingsCandidate? settings = null;

        try
        {
            using var stateDb = ExternalSqliteSnapshot.Open(selectedProfile.DataPath);
            var orcaBotsRoot = ExternalImportHelpers.NormalizePath(ResolveOrcaBotsRoot(customRootPath));

            // Collect bot folderWorkspaceIds upfront so Orca's internal ~/.orca/bots/* backing workspaces
            // and their synthetic parent group are imported as Bots only, never duplicated as coding projects.
            var botFolderWorkspaceIds = new HashSet<string>(StringComparer.Ordinal);
            if (TryReadDocument(stateDb, "bots", out var rawBotsJson, warnings: null))
            {
                try
                {
                    using var botsDoc = JsonDocument.Parse(rawBotsJson);
                    if (botsDoc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var bEl in botsDoc.RootElement.EnumerateArray())
                        {
                            var fwId = ExternalImportHelpers.GetOptionalString(bEl, "folderWorkspaceId");
                            if (fwId is not null)
                            {
                                botFolderWorkspaceIds.Add(fwId);
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // Full bots parse below will report any malformed JSON warning.
                }
            }

            // 1. Project groups (local only, excluding Orca's internal bots parent folder group).
            var groupByParentPath = new Dictionary<string, ExternalImportGroupCandidate>(_pathComparer);
            if (TryReadDocument(stateDb, "projectGroups", out var groupsJson, warnings))
            {
                using var doc = JsonDocument.Parse(groupsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }
                        if (ExternalImportHelpers.GetOptionalString(el, "connectionId") is not null)
                        {
                            continue;
                        }
                        var id = ExternalImportHelpers.GetOptionalString(el, "id");
                        var name = ExternalImportHelpers.GetOptionalString(el, "name");
                        if (id is null || name is null)
                        {
                            continue;
                        }
                        var parentPath = ExternalImportHelpers.NormalizePath(ExternalImportHelpers.GetOptionalString(el, "parentPath"));
                        if (parentPath is not null
                            && orcaBotsRoot is not null
                            && ExternalImportHelpers.IsInsideDirectory(parentPath, orcaBotsRoot, _pathComparer))
                        {
                            continue;
                        }
                        var color = ExternalImportHelpers.NormalizeHexColor(ExternalImportHelpers.GetOptionalString(el, "color"));
                        var group = new ExternalImportGroupCandidate(id, name, color);
                        groups.Add(group);
                        groupsById[id] = group;
                        if (parentPath is not null)
                        {
                            groupByParentPath[parentPath] = group;
                        }
                    }
                }
            }

            // 2. Git repositories (`repos`).
            if (TryReadDocument(stateDb, "repos", out var reposJson, warnings))
            {
                using var doc = JsonDocument.Parse(reposJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }
                        var id = ExternalImportHelpers.GetOptionalString(el, "id");
                        var path = ExternalImportHelpers.NormalizePath(ExternalImportHelpers.GetOptionalString(el, "path"));
                        if (id is null || path is null)
                        {
                            continue;
                        }
                        if (projectsByPath.ContainsKey(path))
                        {
                            continue;
                        }

                        var name = ExternalImportHelpers.GetOptionalString(el, "displayName")
                            ?? ExternalImportHelpers.FallbackDirectoryName(path);
                        var color = ExternalImportHelpers.NormalizeHexColor(ExternalImportHelpers.GetOptionalString(el, "badgeColor"));
                        var exists = Directory.Exists(path);
                        var matchedGroup = FindGroupForPath(path, groupByParentPath);

                        var proj = new MutableProject(
                            id,
                            name,
                            path,
                            color,
                            matchedGroup?.SourceId,
                            matchedGroup?.Name,
                            isFolderWorkspace: false,
                            existsOnDisk: exists);

                        // Extract hookSettings.scripts.
                        if (el.TryGetProperty("hookSettings", out var hooksEl)
                            && hooksEl.ValueKind == JsonValueKind.Object
                            && hooksEl.TryGetProperty("scripts", out var scriptsEl)
                            && scriptsEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in scriptsEl.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == JsonValueKind.String)
                                {
                                    var cmd = prop.Value.GetString()?.Trim();
                                    if (!string.IsNullOrWhiteSpace(cmd))
                                    {
                                        proj.AddRunConfig(new ExternalImportRunConfigCandidate(
                                            ExternalImportHelpers.FormatScriptName(prop.Name),
                                            cmd));
                                    }
                                }
                            }
                        }

                        // Merge scripts from repo's orca.yaml if present.
                        if (exists)
                        {
                            foreach (var script in ExternalImportHelpers.ReadOrcaYamlScripts(path))
                            {
                                proj.AddRunConfig(script);
                            }
                        }

                        mutableProjects.Add(proj);
                        projectsBySourceId[id] = proj;
                        projectsByPath[path] = proj;
                    }
                }
            }

            // 3. Non-git folder workspaces (`folderWorkspaces`, local & non-archived).
            if (TryReadDocument(stateDb, "folderWorkspaces", out var foldersJson, warnings))
            {
                using var doc = JsonDocument.Parse(foldersJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }
                        if (ExternalImportHelpers.GetOptionalString(el, "connectionId") is not null)
                        {
                            continue;
                        }
                        if (ExternalImportHelpers.TryGetBool(el, "isArchived", out var archived) && archived)
                        {
                            continue;
                        }
                        var id = ExternalImportHelpers.GetOptionalString(el, "id");
                        var path = ExternalImportHelpers.NormalizePath(ExternalImportHelpers.GetOptionalString(el, "folderPath"));
                        if (id is null || path is null)
                        {
                            continue;
                        }
                        // Skip Orca bot backing folders (~/.orca/bots/*); they are imported as Bots instead.
                        if (botFolderWorkspaceIds.Contains(id)
                            || (orcaBotsRoot is not null && ExternalImportHelpers.IsInsideDirectory(path, orcaBotsRoot, _pathComparer)))
                        {
                            continue;
                        }
                        if (projectsByPath.TryGetValue(path, out var existingProj))
                        {
                            // Still register folder alias so agent sessions targeting `folder:<id>` resolve to it.
                            projectsBySourceId[id] = existingProj;
                            projectsBySourceId["folder:" + id] = existingProj;
                            continue;
                        }

                        var groupId = ExternalImportHelpers.GetOptionalString(el, "projectGroupId");
                        var groupName = groupId is not null && groupsById.TryGetValue(groupId, out var grp) ? grp.Name : null;
                        var name = ExternalImportHelpers.GetOptionalString(el, "name")
                            ?? ExternalImportHelpers.FallbackDirectoryName(path);

                        var proj = new MutableProject(
                            id,
                            name,
                            path,
                            color: null,
                            groupId,
                            groupName,
                            isFolderWorkspace: true,
                            existsOnDisk: Directory.Exists(path));

                        mutableProjects.Add(proj);
                        projectsBySourceId[id] = proj;
                        projectsBySourceId["folder:" + id] = proj;
                        projectsByPath[path] = proj;
                    }
                }
            }

            // 4. Git worktrees (`worktreeMeta`, preferring incremental parts when newer than document blob).
            var worktreeMetaMap = ReadMapDomain(stateDb, "worktreeMeta", warnings);
            var branchCacheByRepo = new Dictionary<string, Dictionary<string, string>>(_pathComparer);

            foreach (var (wtKey, wtJson) in worktreeMetaMap)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sepIndex = wtKey.IndexOf("::", StringComparison.Ordinal);
                if (sepIndex <= 0 || sepIndex + 2 >= wtKey.Length)
                {
                    continue;
                }
                var repoId = wtKey[..sepIndex];
                var wtPath = ExternalImportHelpers.NormalizePath(wtKey[(sepIndex + 2)..]);
                if (wtPath is null || !projectsBySourceId.TryGetValue(repoId, out var parentProj))
                {
                    continue;
                }
                // Skip the main repository checkout itself.
                if (_pathComparer.Equals(wtPath, parentProj.Path))
                {
                    continue;
                }

                try
                {
                    using var wtDoc = JsonDocument.Parse(wtJson);
                    var el = wtDoc.RootElement;
                    if (el.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var hostId = ExternalImportHelpers.GetOptionalString(el, "hostId");
                    if (hostId is not null && !string.Equals(hostId, "local", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var exists = Directory.Exists(wtPath);
                    string? branch = null;
                    if (exists && parentProj.ExistsOnDisk)
                    {
                        if (!branchCacheByRepo.TryGetValue(parentProj.Path, out var branchMap))
                        {
                            branchMap = await ExternalImportHelpers.ResolveGitWorktreeBranchesAsync(
                                git,
                                parentProj.Path,
                                _pathComparer,
                                cancellationToken).ConfigureAwait(false);
                            branchCacheByRepo[parentProj.Path] = branchMap;
                        }
                        branchMap.TryGetValue(wtPath, out branch);
                    }

                    var displayName = ExternalImportHelpers.GetOptionalString(el, "displayName");
                    var effectiveBranch = branch ?? displayName ?? ExternalImportHelpers.FallbackDirectoryName(wtPath);
                    var effectiveName = displayName ?? effectiveBranch;
                    var lastActivity = el.TryGetProperty("lastActivityAt", out var laEl)
                        ? ExternalImportHelpers.ParseTimestamp(laEl)
                        : null;

                    parentProj.AddWorkspace(new ExternalImportWorkspaceCandidate(
                        wtKey,
                        parentProj.SourceId,
                        effectiveName,
                        effectiveBranch,
                        wtPath,
                        exists,
                        AlreadyInOctopus: false,
                        LastActivityAt: lastActivity), _pathComparer);
                }
                catch (JsonException)
                {
                    warnings.Add($"Skipped malformed Orca worktree metadata entry '{wtKey}'.");
                }
            }

            // 5. Orca Bots (`bots` + ~/.orca/bots/<folder>).
            if (TryReadDocument(stateDb, "bots", out var botsJson, warnings))
            {
                using var doc = JsonDocument.Parse(botsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }
                        var hostId = ExternalImportHelpers.GetOptionalString(el, "hostId");
                        if (hostId is not null && !string.Equals(hostId, "local", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        var id = ExternalImportHelpers.GetOptionalString(el, "id");
                        var name = ExternalImportHelpers.GetOptionalString(el, "name");
                        if (id is null || name is null)
                        {
                            continue;
                        }

                        var folder = ExternalImportHelpers.GetOptionalString(el, "folder") ?? Slugify(name);
                        var agentId = ExternalImportHelpers.NormalizeAgentId(ExternalImportHelpers.GetOptionalString(el, "agent")) ?? "claude";
                        string? model = null;
                        if (el.TryGetProperty("launch", out var launchEl) && launchEl.ValueKind == JsonValueKind.Object)
                        {
                            model = ExternalImportHelpers.GetOptionalString(launchEl, "model");
                        }

                        var paused = ExternalImportHelpers.TryGetBool(el, "paused", out var pVal) && pVal;
                        var notifyPerm = true;
                        var notifyDone = true;
                        var notifyFail = true;
                        if (el.TryGetProperty("notifications", out var notifEl) && notifEl.ValueKind == JsonValueKind.Object)
                        {
                            if (ExternalImportHelpers.TryGetBool(notifEl, "needsPermission", out var np)) notifyPerm = np;
                            if (ExternalImportHelpers.TryGetBool(notifEl, "taskComplete", out var tc)) notifyDone = tc;
                            if (ExternalImportHelpers.TryGetBool(notifEl, "couldNotFinish", out var cf)) notifyFail = cf;
                        }

                        var botHome = !string.IsNullOrWhiteSpace(orcaBotsRoot)
                            ? Path.Combine(orcaBotsRoot, folder)
                            : null;
                        var homeExists = botHome is not null && Directory.Exists(botHome);
                        var hasSoul = homeExists && File.Exists(Path.Combine(botHome!, "SOUL.md"));
                        var hasMemory = homeExists && File.Exists(Path.Combine(botHome!, "MEMORY.md"));
                        var memoryDir = homeExists ? Path.Combine(botHome!, "memory") : null;
                        var memoryFileCount = memoryDir is not null && Directory.Exists(memoryDir)
                            ? SafeCountFiles(memoryDir)
                            : 0;

                        bots.Add(new ExternalImportBotCandidate(
                            id,
                            name,
                            Slugify(folder),
                            agentId,
                            model,
                            "#5b5bd6",
                            paused,
                            notifyPerm,
                            notifyDone,
                            notifyFail,
                            homeExists ? botHome : null,
                            hasSoul,
                            hasMemory,
                            memoryFileCount));
                    }
                }
            }

            // 6. Optional user preferences (`settings`).
            if (TryReadDocument(stateDb, "settings", out var settingsJson, warnings))
            {
                settings = ParseOrcaSettings(settingsJson, warnings);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or JsonException)
        {
            warnings.Add($"Failed to read Orca profile database: {ex.Message}");
        }

        // 7. Recent active Agent sessions from `agent-session-domain.db` (past N days, native session id required).
        var sessionDbPath = Path.Combine(rootDir, "agent-session-domain.db");
        if (File.Exists(sessionDbPath) && sessionMaxAgeDays > 0)
        {
            ReadOrcaSessions(
                sessionDbPath,
                rootDir,
                sessionMaxAgeDays,
                projectsBySourceId,
                projectsByPath,
                warnings);
        }

        var finalProjects = mutableProjects
            .Select(p => p.ToCandidate())
            .ToList();

        return new ExternalImportScanResult(
            Kind,
            rootDir,
            selectedProfile.Id,
            profiles,
            groups,
            finalProjects,
            bots,
            settings,
            warnings,
            sessionMaxAgeDays);
    }

    private void ReadOrcaSessions(
        string sessionDbPath,
        string orcaRootDir,
        int sessionMaxAgeDays,
        Dictionary<string, MutableProject> projectsBySourceId,
        Dictionary<string, MutableProject> projectsByPath,
        List<string> warnings)
    {
        var cutoff = _timeProvider.GetUtcNow().AddDays(-sessionMaxAgeDays);
        try
        {
            using var sessionDb = ExternalSqliteSnapshot.Open(sessionDbPath);
            if (!sessionDb.TableExists("agent_session_records"))
            {
                return;
            }

            var hasAdoptedNative = sessionDb.ColumnExists("agent_session_records", "adopted_native_id");
            using var cmd = sessionDb.Connection.CreateCommand();
            cmd.CommandText = hasAdoptedNative
                ? "SELECT session_id, record_json, adopted_native_id FROM agent_session_records"
                : "SELECT session_id, record_json, NULL FROM agent_session_records";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var sessionId = reader.IsDBNull(0) ? null : reader.GetString(0);
                var recordJson = reader.IsDBNull(1) ? null : reader.GetString(1);
                var adoptedNativeId = reader.IsDBNull(2) ? null : reader.GetString(2);
                if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(recordJson))
                {
                    continue;
                }

                try
                {
                    using var doc = JsonDocument.Parse(recordJson);
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    // Skip non-local sessions.
                    if (!root.TryGetProperty("location", out var locEl) || locEl.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    var execHost = ExternalImportHelpers.GetOptionalString(locEl, "executionHostId");
                    if (execHost is not null && !string.Equals(execHost, "local", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    // Skip sessions bound to Orca's internal runtime home (would break if Orca is uninstalled).
                    if (root.TryGetProperty("accountHome", out var acctEl) && acctEl.ValueKind == JsonValueKind.Object)
                    {
                        var acctPath = ExternalImportHelpers.GetOptionalString(acctEl, "path");
                        if (acctPath is not null && ExternalImportHelpers.IsInsideDirectory(acctPath, orcaRootDir, _pathComparer))
                        {
                            continue;
                        }
                    }

                    var updatedAt = (root.TryGetProperty("updatedAt", out var updEl) ? ExternalImportHelpers.ParseTimestamp(updEl) : null)
                        ?? (root.TryGetProperty("createdAt", out var crEl) ? ExternalImportHelpers.ParseTimestamp(crEl) : null);
                    if (updatedAt is null || updatedAt.Value < cutoff)
                    {
                        continue;
                    }

                    var nativeId = !string.IsNullOrWhiteSpace(adoptedNativeId)
                        ? adoptedNativeId.Trim()
                        : ExtractNativeSessionId(root);
                    if (string.IsNullOrWhiteSpace(nativeId))
                    {
                        continue;
                    }

                    var agentId = ExternalImportHelpers.NormalizeAgentId(ExternalImportHelpers.GetOptionalString(root, "provider"));
                    if (agentId is null)
                    {
                        continue;
                    }

                    var workspaceId = ExternalImportHelpers.GetOptionalString(locEl, "workspaceId");
                    if (workspaceId is null)
                    {
                        continue;
                    }

                    if (!TryResolveSessionTarget(workspaceId, projectsBySourceId, projectsByPath, out var targetProject, out var targetWorkspacePath))
                    {
                        continue;
                    }

                    string? model = null;
                    string? effort = null;
                    if (root.TryGetProperty("options", out var optEl) && optEl.ValueKind == JsonValueKind.Object)
                    {
                        model = ExternalImportHelpers.GetOptionalString(optEl, "model");
                        effort = ExternalImportHelpers.GetOptionalString(optEl, "effort");
                    }

                    var title = ExternalImportHelpers.GetOptionalString(root, "conversationName")
                        ?? $"{agentId} ({updatedAt.Value.ToLocalTime():MM-dd HH:mm})";

                    targetProject.AddSession(new ExternalImportSessionCandidate(
                        sessionId,
                        targetProject.SourceId,
                        targetWorkspacePath,
                        agentId,
                        nativeId,
                        title,
                        model,
                        effort,
                        updatedAt.Value));
                }
                catch (JsonException)
                {
                    // Skip malformed session row without failing the scan.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            warnings.Add($"Failed to read Orca agent sessions database: {ex.Message}");
        }
    }

    private bool TryResolveSessionTarget(
        string workspaceId,
        Dictionary<string, MutableProject> projectsBySourceId,
        Dictionary<string, MutableProject> projectsByPath,
        out MutableProject project,
        out string? workspacePath)
    {
        var sepIndex = workspaceId.IndexOf("::", StringComparison.Ordinal);
        if (sepIndex > 0 && sepIndex + 2 < workspaceId.Length)
        {
            var repoId = workspaceId[..sepIndex];
            var path = ExternalImportHelpers.NormalizePath(workspaceId[(sepIndex + 2)..]);
            if (projectsBySourceId.TryGetValue(repoId, out var byId))
            {
                project = byId;
                workspacePath = path is not null && !_pathComparer.Equals(path, byId.Path) ? path : null;
                return true;
            }
            if (path is not null && projectsByPath.TryGetValue(path, out var byPath))
            {
                project = byPath;
                workspacePath = null;
                return true;
            }
        }
        else if (projectsBySourceId.TryGetValue(workspaceId, out var folderProj))
        {
            project = folderProj;
            workspacePath = null;
            return true;
        }

        project = null!;
        workspacePath = null;
        return false;
    }

    private static string? ExtractNativeSessionId(JsonElement root)
    {
        if (!root.TryGetProperty("providerHandleChain", out var chain)
            || chain.ValueKind != JsonValueKind.Array
            || chain.GetArrayLength() == 0)
        {
            return null;
        }
        for (var i = chain.GetArrayLength() - 1; i >= 0; i--)
        {
            var link = chain[i];
            if (link.ValueKind != JsonValueKind.Object
                || !link.TryGetProperty("handle", out var handle)
                || handle.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var id = ExternalImportHelpers.GetOptionalString(handle, "nativeId")
                ?? ExternalImportHelpers.GetOptionalString(handle, "sessionId")
                ?? ExternalImportHelpers.GetOptionalString(handle, "threadId");
            if (id is not null)
            {
                return id;
            }
        }
        return null;
    }

    private static ExternalImportSettingsCandidate? ParseOrcaSettings(string settingsJson, List<string> warnings)
    {
        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var theme = ExternalImportHelpers.NormalizeTheme(ExternalImportHelpers.GetOptionalString(root, "theme"));
            var language = ExternalImportHelpers.NormalizeLanguage(ExternalImportHelpers.GetOptionalString(root, "uiLanguage"));
            var termFont = ExternalImportHelpers.GetOptionalString(root, "terminalFontFamily");
            double? termSize = ExternalImportHelpers.TryGetDouble(root, "terminalFontSize", out var fs) && fs is >= 8 and <= 36 ? fs : null;
            double? termLineHeight = ExternalImportHelpers.TryGetDouble(root, "terminalLineHeight", out var lh) && lh is >= 0.8 and <= 2.5 ? lh : null;
            var termShell = ExternalImportHelpers.GetOptionalString(root, "terminalDefaultShell");
            var defaultAgent = ExternalImportHelpers.NormalizeAgentId(ExternalImportHelpers.GetOptionalString(root, "defaultTuiAgent"));

            bool? cleanMerged = null;
            bool? cleanUnchanged = null;
            bool? cleanInactive = null;
            int? cleanInactiveDays = null;
            if (root.TryGetProperty("workspaceCleanupPolicy", out var policy) && policy.ValueKind == JsonValueKind.Object)
            {
                if (policy.TryGetProperty("merged", out var m) && ExternalImportHelpers.TryGetBool(m, "enabled", out var me))
                {
                    cleanMerged = me;
                }
                if (policy.TryGetProperty("unchanged", out var u) && ExternalImportHelpers.TryGetBool(u, "enabled", out var ue))
                {
                    cleanUnchanged = ue;
                }
                if (policy.TryGetProperty("inactive", out var inac) && inac.ValueKind == JsonValueKind.Object)
                {
                    if (ExternalImportHelpers.TryGetBool(inac, "enabled", out var ie))
                    {
                        cleanInactive = ie;
                    }
                    if (ExternalImportHelpers.TryGetInt32(inac, "afterDays", out var days) && days is >= 1 and <= 365)
                    {
                        cleanInactiveDays = days;
                    }
                }
            }

            Dictionary<string, string>? binaryOverrides = null;
            if (root.TryGetProperty("agentCmdOverrides", out var cmdOverrides) && cmdOverrides.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in cmdOverrides.EnumerateObject())
                {
                    var agentId = ExternalImportHelpers.NormalizeAgentId(prop.Name);
                    var cmd = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString()?.Trim() : null;
                    if (agentId is not null && !string.IsNullOrWhiteSpace(cmd))
                    {
                        binaryOverrides ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        binaryOverrides[agentId] = cmd;
                    }
                }
            }

            Dictionary<string, IReadOnlyList<string>>? extraArgs = null;
            if (root.TryGetProperty("agentDefaultArgs", out var argsObj) && argsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in argsObj.EnumerateObject())
                {
                    var agentId = ExternalImportHelpers.NormalizeAgentId(prop.Name);
                    if (agentId is null)
                    {
                        continue;
                    }
                    var parsedArgs = ExtractArgs(prop.Value);
                    if (parsedArgs.Count > 0)
                    {
                        extraArgs ??= new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                        extraArgs[agentId] = parsedArgs;
                    }
                }
            }

            var candidate = new ExternalImportSettingsCandidate(
                Theme: theme,
                Language: language,
                TerminalFontFamily: termFont,
                TerminalFontSize: termSize,
                TerminalLineHeight: termLineHeight,
                TerminalShell: termShell,
                DefaultAgentId: defaultAgent,
                CleanupDeleteMerged: cleanMerged,
                CleanupDeleteUnchanged: cleanUnchanged,
                CleanupDeleteInactive: cleanInactive,
                CleanupInactiveDays: cleanInactiveDays,
                AgentBinaryOverrides: binaryOverrides,
                AgentExtraArgs: extraArgs);
            return candidate.HasAnyValue ? candidate : null;
        }
        catch (JsonException ex)
        {
            warnings.Add($"Could not parse Orca settings: {ex.Message}");
            return null;
        }
    }

    private static IReadOnlyList<string> ExtractArgs(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in element.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        list.Add(s);
                    }
                }
            }
            return list;
        }
        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                return raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }
        }
        return [];
    }

    private static bool TryReadDocument(ExternalSqliteSnapshot db, string domain, out string payload, List<string>? warnings)
    {
        payload = "";
        if (!db.TableExists("profile_state_documents"))
        {
            return false;
        }
        try
        {
            using var cmd = db.Connection.CreateCommand();
            cmd.CommandText = "SELECT payload FROM profile_state_documents WHERE domain = $domain LIMIT 1";
            cmd.Parameters.AddWithValue("$domain", domain);
            if (cmd.ExecuteScalar() is string s && !string.IsNullOrWhiteSpace(s))
            {
                payload = s;
                return true;
            }
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            warnings?.Add($"Failed to read Orca domain '{domain}': {ex.Message}");
        }
        return false;
    }

    /// <summary>
    /// Reads a key-value map domain (such as <c>worktreeMeta</c>), choosing <c>profile_state_document_parts</c>
    /// whenever its revision is greater than or equal to the legacy <c>profile_state_documents</c> revision.
    /// </summary>
    private static Dictionary<string, string> ReadMapDomain(ExternalSqliteSnapshot db, string domain, List<string> warnings)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        long? docRev = null;
        string? docPayload = null;

        if (db.TableExists("profile_state_documents"))
        {
            using var cmd = db.Connection.CreateCommand();
            cmd.CommandText = "SELECT revision, payload FROM profile_state_documents WHERE domain = $domain LIMIT 1";
            cmd.Parameters.AddWithValue("$domain", domain);
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                docRev = reader.IsDBNull(0) ? 0L : reader.GetInt64(0);
                docPayload = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        long? partsRev = null;
        if (db.TableExists("profile_state_document_parts_meta") && db.TableExists("profile_state_document_parts"))
        {
            using var cmd = db.Connection.CreateCommand();
            cmd.CommandText = "SELECT revision FROM profile_state_document_parts_meta WHERE domain = $domain LIMIT 1";
            cmd.Parameters.AddWithValue("$domain", domain);
            if (cmd.ExecuteScalar() is long r)
            {
                partsRev = r;
            }
        }

        if (partsRev is not null && (docRev is null || partsRev.Value >= docRev.Value))
        {
            using var cmd = db.Connection.CreateCommand();
            cmd.CommandText = "SELECT part_key, payload FROM profile_state_document_parts WHERE domain = $domain ORDER BY ordinal";
            cmd.Parameters.AddWithValue("$domain", domain);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var rawKey = reader.IsDBNull(0) ? null : reader.GetString(0);
                var partPayload = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (string.IsNullOrWhiteSpace(rawKey) || string.IsNullOrWhiteSpace(partPayload))
                {
                    continue;
                }
                var key = UnwrapSinglePartKey(rawKey);
                if (key is not null)
                {
                    result[key] = partPayload;
                }
            }
            if (result.Count > 0)
            {
                return result;
            }
        }

        if (!string.IsNullOrWhiteSpace(docPayload))
        {
            try
            {
                using var doc = JsonDocument.Parse(docPayload);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        result[prop.Name] = prop.Value.GetRawText();
                    }
                }
            }
            catch (JsonException ex)
            {
                warnings.Add($"Failed to parse Orca domain '{domain}': {ex.Message}");
            }
        }

        return result;
    }

    private static string? UnwrapSinglePartKey(string rawKey)
    {
        try
        {
            var node = JsonNode.Parse(rawKey);
            if (node is JsonArray { Count: 1 } arr && arr[0]?.GetValue<string>() is { Length: > 0 } key)
            {
                return key;
            }
        }
        catch (JsonException)
        {
            // Fall through to raw string.
        }
        return rawKey.Length > 0 ? rawKey : null;
    }

    private ExternalImportGroupCandidate? FindGroupForPath(
        string projectPath,
        Dictionary<string, ExternalImportGroupCandidate> groupByParentPath)
    {
        var parent = Path.GetDirectoryName(projectPath);
        if (parent is not null && groupByParentPath.TryGetValue(parent, out var exact))
        {
            return exact;
        }
        return null;
    }

    private (string RootDirectory, string? DirectProfileDbPath)? ResolveRoot(string? customRootPath)
    {
        if (!string.IsNullOrWhiteSpace(customRootPath))
        {
            var normalized = ExternalImportHelpers.NormalizePath(customRootPath);
            if (normalized is null)
            {
                return null;
            }
            if (File.Exists(normalized) && string.Equals(Path.GetFileName(normalized), "profile-state.db", StringComparison.OrdinalIgnoreCase))
            {
                var profileDir = Path.GetDirectoryName(normalized) ?? normalized;
                var maybeProfiles = Path.GetDirectoryName(profileDir);
                var rootDir = maybeProfiles is not null && string.Equals(Path.GetFileName(maybeProfiles), "profiles", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(maybeProfiles) ?? profileDir
                    : profileDir;
                return (rootDir, normalized);
            }
            if (Directory.Exists(normalized))
            {
                var directDb = Path.Combine(normalized, "profile-state.db");
                if (File.Exists(directDb))
                {
                    return (normalized, directDb);
                }
                if (HasOrcaData(normalized))
                {
                    return (normalized, null);
                }
            }
            return null;
        }

        foreach (var dir in paths.GetOrcaDataDirectories())
        {
            var normalized = ExternalImportHelpers.NormalizePath(dir);
            if (normalized is not null && Directory.Exists(normalized) && HasOrcaData(normalized))
            {
                return (normalized, null);
            }
        }
        return null;
    }

    private static bool HasOrcaData(string dir)
    {
        if (File.Exists(Path.Combine(dir, "orca-profile-index.json")))
        {
            return true;
        }
        var profilesDir = Path.Combine(dir, "profiles");
        if (!Directory.Exists(profilesDir))
        {
            return false;
        }
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(profilesDir))
            {
                if (File.Exists(Path.Combine(sub, "profile-state.db")))
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        return false;
    }

    private static IReadOnlyList<ExternalImportProfileInfo> DiscoverProfiles(string rootDirectory, string? directProfileDbPath)
    {
        var results = new List<ExternalImportProfileInfo>();
        if (directProfileDbPath is not null && File.Exists(directProfileDbPath))
        {
            var id = Path.GetFileName(Path.GetDirectoryName(directProfileDbPath)) ?? "default";
            results.Add(new ExternalImportProfileInfo(id, id, true, directProfileDbPath));
            return results;
        }

        var indexPath = Path.Combine(rootDirectory, "orca-profile-index.json");
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(indexPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
                var root = doc.RootElement;
                var activeId = ExternalImportHelpers.GetOptionalString(root, "activeProfileId");
                if (root.TryGetProperty("profiles", out var profilesEl) && profilesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in profilesEl.EnumerateArray())
                    {
                        var id = ExternalImportHelpers.GetOptionalString(p, "id");
                        if (id is null)
                        {
                            continue;
                        }
                        var dbPath = Path.Combine(rootDirectory, "profiles", id, "profile-state.db");
                        if (!File.Exists(dbPath))
                        {
                            continue;
                        }
                        var name = ExternalImportHelpers.GetOptionalString(p, "name") ?? id;
                        var isActive = activeId is not null && string.Equals(id, activeId, StringComparison.OrdinalIgnoreCase);
                        results.Add(new ExternalImportProfileInfo(id, name, isActive, dbPath));
                        seenIds.Add(id);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // Fall back to directory enumeration below.
            }
        }

        var profilesDir = Path.Combine(rootDirectory, "profiles");
        if (Directory.Exists(profilesDir))
        {
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(profilesDir))
                {
                    var id = Path.GetFileName(sub);
                    if (string.IsNullOrWhiteSpace(id) || seenIds.Contains(id))
                    {
                        continue;
                    }
                    var dbPath = Path.Combine(sub, "profile-state.db");
                    if (File.Exists(dbPath))
                    {
                        results.Add(new ExternalImportProfileInfo(id, id, results.Count == 0, dbPath));
                        seenIds.Add(id);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ignore unreadable profiles directory.
            }
        }

        return results;
    }

    private static ExternalImportProfileInfo? SelectProfile(IReadOnlyList<ExternalImportProfileInfo> profiles, string? profileId)
    {
        if (profiles.Count == 0)
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(profileId))
        {
            return profiles.FirstOrDefault(p => string.Equals(p.Id, profileId.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? profiles.FirstOrDefault(p => p.IsActive)
                ?? profiles[0];
        }
        return profiles.FirstOrDefault(p => p.IsActive) ?? profiles[0];
    }

    private string ResolveOrcaBotsRoot(string? customRootPath)
    {
        if (!string.IsNullOrWhiteSpace(customRootPath))
        {
            var normalized = ExternalImportHelpers.NormalizePath(customRootPath);
            if (normalized is not null)
            {
                var siblingBots = Path.Combine(normalized, "bots");
                if (Directory.Exists(siblingBots))
                {
                    return siblingBots;
                }
            }
        }
        return paths.GetOrcaBotsDirectory();
    }

    private static int SafeCountFiles(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string Slugify(string value)
    {
        var chars = value.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var slug = new string(chars).Trim('-');
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }
        return slug.Length == 0 ? "bot" : slug;
    }

    private sealed class MutableProject(
        string sourceId,
        string name,
        string path,
        string? color,
        string? groupSourceId,
        string? groupName,
        bool isFolderWorkspace,
        bool existsOnDisk)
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
            color,
            groupSourceId,
            groupName,
            isFolderWorkspace,
            existsOnDisk,
            _workspaces.OrderByDescending(w => w.LastActivityAt ?? DateTimeOffset.MinValue).ToList(),
            _runConfigs,
            _sessions.OrderByDescending(s => s.UpdatedAt).ToList());
    }
}
