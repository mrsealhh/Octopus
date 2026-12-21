using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Import;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Runtime.Import;

/// <summary>Detects, scans, and idempotently imports projects, worktrees, scripts, active sessions, bots, and preferences from Orca and T3 Code.</summary>
public interface IExternalImportService
{
    IReadOnlyList<ExternalImportDetection> DetectAll();

    ExternalImportDetection Detect(ExternalImportSourceKind kind, string? customRootPath = null);

    Task<ExternalImportScanResult> ScanAsync(
        ExternalImportSourceKind kind,
        string? customRootPath = null,
        string? profileId = null,
        int sessionMaxAgeDays = ExternalImportDefaults.SessionMaxAgeDays,
        CancellationToken cancellationToken = default);

    Task<ExternalImportResult> ExecuteAsync(
        ExternalImportScanResult scan,
        ExternalImportSelection? selection = null,
        CancellationToken cancellationToken = default);
}

public sealed class ExternalImportService : IExternalImportService
{
    private readonly IProjectService _projects;
    private readonly IBotService? _bots;
    private readonly ISettingsStore _settings;
    private readonly PathComparer _pathComparer;
    private readonly Dictionary<ExternalImportSourceKind, IExternalToolImportSource> _sources;

    public ExternalImportService(
        IProjectService projects,
        ISettingsStore settings,
        IExternalToolPaths externalToolPaths,
        PathComparer pathComparer,
        IGitService? git = null,
        IBotService? bots = null,
        TimeProvider? timeProvider = null)
        : this(
            projects,
            settings,
            pathComparer,
            [
                new OrcaImportSource(externalToolPaths, git, pathComparer, timeProvider),
                new T3CodeImportSource(externalToolPaths, git, pathComparer, timeProvider),
            ],
            bots)
    {
    }

    public ExternalImportService(
        IProjectService projects,
        ISettingsStore settings,
        PathComparer pathComparer,
        IEnumerable<IExternalToolImportSource> sources,
        IBotService? bots = null)
    {
        _projects = projects;
        _settings = settings;
        _pathComparer = pathComparer;
        _bots = bots;
        _sources = sources.ToDictionary(s => s.Kind);
    }

    public IReadOnlyList<ExternalImportDetection> DetectAll() =>
        _sources.Values
            .OrderBy(s => s.Kind)
            .Select(s => s.Detect())
            .ToList();

    public ExternalImportDetection Detect(ExternalImportSourceKind kind, string? customRootPath = null) =>
        GetSource(kind).Detect(customRootPath);

    public async Task<ExternalImportScanResult> ScanAsync(
        ExternalImportSourceKind kind,
        string? customRootPath = null,
        string? profileId = null,
        int sessionMaxAgeDays = ExternalImportDefaults.SessionMaxAgeDays,
        CancellationToken cancellationToken = default)
    {
        // Sources offload SQLite and disk I/O to the thread pool; resume on the caller's context so
        // AnnotateWithExistingState reads live project/bot stores safely on the UI thread in desktop mode.
        var raw = await GetSource(kind)
            .ScanAsync(customRootPath, profileId, sessionMaxAgeDays, cancellationToken);
        return AnnotateWithExistingState(raw);
    }

    public async Task<ExternalImportResult> ExecuteAsync(
        ExternalImportScanResult scan,
        ExternalImportSelection? selection = null,
        CancellationToken cancellationToken = default)
    {
        var effective = selection ?? ExternalImportSelection.Default;
        var warnings = new List<string>(scan.Warnings);

        var projectsAdded = 0;
        var projectsMerged = 0;
        var projectsSkipped = 0;
        var groupsAdded = 0;
        var workspacesAdded = 0;
        var workspacesSkipped = 0;
        var runConfigsAdded = 0;
        var runConfigsSkipped = 0;
        var sessionsAdded = 0;
        var sessionsSkipped = 0;
        var botsAdded = 0;
        var botsSkipped = 0;
        var settingsApplied = 0;

        // Determine selected projects first so we only create groups referenced by at least one selected project.
        var selectedProjects = scan.Projects
            .Where(p => effective.SelectedProjectSourceIds is null
                ? p.ExistsOnDisk
                : effective.SelectedProjectSourceIds.Contains(p.SourceId))
            .ToList();

        // 1. Groups.
        var groupIdBySourceId = new Dictionary<string, string>(StringComparer.Ordinal);
        if (effective.IncludeGroups && scan.Groups.Count > 0)
        {
            var referencedGroupIds = selectedProjects
                .Where(p => !string.IsNullOrWhiteSpace(p.GroupSourceId))
                .Select(p => p.GroupSourceId!)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var groupCandidate in scan.Groups)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!referencedGroupIds.Contains(groupCandidate.SourceId))
                {
                    continue;
                }

