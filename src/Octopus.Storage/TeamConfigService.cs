using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Common;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>
/// Loads, validates, SHA-256 trust-gates, merges, and exports project-scoped <c>.octopus/team.json</c> configuration.
/// </summary>
public sealed class TeamConfigService : ITeamConfigService
{
    private const long MaxTeamConfigBytes = 2 * 1024 * 1024;

    private readonly ISettingsStore _settings;
    private readonly ISecretStore? _secrets;
    private readonly Func<string, string?> _envReader;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, TeamCloudConfigSnapshot> _cloudConfigs = new(StringComparer.Ordinal);

    public TeamConfigService(
        ISettingsStore settings,
        ISecretStore? secrets = null,
        Func<string, string?>? envReader = null)
    {
        _settings = settings;
        _secrets = secrets;
        _envReader = envReader ?? Environment.GetEnvironmentVariable;
    }

    public event EventHandler? Changed;

    public void SetTeamCloudConfig(TeamCloudConfigSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(snapshot.TeamId)) return;
        _cloudConfigs[snapshot.TeamId.Trim()] = snapshot;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ClearTeamCloudConfig(string teamId)
    {
        if (string.IsNullOrWhiteSpace(teamId)) return;
        if (_cloudConfigs.TryRemove(teamId.Trim(), out _))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public TeamCloudConfigSnapshot? GetTeamCloudConfig(string? teamId)
    {
        if (string.IsNullOrWhiteSpace(teamId)) return null;
        return _cloudConfigs.TryGetValue(teamId.Trim(), out var snapshot) ? snapshot : null;
    }

    public TeamEnforcedPolicy? ResolveEnforcedPolicy(Project? project) =>
        GetTeamCloudConfig(project?.TeamId)?.EnforcedPolicy;

    public TeamConfigLoadResult Load(Project? project, string? activeWorkspacePath = null)
    {
        if (project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return TeamConfigLoadResult.Empty;
        }

        var candidateWorkspace = !string.IsNullOrWhiteSpace(activeWorkspacePath)
            ? activeWorkspacePath
            : RunConfigurationPaths.ResolveTargetWorkspace(project, workspaceId: null)?.Path;

        return LoadFromRoot(candidateWorkspace, project.Path, ResolveTrustKey(project));
    }

    public TeamConfigLoadResult LoadFromRoot(string? workspaceRoot, string? fallbackProjectRoot = null, string? trustKey = null)
    {
        var (filePath, effectiveRoot) = ResolveTeamConfigFile(workspaceRoot, fallbackProjectRoot);
        if (filePath is null || effectiveRoot is null)
        {
            return TeamConfigLoadResult.Empty;
        }

        var resolvedTrustKey = !string.IsNullOrWhiteSpace(trustKey)
            ? trustKey.Trim()
            : NormalizeTrustKeyPath(fallbackProjectRoot ?? effectiveRoot);

        TeamConfigDocument? raw;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length == 0)
            {
                return TeamConfigLoadResult.Empty;
            }
            if (info.Length > MaxTeamConfigBytes)
            {
                return InvalidResult(
                    filePath,
                    effectiveRoot,
                    resolvedTrustKey,
                    new TeamConfigWarning(
                        TeamConfigWarningKind.InvalidJson,
                        TeamConfigDocument.RelativeFilePath,
                        ".octopus/team.json exceeds maximum allowed size and was ignored."));
            }

            var json = File.ReadAllText(filePath, Encoding.UTF8);
            raw = JsonSerializer.Deserialize(json, TeamConfigJsonContext.Default.TeamConfigDocument);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return InvalidResult(
                filePath,
                effectiveRoot,
                resolvedTrustKey,
                new TeamConfigWarning(
                    TeamConfigWarningKind.InvalidJson,
                    TeamConfigDocument.RelativeFilePath,
                    $"Could not read .octopus/team.json: {ex.Message}"));
        }

        if (raw is null)
        {
            return InvalidResult(
                filePath,
                effectiveRoot,
                resolvedTrustKey,
                new TeamConfigWarning(
                    TeamConfigWarningKind.InvalidJson,
                    TeamConfigDocument.RelativeFilePath,
                    ".octopus/team.json is empty or null."));
        }

        if (raw.SchemaVersion != TeamConfigDocument.CurrentSchemaVersion)
        {
            return InvalidResult(
                filePath,
                effectiveRoot,
                resolvedTrustKey,
                new TeamConfigWarning(
                    TeamConfigWarningKind.SchemaVersionUnsupported,
                    "schemaVersion",
                    $"Unsupported .octopus/team.json schemaVersion {raw.SchemaVersion} (expected {TeamConfigDocument.CurrentSchemaVersion})."));
        }

        var warnings = new List<TeamConfigWarning>();

        // 1. Non-executable defaults: defaultAgentId, agentDefaults, sandbox
        var defaultAgentId = SanitizeSimpleIdentifier(raw.DefaultAgentId, "defaultAgentId", warnings);
        var agentDefaults = SanitizeAgentDefaults(raw.AgentDefaults, warnings);
        var sandbox = SanitizeSandbox(raw.Sandbox, warnings);

        // 2. Executable surface: mcpServers + runConfigurations
        var mcpServers = SanitizeMcpServers(raw.McpServers, effectiveRoot, warnings);
        var runConfigs = SanitizeRunConfigurations(raw.RunConfigurations, effectiveRoot, warnings);

        // 3. Canonical SHA-256 Workspace Trust check
        var hasExecutable = mcpServers.Count > 0 || runConfigs.Count > 0;
        var executableHash = hasExecutable ? ComputeExecutableHash(mcpServers, runConfigs) : null;
        var isTrusted = !hasExecutable || IsTrusted(resolvedTrustKey, executableHash);
        var requiresTrust = hasExecutable && !isTrusted;

