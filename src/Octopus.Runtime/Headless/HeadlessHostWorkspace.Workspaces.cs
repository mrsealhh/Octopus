using Octopus.Agents.Engine;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;

namespace Octopus.Runtime.Headless;

public sealed partial class HeadlessHostWorkspace
{
    private static string RepositoriesRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus", "repos");

    private string WorkspacesRootDirectory
    {
        get
        {
            var custom = _settings.Current.Workspaces.RootDirectory;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                return Path.GetFullPath(ExpandHome(custom.Trim()));
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus", "workspaces");
        }
    }

    private string ProjectWorkspacesDirectory(Project project) =>
        Path.Combine(WorkspacesRootDirectory, WorkspacePaths.SanitizeSegment(project.Name, "project"));

    // ------------------------------------------------------------------ Workspaces v1 & v2

    public Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(string projectId) =>
        GetWorkspaceOptionsAsync(new WorkspaceOptionsRequestMessage { ProjectId = projectId });

    public async Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(WorkspaceOptionsRequestMessage request)
    {
        Project project;
        lock (_projectsGate)
        {
            project = FindLocalProjectLocked(request.ProjectId);
        }
        if (!Directory.Exists(project.Path)) return new WorkspaceOptionsMessage();
        var repoRoot = await _git.FindRepositoryRootAsync(project.Path).ConfigureAwait(false);
        if (repoRoot is null) return new WorkspaceOptionsMessage();

        if (request.Fetch)
        {
            using var fetchLimit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await _git.FetchAsync(repoRoot, fetchLimit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }

        var branchesTask = _git.GetBranchesAsync(repoRoot);
        var worktreesTask = _git.GetWorktreesAsync(repoRoot);
        Task<TaskProviderResult>? issuesTask = null;
        Task<TaskProviderResult>? prsTask = null;
        CancellationTokenSource? taskLimit = null;
        if (_taskProvider is not null)
        {
            taskLimit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            issuesTask = SafeLoadTasksAsync(() => _taskProvider.ListIssuesAsync(repoRoot, taskLimit.Token));
            prsTask = SafeLoadTasksAsync(() => _taskProvider.ListPullRequestsAsync(repoRoot, taskLimit.Token));
        }

        await Task.WhenAll(branchesTask, worktreesTask).ConfigureAwait(false);
        var branches = branchesTask.Result;
        var worktrees = worktreesTask.Result;

        var occupied = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var wt in worktrees)
        {
            if (string.IsNullOrWhiteSpace(wt.Branch)) continue;
            occupied[wt.Branch] = wt.IsMain ? project.Name : (wt.Branch ?? Path.GetFileName(wt.Path));
        }

        var defaultBranch = branches.FirstOrDefault(static b => !b.IsRemote && b.IsCurrent)?.Name
            ?? branches.FirstOrDefault(static b => !b.IsRemote && b.Name is "main" or "master")?.Name
            ?? branches.FirstOrDefault(static b => !b.IsRemote)?.Name;

        var homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var message = new WorkspaceOptionsMessage
        {
            IsGitRepository = true,
            DefaultBranch = defaultBranch,
            WorkspacesDirectory = WorkspacePaths.FormatHomePath(ProjectWorkspacesDirectory(project), homeDir),
            Branches =
            [
                .. branches.Select(b =>
                {
                    var localName = b.IsRemote && b.Name.IndexOf('/') is var slash and >= 0 ? b.Name[(slash + 1)..] : b.Name;
                    occupied.TryGetValue(b.IsRemote ? localName : b.Name, out var by);
                    return new WorkspaceBranchMessage
                    {
                        Name = b.Name,
                        IsRemote = b.IsRemote,
                        IsCurrent = b.IsCurrent,
                        ShortHash = string.IsNullOrEmpty(b.ShortHash) ? null : b.ShortHash,
                        OccupiedBy = by,
                    };
                }),
            ],
        };

        if (issuesTask is not null && prsTask is not null)
        {
            try
            {
                await Task.WhenAll(issuesTask, prsTask).ConfigureAwait(false);
                var issues = issuesTask.Result;
                var prs = prsTask.Result;
                message.GhAvailable = issues.IsAvailable || prs.IsAvailable;
                message.Issues = [.. issues.Items.Select(ToTaskOptionMessage)];
                message.PullRequests = [.. prs.Items.Select(ToTaskOptionMessage)];
            }
            finally
            {
                taskLimit?.Dispose();
            }
        }

        return message;
    }