                var existingGroup = _projects.Groups.FirstOrDefault(g =>
                    g.RemoteHost is null && string.Equals(g.Name, groupCandidate.Name, StringComparison.OrdinalIgnoreCase));
                if (existingGroup is not null)
                {
                    groupIdBySourceId[groupCandidate.SourceId] = existingGroup.Id;
                    continue;
                }

                var createdGroup = _projects.AddGroup(groupCandidate.Name);
                if (!string.IsNullOrWhiteSpace(groupCandidate.Color))
                {
                    _projects.SetGroupColor(createdGroup.Id, groupCandidate.Color);
                }
                groupIdBySourceId[groupCandidate.SourceId] = createdGroup.Id;
                groupsAdded++;
            }
        }

        // 2. Projects, Workspaces, Run Configurations, and Active Sessions.
        foreach (var candidate in selectedProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(candidate.Path))
            {
                projectsSkipped++;
                warnings.Add($"Skipped project '{candidate.Name}' because '{candidate.Path}' does not exist on disk.");
                continue;
            }

            var existingProject = FindLocalProject(candidate.Path);
            Project project;
            if (existingProject is null)
            {
                project = _projects.AddProject(candidate.Path, candidate.Name, sshHost: null, activate: false);
                if (!string.IsNullOrWhiteSpace(candidate.Color))
                {
                    _projects.SetProjectColor(project.Id, candidate.Color);
                }
                if (candidate.GroupSourceId is not null && groupIdBySourceId.TryGetValue(candidate.GroupSourceId, out var targetGroupId))
                {
                    _projects.MoveProjectToGroup(project.Id, targetGroupId);
                }
                projectsAdded++;
            }
            else
            {
                project = existingProject;
                if (project.GroupId is null
                    && candidate.GroupSourceId is not null
                    && groupIdBySourceId.TryGetValue(candidate.GroupSourceId, out var targetGroupId))
                {
                    _projects.MoveProjectToGroup(project.Id, targetGroupId);
                }
                projectsMerged++;
            }

            // 2a. Git worktrees.
            if (effective.IncludeWorkspaces)
            {
                foreach (var ws in candidate.Workspaces)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ws.ExistsOnDisk || !Directory.Exists(ws.Path))
                    {
                        workspacesSkipped++;
                        continue;
                    }
                    if (FindLocalWorkspace(project, ws.Path) is not null)
                    {
                        workspacesSkipped++;
                        continue;
                    }
                    _projects.AddWorkspace(project, new ProjectWorkspace
                    {
                        Name = ws.Name,
                        Branch = ws.Branch,
                        Path = ws.Path,
                        LastActivityAt = ws.LastActivityAt,
                    });
                    workspacesAdded++;
                }
            }

            // 2b. Run configurations (scripts).
            if (effective.IncludeRunConfigurations)
            {
                foreach (var rc in candidate.RunConfigurations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (HasRunConfiguration(project, rc))
                    {
                        runConfigsSkipped++;
                        continue;
                    }
                    _projects.AddRunConfiguration(project, new ProjectRunConfiguration
                    {
                        Name = rc.Name,
                        Command = rc.Command,
                        WorkingDirectory = rc.WorkingDirectory,
                    });
                    runConfigsAdded++;
                }
            }

            // 2c. Recent active Agent sessions (last 14 days, lazy-loaded as closed sidebar items).
            if (effective.IncludeSessions)
            {
                foreach (var session in candidate.Sessions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (HasAgentSession(project, session))
                    {
                        sessionsSkipped++;
                        continue;
                    }

                    ProjectWorkspace? targetWorkspace = null;
                    if (!string.IsNullOrWhiteSpace(session.WorkspacePath))
                    {
                        targetWorkspace = FindLocalWorkspace(project, session.WorkspacePath);
                        if (targetWorkspace is null && !Directory.Exists(session.WorkspacePath))
                        {
                            sessionsSkipped++;
                            continue;
                        }
                    }

                    var item = new ProjectItem
                    {
                        Kind = ProjectItemKind.Agent,
                        AgentId = session.AgentId,
                        Title = session.Title,
                        CustomTitle = session.Title,
                        TabClosed = true,
                        WorkspaceId = targetWorkspace?.Id,
                        WorkingDirectory = targetWorkspace?.Path ?? (session.WorkspacePath is not null && Directory.Exists(session.WorkspacePath) ? session.WorkspacePath : null),
                        AcpSessionId = session.NativeSessionId,
                        LastActivityAt = session.UpdatedAt,
                        Launch = new AgentLaunchOptions
                        {
                            SessionId = session.NativeSessionId,
                            Model = session.Model,
                            Effort = session.Effort,
                        },
                    };
                    _projects.AddItem(project, item, activate: false);
                    sessionsAdded++;
                }
            }
        }

        // 3. Orca Bots.
        if (effective.IncludeBots && _bots is not null && scan.Bots.Count > 0)
        {
            var selectedBots = scan.Bots
                .Where(b => effective.SelectedBotSourceIds is null || effective.SelectedBotSourceIds.Contains(b.SourceId))
                .ToList();

            foreach (var botCandidate in selectedBots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (HasBot(botCandidate))
                {
                    botsSkipped++;
                    continue;
                }

                var created = _bots.CreateBot(new NewBotRequest(
                    Name: botCandidate.Name,
                    AgentId: botCandidate.AgentId,
                    Color: botCandidate.Color,
                    TemplateId: null,
                    Soul: null,
                    HostDeviceKey: "local",
                    Model: botCandidate.Model));

                _bots.UpdateBotSettings(created.Id, def =>
                {
                    def.IsPaused = botCandidate.IsPaused;
                    def.NotifyNeedsPermission = botCandidate.NotifyNeedsPermission;
                    def.NotifyTaskCompleted = botCandidate.NotifyTaskCompleted;
                    def.NotifyUnableToComplete = botCandidate.NotifyUnableToComplete;
                });

                if (!string.IsNullOrWhiteSpace(botCandidate.SourceHomeDirectory)
                    && Directory.Exists(botCandidate.SourceHomeDirectory))
                {
                    CopyBotKnowledgeFiles(botCandidate.SourceHomeDirectory, created, warnings);
                }

                botsAdded++;
            }
        }

        // 4. Optional user preferences (opt-in only).
        if (effective.IncludeSettings && scan.Settings is { HasAnyValue: true } pref)
        {
            settingsApplied = ApplySettings(pref);
            _settings.Flush();
        }

        await _projects.FlushAsync().ConfigureAwait(false);

        return new ExternalImportResult(
            scan.Kind,
            projectsAdded,
            projectsMerged,
            projectsSkipped,
            groupsAdded,
            workspacesAdded,
            workspacesSkipped,
            runConfigsAdded,
            runConfigsSkipped,
            sessionsAdded,
            sessionsSkipped,
            botsAdded,
            botsSkipped,
            settingsApplied,
            warnings);
    }

    private ExternalImportScanResult AnnotateWithExistingState(ExternalImportScanResult raw)
    {
        var annotatedGroups = raw.Groups
            .Select(g => g with
            {
                AlreadyInOctopus = _projects.Groups.Any(eg =>
                    eg.RemoteHost is null && string.Equals(eg.Name, g.Name, StringComparison.OrdinalIgnoreCase)),
            })
            .ToList();

        var annotatedProjects = new List<ExternalImportProjectCandidate>(raw.Projects.Count);
        foreach (var p in raw.Projects)
        {
            var existing = FindLocalProject(p.Path);
            var workspaces = p.Workspaces
                .Select(w => w with { AlreadyInOctopus = existing is not null && FindLocalWorkspace(existing, w.Path) is not null })
                .ToList();
            var runConfigs = p.RunConfigurations
                .Select(rc => rc with { AlreadyInOctopus = existing is not null && HasRunConfiguration(existing, rc) })
                .ToList();
            var sessions = p.Sessions
                .Select(s => s with { AlreadyInOctopus = existing is not null && HasAgentSession(existing, s) })
                .ToList();

            annotatedProjects.Add(p with
            {
                AlreadyInOctopus = existing is not null,
                Workspaces = workspaces,
                RunConfigurations = runConfigs,
                Sessions = sessions,
            });
        }

        var annotatedBots = raw.Bots
            .Select(b => b with { AlreadyInOctopus = HasBot(b) })
            .ToList();

        return raw with
        {
            Groups = annotatedGroups,
            Projects = annotatedProjects,
            Bots = annotatedBots,
        };
    }

    private int ApplySettings(ExternalImportSettingsCandidate pref)
    {
        var applied = 0;
        _settings.Update(model =>
        {
            if (!string.IsNullOrWhiteSpace(pref.Theme) && model.Appearance.Theme != pref.Theme)
            {
                model.Appearance.Theme = pref.Theme;
                applied++;
            }
            if (!string.IsNullOrWhiteSpace(pref.Language) && model.Appearance.Language != pref.Language)
            {
                model.Appearance.Language = pref.Language;
                applied++;
            }
            if (!string.IsNullOrWhiteSpace(pref.TerminalFontFamily) && model.Terminal.FontFamily != pref.TerminalFontFamily)
            {
                model.Terminal.FontFamily = pref.TerminalFontFamily;
                applied++;
            }
            if (pref.TerminalFontSize is { } fontSize && Math.Abs(model.Terminal.FontSize - fontSize) > 0.01)
            {
                model.Terminal.FontSize = fontSize;
                applied++;
            }
            if (pref.TerminalLineHeight is { } lineHeight)
            {
                var normalized = TerminalSettings.NormalizeLineHeight(lineHeight);
                if (Math.Abs(model.Terminal.LineHeight - normalized) > 0.001)
                {
                    model.Terminal.LineHeight = normalized;
                    applied++;
                }
            }
            if (!string.IsNullOrWhiteSpace(pref.TerminalShell) && File.Exists(pref.TerminalShell) && model.Terminal.Shell != pref.TerminalShell)
            {
                model.Terminal.Shell = pref.TerminalShell;
                applied++;
            }
            if (!string.IsNullOrWhiteSpace(pref.DefaultAgentId) && string.IsNullOrWhiteSpace(model.Agents.DefaultAgentId))
            {
                model.Agents.DefaultAgentId = pref.DefaultAgentId;
                applied++;
            }
            if (pref.CleanupDeleteMerged is { } cm && model.WorkspaceCleanup.DeleteMerged != cm)
            {
                model.WorkspaceCleanup.DeleteMerged = cm;
                applied++;
            }
            if (pref.CleanupDeleteUnchanged is { } cu && model.WorkspaceCleanup.DeleteUnchanged != cu)
            {
                model.WorkspaceCleanup.DeleteUnchanged = cu;
                applied++;
            }
            if (pref.CleanupDeleteInactive is { } ci && model.WorkspaceCleanup.DeleteInactive != ci)
            {
                model.WorkspaceCleanup.DeleteInactive = ci;
                applied++;
            }
            if (pref.CleanupInactiveDays is { } days && model.WorkspaceCleanup.InactiveDays != days)
            {
                model.WorkspaceCleanup.InactiveDays = Math.Clamp(days, WorkspaceCleanupSettings.MinInactiveDays, WorkspaceCleanupSettings.MaxInactiveDays);
                applied++;
            }

            if (pref.AgentBinaryOverrides is { Count: > 0 })
            {
                foreach (var (agentId, binary) in pref.AgentBinaryOverrides)
                {
                    if (!model.Agents.Profiles.TryGetValue(agentId, out var profile))
                    {
                        profile = new AgentProfile();
                        model.Agents.Profiles[agentId] = profile;
                    }
                    if (string.IsNullOrWhiteSpace(profile.Command))
                    {
                        profile.Command = binary;
                        applied++;
                    }
                }
            }

            if (pref.AgentExtraArgs is { Count: > 0 })
            {
                foreach (var (agentId, extraArgs) in pref.AgentExtraArgs)
                {
                    if (!model.Agents.Profiles.TryGetValue(agentId, out var profile))
                    {
                        profile = new AgentProfile();
                        model.Agents.Profiles[agentId] = profile;
                    }
                    if (profile.ExtraArgs.Count == 0 && extraArgs.Count > 0)
                    {
                        profile.ExtraArgs = [.. extraArgs];
                        applied++;
                    }
                }
            }
        });
        return applied;
    }

    private void CopyBotKnowledgeFiles(string sourceBotHome, Core.Bots.BotDefinition createdBot, List<string> warnings)
    {
        if (_bots is null)
        {
            return;
        }
        try
        {
            _bots.Home.EnsureHome(createdBot);

            var srcSoul = Path.Combine(sourceBotHome, "SOUL.md");
            if (File.Exists(srcSoul))
            {
                var content = File.ReadAllText(srcSoul);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    File.WriteAllText(_bots.Home.GetSoulPath(createdBot), content);
                }
            }

            var srcMemory = Path.Combine(sourceBotHome, "MEMORY.md");
            if (File.Exists(srcMemory))
            {
                var content = File.ReadAllText(srcMemory);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    File.WriteAllText(_bots.Home.GetMemoryPath(createdBot), content);
                }
            }

            var srcMemDir = Path.Combine(sourceBotHome, "memory");
            if (Directory.Exists(srcMemDir))
            {
                var dstMemDir = Path.Combine(_bots.Home.GetHomePath(createdBot), "memory");
                CopyDirectoryContents(srcMemDir, dstMemDir);
            }

            _bots.Home.SyncManagedFiles(createdBot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"Copied bot '{createdBot.Name}' partially: {ex.Message}");
        }
    }

    private static void CopyDirectoryContents(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            if (!File.Exists(destFile))
            {
                File.Copy(file, destFile, overwrite: false);
            }
        }
        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectoryContents(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
        }
    }

    private Project? FindLocalProject(string path) =>
        _projects.Projects.FirstOrDefault(p =>
            p.RemoteHost is null
            && p.SshHost is null
            && _pathComparer.Equals(p.Path, path));

    private ProjectWorkspace? FindLocalWorkspace(Project project, string path) =>
        project.Workspaces.FirstOrDefault(w =>
            w.Device is null
            && _pathComparer.Equals(w.Path, path));

    private static bool HasRunConfiguration(Project project, ExternalImportRunConfigCandidate candidate) =>
        project.RunConfigurations.Any(rc =>
            string.Equals(rc.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(rc.Command, candidate.Command, StringComparison.Ordinal));

    private static bool HasAgentSession(Project project, ExternalImportSessionCandidate candidate) =>
        project.Items.Any(i =>
            i.Kind == ProjectItemKind.Agent
            && string.Equals(i.AgentId, candidate.AgentId, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(i.AcpSessionId, candidate.NativeSessionId, StringComparison.Ordinal)
                || string.Equals(i.Launch?.SessionId, candidate.NativeSessionId, StringComparison.Ordinal)));

    private bool HasBot(ExternalImportBotCandidate candidate) =>
        _bots is not null && _bots.Bots.Any(b =>
            string.Equals(b.HostDeviceKey, "local", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(b.Slug, candidate.Slug, StringComparison.OrdinalIgnoreCase)
                || string.Equals(b.Name, candidate.Name, StringComparison.OrdinalIgnoreCase)));

    private IExternalToolImportSource GetSource(ExternalImportSourceKind kind) =>
        _sources.TryGetValue(kind, out var source)
            ? source
            : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported external import source.");
}