        return new TeamConfigLoadResult(
            Exists: true,
            IsValid: true,
            FilePath: filePath,
            EffectiveRoot: effectiveRoot,
            TrustKey: resolvedTrustKey,
            DefaultAgentId: defaultAgentId,
            AgentDefaults: agentDefaults,
            Sandbox: sandbox,
            AllMcpServers: mcpServers,
            AllRunConfigurations: runConfigs,
            IsTrusted: isTrusted,
            RequiresTrust: requiresTrust,
            ExecutableHash: executableHash,
            Warnings: warnings);
    }

    public bool IsTrusted(string trustKey, string? executableHash)
    {
        if (string.IsNullOrWhiteSpace(trustKey) || string.IsNullOrWhiteSpace(executableHash))
        {
            return false;
        }
        var map = _settings.Current.TrustedTeamConfigHashes;
        if (map is null || !map.TryGetValue(trustKey.Trim(), out var approved) || string.IsNullOrWhiteSpace(approved))
        {
            return false;
        }
        return FixedTimeEqualsHex(approved, executableHash);
    }

    public void ApproveTrust(string trustKey, string executableHash)
    {
        if (string.IsNullOrWhiteSpace(trustKey) || string.IsNullOrWhiteSpace(executableHash))
        {
            return;
        }
        var key = trustKey.Trim();
        var hash = executableHash.Trim().ToLowerInvariant();
        _settings.Update(s => s.TrustedTeamConfigHashes[key] = hash);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ApproveTrust(Project project, string executableHash)
    {
        ArgumentNullException.ThrowIfNull(project);
        ApproveTrust(ResolveTrustKey(project), executableHash);
    }

    public void RevokeTrust(string trustKey)
    {
        if (string.IsNullOrWhiteSpace(trustKey)) return;
        var key = trustKey.Trim();
        var removed = false;
        _settings.Update(s => removed = s.TrustedTeamConfigHashes.Remove(key));
        if (removed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RevokeTrust(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);
        RevokeTrust(ResolveTrustKey(project));
    }

    public IReadOnlyList<McpServerRecord> ResolveEffectiveMcpServers(
        Project? project,
        string? activeWorkspacePath = null,
        bool resolvePlaceholders = true)
    {
        var userServers = _settings.Current.Agents.McpServers ?? [];
        var loaded = Load(project, activeWorkspacePath);
        var trustedTeam = loaded.TrustedMcpServers;
        var cloudSnapshot = GetTeamCloudConfig(project?.TeamId);
        var enforced = cloudSnapshot?.EnforcedPolicy;

        var localProjectUser = new List<McpServerRecord>();
        var globalUser = new List<McpServerRecord>();
        foreach (var server in userServers)
        {
            if (server is null) continue;
            if (McpScopes.Normalize(server.Scope) == McpScopes.Project)
            {
                localProjectUser.Add(server);
            }
            else
            {
                globalUser.Add(server);
            }
        }

        var scopePath = !string.IsNullOrWhiteSpace(activeWorkspacePath)
            ? SafeFullPath(activeWorkspacePath) ?? activeWorkspacePath
            : loaded.EffectiveRoot ?? project?.Path;

        var teamResolved = new List<McpServerRecord>(trustedTeam.Count);
        foreach (var teamServer in trustedTeam)
        {
            var clone = teamServer.Clone();
            clone.Origin = ConfigOrigins.Team;
            clone.Scope = McpScopes.Project;
            clone.ProjectPath = scopePath;
            if (resolvePlaceholders)
            {
                MaterializeTeamMcpServer(clone, loaded.EffectiveRoot);
            }
            teamResolved.Add(clone);
        }

        // Layer 3: Team Cloud Config MCP servers (sanitized against workspace root; never overrides Layer 4/5)
        var cloudResolved = new List<McpServerRecord>();
        if (cloudSnapshot?.CloudConfig?.McpServers is { Count: > 0 } cloudMcps)
        {
            var warnings = new List<TeamConfigWarning>();
            var sanitized = SanitizeMcpServers(cloudMcps, scopePath ?? "", warnings);
            foreach (var s in sanitized)
            {
                var clone = s.Clone();
                clone.Origin = ConfigOrigins.TeamCloud;
                clone.Scope = McpScopes.Project;
                clone.ProjectPath = scopePath;
                if (resolvePlaceholders)
                {
                    MaterializeTeamMcpServer(clone, scopePath);
                }
                cloudResolved.Add(clone);
            }
        }

        // Deterministic 6-layer precedence (first-seen by normalized name wins in McpConfigInjector):
        // Layer 5 Local Project Override > Layer 4 .octopus/team.json (trusted) > Layer 3 Team Cloud Config > Layer 2 Global User.
        var merged = new List<McpServerRecord>(localProjectUser.Count + teamResolved.Count + cloudResolved.Count + globalUser.Count);
        merged.AddRange(localProjectUser);
        merged.AddRange(teamResolved);
        merged.AddRange(cloudResolved);
        merged.AddRange(globalUser);

        // Layer 6: Team Enforced Policy (highest precedence) filters out explicitly blocked MCPs even if configured locally.
        if (enforced?.BlockedMcpNames is { Count: > 0 } blockedNames)
        {
            var blocked = new HashSet<string>(
                blockedNames.Where(static n => !string.IsNullOrWhiteSpace(n)).Select(static n => BotCatalog.NormalizeMcpServerName(n.Trim())),
                StringComparer.OrdinalIgnoreCase);
            merged.RemoveAll(s => blocked.Contains(BotCatalog.NormalizeMcpServerName(s.Name)));
        }

        return merged;
    }

    public IReadOnlyList<ProjectRunConfiguration> ResolveEffectiveRunConfigurations(
        Project project,
        string? activeWorkspacePath = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        var result = new List<ProjectRunConfiguration>();
        HashSet<string> seenIds = [with(StringComparer.Ordinal)];
        HashSet<string> seenNames = [with(StringComparer.OrdinalIgnoreCase)];

        // Layer 5: Local Project Override entries come first and win on matching Id or Name.
        if (project.RunConfigurations is not null)
        {
            foreach (var local in project.RunConfigurations)
            {
                if (local is null) continue;
                var clone = local.Clone();
                clone.Origin = null;
                result.Add(clone);
                if (!string.IsNullOrWhiteSpace(clone.Id)) seenIds.Add(clone.Id.Trim());
                if (!string.IsNullOrWhiteSpace(clone.Name)) seenNames.Add(clone.Name.Trim());
            }
        }

        // Layer 4: .octopus/team.json (trusted)
        var loaded = Load(project, activeWorkspacePath);
        foreach (var teamConfig in loaded.TrustedRunConfigurations)
        {
            var id = teamConfig.Id?.Trim() ?? "";
            var name = teamConfig.Name?.Trim() ?? "";
            if ((id.Length > 0 && seenIds.Contains(id)) || (name.Length > 0 && seenNames.Contains(name)))
            {
                continue;
            }
            var clone = teamConfig.Clone();
            clone.Origin = ConfigOrigins.Team;
            result.Add(clone);
            if (id.Length > 0) seenIds.Add(id);
            if (name.Length > 0) seenNames.Add(name);
        }

        // Layer 3: Team Cloud Config Run/Test configurations
        var cloudSnapshot = GetTeamCloudConfig(project.TeamId);
        if (cloudSnapshot?.CloudConfig?.RunConfigurations is { Count: > 0 } cloudRuns)
        {
            var warnings = new List<TeamConfigWarning>();
            var root = activeWorkspacePath ?? project.Path;
            foreach (var rc in SanitizeRunConfigurations(cloudRuns, root, warnings))
            {
                var id = rc.Id?.Trim() ?? "";
                var name = rc.Name?.Trim() ?? "";
                if ((id.Length > 0 && seenIds.Contains(id)) || (name.Length > 0 && seenNames.Contains(name)))
                {
                    continue;
                }
                var clone = rc.Clone();
                clone.Origin = ConfigOrigins.TeamCloud;
                result.Add(clone);
                if (id.Length > 0) seenIds.Add(id);
                if (name.Length > 0) seenNames.Add(name);
            }
        }

        return result;
    }

    public string? ResolveEffectiveDefaultAgentId(
        Project? project,
        string? activeWorkspacePath = null,
        string? localOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(localOverride))
        {
            return localOverride.Trim();
        }
        var loaded = Load(project, activeWorkspacePath);
        if (!string.IsNullOrWhiteSpace(loaded.DefaultAgentId))
        {
            return loaded.DefaultAgentId;
        }
        var cloudDefault = TrimOrNull(GetTeamCloudConfig(project?.TeamId)?.CloudConfig?.DefaultAgentId);
        if (cloudDefault is not null)
        {
            return cloudDefault;
        }
        var globalDefault = _settings.Current.Agents.DefaultAgentId;
        return string.IsNullOrWhiteSpace(globalDefault) ? null : globalDefault.Trim();
    }

    public EffectiveAgentDefaults ResolveEffectiveAgentDefaults(
        Project? project,
        string agentId,
        string? activeWorkspacePath = null,
        AgentLaunchOptions? localOverride = null)
    {
        var global = _settings.Current.Agents;
        var profile = string.IsNullOrWhiteSpace(agentId) ? new AgentProfile() : global.ProfileOf(agentId);
        var loaded = Load(project, activeWorkspacePath);
        TeamAgentDefaults? team = null;
        if (!string.IsNullOrWhiteSpace(agentId) && loaded.AgentDefaults.TryGetValue(agentId.Trim(), out var found))
        {
            team = found;
        }

        var cloudSnapshot = GetTeamCloudConfig(project?.TeamId);
        TeamAgentDefaults? cloudDefaults = null;
        if (!string.IsNullOrWhiteSpace(agentId)
            && cloudSnapshot?.CloudConfig?.AgentDefaults is { } cloudMap
            && cloudMap.TryGetValue(agentId.Trim(), out var cloudFound))
        {
            cloudDefaults = cloudFound;
        }

        // 6-layer precedence:
        // 1. BuiltIn < 2. Global User < 3. Team Cloud Config < 4. .octopus/team.json < 5. Local Project/Launch Override < 6. Team Enforced Policy
        var model = localOverride?.ModelPinned == true
            ? TrimOrNull(localOverride.Model)
            : TrimOrNull(localOverride?.Model)
              ?? TrimOrNull(team?.Model)
              ?? TrimOrNull(cloudDefaults?.Model)
              ?? TrimOrNull(profile.Model)
              ?? TrimOrNull(global.DefaultModel);

        var effort = localOverride?.EffortPinned == true
            ? TrimOrNull(localOverride.Effort)
            : TrimOrNull(localOverride?.Effort)
              ?? TrimOrNull(team?.Effort)
              ?? TrimOrNull(cloudDefaults?.Effort)
              ?? TrimOrNull(profile.Effort);

        var permission = TrimOrNull(localOverride?.Permission)
            ?? TrimOrNull(team?.Permission)
            ?? TrimOrNull(cloudDefaults?.Permission)
            ?? TrimOrNull(profile.Permission)
            ?? TrimOrNull(global.DefaultPermission)
            ?? PermissionModes.Default;

        var surface = localOverride?.Surface
            ?? team?.Surface
            ?? cloudDefaults?.Surface
            ?? profile.Surface
            ?? global.DefaultSurface;

        var fast = localOverride?.Fast
            ?? team?.Fast
            ?? cloudDefaults?.Fast
            ?? profile.Fast;

        // Layer 6: Team Enforced Policy (highest precedence — clamps permissions & enforces model allow/blocklist)
        var enforced = cloudSnapshot?.EnforcedPolicy;
        if (enforced is not null)
        {
            if (!string.IsNullOrWhiteSpace(enforced.MaxPermissionMode))
            {
                permission = ClampPermissionMode(permission, enforced.MaxPermissionMode.Trim());
            }

            if (!string.IsNullOrWhiteSpace(enforced.ForcedModel))
            {
                model = enforced.ForcedModel.Trim();
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(model)
                    && enforced.BlockedModels is { Count: > 0 } blocked
                    && blocked.Any(b => string.Equals(b?.Trim(), model, StringComparison.OrdinalIgnoreCase)))
                {
                    model = null;
                }

                if (enforced.AllowedModels is { Count: > 0 } allowed
                    && (string.IsNullOrWhiteSpace(model)
                        || !allowed.Any(a => string.Equals(a?.Trim(), model, StringComparison.OrdinalIgnoreCase))))
                {
                    model = allowed.FirstOrDefault(a =>
                        !string.IsNullOrWhiteSpace(a)
                        && (enforced.BlockedModels is not { Count: > 0 } blockedList
                            || !blockedList.Any(b => string.Equals(b?.Trim(), a.Trim(), StringComparison.OrdinalIgnoreCase))))?.Trim();
                }
            }
        }

        return new EffectiveAgentDefaults(model, effort, permission, surface, fast);
    }

    private static string ClampPermissionMode(string current, string ceiling)
    {
        static int Rank(string mode, bool unknownAsMax) => mode.Trim().ToLowerInvariant() switch
        {
            "plan" => 0,
            "default" => 1,
            "acceptedits" => 2,
            "auto" => 3,
            "dontask" => 4,
            "full" => 5,
            _ => unknownAsMax ? 5 : 1,
        };

        return Rank(current, unknownAsMax: true) > Rank(ceiling, unknownAsMax: false) ? ceiling : current;
    }

    public Task<TeamConfigExportPreview> PreviewExportAsync(
        Project project,
        TeamConfigExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        cancellationToken.ThrowIfCancellationRequested();

        options ??= new TeamConfigExportOptions();
        var targetRoot = !string.IsNullOrWhiteSpace(options.WorkspaceRootOverride)
            ? Path.GetFullPath(options.WorkspaceRootOverride)
            : Path.GetFullPath(project.Path);
        var targetPath = Path.Combine(targetRoot, ".octopus", "team.json");

        var warnings = new List<TeamConfigWarning>();
        var strippedSecrets = 0;
        var strippedPaths = 0;
        var doc = new TeamConfigDocument { SchemaVersion = TeamConfigDocument.CurrentSchemaVersion };

        var agentSettings = _settings.Current.Agents;

        if (project.AgentAccounts is { Count: > 0 } || project.AgentBackends is { Count: > 0 })
        {
            warnings.Add(new TeamConfigWarning(
                TeamConfigWarningKind.SecretDetected,
                "project.agentAccounts",
                "Local AgentAccounts and AgentBackends were excluded from .octopus/team.json."));
        }

        if (options.IncludeDefaultAgent && !string.IsNullOrWhiteSpace(agentSettings.DefaultAgentId))
        {
            doc.DefaultAgentId = agentSettings.DefaultAgentId.Trim();
        }

        if (options.IncludeAgentDefaults && agentSettings.Profiles is { Count: > 0 })
        {
            foreach (var (agentId, profile) in agentSettings.Profiles.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(agentId) || profile is null) continue;
                var model = TrimOrNull(profile.Model);
                var effort = TrimOrNull(profile.Effort);
                var permission = TrimOrNull(profile.Permission);
                var surface = profile.Surface;
                var fast = profile.Fast;

                if (model is null && effort is null && permission is null && surface is null && fast is null)
                {
                    continue;
                }

                doc.AgentDefaults[agentId.Trim()] = new TeamAgentDefaults
                {
                    Model = model,
                    Effort = effort,
                    Permission = permission,
                    Surface = surface,
                    Fast = fast,
                };
            }
        }

        if (options.IncludeMcpServers && agentSettings.McpServers is { Count: > 0 })
        {
            HashSet<string> exportedNames = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var server in agentSettings.McpServers)
            {
                if (server is null || !server.Enabled || string.IsNullOrWhiteSpace(server.Name)) continue;
                var scope = McpScopes.Normalize(server.Scope);
                if (scope == McpScopes.Project)
                {
                    if (!MatchesProjectPath(server.ProjectPath, targetRoot) && !MatchesProjectPath(server.ProjectPath, project.Path))
                    {
                        continue;
                    }
                }
                else if (!options.IncludeGlobalMcpServers)
                {
                    continue;
                }

                var normName = BotCatalog.NormalizeMcpServerName(server.Name);
                if (string.IsNullOrWhiteSpace(normName) || !exportedNames.Add(normName)) continue;

                var transport = McpTransportKinds.Normalize(server.Transport);
                var exported = new TeamMcpServerConfig
                {
                    Name = normName,
                    Description = TrimOrNull(server.Description),
                    Transport = transport,
                    Enabled = true,
                    AssignMode = McpAssignModes.Normalize(server.AssignMode),
                    AssignedAgentIds = McpAssignModes.Normalize(server.AssignMode) == McpAssignModes.Selected
                        ? server.AssignedAgentIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                        : [],
                };

                if (transport == McpTransportKinds.Stdio)
                {
                    var sanitizedCmd = SanitizeExportCommand(server.Command, targetRoot, $"mcpServers.{normName}.command", warnings, ref strippedPaths);
                    if (string.IsNullOrWhiteSpace(sanitizedCmd))
                    {
                        continue;
                    }
                    exported.Command = sanitizedCmd;

                    var args = new List<string>();
                    foreach (var arg in server.Args ?? [])
                    {
                        if (string.IsNullOrWhiteSpace(arg)) continue;
                        var trimmedArg = arg.Trim();
                        if (ConfigSecretScanner.ContainsEmbeddedSecret(trimmedArg) || ConfigSecretScanner.IsSecretValue(trimmedArg))
                        {
                            strippedSecrets++;
                            warnings.Add(new TeamConfigWarning(
                                TeamConfigWarningKind.SecretDetected,
                                $"mcpServers.{normName}.args",
                                $"Stripped secret-bearing argument from MCP server '{normName}'."));
                            continue;
                        }
                        if (TryRelativizePath(trimmedArg, targetRoot, out var relativeArg))
                        {
                            args.Add(relativeArg);
                        }
                        else if (ConfigSecretScanner.LooksLikeAbsoluteHomePath(trimmedArg))
                        {
                            strippedPaths++;
                            warnings.Add(new TeamConfigWarning(
                                TeamConfigWarningKind.AbsolutePathStripped,
                                $"mcpServers.{normName}.args",
                                $"Stripped absolute home path argument '{trimmedArg}' from MCP server '{normName}'."));
                        }
                        else
                        {
                            args.Add(trimmedArg);
                        }
                    }
                    exported.Args = args;

                    foreach (var (k, v) in (server.Env ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        if (string.IsNullOrWhiteSpace(k)) continue;
                        var key = k.Trim();
                        var val = v ?? "";
                        if (ConfigSecretScanner.IsSafeTeamPlaceholder(val))
                        {
                            exported.Env[key] = val.Trim();
                            continue;
                        }
                        if (ConfigSecretScanner.IsSecretKeyName(key) || ConfigSecretScanner.IsSecretValue(val) || ConfigSecretScanner.ContainsEmbeddedSecret(val))
                        {
                            var placeholder = ConfigSecretScanner.ToEnvPlaceholder(key, val, isHeader: false);
                            exported.Env[key] = placeholder;
                            strippedSecrets++;
                            warnings.Add(new TeamConfigWarning(
                                TeamConfigWarningKind.SecretDetected,
                                $"mcpServers.{normName}.env.{key}",
                                $"Replaced secret env '{key}' on MCP server '{normName}' with placeholder '{placeholder}'."));
                            continue;
                        }
                        if (ConfigSecretScanner.LooksLikeAbsoluteHomePath(val))
                        {
                            strippedPaths++;
                            warnings.Add(new TeamConfigWarning(
                                TeamConfigWarningKind.AbsolutePathStripped,
                                $"mcpServers.{normName}.env.{key}",
                                $"Stripped absolute home path env '{key}' on MCP server '{normName}'."));
                            continue;
                        }
                        exported.Env[key] = val;
                    }
                }
                else
                {
                    var url = TrimOrNull(server.Url);
                    if (url is null) continue;
                    if (ConfigSecretScanner.ContainsEmbeddedSecret(url))
                    {
                        strippedSecrets++;
                        warnings.Add(new TeamConfigWarning(
                            TeamConfigWarningKind.SecretDetected,
                            $"mcpServers.{normName}.url",
                            $"Skipped MCP server '{normName}' because its URL embeds credentials or secret query parameters."));
                        continue;
                    }
                    exported.Url = url;

                    foreach (var (k, v) in (server.Headers ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        if (string.IsNullOrWhiteSpace(k)) continue;
                        var key = k.Trim();
                        var val = v ?? "";
                        if (ConfigSecretScanner.IsSafeTeamPlaceholder(val))
                        {
                            exported.Headers[key] = val.Trim();
                            continue;
                        }
                        if (ConfigSecretScanner.IsSecretKeyName(key) || ConfigSecretScanner.IsSecretValue(val) || ConfigSecretScanner.ContainsEmbeddedSecret(val))
                        {
                            var placeholder = ConfigSecretScanner.ToEnvPlaceholder(key, val, isHeader: true);
                            exported.Headers[key] = placeholder;
                            strippedSecrets++;
                            warnings.Add(new TeamConfigWarning(
                                TeamConfigWarningKind.SecretDetected,
                                $"mcpServers.{normName}.headers.{key}",
                                $"Replaced secret header '{key}' on MCP server '{normName}' with placeholder '{placeholder}'."));
                            continue;
                        }
                        exported.Headers[key] = val;
                    }
                }

                doc.McpServers.Add(exported);
            }
        }

        if (options.IncludeRunConfigurations && project.RunConfigurations is { Count: > 0 })
        {
            foreach (var rc in project.RunConfigurations)
            {
                if (rc is null || string.IsNullOrWhiteSpace(rc.Name) || string.IsNullOrWhiteSpace(rc.Command)) continue;
                var name = rc.Name.Trim();
                var command = rc.Command.Trim();
                if (ConfigSecretScanner.ContainsEmbeddedSecret(command))
                {
                    strippedSecrets++;
                    warnings.Add(new TeamConfigWarning(
                        TeamConfigWarningKind.SecretDetected,
                        $"runConfigurations.{name}.command",
                        $"Skipped run configuration '{name}' because its command embeds a literal secret."));
                    continue;
                }

                var workingDir = TrimOrNull(rc.WorkingDirectory);
                if (workingDir is not null && !RunConfigurationPaths.TryResolveWorkingDirectory(targetRoot, workingDir, out _, out _))
                {
                    if (TryRelativizePath(workingDir, targetRoot, out var relativized))
                    {
                        workingDir = relativized;
                    }
                    else
                    {
                        strippedPaths++;
                        warnings.Add(new TeamConfigWarning(
                            TeamConfigWarningKind.AbsolutePathStripped,
                            $"runConfigurations.{name}.workingDirectory",
                            $"Cleared unsafe working directory '{workingDir}' on run configuration '{name}'."));
                        workingDir = null;
                    }
                }

                var secretKeys = new List<string>();
                HashSet<string> secretKeySet = [with(StringComparer.Ordinal)];
                foreach (var sk in rc.SecretEnvKeys ?? [])
                {
                    if (!string.IsNullOrWhiteSpace(sk) && secretKeySet.Add(sk.Trim()))
                    {
                        secretKeys.Add(sk.Trim());
                    }
                }

                var cleanEnv = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in (rc.Env ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (string.IsNullOrWhiteSpace(k)) continue;
                    var key = k.Trim();
                    var val = v ?? "";
                    if (secretKeySet.Contains(key)) continue;

                    if (ConfigSecretScanner.IsSecretKeyName(key) || ConfigSecretScanner.IsSecretValue(val) || ConfigSecretScanner.ContainsEmbeddedSecret(val))
                    {
                        if (secretKeySet.Add(key)) secretKeys.Add(key);
                        strippedSecrets++;
                        warnings.Add(new TeamConfigWarning(
                            TeamConfigWarningKind.SecretDetected,
                            $"runConfigurations.{name}.env.{key}",
                            $"Moved secret env '{key}' on run configuration '{name}' to secretEnvKeys (value stripped)."));
                        continue;
                    }
                    if (ConfigSecretScanner.LooksLikeAbsoluteHomePath(val))
                    {
                        strippedPaths++;
                        warnings.Add(new TeamConfigWarning(
                            TeamConfigWarningKind.AbsolutePathStripped,
                            $"runConfigurations.{name}.env.{key}",
                            $"Stripped absolute home path env '{key}' on run configuration '{name}'."));
                        continue;
                    }
                    cleanEnv[key] = val;
                }

                doc.RunConfigurations.Add(new TeamRunConfiguration
                {
                    Id = TrimOrNull(rc.Id),
                    Name = name,
                    Command = command,
                    WorkingDirectory = workingDir,
                    Env = cleanEnv,
                    SecretEnvKeys = secretKeys,
                });
            }
        }

        if (options.IncludeSandboxDefaults && project.Sandbox is { Enabled: true } sb)
        {
            var image = TrimOrNull(sb.ImageOverride);
            if (image is not null && ConfigSecretScanner.LooksLikeAbsoluteHomePath(image))
            {
                strippedPaths++;
                warnings.Add(new TeamConfigWarning(
                    TeamConfigWarningKind.AbsolutePathStripped,
                    "sandbox.image",
                    "Stripped absolute home path from sandbox image override."));
                image = null;
            }
            var ports = sb.ExtraExposedPorts is { Count: > 0 }
                ? sb.ExtraExposedPorts.Where(p => p is > 0 and <= 65535).Distinct().Order().ToList()
                : null;
            if (sb.NetworkPolicyOverride is not null
                || sb.GitMountModeOverride is not null
                || image is not null
                || ports is { Count: > 0 })
            {
                doc.Sandbox = new TeamSandboxDefaults
                {
                    NetworkPolicy = sb.NetworkPolicyOverride,
                    GitMountMode = sb.GitMountModeOverride,
                    WorktreeMode = sb.WorktreeMode,
                    Image = image,
                    ExposedPorts = ports,
                };
            }
        }

        var json = JsonSerializer.Serialize(doc, TeamConfigJsonContext.Default.TeamConfigDocument) + "\n";
        return Task.FromResult(new TeamConfigExportPreview(
            targetPath,
            doc,
            json,
            warnings,
            strippedSecrets,
            strippedPaths));
    }

    public async Task<TeamConfigExportResult> ExportAsync(
        Project project,
        TeamConfigExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        options ??= new TeamConfigExportOptions();

        try
        {
            var preview = await PreviewExportAsync(project, options, cancellationToken).ConfigureAwait(false);
            AtomicFile.WriteAllText(preview.TargetPath, preview.PreviewJson);

            if (options.TrustExportedFile)
            {
                var targetRoot = !string.IsNullOrWhiteSpace(options.WorkspaceRootOverride)
                    ? Path.GetFullPath(options.WorkspaceRootOverride)
                    : Path.GetFullPath(project.Path);
                var reloaded = LoadFromRoot(targetRoot, project.Path, ResolveTrustKey(project));
                if (reloaded.IsValid && !string.IsNullOrWhiteSpace(reloaded.ExecutableHash))
                {
                    ApproveTrust(project, reloaded.ExecutableHash);
                    return new TeamConfigExportResult(true, preview.TargetPath, preview);
                }
            }

            Changed?.Invoke(this, EventArgs.Empty);
            return new TeamConfigExportResult(true, preview.TargetPath, preview);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or JsonException)
        {
            var fallbackPath = Path.Combine(
                !string.IsNullOrWhiteSpace(options.WorkspaceRootOverride) ? options.WorkspaceRootOverride : project.Path,
                ".octopus",
                "team.json");
            return new TeamConfigExportResult(false, fallbackPath, Error: ex.Message);
        }
    }

    /// <summary>
    /// Computes the deterministic canonical SHA-256 hex digest of the executable surface
    /// (<c>mcpServers</c> commands/args/urls/env/headers + <c>runConfigurations</c> commands/workingDirectory/env/secretEnvKeys).
    /// Non-executable defaults (<c>defaultAgentId</c>, <c>agentDefaults</c>, <c>sandbox</c>) are intentionally excluded.
    /// </summary>
    public static string ComputeExecutableHash(
        IReadOnlyList<McpServerRecord> mcpServers,
        IReadOnlyList<ProjectRunConfiguration> runConfigurations)
    {
        var sb = new StringBuilder(512);
        sb.Append("octopus-team-exec-v1\n");

        var orderedMcp = mcpServers
            .OrderBy(m => BotCatalog.NormalizeMcpServerName(m.Name), StringComparer.OrdinalIgnoreCase)
            .ThenBy(m => m.Name, StringComparer.Ordinal);
        foreach (var m in orderedMcp)
        {
            sb.Append("mcp:");
            AppendField(sb, BotCatalog.NormalizeMcpServerName(m.Name));
            AppendField(sb, McpTransportKinds.Normalize(m.Transport));
            AppendField(sb, m.Enabled ? "1" : "0");
            AppendField(sb, m.Command ?? "");
            AppendField(sb, m.Url ?? "");
            AppendField(sb, m.Args.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var a in m.Args) AppendField(sb, a);
            var envEntries = m.Env.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            AppendField(sb, envEntries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var (k, v) in envEntries)
            {
                AppendField(sb, k);
                AppendField(sb, v);
            }
            var hdrEntries = m.Headers.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            AppendField(sb, hdrEntries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var (k, v) in hdrEntries)
            {
                AppendField(sb, k);
                AppendField(sb, v);
            }
            AppendField(sb, McpAssignModes.Normalize(m.AssignMode));
            var agents = m.AssignedAgentIds.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList();
            AppendField(sb, agents.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var a in agents) AppendField(sb, a);
            sb.Append('\n');
        }

        var orderedRuns = runConfigurations
            .OrderBy(r => r.Id, StringComparer.Ordinal)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var r in orderedRuns)
        {
            sb.Append("run:");
            AppendField(sb, r.Id);
            AppendField(sb, r.Name);
            AppendField(sb, r.Command);
            AppendField(sb, r.WorkingDirectory ?? "");
            var envEntries = r.Env.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            AppendField(sb, envEntries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var (k, v) in envEntries)
            {
                AppendField(sb, k);
                AppendField(sb, v);
            }
            var secrets = r.SecretEnvKeys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            AppendField(sb, secrets.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var s in secrets) AppendField(sb, s);
            sb.Append('\n');
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        return Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    }

    public static string ResolveTrustKey(Project project) =>
        !string.IsNullOrWhiteSpace(project.Id) ? project.Id.Trim() : NormalizeTrustKeyPath(project.Path);

    private static (string? FilePath, string? EffectiveRoot) ResolveTeamConfigFile(string? workspaceRoot, string? fallbackProjectRoot)
    {
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var fullWs = SafeFullPath(workspaceRoot);
            if (fullWs is not null)
            {
                var candidate = Path.Combine(fullWs, ".octopus", "team.json");
                if (File.Exists(candidate))
                {
                    return (candidate, fullWs);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackProjectRoot))
        {
            var fullProj = SafeFullPath(fallbackProjectRoot);
            if (fullProj is not null)
            {
                var candidate = Path.Combine(fullProj, ".octopus", "team.json");
                if (File.Exists(candidate))
                {
                    return (candidate, fullProj);
                }
            }
        }

        return (null, null);
    }

    private static string? SanitizeSimpleIdentifier(string? value, string location, List<TeamConfigWarning> warnings)
    {
        var trimmed = TrimOrNull(value);
        if (trimmed is null) return null;
        if (ConfigSecretScanner.IsSecretValue(trimmed) || ConfigSecretScanner.ContainsEmbeddedSecret(trimmed))
        {
            warnings.Add(new TeamConfigWarning(
                TeamConfigWarningKind.SecretDetected,
                location,
                $"Secret detected in .octopus/team.json — ignored ({location})."));
            return null;
        }
        return trimmed;
    }

    private static Dictionary<string, TeamAgentDefaults> SanitizeAgentDefaults(
        Dictionary<string, TeamAgentDefaults>? raw,
        List<TeamConfigWarning> warnings)
    {
        var result = new Dictionary<string, TeamAgentDefaults>(StringComparer.OrdinalIgnoreCase);
        if (raw is null) return result;
        foreach (var (agentId, preset) in raw)
        {
            if (string.IsNullOrWhiteSpace(agentId) || preset is null) continue;
            var id = agentId.Trim();
            var model = SanitizeSimpleIdentifier(preset.Model, $"agentDefaults.{id}.model", warnings);
            var effort = SanitizeSimpleIdentifier(preset.Effort, $"agentDefaults.{id}.effort", warnings);
            var permission = SanitizeSimpleIdentifier(preset.Permission, $"agentDefaults.{id}.permission", warnings);
            if (permission is not null)
            {
                var matchedPerm = PermissionModes.All.FirstOrDefault(m => string.Equals(m, permission, StringComparison.OrdinalIgnoreCase));
                if (matchedPerm is null)
                {
                    warnings.Add(new TeamConfigWarning(
                        TeamConfigWarningKind.InvalidEntry,
                        $"agentDefaults.{id}.permission",
                        $"Unknown permission mode '{permission}' in .octopus/team.json — ignored."));
                    permission = null;
                }
                else
                {
                    permission = matchedPerm;
                }
            }
            if (model is null && effort is null && permission is null && preset.Surface is null && preset.Fast is null)
            {
                continue;
            }
            result[id] = new TeamAgentDefaults
            {
                Model = model,
                Effort = effort,
                Permission = permission,
                Surface = preset.Surface,
                Fast = preset.Fast,
            };
        }
        return result;
    }

    private static TeamSandboxDefaults? SanitizeSandbox(TeamSandboxDefaults? raw, List<TeamConfigWarning> warnings)
    {
        if (raw is null) return null;
        var image = SanitizeSimpleIdentifier(raw.Image, "sandbox.image", warnings);
        if (image is not null && (Path.IsPathRooted(image) || ConfigSecretScanner.LooksLikeAbsoluteHomePath(image) || image.Contains("..", StringComparison.Ordinal)))
        {
            warnings.Add(new TeamConfigWarning(
                TeamConfigWarningKind.PathTraversalRejected,
                "sandbox.image",
                "Rejected path-like sandbox image in .octopus/team.json."));
            image = null;
        }
        var allowedDomains = raw.AllowedDomains?
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var exposedPorts = raw.ExposedPorts?
            .Where(p => p is > 0 and <= 65535)
            .Distinct()
            .Order()
            .ToList();

        if (raw.NetworkPolicy is null && raw.GitMountMode is null && raw.WorktreeMode is null
            && raw.LifecyclePolicy is null && image is null
            && (allowedDomains is null || allowedDomains.Count == 0)
            && (exposedPorts is null || exposedPorts.Count == 0)
            && raw.BlockSensitiveHostPaths is null)
        {
            return null;
        }

        return new TeamSandboxDefaults
        {
            NetworkPolicy = raw.NetworkPolicy,
            GitMountMode = raw.GitMountMode,
            WorktreeMode = raw.WorktreeMode,
            LifecyclePolicy = raw.LifecyclePolicy,
            Image = image,
            AllowedDomains = allowedDomains is { Count: > 0 } ? allowedDomains : null,
            ExposedPorts = exposedPorts is { Count: > 0 } ? exposedPorts : null,
            BlockSensitiveHostPaths = raw.BlockSensitiveHostPaths,
        };
    }

    private static List<McpServerRecord> SanitizeMcpServers(
        List<TeamMcpServerConfig>? raw,
        string effectiveRoot,
        List<TeamConfigWarning> warnings)
    {
        var result = new List<McpServerRecord>();
        if (raw is null || raw.Count == 0) return result;
        HashSet<string> seenNames = [with(StringComparer.OrdinalIgnoreCase)];

        foreach (var entry in raw)
        {
            if (entry is null) continue;
            var normName = BotCatalog.NormalizeMcpServerName(entry.Name ?? "");
            if (string.IsNullOrWhiteSpace(normName) || !seenNames.Add(normName)) continue;

            var transport = McpTransportKinds.Normalize(entry.Transport);
            if (transport == McpTransportKinds.Stdio)
            {
                var cmd = TrimOrNull(entry.Command);
                if (cmd is null)
                {
                    warnings.Add(new TeamConfigWarning(
                        TeamConfigWarningKind.InvalidEntry,
                        $"mcpServers.{normName}.command",
                        $"MCP server '{normName}' is missing a stdio command — ignored."));
                    continue;
                }
                if (ConfigSecretScanner.IsSecretValue(cmd) || ConfigSecretScanner.ContainsEmbeddedSecret(cmd))
                {
                    warnings.Add(new TeamConfigWarning(
                        TeamConfigWarningKind.SecretDetected,
                        $"mcpServers.{normName}.command",
                        $"Secret detected in .octopus/team.json — ignored (mcpServers.{normName}.command)."));
                    continue;
                }
                if (!ValidateTeamCommandPath(cmd, effectiveRoot, $"mcpServers.{normName}.command", warnings))
                {
                    continue;
                }

                var args = new List<string>();
                var rejectedArg = false;
                foreach (var rawArg in entry.Args ?? [])
                {
                    if (rawArg is null) continue;
                    var arg = rawArg;
                    if (ConfigSecretScanner.IsSecretValue(arg) || ConfigSecretScanner.ContainsEmbeddedSecret(arg))
                    {
                        warnings.Add(new TeamConfigWarning(
                            TeamConfigWarningKind.SecretDetected,
                            $"mcpServers.{normName}.args",
                            $"Secret detected in .octopus/team.json — ignored (mcpServers.{normName}.args)."));
                        rejectedArg = true;
                        break;
                    }
                    if (!ValidateTeamArgPath(arg, effectiveRoot, $"mcpServers.{normName}.args", warnings))
                    {
                        rejectedArg = true;
                        break;
                    }
                    args.Add(arg);
                }
                if (rejectedArg) continue;

                var cleanEnv = SanitizeTeamStringMap(entry.Env, $"mcpServers.{normName}.env", warnings);

                result.Add(new McpServerRecord
                {
                    Id = $"team:{normName}",
                    Name = normName,
                    Description = TrimOrNull(entry.Description),
                    Transport = transport,
                    Scope = McpScopes.Project,
                    ProjectPath = effectiveRoot,
                    Enabled = entry.Enabled,
                    Command = cmd,
                    Args = args,
                    Env = cleanEnv,
                    AssignMode = McpAssignModes.Normalize(entry.AssignMode),
                    AssignedAgentIds = entry.AssignedAgentIds?
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .Select(a => a.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList() ?? [],
                    Origin = ConfigOrigins.Team,
                });
            }
            else
            {
                var url = TrimOrNull(entry.Url);
                if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var parsed)
                    || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                {
                    warnings.Add(new TeamConfigWarning(
                        TeamConfigWarningKind.InvalidEntry,
                        $"mcpServers.{normName}.url",
                        $"MCP server '{normName}' has an invalid HTTP(S) URL — ignored."));
                    continue;
                }
                if (ConfigSecretScanner.ContainsEmbeddedSecret(url))
                {
                    warnings.Add(new TeamConfigWarning(
                        TeamConfigWarningKind.SecretDetected,
                        $"mcpServers.{normName}.url",
                        $"Secret detected in .octopus/team.json — ignored (mcpServers.{normName}.url)."));
                    continue;
                }

                var cleanHeaders = SanitizeTeamStringMap(entry.Headers, $"mcpServers.{normName}.headers", warnings);
                result.Add(new McpServerRecord
                {
                    Id = $"team:{normName}",
                    Name = normName,
                    Description = TrimOrNull(entry.Description),
                    Transport = transport,
                    Scope = McpScopes.Project,
                    ProjectPath = effectiveRoot,
                    Enabled = entry.Enabled,
                    Url = url,
                    Headers = cleanHeaders,
                    AssignMode = McpAssignModes.Normalize(entry.AssignMode),
                    AssignedAgentIds = entry.AssignedAgentIds?
                        .Where(a => !string.IsNullOrWhiteSpace(a))
                        .Select(a => a.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList() ?? [],
                    Origin = ConfigOrigins.Team,
                });
            }
        }

        return result;
    }

    private static List<ProjectRunConfiguration> SanitizeRunConfigurations(
        List<TeamRunConfiguration>? raw,
        string effectiveRoot,
        List<TeamConfigWarning> warnings)
    {
        var result = new List<ProjectRunConfiguration>();
        if (raw is null || raw.Count == 0) return result;

        HashSet<string> seenIds = [with(StringComparer.Ordinal)];
        HashSet<string> seenNames = [with(StringComparer.OrdinalIgnoreCase)];

        foreach (var entry in raw)
        {
            if (entry is null) continue;
            var name = TrimOrNull(entry.Name);
            var command = TrimOrNull(entry.Command);
            if (name is null || command is null)
            {
                warnings.Add(new TeamConfigWarning(
                    TeamConfigWarningKind.InvalidEntry,
                    "runConfigurations",
                    "Skipped run configuration missing name or command in .octopus/team.json."));
                continue;
            }
            if (ConfigSecretScanner.IsSecretValue(command) || ConfigSecretScanner.ContainsEmbeddedSecret(command))
            {
                warnings.Add(new TeamConfigWarning(
                    TeamConfigWarningKind.SecretDetected,
                    $"runConfigurations.{name}.command",
                    $"Secret detected in .octopus/team.json — ignored (runConfigurations.{name}.command)."));
                continue;
            }

            var workingDir = TrimOrNull(entry.WorkingDirectory);
            if (!RunConfigurationPaths.TryResolveWorkingDirectory(effectiveRoot, workingDir, out _, out var pathError))
            {
                warnings.Add(new TeamConfigWarning(
                    TeamConfigWarningKind.PathTraversalRejected,
                    $"runConfigurations.{name}.workingDirectory",
                    pathError ?? $"Rejected unsafe workingDirectory '{workingDir}' in run configuration '{name}'."));
                continue;
            }

            var id = TrimOrNull(entry.Id) ?? $"team:{BotCatalog.NormalizeMcpServerName(name)}";
            if (!seenIds.Add(id) || !seenNames.Add(name)) continue;

            var secretKeys = entry.SecretEnvKeys?
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList() ?? [];
            var secretSet = new HashSet<string>(secretKeys, StringComparer.Ordinal);

            var cleanEnv = new Dictionary<string, string>(StringComparer.Ordinal);
            if (entry.Env is not null)
            {
                foreach (var (rawKey, rawVal) in entry.Env)
                {
                    if (string.IsNullOrWhiteSpace(rawKey)) continue;
                    var key = rawKey.Trim();
                    var val = rawVal ?? "";
                    if (secretSet.Contains(key)) continue;
                    if (ConfigSecretScanner.ContainsLiteralSecret(key, val))
                    {
                        warnings.Add(new TeamConfigWarning(
                            TeamConfigWarningKind.SecretDetected,
                            $"runConfigurations.{name}.env.{key}",
                            $"Secret detected in .octopus/team.json — ignored (runConfigurations.{name}.env.{key})."));
                        continue;
                    }
                    cleanEnv[key] = val;
                }
            }

            result.Add(new ProjectRunConfiguration
            {
                Id = id,
                Name = name,
                Command = command,
                WorkingDirectory = workingDir,
                Env = cleanEnv,
                SecretEnvKeys = secretKeys,
                Origin = ConfigOrigins.Team,
            });
        }

        return result;
    }

    private static Dictionary<string, string> SanitizeTeamStringMap(
        Dictionary<string, string>? raw,
        string locationPrefix,
        List<TeamConfigWarning> warnings)
    {
        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw is null) return clean;
        foreach (var (rawKey, rawVal) in raw)
        {
            if (string.IsNullOrWhiteSpace(rawKey)) continue;
            var key = rawKey.Trim();
            var val = rawVal ?? "";
            if (ConfigSecretScanner.ContainsLiteralSecret(key, val))
            {
                warnings.Add(new TeamConfigWarning(
                    TeamConfigWarningKind.SecretDetected,
                    $"{locationPrefix}.{key}",
                    $"Secret detected in .octopus/team.json — ignored ({locationPrefix}.{key})."));
                continue;
            }
            clean[key] = val;
        }
        return clean;
    }

    private static bool ValidateTeamCommandPath(
        string command,
        string effectiveRoot,
        string location,
        List<TeamConfigWarning> warnings)
    {
        if (Path.IsPathRooted(command)
            || command == "~"
            || command.StartsWith("~/", StringComparison.Ordinal)
            || command.StartsWith("~\\", StringComparison.Ordinal))
        {
            warnings.Add(new TeamConfigWarning(
                TeamConfigWarningKind.PathTraversalRejected,
                location,
                $"Rejected absolute or home-relative command '{command}' in .octopus/team.json."));
            return false;
        }

        if (command.Contains('/', StringComparison.Ordinal)
            || command.Contains('\\', StringComparison.Ordinal)
            || command.Contains("..", StringComparison.Ordinal))
        {
            if (!RunConfigurationPaths.TryResolveWorkingDirectory(effectiveRoot, command, out _, out var err))
            {
                warnings.Add(new TeamConfigWarning(
                    TeamConfigWarningKind.PathTraversalRejected,
                    location,
                    err ?? $"Rejected command path '{command}' escaping workspace root."));
                return false;
            }
        }

        return true;
    }

    private static bool ValidateTeamArgPath(
        string arg,
        string effectiveRoot,
        string location,
        List<TeamConfigWarning> warnings)
    {
        var trimmed = arg.Trim();
        if (trimmed.Length == 0) return true;

        var looksLikeTraversal = trimmed == ".."
            || trimmed.StartsWith("../", StringComparison.Ordinal)
            || trimmed.StartsWith("..\\", StringComparison.Ordinal)
            || trimmed.Contains("/../", StringComparison.Ordinal)
            || trimmed.Contains("\\..\\", StringComparison.Ordinal)
            || trimmed.EndsWith("/..", StringComparison.Ordinal)
            || trimmed.EndsWith("\\..", StringComparison.Ordinal);

        if (looksLikeTraversal)
        {
            if (!RunConfigurationPaths.TryResolveWorkingDirectory(effectiveRoot, trimmed, out _, out var err))
            {
                warnings.Add(new TeamConfigWarning(
                    TeamConfigWarningKind.PathTraversalRejected,
                    location,
                    err ?? $"Rejected traversal argument '{trimmed}' escaping workspace root."));
                return false;
            }
        }

        return true;
    }

    private void MaterializeTeamMcpServer(McpServerRecord server, string? effectiveRoot)
    {
        if (!string.IsNullOrWhiteSpace(effectiveRoot)
            && McpTransportKinds.Normalize(server.Transport) == McpTransportKinds.Stdio
            && !string.IsNullOrWhiteSpace(server.Command)
            && (server.Command.Contains('/', StringComparison.Ordinal) || server.Command.Contains('\\', StringComparison.Ordinal))
            && RunConfigurationPaths.TryResolveWorkingDirectory(effectiveRoot, server.Command, out var fullCommand, out _))
        {
            server.Command = fullCommand;
        }

        server.Env = ResolvePlaceholderMap(server.Env);
        server.Headers = ResolvePlaceholderMap(server.Headers);
    }

    private Dictionary<string, string> ResolvePlaceholderMap(Dictionary<string, string> source)
    {
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, rawValue) in source)
        {
            if (TryResolvePlaceholderValue(rawValue, out var actual))
            {
                resolved[key] = actual;
            }
        }
        return resolved;
    }

    private bool TryResolvePlaceholderValue(string rawValue, out string resolvedValue)
    {
        var trimmed = rawValue.Trim();
        if (ConfigSecretScanner.TryParseEnvVarPlaceholder(trimmed, out var envName))
        {
            var val = _envReader(envName);
            if (!string.IsNullOrEmpty(val))
            {
                resolvedValue = val;
                return true;
            }
            resolvedValue = "";
            return false;
        }

        if (ConfigSecretScanner.TryParseTeamSecretPlaceholder(trimmed, out var proj, out var secretKey))
        {
            var val = ReadTeamSecretSync(proj, secretKey);
            if (!string.IsNullOrEmpty(val))
            {
                resolvedValue = val;
                return true;
            }
            resolvedValue = "";
            return false;
        }

        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = trimmed[7..].Trim();
            if (ConfigSecretScanner.IsEnvVarPlaceholder(suffix) || ConfigSecretScanner.IsTeamSecretPlaceholder(suffix))
            {
                if (TryResolvePlaceholderValue(suffix, out var inner))
                {
                    resolvedValue = "Bearer " + inner;
                    return true;
                }
                resolvedValue = "";
                return false;
            }
        }

        if (trimmed.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = trimmed[6..].Trim();
            if (ConfigSecretScanner.IsEnvVarPlaceholder(suffix) || ConfigSecretScanner.IsTeamSecretPlaceholder(suffix))
            {
                if (TryResolvePlaceholderValue(suffix, out var inner))
                {
                    resolvedValue = "Basic " + inner;
                    return true;
                }
                resolvedValue = "";
                return false;
            }
        }

        resolvedValue = rawValue;
        return true;
    }

    private string? ReadTeamSecretSync(string projectSlug, string key)
    {
        if (_secrets is not { IsAvailable: true }) return null;
        try
        {
            return Task.Run(() => _secrets.GetAsync(
                ConfigSecretScanner.TeamSecretServiceName,
                $"{projectSlug}/{key}")).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? SanitizeExportCommand(
        string? rawCommand,
        string targetRoot,
        string location,
        List<TeamConfigWarning> warnings,
        ref int strippedPaths)
    {
        var cmd = TrimOrNull(rawCommand);
        if (cmd is null) return null;

        if (TryRelativizePath(cmd, targetRoot, out var relative))
        {
            return relative;
        }

        if (ConfigSecretScanner.LooksLikeAbsoluteHomePath(cmd) || Path.IsPathRooted(cmd))
        {
            strippedPaths++;
            var baseName = Path.GetFileName(cmd.TrimEnd('/', '\\'));
            warnings.Add(new TeamConfigWarning(
                TeamConfigWarningKind.AbsolutePathStripped,
                location,
                $"Stripped absolute path '{cmd}' to '{baseName}' so local machine paths are not exported."));
            return string.IsNullOrWhiteSpace(baseName) ? null : baseName;
        }

        return cmd;
    }

    private static bool TryRelativizePath(string candidate, string root, out string relative)
    {
        relative = "";
        if (!Path.IsPathRooted(candidate)) return false;
        try
        {
            var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (string.Equals(fullCandidate, fullRoot, cmp))
            {
                relative = ".";
                return true;
            }
            var prefix = fullRoot + Path.DirectorySeparatorChar;
            if (fullCandidate.StartsWith(prefix, cmp))
            {
                relative = "./" + Path.GetRelativePath(fullRoot, fullCandidate).Replace('\\', '/');
                return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        return false;
    }

    private static bool MatchesProjectPath(string? scopedPath, string? targetPath)
    {
        if (string.IsNullOrWhiteSpace(scopedPath) || string.IsNullOrWhiteSpace(targetPath)) return false;
        var normScoped = SafeFullPath(scopedPath);
        var normTarget = SafeFullPath(targetPath);
        if (normScoped is null || normTarget is null) return false;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(normTarget, normScoped, cmp)
            || normTarget.StartsWith(normScoped + Path.DirectorySeparatorChar, cmp);
    }

    private static string? SafeFullPath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string NormalizeTrustKeyPath(string path)
    {
        var full = SafeFullPath(path) ?? path.Trim();
        return OperatingSystem.IsLinux() ? full : full.ToLowerInvariant();
    }

    private static void AppendField(StringBuilder sb, string value)
    {
        sb.Append(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(':');
        sb.Append(value);
        sb.Append('|');
    }

    private static bool FixedTimeEqualsHex(string actualHex, string expectedHex)
    {
        var a = actualHex.Trim();
        var b = expectedHex.Trim();
        if (a.Length == 0 || a.Length != b.Length) return false;
        try
        {
            var aBytes = Convert.FromHexString(a);
            var bBytes = Convert.FromHexString(b);
            return CryptographicOperations.FixedTimeEquals(aBytes, bBytes);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static TeamConfigLoadResult InvalidResult(
        string filePath,
        string effectiveRoot,
        string trustKey,
        TeamConfigWarning warning) =>
        new(
            Exists: true,
            IsValid: false,
            FilePath: filePath,
            EffectiveRoot: effectiveRoot,
            TrustKey: trustKey,
            DefaultAgentId: null,
            AgentDefaults: new Dictionary<string, TeamAgentDefaults>(StringComparer.OrdinalIgnoreCase),
            Sandbox: null,
            AllMcpServers: [],
            AllRunConfigurations: [],
            IsTrusted: false,
            RequiresTrust: false,
            ExecutableHash: null,
            Warnings: [warning]);

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