    public async Task<WorkspaceMessage> CreateWorkspaceAsync(CreateWorkspaceMessage request)
    {
        Project project;
        lock (_projectsGate)
        {
            project = FindLocalProjectLocked(request.ProjectId);
        }
        var branch = request.BranchName.Trim();
        if (branch.Length == 0)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "A branch name is required.");
        }

        var repoRoot = await _git.FindRepositoryRootAsync(project.Path).ConfigureAwait(false)
            ?? throw new RemoteException(RemoteMethods.StartFailed, "Project is not a Git repository.");

        var localBranch = request.IsRemoteBranch && branch.IndexOf('/') is var slash and >= 0
            ? branch[(slash + 1)..]
            : branch;
        var targetPath = Path.Combine(ProjectWorkspacesDirectory(project), WorkspacePaths.SanitizeSegment(localBranch, "workspace"));
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);

        var baseRef = BlankString(request.BaseCommit) ?? BlankString(request.BaseRef);
        var addResult = await _git.AddWorktreeAsync(
            repoRoot,
            targetPath,
            branch,
            baseRef: baseRef,
            createBranch: request.CreateBranch,
            isRemote: request.IsRemoteBranch).ConfigureAwait(false);
        if (!addResult.Succeeded)
        {
            throw new RemoteException(RemoteMethods.StartFailed, addResult.Error ?? "Failed to create branch workspace.");
        }

        var initialHead = await _git.GetHeadHashAsync(targetPath).ConfigureAwait(false);
        WorkspaceTaskLink? task = null;
        if (!string.IsNullOrWhiteSpace(request.TaskKind) || !string.IsNullOrWhiteSpace(request.TaskTitle) || !string.IsNullOrWhiteSpace(request.TaskUrl))
        {
            var kind = request.TaskKind switch
            {
                "issue" => WorkspaceTaskKind.GitHubIssue,
                "pr" => WorkspaceTaskKind.GitHubPr,
                "url" => WorkspaceTaskKind.Url,
                _ => !string.IsNullOrWhiteSpace(request.TaskUrl) ? WorkspaceTaskKind.Url : WorkspaceTaskKind.Note,
            };
            task = new WorkspaceTaskLink
            {
                Kind = kind,
                Key = string.IsNullOrWhiteSpace(request.TaskKey)
                    ? (kind == WorkspaceTaskKind.Url ? "LINK" : "NOTE")
                    : request.TaskKey.Trim(),
                Title = BlankString(request.TaskTitle) ?? BlankString(request.TaskUrl) ?? "",
                Url = BlankString(request.TaskUrl),
                Body = BlankString(request.TaskBody),
            };
        }

        var originDeviceName = BlankString(request.OriginDevice);
        var originDeviceId = BlankString(request.OriginDeviceId);
        var workspace = new ProjectWorkspace
        {
            Name = localBranch,
            Branch = localBranch,
            Path = targetPath,
            BaseRef = baseRef,
            InitialHead = initialHead,
            Task = task,
            IsDelegated = request.IsDelegated,
            OriginDeviceName = originDeviceName,
            OriginDeviceId = originDeviceId,
            OriginSessionTitle = originDeviceName is null ? null : BlankString(request.OriginSession),
            OriginSessionId = originDeviceName is null ? null : BlankString(request.OriginSessionId),
            SyncState = request.IsDelegated ? WorkspaceSyncState.Active : WorkspaceSyncState.None,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        lock (_projectsGate)
        {
            if (_projectService is not null)
            {
                _projectService.AddWorkspace(project, workspace);
            }
            else
            {
                project.Workspaces.Add(workspace);
            }
        }
        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
        return ToWorkspaceMessage(workspace);
    }

    public async Task MarkWorkspaceFetchedAsync(WorkspaceMarkFetchedMessage request)
    {
        if (string.IsNullOrWhiteSpace(request.ProjectId)
            || string.IsNullOrWhiteSpace(request.WorkspaceId)
            || string.IsNullOrWhiteSpace(request.HeadSha))
        {
            return;
        }
        var updated = false;
        lock (_projectsGate)
        {
            var project = ActiveProjectsLocked().FirstOrDefault(p => p.Id == request.ProjectId);
            if (project is null || !ProjectLocation.IsOnThisComputer(project)) return;
            var workspace = project.Workspaces.FirstOrDefault(w => w.Id == request.WorkspaceId);
            if (workspace is null) return;
            workspace.OriginFetchedHeadSha = request.HeadSha.Trim();
            if (workspace.SyncState is WorkspaceSyncState.None or WorkspaceSyncState.Active or WorkspaceSyncState.Unfetched)
            {
                workspace.SyncState = WorkspaceSyncState.Fetched;
            }
            _projectService?.UpdateWorkspace(project, workspace);
            updated = true;
        }
        if (updated)
        {
            await SaveProjectsAsync().ConfigureAwait(false);
            Changed?.Invoke();
        }
    }

    public Task<WorkspaceFetchBackResultMessage> FetchBackWorkspaceAsync(WorkspaceFetchBackMessage request)
    {
        lock (_projectsGate)
        {
            var project = FindLocalProjectLocked(request.ProjectId);
            var workspace = project.Workspaces.FirstOrDefault(w => w.Id == request.WorkspaceId)
                ?? throw new RemoteException(RemoteMethods.NotFound, "The branch workspace does not exist on the host.");
            if (!workspace.IsOnOtherDevice())
            {
                return Task.FromResult(new WorkspaceFetchBackResultMessage
                {
                    Succeeded = false,
                    Error = "Workspace is already local on this host.",
                });
            }
        }
        return Task.FromResult(new WorkspaceFetchBackResultMessage
        {
            Succeeded = false,
            Error = "Remote device fetch-back requires a paired device connection.",
        });
    }

    public async Task<ProjectMessage> CloneRepositoryAsync(RepoCloneMessage request)
    {
        var url = request.Url.Trim();
        if (url.Length == 0 || url.StartsWith('-') || !(url.Contains("://", StringComparison.Ordinal) || url.Contains(':')))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "A repository URL is needed.");
        }
        if (url.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("ext::", StringComparison.OrdinalIgnoreCase))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Only network repository URLs may be cloned.");
        }
        var name = SafeRepositoryName(request.Name, url);
        var target = TargetFolder(request.TargetDirectory, name);
        var result = await _git.CloneAsync(url, target).ConfigureAwait(false);
        if (!result.Succeeded) throw new RemoteException(RemoteMethods.GitFailed, result.Error ?? "git clone failed.");

        Project project;
        lock (_projectsGate)
        {
            project = _projectService is not null
                ? _projectService.AddProject(target, name, activate: false)
                : AddProjectFallbackLocked(target, name);
            EnsureProjectTeamId(project);
        }
        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
        return ToProjectMessage(project);
    }

    public async Task<RepoRefsMessage> GetRepositoryRefsAsync(RepoRefsRequestMessage request)
    {
        string path;
        lock (_projectsGate)
        {
            path = FindLocalProjectLocked(request.ProjectId).Path;
        }
        var tips = await _git.GetRefTipsAsync(path).ConfigureAwait(false);
        return new RepoRefsMessage { Refs = [.. tips.Select(static t => new RepoRefMessage { Name = t.Name, Sha = t.Sha })] };
    }

    public async Task<RepoImportResultMessage> ImportBundleAsync(RepoImportBundleMessage request, string bundlePath)
    {
        if (!string.IsNullOrWhiteSpace(request.CloneAs))
        {
            var name = SafeRepositoryName(request.CloneAs, request.OriginUrl ?? request.CloneAs);
            var target = TargetFolder(null, name);
            var clone = await _git.CloneAsync(bundlePath, target).ConfigureAwait(false);
            if (!clone.Succeeded) throw new RemoteException(RemoteMethods.GitFailed, clone.Error ?? "git clone failed.");
            if (!string.IsNullOrWhiteSpace(request.OriginUrl))
            {
                await _git.SetRemoteUrlAsync(target, "origin", RepoIdentity.StripCredentials(request.OriginUrl)).ConfigureAwait(false);
            }
            await _git.FetchBundleAsync(target, bundlePath).ConfigureAwait(false);
            Project created;
            lock (_projectsGate)
            {
                created = _projectService is not null
                    ? _projectService.AddProject(target, name, activate: false)
                    : AddProjectFallbackLocked(target, name);
                EnsureProjectTeamId(created);
            }
            await SaveProjectsAsync().ConfigureAwait(false);
            Changed?.Invoke();
            return new RepoImportResultMessage { Project = ToProjectMessage(created) };
        }

        Project project;
        lock (_projectsGate)
        {
            project = FindLocalProjectLocked(request.ProjectId);
        }
        var fetched = await _git.FetchBundleAsync(project.Path, bundlePath).ConfigureAwait(false);
        if (!fetched.Succeeded) throw new RemoteException(RemoteMethods.GitFailed, fetched.Error ?? "git fetch from the bundle failed.");
        return new RepoImportResultMessage { Project = ToProjectMessage(project) };
    }

    public async Task<WorkspaceStatusMessage> GetWorkspaceStatusAsync(WorkspaceRefMessage request)
    {
        ProjectWorkspace workspace;
        int sessions;
        lock (_projectsGate)
        {
            (_, workspace, sessions) = FindWorkspaceLocked(request.ProjectId, request.WorkspaceId);
        }
        return await StatusOfWorkspaceAsync(workspace, sessions).ConfigureAwait(false);
    }

    public async Task<RemoveWorkspaceResultMessage> RemoveWorkspaceAsync(RemoveWorkspaceMessage request)
    {
        Project project;
        ProjectWorkspace workspace;
        int sessions;
        List<string> itemIds;
        lock (_projectsGate)
        {
            (project, workspace, sessions) = FindWorkspaceLocked(request.ProjectId, request.WorkspaceId);
            itemIds = [.. project.Items.Where(i => i.WorkspaceId == workspace.Id).Select(static i => i.Id)];
        }
        var status = await StatusOfWorkspaceAsync(workspace, sessions).ConfigureAwait(false);
        if (!request.Force && status.Exists && (status.ChangedFiles > 0 || status.RunningItems > 0))
        {
            return new RemoveWorkspaceResultMessage { Removed = false, Status = status };
        }

        foreach (var itemId in itemIds)
        {
            await _sessions.CloseAsync(itemId).ConfigureAwait(false);
            await _conversations.CloseAsync(itemId).ConfigureAwait(false);
        }

        var repoRoot = await _git.FindRepositoryRootAsync(project.Path).ConfigureAwait(false) ?? project.Path;
        if (Directory.Exists(workspace.Path))
        {
            var removed = await _git.RemoveWorktreeAsync(repoRoot, workspace.Path, request.Force).ConfigureAwait(false);
            if (!removed.Succeeded)
            {
                throw new RemoteException(RemoteMethods.StartFailed, removed.Error ?? "Failed to remove branch workspace.");
            }
        }
        else
        {
            await _git.PruneWorktreesAsync(repoRoot).ConfigureAwait(false);
        }

        var branchDeleted = false;
        if (request.DeleteBranch && !string.IsNullOrWhiteSpace(workspace.Branch))
        {
            var forceDelete = request.ForceDeleteBranch && (workspace.IsDelegated || request.Force);
            var del = await _git.DeleteBranchAsync(repoRoot, workspace.Branch, forceDelete).ConfigureAwait(false);
            branchDeleted = del.Succeeded;
        }

        lock (_projectsGate)
        {
            if (_projectService is not null)
            {
                _projectService.RemoveWorkspace(project, workspace.Id);
            }
            else
            {
                project.Items.RemoveAll(i => i.WorkspaceId == workspace.Id);
                project.Workspaces.RemoveAll(w => w.Id == workspace.Id);
            }
        }
        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
        return new RemoveWorkspaceResultMessage { Removed = true, BranchDeleted = branchDeleted, Status = status };
    }

    public async Task<(WorkspaceExportMessage Result, string? BundlePath)> ExportWorkspaceAsync(WorkspaceExportRequestMessage request)
    {
        Project project;
        ProjectWorkspace workspace;
        lock (_projectsGate)
        {
            (project, workspace, _) = FindWorkspaceLocked(request.ProjectId, request.WorkspaceId);
        }
        if (ResolveActiveEnforcedPolicy(project)?.DisallowWorkspaceExport == true)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "workspace_export_disallowed_by_policy");
        }
        if (!Directory.Exists(workspace.Path))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The branch workspace's folder is gone.");
        }

        var status = await _git.GetStatusAsync(workspace.Path).ConfigureAwait(false);
        var changed = status?.Changes.Select(static c => c.Path).Distinct(StringComparer.Ordinal).Count() ?? 0;
        var committed = false;
        if (changed > 0 && request.CommitDirty)
        {
            var staged = await _git.StageAsync(workspace.Path, ["."]).ConfigureAwait(false);
            if (!staged.Succeeded) throw new RemoteException(RemoteMethods.GitFailed, staged.Error ?? "git add failed.");
            var message = string.IsNullOrWhiteSpace(request.CommitMessage) ? "WIP: work collected by Octopus" : request.CommitMessage.Trim();
            var commit = await _git.CommitAsync(workspace.Path, message).ConfigureAwait(false);
            if (!commit.Succeeded) throw new RemoteException(RemoteMethods.GitFailed, commit.Error ?? "git commit failed.");
            committed = true;
            changed = 0;
        }

        var branch = status?.Branch is { Length: > 0 } current ? current : workspace.Branch;
        var head = await _git.GetHeadHashAsync(workspace.Path).ConfigureAwait(false)
            ?? throw new RemoteException(RemoteMethods.GitFailed, "The workspace has no commit checked out.");
        var known = new List<string>();
        foreach (var sha in request.Known.Where(static s => s.Length is >= 7 and <= 64 && s.All(char.IsAsciiHexDigit)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2000))
        {
            if (await _git.HasCommitAsync(workspace.Path, sha).ConfigureAwait(false)) known.Add(sha);
        }

        var result = new WorkspaceExportMessage
        {
            Branch = branch,
            HeadSha = head,
            BaseSha = workspace.InitialHead,
            Committed = committed,
            ChangedFiles = changed,
            DiffStat = workspace.InitialHead is { Length: > 0 } from ? await _git.GetDiffStatAsync(workspace.Path, from, head).ConfigureAwait(false) : null,
        };
        if (known.Contains(head, StringComparer.OrdinalIgnoreCase)) return (result, null);

        var folder = Path.Combine(Path.GetTempPath(), "octopus-bundles");
        Directory.CreateDirectory(folder);
        var bundle = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".bundle");
        var made = await _git.CreateBundleAsync(workspace.Path, bundle, ["HEAD"], known).ConfigureAwait(false);
        if (!made.Succeeded) throw new RemoteException(RemoteMethods.GitFailed, made.Error ?? "git bundle create failed.");
        return (result, made.Written ? bundle : null);
    }

    public async Task<CleanupRunResultMessage> RunWorkspaceCleanupAsync(CancellationToken cancellationToken = default)
    {
        var cleanupCfg = _settings.Current.WorkspaceCleanup;
        List<(Project Project, ProjectWorkspace Workspace)> candidates = [];
        lock (_projectsGate)
        {
            foreach (var p in ActiveProjectsLocked())
            {
                if (!ProjectLocation.IsOnThisComputer(p)) continue;
                foreach (var w in p.Workspaces)
                {
                    if (!w.IsOnOtherDevice()) candidates.Add((p, w));
                }
            }
        }

        var inspected = 0;
        var removed = 0;
        var branchesDeleted = 0;
        var skipped = 0;
        var now = DateTimeOffset.UtcNow;

        foreach (var (project, ws) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            inspected++;

            if (ws.IsPinned || ws.IsDelegated)
            {
                skipped++;
                continue;
            }

            var hasRunning = false;
            lock (_projectsGate)
            {
                hasRunning = project.Items.Any(i => i.WorkspaceId == ws.Id
                    && (_sessions.Find(i.Id)?.IsRunning == true || _conversations.Find(i.Id)?.IsRunning == true));
            }
            if (hasRunning)
            {
                skipped++;
                continue;
            }

            if (!Directory.Exists(ws.Path))
            {
                lock (_projectsGate)
                {
                    if (_projectService is not null) _projectService.RemoveWorkspace(project, ws.Id);
                    else project.Workspaces.RemoveAll(w => w.Id == ws.Id);
                }
                removed++;
                continue;
            }

            var status = await _git.GetStatusAsync(ws.Path, cancellationToken).ConfigureAwait(false);
            if (status is null || status.Changes.Count > 0 || status.Ahead > 0)
            {
                skipped++;
                continue;
            }

            var head = await _git.GetHeadHashAsync(ws.Path, cancellationToken).ConfigureAwait(false);
            var isUnchanged = !string.IsNullOrWhiteSpace(ws.InitialHead)
                && string.Equals(head, ws.InitialHead, StringComparison.OrdinalIgnoreCase);
            var ageDays = (now - ws.CreatedAt).TotalDays;
            var isInactive = ageDays >= Math.Max(1, cleanupCfg.InactiveDays);

            var shouldRemove = (cleanupCfg.DeleteUnchanged && isUnchanged && ageDays >= 1)
                || (cleanupCfg.DeleteInactive && isInactive);
            if (!shouldRemove) continue;

            var repoRoot = await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false) ?? project.Path;
            var removeRes = await _git.RemoveWorktreeAsync(repoRoot, ws.Path, force: false, cancellationToken).ConfigureAwait(false);
            if (!removeRes.Succeeded)
            {
                skipped++;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(ws.Branch))
            {
                var delBranch = await _git.DeleteBranchAsync(repoRoot, ws.Branch, force: false, cancellationToken).ConfigureAwait(false);
                if (delBranch.Succeeded) branchesDeleted++;
            }

            lock (_projectsGate)
            {
                if (_projectService is not null) _projectService.RemoveWorkspace(project, ws.Id);
                else project.Workspaces.RemoveAll(w => w.Id == ws.Id);
            }
            removed++;
        }

        if (removed > 0)
        {
            await SaveProjectsAsync().ConfigureAwait(false);
            Changed?.Invoke();
        }

        return new CleanupRunResultMessage
        {
            RemovedCount = removed,
            SkippedCount = skipped,
            Summary = removed > 0
                ? $"Removed {removed} workspace(s) ({branchesDeleted} branch(es) deleted)."
                : $"Inspected {inspected} workspace(s); none eligible for cleanup.",
        };
    }

    // ------------------------------------------------------------------ ACP Mentions & SwitchAgent

    public Task<AcpMentionTargetsMessage> ListMentionTargetsAsync(AcpMentionTargetsRequestMessage request)
    {
        var query = (request.Query ?? "").Trim();
        var targets = new List<AcpMentionTargetMessage>();

        Project project;
        ProjectItem currentItem;
        lock (_projectsGate)
        {
            (project, currentItem) = FindItemLocked(request.ItemId);
            // Same scope as the desktop host: current project first, then merged peers and other local projects.
            foreach (var visibleProject in ResolveMentionProjectsLocked(project))
            {
                foreach (var item in visibleProject.Items)
                {
                    if (item.Id == currentItem.Id || item.TabClosed) continue;
                    // Agent sessions only: a headless terminal has no collaboration bridge
                    // (HeadlessSessionHost.GetOrCreateConversationTarget returns null for it), so a mentioned terminal
                    // could never receive the send_message the mention asks the model to make.
                    if (item.Kind != ProjectItemKind.Agent) continue;
                    var def = item.AgentId is not null ? _catalog.Find(item.AgentId) : null;
                    var name = def?.Name ?? item.AgentId ?? "Agent";
                    var title = item.DisplayTitle;
                    var aliases = CollabAgentAliases.For(item.AgentId);
                    if (query.Length > 0
                        && !name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && !visibleProject.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && !title.Contains(query, StringComparison.OrdinalIgnoreCase)
                        && !(item.AgentId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        && !aliases.Any(a => a.Contains(query, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }
                    targets.Add(new AcpMentionTargetMessage
                    {
                        Kind = CollabMentionKinds.Session,
                        TargetId = item.Id,
                        Name = name,
                        Detail = title,
                        AgentId = item.AgentId,
                        Subtitle = (visibleProject == project ? "" : visibleProject.Name + " · ") + DescribeMentionSubtitleLocked(visibleProject, item),
                        Aliases = aliases.Count > 0 ? [.. aliases] : null,
                    });
                }
            }
        }

        foreach (var def in _catalog.Definitions)
        {
            var profile = _settings.Current.Agents.ProfileOf(def.Id);
            if (!profile.Enabled) continue;
            var installed = _scannedAgents.Installations.Any(i => string.Equals(i.AgentId, def.Id, StringComparison.OrdinalIgnoreCase))
                || _scanner.Find(def.Id) is not null;
            if (!installed) continue;
            var aliases = CollabAgentAliases.For(def.Id);
            if (query.Length > 0
                && !def.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !def.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !aliases.Any(a => a.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            targets.Add(new AcpMentionTargetMessage
            {
                Kind = CollabMentionKinds.Agent,
                TargetId = def.Id,
                Name = def.Name,
                AgentId = def.Id,
                Subtitle = def.SupportsAcp ? "ACP" : "CLI",
                Aliases = aliases.Count > 0 ? [.. aliases] : null,
            });
        }

        return Task.FromResult(new AcpMentionTargetsMessage { Targets = targets });
    }

    /// <summary>The projects whose sessions an <c>@</c> mention may reach: this project, or its merged group's local projects.</summary>
    private IReadOnlyList<Project> ResolveMentionProjectsLocked(Project project)
    {
        if (!IsMentionProject(project)) return [];
        var merged = project.GroupId is not null && _projectService?.Groups.Any(g =>
            g.Id == project.GroupId && g.RemoteHost is null && g.MergeWorkspaces) == true;
        return ActiveProjectsLocked().Where(IsMentionProject)
            .OrderBy(p => p.Id == project.Id ? 0 : merged && p.GroupId == project.GroupId ? 1 : 2).ToList();
    }

    private static bool IsMentionProject(Project project) =>
        ProjectLocation.IsOnThisComputer(project) && !project.Id.StartsWith(Octopus.App.Bots.BotService.BackingProjectPrefix, StringComparison.Ordinal);


    /// <summary>A session's second line in the mention picker: its branch (when in a workspace) and activity.</summary>
    private string DescribeMentionSubtitleLocked(Project project, ProjectItem item)
    {
        var status = DescribeMentionStatusLocked(item);
        var branch = item.WorkspaceId is { } workspaceId
            ? project.Workspaces.FirstOrDefault(w => w.Id == workspaceId)?.Branch
            : null;
        var surface = IsGui(item) ? "gui" : "terminal";
        return string.IsNullOrEmpty(branch) ? $"{surface} · {status}" : $"{branch} · {status}";
    }

    /// <summary>Activity of a mentioned peer, matching the desktop host's status names closely enough for the model.</summary>
    private string DescribeMentionStatusLocked(ProjectItem item)
    {
        if (!IsGui(item))
        {
            return _sessions.Find(item.Id)?.IsRunning == true ? ItemActivities.Working : ItemActivities.Idle;
        }
        return _conversations.Find(item.Id)?.Activity switch
        {
            ItemActivities.Waiting => "waiting_approval",
            null => ItemActivities.Idle,
            var activity => activity,
        };
    }

    private List<AcpSwitchableAgentMessage> BuildSwitchableAgentsForConversation(
        Project project,
        ProjectItem item,
        string? currentBackendRef,
        string? currentBackendLabel)
    {
        if (_providers is null)
        {
            return [];
        }

        var engines = new EngineCatalog(
            _catalog,
            _scanner,
            () => _settings.Current.Agents,
            _providers,
            _compiler,
            _modelDiscovery,
            _accounts is null ? null : _accounts.GetAccounts,
            isTeamProviderEnforced: proj =>
                proj is not null
                && !string.IsNullOrWhiteSpace(proj.TeamId)
                && _teamConfig?.ResolveEnforcedPolicy(proj)?.EnforceTeamProvider == true);

        var context = new EngineContext(EngineMode.Session, project, IsRemoteHost: false, CurrentAgentId: item.AgentId);
        var currentAgentId = item.AgentId ?? "";
        var listed = engines.ListAgents(context);
        var result = new List<AcpSwitchableAgentMessage>(listed.Count);
        foreach (var entry in listed)
        {
            var definition = _catalog.Find(entry.Id);
            if (definition is null) continue;
            var isCurrent = string.Equals(entry.Id, currentAgentId, StringComparison.OrdinalIgnoreCase);
            var msg = new AcpSwitchableAgentMessage
            {
                Id = entry.Id,
                Name = entry.Name,
                IsCurrent = isCurrent,
                Models = [.. engines.ListModels(definition, null, context).Select(static m => new AcpSwitchableModelMessage
                {
                    Id = m.Id,
                    Label = m.Label,
                    Note = m.Note,
                    ProviderName = m.ProviderName,
                })],
                Efforts = [.. engines.ListEfforts(definition, null, null, context).Select(static e => new AcpSwitchableEffortMessage
                {
                    Id = e.Id,
                    Label = e.Label,
                })],
            };
            if (isCurrent)
            {
                msg.CurrentBackendRef = currentBackendRef;
                msg.CurrentBackendLabel = currentBackendLabel;
            }
            switch (engines.GetBackendSwitch(definition, context))
            {
                case EngineBackendSwitch.LockedByTeam:
                    msg.BackendSwitch = "locked";
                    break;
                case EngineBackendSwitch.Available:
                    msg.BackendSwitch = "available";
                    msg.Backends =
                    [
                        .. engines.ListBackends(definition, context).Select(b =>
                        {
                            var backendMsg = new AcpSwitchableBackendMessage
                            {
                                Ref = b.BackendRef,
                                Label = b.Label,
                                Meta = b.Meta,
                                Kind = b.Kind == EngineBackendKind.Account ? AcpSwitchableBackendKinds.Account : AcpSwitchableBackendKinds.Provider,
                                IsDefault = b.IsDefaultChoice,
                            };
                            if (b.Kind != EngineBackendKind.Account)
                            {
                                backendMsg.Models = [.. engines.ListModels(definition, b.BackendRef, context).Select(static m => new AcpSwitchableModelMessage
                                {
                                    Id = m.Id,
                                    Label = m.Label,
                                    Note = m.Note,
                                    ProviderName = m.ProviderName,
                                })];
                                backendMsg.Efforts = [.. engines.ListEfforts(definition, b.BackendRef, null, context).Select(static e => new AcpSwitchableEffortMessage
                                {
                                    Id = e.Id,
                                    Label = e.Label,
                                })];
                            }
                            return backendMsg;
                        }),
                    ];
                    break;
            }
            result.Add(msg);
        }
        return result;
    }

    public async Task SwitchConversationAgentAsync(AcpSwitchAgentMessage request)
    {
        if (string.IsNullOrWhiteSpace(request.TargetAgentId))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Target agent id is required.");
        }

        var targetDef = _catalog.Find(request.TargetAgentId.Trim())
            ?? throw new RemoteException(RemoteMethods.NotFound, $"Unknown agent: {request.TargetAgentId}");
        if (!targetDef.SupportsAcp)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, $"The agent '{targetDef.Name}' does not support GUI conversations.");
        }

        string? handoffSummary = null;
        if (request.CarryContext && _conversations.Find(request.ItemId) is { } existingConv)
        {
            handoffSummary = existingConv.ReadRecentSummary(maxTurns: 6);
        }

        await _conversations.CloseAsync(request.ItemId).ConfigureAwait(false);

        string? nextModel = null;
        string? nextEffort = null;
        string? nextBackendRef = null;
        var hasModel = !string.IsNullOrWhiteSpace(request.TargetModelId);
        var hasEffort = !string.IsNullOrWhiteSpace(request.TargetEffortId);
        if (hasModel) nextModel = request.TargetModelId!.Trim();
        if (hasEffort) nextEffort = request.TargetEffortId!.Trim();
        if (request.ApplyBackend)
        {
            nextBackendRef = HostProviderSettingsHelper.NormalizeHostBackendRef(request.TargetBackendRef) ?? "";
        }

        lock (_projectsGate)
        {
            var (project, item) = FindItemLocked(request.ItemId);
            item.AgentId = targetDef.Id;
            item.AcpSessionId = null;
            item.Launch ??= new AgentLaunchOptions();
            item.Launch.SessionId = null;
            if (request.ApplyBackend)
            {
                item.Launch.TunnelProvider = null;
                item.Launch.TunnelLoopbackBaseUrl = null;
                item.Launch.BackendRef = string.IsNullOrEmpty(nextBackendRef) ? null : nextBackendRef;
                item.Launch.BackendPinned = true;
            }
            if (hasModel)
            {
                item.Launch.Model = nextModel;
                item.Launch.ModelPinned = true;
            }
            if (hasEffort)
            {
                item.Launch.Effort = nextEffort;
                item.Launch.EffortPinned = true;
            }
            if (!string.IsNullOrWhiteSpace(handoffSummary))
            {
                item.Launch.Prompt = $"[Context handoff from previous agent]\n{handoffSummary}";
            }
            ApplyEnforcedAgentLaunchPolicy(project, item);
        }

        _bots?.UpdateChatLaunch(request.ItemId, chat =>
        {
            chat.AgentId = targetDef.Id;
            if (hasModel) chat.Model = nextModel;
            if (hasEffort) chat.Effort = nextEffort;
            if (request.ApplyBackend) chat.BackendRef = nextBackendRef;
        });

        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Helpers

    private Project FindLocalProjectLocked(string projectId) =>
        ActiveProjectsLocked().FirstOrDefault(p => p.Id == projectId && ProjectLocation.IsOnThisComputer(p))
        ?? throw new RemoteException(RemoteMethods.NotFound, $"Project not found: {projectId}");

    private (Project Project, ProjectWorkspace Workspace, int Sessions) FindWorkspaceLocked(string projectId, string workspaceId)
    {
        var project = FindLocalProjectLocked(projectId);
        var workspace = project.Workspaces.FirstOrDefault(w => w.Id == workspaceId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "No such branch workspace.");
        var sessions = project.Items.Count(i => i.WorkspaceId == workspace.Id && i.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent);
        return (project, workspace, sessions);
    }

    private Project AddProjectFallbackLocked(string path, string name)
    {
        var project = new Project
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = name,
            Path = path,
            Items = [],
        };
        _projects.Add(project);
        return project;
    }

    private async Task<WorkspaceStatusMessage> StatusOfWorkspaceAsync(ProjectWorkspace workspace, int sessions)
    {
        if (!Directory.Exists(workspace.Path))
        {
            return new WorkspaceStatusMessage { Exists = false, Branch = workspace.Branch, Ahead = -1, RunningItems = sessions };
        }
        var status = await _git.GetStatusAsync(workspace.Path).ConfigureAwait(false);
        var head = await _git.GetHeadHashAsync(workspace.Path).ConfigureAwait(false);
        return new WorkspaceStatusMessage
        {
            Exists = true,
            Branch = status?.Branch ?? workspace.Branch,
            HeadSha = head,
            ChangedFiles = status?.Changes.Select(static c => c.Path).Distinct(StringComparer.Ordinal).Count() ?? 0,
            Ahead = status is { Upstream.Length: > 0 } ? status.Ahead : -1,
            RunningItems = sessions,
        };
    }

    private static string SafeRepositoryName(string? requested, string url)
    {
        var name = string.IsNullOrWhiteSpace(requested)
            ? (RepoIdentity.Normalize(url) ?? "repository").Split('/').Last()
            : requested.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        name = new string([.. name.Select(c => invalid.Contains(c) || c is '/' or '\\' ? '-' : c)]).Trim('.', ' ', '-');
        return name.Length == 0 ? "repository" : name;
    }

    private static string TargetFolder(string? requested, string name)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var path = ExpandHome(requested.Trim());
            if (!Path.IsPathRooted(path)) throw new RemoteException(RemoteProtocol.InvalidParams, "The folder must be a full path on the host.");
            return Path.GetFullPath(path);
        }
        Directory.CreateDirectory(RepositoriesRoot);
        var candidate = Path.Combine(RepositoriesRoot, name);
        for (var n = 2; Directory.Exists(candidate) && Directory.EnumerateFileSystemEntries(candidate).Any(); n++)
        {
            candidate = Path.Combine(RepositoriesRoot, $"{name}-{n}");
        }
        return candidate;
    }

    private static async Task<TaskProviderResult> SafeLoadTasksAsync(Func<Task<TaskProviderResult>> load)
    {
        try { return await load().ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or IOException) { return new TaskProviderResult(false, null, []); }
    }

    private static WorkspaceTaskOptionMessage ToTaskOptionMessage(RemoteTaskItem item) => new()
    {
        Kind = item.Kind == WorkspaceTaskKind.GitHubPr ? "pr" : "issue",
        Key = item.Key,
        Title = item.Title,
        Url = item.Url,
        Body = item.ToTaskLink().Body,
        SuggestedBranch = item.SuggestedBranch(),
        HeadBranch = item.HeadBranch,
    };

    private static WorkspaceMessage ToWorkspaceMessage(ProjectWorkspace workspace) => new()
    {
        Id = workspace.Id,
        Name = workspace.Name,
        Branch = workspace.Branch,
        Path = workspace.Path,
        TaskKind = workspace.Task?.Kind switch
        {
            WorkspaceTaskKind.GitHubIssue => "issue",
            WorkspaceTaskKind.GitHubPr => "pr",
            WorkspaceTaskKind.Url => "url",
            WorkspaceTaskKind.Note => "note",
            _ => null,
        },
        TaskKey = workspace.Task?.Key,
        TaskTitle = workspace.Task?.Title,
        TaskUrl = workspace.Task?.Url,
        BaseRef = workspace.BaseRef,
        IsDelegated = workspace.IsDelegated,
        OriginDevice = workspace.OriginDeviceName,
        OriginDeviceId = workspace.OriginDeviceId,
        OriginSession = workspace.OriginSessionTitle,
        SyncState = workspace.SyncState switch
        {
            WorkspaceSyncState.Active => "active",
            WorkspaceSyncState.Unfetched => "unfetched",
            WorkspaceSyncState.Fetched => "fetched",
            WorkspaceSyncState.Merged => "merged",
            _ => null,
        },
        CreatedAt = workspace.CreatedAt,
    };
}
