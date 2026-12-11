using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;
using Octopus.Core.SystemMetrics;
using Octopus.Platform;
using Octopus.Platform.SystemMetrics;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Usage;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;
using Octopus.Ssh;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;

namespace Octopus.App.Remote;

/// <summary>
/// This computer's workspace as a connected device may use it (design/12-远程操作.md §3): the same projects, items
/// and sessions the window shows. Requests arrive on network threads and are carried out on the UI thread, where the
/// project service lives. What a device adds appears in the window too, but never takes its front tab or project.
/// </summary>
public sealed partial class HostWorkspace : IHostWorkspaceRuntime
{
    private readonly IProjectService _projects;
    private readonly IItemLaunchService _launcher;
    private readonly ITerminalConnectionFactory _factory;
    private readonly TerminalSessionRegistry _sessions;
    private readonly ITabContentRegistry _tabs;
    private readonly IItemActivityService _activity;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly IShellResolver _shells;
    private readonly Octopus.FileSystem.IFileTreeService _files;
    private readonly Octopus.Git.IGitService _git;
    private readonly PathComparer _paths;
    private readonly IWorkspaceManager? _workspaces;
    private readonly IGitHubTaskProvider? _taskProvider;
    private readonly ILocalSystemMetricsCollector? _metrics;
    private readonly IExecutableLocator? _locator;
    private readonly ILoginEnvironment? _login;
    private readonly IProjectIconStore? _icons;
    private readonly IBotService? _bots;
    private readonly IBotGroupService? _botGroups;
    private readonly RemoteClientRuntime? _groupPeers;
    private readonly IBotGroupRemoteRuntime? _groupMemberRuntime;
    private readonly IDeviceWorkspaceOperations? _deviceWorkspaces;
    private readonly UsageRegistry? _usage;
    private readonly IAgentAccountService? _accounts;
    private readonly ISshHostCatalog? _sshHosts;
    private readonly ISshHostTester? _sshTester;
    private readonly ITunnelService? _tunnels;
    private readonly IModelProviderService? _providers;
    private readonly IModelDiscovery? _modelDiscovery;
    private readonly IWorkspaceCleanupService? _cleanup;
    private readonly IPluginCatalog? _pluginCatalog;
    private readonly PluginManager? _pluginManager;
    private readonly IAutoStartService? _autoStart;
    private readonly IAppPaths? _appPaths;
    private readonly CoWorkIntegrationService? _cowork;
    private readonly IConfigBackupService? _configBackup;
    private readonly ITeamConfigService? _teamConfig;
    private readonly HostConversations _conversations;
    private readonly HostReadablePaths _readablePaths = new([ClipboardImages.DefaultFolder]);
    private readonly Lock _agentsSignatureGate = new();
    private readonly CancellationTokenSource _agentScanLoopStop = new();
    private string _lastExposedAgentsSignature;
    private readonly HostAgentModels _agentModels;

    // An agent installed after startup (or one an installer drops onto a PATH the login shell only exports later)
    // shows up within one interval; clients learn of it through the Changed notification pipeline.
    private static readonly TimeSpan AgentRescanInterval = TimeSpan.FromMinutes(5);

    public HostWorkspace(IProjectService projects, IItemLaunchService launcher, ITerminalConnectionFactory factory, TerminalSessionRegistry sessions,
        ITabContentRegistry tabs, IItemActivityService activity, IAgentCatalog catalog, IAgentScanner scanner, ISettingsStore settings, IShellResolver shells,
        Octopus.FileSystem.IFileTreeService files, Octopus.Git.IGitService git, PathComparer paths,
        IWorkspaceManager? workspaces = null, IGitHubTaskProvider? taskProvider = null,
        ILocalSystemMetricsCollector? metrics = null, IExecutableLocator? locator = null, ILoginEnvironment? login = null,
        IProjectIconStore? icons = null, IBotService? bots = null, IBotGroupService? botGroups = null,
        UsageRegistry? usage = null, IAgentAccountService? accounts = null,
        ISshHostCatalog? sshHosts = null, ISshHostTester? sshTester = null, ITunnelService? tunnels = null,
        IModelProviderService? providers = null, IWorkspaceCleanupService? cleanup = null,
        IPluginCatalog? pluginCatalog = null, PluginManager? pluginManager = null, IAutoStartService? autoStart = null,
        IModelDiscovery? modelDiscovery = null,
        RemoteClientRuntime? groupPeers = null, IBotGroupRemoteRuntime? groupMemberRuntime = null,
        IDeviceWorkspaceOperations? deviceWorkspaces = null,
        IAppPaths? appPaths = null, CoWorkIntegrationService? cowork = null,
        IConfigBackupService? configBackup = null, ITeamConfigService? teamConfig = null)
    {
        _files = files;
        _git = git;
        _paths = paths;
        _workspaces = workspaces;
        _taskProvider = taskProvider;
        _metrics = metrics;
        _locator = locator;
        _login = login;
        _icons = icons;
        _bots = bots;
        _botGroups = botGroups;
        _groupPeers = groupPeers;
        _groupMemberRuntime = groupMemberRuntime;
        _deviceWorkspaces = deviceWorkspaces;
        _usage = usage;
        _accounts = accounts;
        _sshHosts = sshHosts;
        _sshTester = sshTester;
        _tunnels = tunnels;
        _providers = providers;
        _modelDiscovery = modelDiscovery;
        _cleanup = cleanup;
        _pluginCatalog = pluginCatalog;
        _pluginManager = pluginManager;
        _autoStart = autoStart;
        _appPaths = appPaths;
        _cowork = cowork;
        _configBackup = configBackup;
        _teamConfig = teamConfig;
        _projects = projects;
        _launcher = launcher;
        _factory = factory;
        _sessions = sessions;
        _tabs = tabs;
        _activity = activity;
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _shells = shells;
        _conversations = new HostConversations(tabs);
        _lastExposedAgentsSignature = ComputeExposedAgentsSignature();
        _agentModels = new HostAgentModels(modelDiscovery, () => UiContext.Run(() => AgentCatalogChanged?.Invoke()));
        _scanner.Changed += OnAgentScanChanged;
        projects.Changed += OnProjectsChanged;
        activity.Changed += OnActivityChanged;
        bots?.Changed += OnBotsChanged;
        botGroups?.Changed += OnBotGroupsChanged;
        scanner.Changed += OnAgentsStateChanged;
        catalog.Changed += OnAgentsStateChanged;
        settings.Changed += OnAgentsStateChanged;
        _ = AgentRescanLoopAsync();
    }

    public event Action? Changed;
    public event Action? AgentCatalogChanged;
    public event Action<ItemMessage>? ItemChanged;

    /// <summary>True when any hosted agent conversation currently has an active turn (used by cloud host idle reporting).</summary>
    public bool HasActiveAgentTurns => _conversations.HasActiveAgentTurns;

    /// <summary>Whether the window shows the dark terminal colors: a session started for a device gets the same ones.</summary>
    public Func<bool> IsDark { get; set; } = static () => true;

    /// <summary>Optional team id bound to this cloud host in Team Mode so all local projects inherit its Enforced Policy.</summary>
    public string? HostTeamId { get; set; }

    public HostInfoMessage Info => new()
    {
        Name = Environment.MachineName,
        Os = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "linux",
        AppVersion = AppVersion,
        Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    };

    public static string AppVersion { get; } =
        typeof(HostWorkspace).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    // Only folders of this computer: a project on an SSH host is this computer's view of yet another machine.
    public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => OnUi<IReadOnlyList<ProjectMessage>>(() =>
        [.. _projects.Projects.Where(ProjectLocation.IsOnThisComputer).Select(ToMessage)]);

    public Task<IReadOnlyList<ProjectGroupMessage>> ListProjectGroupsAsync() => OnUi<IReadOnlyList<ProjectGroupMessage>>(() =>
        [.. _projects.Groups.Where(g => g.RemoteHost is null).Select(ToGroupMessage)]);

    public Task<ProjectGroupMessage> CreateProjectGroupAsync(CreateProjectGroupMessage request) => OnUi(() =>
    {
        var name = request.Name.Trim();
        if (name.Length == 0) throw new RemoteException(RemoteProtocol.InvalidParams, "Group name is required.");
        var localProjectIds = request.ProjectIds?
            .Where(id => _projects.Projects.Any(p => p.Id == id && ProjectLocation.IsOnThisComputer(p)))
            .ToList();
        var group = _projects.AddGroup(name, localProjectIds);
        if (!string.IsNullOrWhiteSpace(request.Color)) _projects.SetGroupColor(group.Id, request.Color.Trim());
        if (request.MergeWorkspaces) _projects.SetGroupMergeWorkspaces(group.Id, true);
        return ToGroupMessage(group);
    });

    public Task<ProjectGroupMessage> UpdateProjectGroupAsync(UpdateProjectGroupMessage request) => OnUi(() =>
    {
        var group = _projects.Groups.FirstOrDefault(g => g.Id == request.GroupId && g.RemoteHost is null)
            ?? throw new RemoteException(RemoteMethods.NotFound, "The project group does not exist on the host.");
        if (!string.IsNullOrWhiteSpace(request.Name)) _projects.RenameGroup(group.Id, request.Name.Trim());
        if (request.ClearColor) _projects.SetGroupColor(group.Id, null);
        else if (request.Color is not null) _projects.SetGroupColor(group.Id, Blank(request.Color));
        if (request.MergeWorkspaces is { } merge) _projects.SetGroupMergeWorkspaces(group.Id, merge);
        return ToGroupMessage(group);
    });

    public Task DeleteProjectGroupAsync(string groupId) => OnUi(() =>
    {
        if (_projects.Groups.All(g => g.Id != groupId || g.RemoteHost is not null))
            throw new RemoteException(RemoteMethods.NotFound, "The project group does not exist on the host.");
        _projects.RemoveGroup(groupId);
        return true;
    });

    public Task SetProjectGroupAsync(string projectId, string? groupId) => OnUi(() =>
    {
        FindProject(projectId);
        if (!string.IsNullOrWhiteSpace(groupId) && _projects.Groups.All(g => g.Id != groupId || g.RemoteHost is not null))
            throw new RemoteException(RemoteMethods.NotFound, "The project group does not exist on the host.");
        _projects.MoveProjectToGroup(projectId, string.IsNullOrWhiteSpace(groupId) ? null : groupId);
        return true;
    });

    public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => OnUi(() =>
    {
        var path = ExpandHome(request.Path.Trim());
        if (path.Length == 0 || !Path.IsPathRooted(path)) throw new RemoteException(RemoteProtocol.InvalidParams, "The folder must be a full path on the host.");
        if (!Directory.Exists(path))
        {
            if (!request.CreateFolder) throw new RemoteException(RemoteMethods.NotFound, $"The folder '{path}' does not exist on the host.");
            try { Directory.CreateDirectory(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
        }
        var added = _projects.AddProject(path, request.Name, activate: false);
        EnsureProjectTeamId(added);
        return ToMessage(added);
    });

    public async Task<ProjectIconMessage?> GetProjectIconAsync(string projectId)
    {
        var imageName = await OnUi(() => FindProject(projectId).Image).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(imageName) || _icons is null)
        {
            return new ProjectIconMessage();
        }
        var bytes = await Task.Run(() => _icons.ReadBytes(imageName)).ConfigureAwait(false);
        if (bytes is not { Length: > 0 } || bytes.Length > RemoteMethods.ProjectIconMaxBytes)
        {
            return new ProjectIconMessage();
        }
        return new ProjectIconMessage
        {
            Image = imageName,
            Data = Convert.ToBase64String(bytes),
        };
    }

    public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => OnUi<IReadOnlyList<ItemMessage>>(() =>
    {
        var project = FindProject(projectId);
        return [.. ProjectItemOrder.OrderSessionItems(project).Select(item => ToMessage(project, item))];
    });

    public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) =>
        CreateItemAsync(request, teamProxy: null);

    public async Task<ItemMessage> CreateItemAsync(CreateItemMessage request, TeamSessionProxyContext? teamProxy)
    {
        if (request.Kind == ItemKinds.Agent
            && !string.IsNullOrWhiteSpace(request.AgentId)
            && _catalog.Find(request.AgentId) is { } requestedDefinition
            && _scanner.Find(requestedDefinition.Id) is null)
        {
            // Self-heal when an agent was manually installed on the host after startup scan.
            try { await _scanner.ScanAsync().ConfigureAwait(false); }
            catch (Exception) { }
        }

        return await OnUi(() => CreateItemOnUi(request, teamProxy)).ConfigureAwait(false);
    }

    private ItemMessage CreateItemOnUi(CreateItemMessage request, TeamSessionProxyContext? teamProxy = null)
    {
        var project = FindProject(request.ProjectId);
        EnsureProjectTeamId(project, teamProxy?.TeamId);
        ProjectWorkspace? workspace = null;
        if (!string.IsNullOrWhiteSpace(request.WorkspaceId))
        {
            workspace = project.Workspaces.FirstOrDefault(w => w.Id == request.WorkspaceId)
                ?? throw new RemoteException(RemoteMethods.NotFound, "The branch workspace does not exist on the host.");
        }

        ProjectItem item;
        if (request.Kind == ItemKinds.Agent)
        {
            var definition = request.AgentId is null ? null : _catalog.Find(request.AgentId);
            if (definition is null || _scanner.Find(definition.Id) is null)
            {
                throw new RemoteException(RemoteMethods.NotFound, $"The agent '{request.AgentId}' is not installed on the host.");
            }
            var prompt = Blank(request.Prompt);
            if (request.InjectTaskPrompt && workspace?.Task is { } task)
            {
                var taskBlock = WorkspaceManager.FormatTaskPrompt(task);
                prompt = prompt is null ? taskBlock : $"{taskBlock}\n\n{prompt}";
            }
            AgentSurface? requestedSurface = request.Surface switch
            {
                ItemSurfaces.Gui when definition.SupportsAcp => AgentSurface.Gui,
                ItemSurfaces.Gui => throw new RemoteException(RemoteMethods.NotAllowed, $"The agent '{definition.Name}' does not support GUI conversations."),
                ItemSurfaces.Terminal => AgentSurface.Terminal,
                _ => null,
            };
            RemoteTunnelProviderSpec? tunnelSpec = null;
            string? tunnelLoopback = null;
            string? requestedBackendRef = null;
            if (teamProxy is null && request.TunnelProvider is { } tp && !string.IsNullOrWhiteSpace(tp.LoopbackBaseUrl))
            {
                tunnelLoopback = tp.LoopbackBaseUrl;
                tunnelSpec = ToTunnelSpec(tp);
            }
            else if (teamProxy is null)
            {
                requestedBackendRef = HostProviderSettingsHelper.NormalizeHostBackendRef(request.BackendRef);
            }
            var requestedPermission = ResolveRemotePermission(definition, request.Permission);
            item = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = definition.Id,
                Title = Blank(request.Title)?.Trim() ?? definition.Name,
                CollabOriginDevice = Blank(request.OriginDevice)?.Trim(),
                CollabOriginDeviceId = Blank(request.OriginDeviceId)?.Trim(),
                CollabOriginSession = Blank(request.OriginDevice) is null ? null : Blank(request.OriginSession)?.Trim(),
                CollabOriginSessionId = Blank(request.OriginDevice) is null ? null : Blank(request.OriginSessionId)?.Trim(),
                WorkspaceId = workspace?.Id,
                WorkingDirectory = workspace?.Path,
                Surface = requestedSurface,
                Launch = new AgentLaunchOptions
                {
                    Model = Blank(request.Model),
                    Effort = Blank(request.Effort),
                    Permission = requestedPermission,
                    Prompt = prompt,
                    Surface = requestedSurface,
                    TunnelProvider = tunnelSpec,
                    TunnelLoopbackBaseUrl = tunnelLoopback,
                    BackendRef = requestedBackendRef,
                    BackendPinned = requestedBackendRef is not null,
                    CollabDeliveryId = Blank(request.CollabDeliveryId),
                },
            };
            ApplyTeamSessionProxy(item, teamProxy);
            ApplyEnforcedAgentLaunchPolicy(project, item);
        }
        else
        {
            var chosen = _settings.Current.Terminal.Shell;
            var shell = (string.IsNullOrEmpty(chosen) ? null : _shells.Describe(chosen)) ?? _shells.GetDefaultShell();
            item = new ProjectItem
            {
                Kind = ProjectItemKind.Terminal,
                Title = shell.Name,
                WorkspaceId = workspace?.Id,
                WorkingDirectory = workspace?.Path,
            };
        }
        // Behind whatever the person at this computer is looking at.
        _projects.AddItem(project, item, activate: false);
        return ToMessage(project, item);
    }

    public async Task RemoveItemAsync(string itemId)
    {
        await OnUi(() =>
        {
            FindItem(itemId);
            _projects.RemoveItem(itemId);
            return true;
        }).ConfigureAwait(false);
        // The window closes the item's tab if it built one; a session that never had a tab is ended here.
        await _tabs.ReleaseAsync(itemId).ConfigureAwait(false);
        await _sessions.CloseAsync(itemId).ConfigureAwait(false);
    }

    public Task RenameItemAsync(string itemId, string? title) => OnUi(() =>
    {
        FindItem(itemId);
        _projects.RenameItem(itemId, Blank(title));
        return true;
    });

    public Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(string projectId) =>
        GetWorkspaceOptionsAsync(new WorkspaceOptionsRequestMessage { ProjectId = projectId });

    public async Task<WorkspaceOptionsMessage> GetWorkspaceOptionsAsync(WorkspaceOptionsRequestMessage request)
    {
        var project = await OnUi(() => FindProject(request.ProjectId)).ConfigureAwait(false);
        if (!Directory.Exists(project.Path)) return new WorkspaceOptionsMessage();
        var repoRoot = await _git.FindRepositoryRootAsync(project.Path).ConfigureAwait(false);
        if (repoRoot is null) return new WorkspaceOptionsMessage();
        if (request.Fetch)
        {
            // Best effort: a host without network or credentials still answers with what it has.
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

        var defaultBranch = branches.FirstOrDefault(b => !b.IsRemote && b.IsCurrent)?.Name
            ?? branches.FirstOrDefault(b => !b.IsRemote && (b.Name == "main" || b.Name == "master"))?.Name
            ?? branches.FirstOrDefault(b => !b.IsRemote)?.Name;

        var message = new WorkspaceOptionsMessage
        {
            IsGitRepository = true,
            DefaultBranch = defaultBranch,
            WorkspacesDirectory = _workspaces is null
                ? null
                : WorkspacePaths.FormatHomePath(_workspaces.ProjectWorkspacesDirectory(project), _workspaces.HomeDirectory),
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
        if (_workspaces is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Branch workspaces are not enabled on this host.");
        }
        var project = await OnUi(() => FindProject(request.ProjectId)).ConfigureAwait(false);
        var branch = request.BranchName.Trim();
        if (branch.Length == 0)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "A branch name is required.");
        }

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
                Title = Blank(request.TaskTitle) ?? Blank(request.TaskUrl) ?? "",
                Url = Blank(request.TaskUrl),
                Body = Blank(request.TaskBody),
            };
        }

        var result = await _workspaces.CreateAsync(project, new CreateWorkspaceRequest(
            request.CreateBranch,
            branch,
            Blank(request.BaseCommit) ?? Blank(request.BaseRef),
            request.IsRemoteBranch,
            task,
            InjectTaskPrompt: false,
            AfterCreate: WorkspaceAfterCreate.None)).ConfigureAwait(false);

        if (!result.Succeeded || result.Workspace is null)
        {
            throw new RemoteException(RemoteMethods.StartFailed, result.Error ?? "Failed to create branch workspace.");
        }
        var created = result.Workspace;
        var originDeviceName = Blank(request.OriginDevice)?.Trim();
        var originDeviceId = Blank(request.OriginDeviceId)?.Trim();
        var originSession = originDeviceName is null ? null : Blank(request.OriginSession)?.Trim();
        var originSessionId = originDeviceName is null ? null : Blank(request.OriginSessionId)?.Trim();
        if ((request.IsDelegated && !created.IsDelegated)
            || originDeviceName is not null
            || originDeviceId is not null)
        {
            // Another computer's task works here: keep provenance and protect unmerged work from auto-cleanup (design/29 B4).
            await OnUi(() =>
            {
                if (request.IsDelegated) created.IsDelegated = true;
                if (originDeviceName is not null) created.OriginDeviceName = originDeviceName;
                if (originDeviceId is not null) created.OriginDeviceId = originDeviceId;
                if (originSession is not null) created.OriginSessionTitle = originSession;
                if (originSessionId is not null) created.OriginSessionId = originSessionId;
                if (created.SyncState == WorkspaceSyncState.None && request.IsDelegated)
                {
                    created.SyncState = WorkspaceSyncState.Active;
                }
                _projects.UpdateWorkspace(project, created);
                return true;
            }).ConfigureAwait(false);
        }
        return ToWorkspaceMessage(created);
    }

    public async Task MarkWorkspaceFetchedAsync(WorkspaceMarkFetchedMessage request)
    {
        if (string.IsNullOrWhiteSpace(request.ProjectId)
            || string.IsNullOrWhiteSpace(request.WorkspaceId)
            || string.IsNullOrWhiteSpace(request.HeadSha))
        {
            return;
        }
        await OnUi(() =>
        {
            var project = _projects.Projects.FirstOrDefault(p => p.Id == request.ProjectId);
            if (project is null || !ProjectLocation.IsOnThisComputer(project)) return false;
            var workspace = _projects.FindWorkspace(project, request.WorkspaceId);
            if (workspace is null) return false;
            workspace.OriginFetchedHeadSha = request.HeadSha.Trim();
            if (workspace.SyncState is WorkspaceSyncState.None or WorkspaceSyncState.Active or WorkspaceSyncState.Unfetched)
            {
                workspace.SyncState = WorkspaceSyncState.Fetched;
            }
            _projects.UpdateWorkspace(project, workspace);
            return true;
        }).ConfigureAwait(false);
    }

    public async Task<WorkspaceFetchBackResultMessage> FetchBackWorkspaceAsync(WorkspaceFetchBackMessage request)
    {
        if (_deviceWorkspaces is null)
        {
            return new WorkspaceFetchBackResultMessage { Succeeded = false, Error = "Fetching remote device workspaces is not enabled on this host." };
        }
        var (project, workspace) = await OnUi(() =>
        {
            var p = FindProject(request.ProjectId);
            var w = _projects.FindWorkspace(p, request.WorkspaceId)
                ?? throw new RemoteException(RemoteMethods.NotFound, "The branch workspace does not exist on the host.");
            return (p, w);
        }).ConfigureAwait(false);
        if (!workspace.IsOnOtherDevice())
        {
            return new WorkspaceFetchBackResultMessage { Succeeded = false, Error = "Workspace is already local on this host." };
        }
        var fetched = await _deviceWorkspaces.FetchBackAsync(project, workspace, request.CommitDirty).ConfigureAwait(false);
        return new WorkspaceFetchBackResultMessage
        {
            Succeeded = fetched.Succeeded,
            LocalBranch = fetched.LocalBranch,
            HeadSha = fetched.HeadSha,
            DiffStat = fetched.DiffStat,
            LeftUncommitted = fetched.LeftUncommitted,
            Error = fetched.Error,
        };
    }

    // Repositories for workspaces of another computer's projects (design/27-跨设备分支工作区与设备智能体.md §6.2).

    /// <summary>Where clones made for another computer go: <c>~/.octopus/repos/&lt;name&gt;</c>.</summary>
    private static string RepositoriesRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".octopus", "repos");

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
        return await OnUi(() => ToMessage(_projects.AddProject(target, name, activate: false))).ConfigureAwait(false);
    }

    public async Task<RepoRefsMessage> GetRepositoryRefsAsync(RepoRefsRequestMessage request)
    {
        var path = await OnUi(() => FindProject(request.ProjectId).Path).ConfigureAwait(false);
        var tips = await _git.GetRefTipsAsync(path).ConfigureAwait(false);
        return new RepoRefsMessage { Refs = [.. tips.Select(t => new RepoRefMessage { Name = t.Name, Sha = t.Sha })] };
    }

    public async Task<RepoImportResultMessage> ImportBundleAsync(RepoImportBundleMessage request, string bundlePath)
    {
        if (!string.IsNullOrWhiteSpace(request.CloneAs))
        {
            // Seeding: a repository this host cannot clone from its origin starts from the bundle.
            var name = SafeRepositoryName(request.CloneAs, request.OriginUrl ?? request.CloneAs);
            var target = TargetFolder(null, name);
            var clone = await _git.CloneAsync(bundlePath, target).ConfigureAwait(false);
            if (!clone.Succeeded) throw new RemoteException(RemoteMethods.GitFailed, clone.Error ?? "git clone failed.");
            if (!string.IsNullOrWhiteSpace(request.OriginUrl))
            {
                await _git.SetRemoteUrlAsync(target, "origin", Octopus.Git.RepoIdentity.StripCredentials(request.OriginUrl)).ConfigureAwait(false);
            }
            // The bundle's branches are the clone's remote branches; the same commits also go where a later import puts them.
            await _git.FetchBundleAsync(target, bundlePath).ConfigureAwait(false);
            var created = await OnUi(() => ToMessage(_projects.AddProject(target, name, activate: false))).ConfigureAwait(false);
            return new RepoImportResultMessage { Project = created };
        }
        var (project, root) = await OnUi(() => (FindProject(request.ProjectId), FindProject(request.ProjectId).Path)).ConfigureAwait(false);
        var fetched = await _git.FetchBundleAsync(root, bundlePath).ConfigureAwait(false);
        if (!fetched.Succeeded) throw new RemoteException(RemoteMethods.GitFailed, fetched.Error ?? "git fetch from the bundle failed.");
        return new RepoImportResultMessage { Project = await OnUi(() => ToMessage(project)).ConfigureAwait(false) };
    }

    private static string SafeRepositoryName(string? requested, string url)
    {
        var name = string.IsNullOrWhiteSpace(requested)
            ? (Octopus.Git.RepoIdentity.Normalize(url) ?? "repository").Split('/').Last()
            : requested.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        name = new string([.. name.Select(c => invalid.Contains(c) || c is '/' or '\\' ? '-' : c)]).Trim('.', ' ', '-');
        return name.Length == 0 ? "repository" : name;
    }

    /// <summary>A folder that does not exist yet (or is empty): the one asked for, or a free one under the repositories folder.</summary>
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

    public async Task<WorkspaceStatusMessage> GetWorkspaceStatusAsync(WorkspaceRefMessage request)
    {
        var (_, workspace, sessions) = await OnUi(() => FindWorkspaceOf(request.ProjectId, request.WorkspaceId)).ConfigureAwait(false);
        return await StatusOfAsync(workspace, sessions).ConfigureAwait(false);
    }

    public async Task<RemoveWorkspaceResultMessage> RemoveWorkspaceAsync(RemoveWorkspaceMessage request)
    {
        if (_workspaces is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Branch workspaces are not enabled on this host.");
        }
        var (project, workspace, sessions) = await OnUi(() => FindWorkspaceOf(request.ProjectId, request.WorkspaceId)).ConfigureAwait(false);
        var status = await StatusOfAsync(workspace, sessions).ConfigureAwait(false);
        // The same protection as removing it here: uncommitted work or running sessions need an explicit force.
        if (!request.Force && status.Exists && (status.ChangedFiles > 0 || status.RunningItems > 0))
        {
            return new RemoveWorkspaceResultMessage { Removed = false, Status = status };
        }
        var removed = await _workspaces.RemoveWorkspaceAsync(
            project,
            workspace,
            force: request.Force,
            deleteBranch: request.DeleteBranch,
            forceDeleteBranch: request.DeleteBranch && request.ForceDeleteBranch && (workspace.IsDelegated || request.Force)).ConfigureAwait(false);
        if (!removed.Succeeded)
        {
            throw new RemoteException(RemoteMethods.StartFailed, removed.Error ?? "Failed to remove branch workspace.");
        }
        return new RemoveWorkspaceResultMessage { Removed = true, BranchDeleted = removed.BranchDeleted, Status = status };
    }

    public async Task<(WorkspaceExportMessage Result, string? BundlePath)> ExportWorkspaceAsync(WorkspaceExportRequestMessage request)
    {
        var (project, workspace, _) = await OnUi(() => FindWorkspaceOf(request.ProjectId, request.WorkspaceId)).ConfigureAwait(false);
        if (ResolveActiveEnforcedPolicy(project)?.DisallowWorkspaceExport == true)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "workspace_export_disallowed_by_policy");
        }
        if (!Directory.Exists(workspace.Path)) throw new RemoteException(RemoteMethods.NotFound, "The branch workspace's folder is gone.");
        var status = await _git.GetStatusAsync(workspace.Path).ConfigureAwait(false);
        var changed = status?.Changes.Select(c => c.Path).Distinct(StringComparer.Ordinal).Count() ?? 0;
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
        foreach (var sha in request.Known.Where(s => s.Length is >= 7 and <= 64 && s.All(char.IsAsciiHexDigit)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2000))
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

    private (Project Project, ProjectWorkspace Workspace, int Sessions) FindWorkspaceOf(string projectId, string workspaceId)
    {
        var project = FindProject(projectId);
        var workspace = project.Workspaces.FirstOrDefault(w => w.Id == workspaceId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "No such branch workspace.");
        var sessions = project.Items.Count(i => i.WorkspaceId == workspace.Id && i.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent);
        return (project, workspace, sessions);
    }

    private string? ResolveRemotePermission(AgentDefinition definition, string? requested)
    {
        var raw = Blank(requested);
        if (raw is null) return null;
        var canonical = PermissionModes.All.FirstOrDefault(m => string.Equals(m, raw, StringComparison.OrdinalIgnoreCase))
            ?? throw new RemoteException(RemoteMethods.NotAllowed, $"Unknown permission mode '{raw}'.");
        if (canonical == PermissionModes.Full && !_settings.Current.Agents.Collab.AllowRemoteFullAccess)
        {
            return null;
        }
        if (SupportsPermissionMode(definition, canonical))
        {
            return canonical;
        }
        if (canonical == PermissionModes.Full)
        {
            foreach (var fallback in new[] { PermissionModes.Auto, PermissionModes.DontAsk, PermissionModes.AcceptEdits })
            {
                if (SupportsPermissionMode(definition, fallback)) return fallback;
            }
        }
        return null;
    }

    private static bool SupportsPermissionMode(AgentDefinition definition, string mode)
    {
        if (definition.Acp?.PermissionModes?.ContainsKey(mode) == true) return true;
        if (mode == PermissionModes.Full && definition.Acp?.FullAccessArgs is { Count: > 0 }) return true;
        return definition.Capabilities.Permission?.Modes.ContainsKey(mode) == true;
    }

    private async Task<WorkspaceStatusMessage> StatusOfAsync(ProjectWorkspace workspace, int sessions)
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
            ChangedFiles = status?.Changes.Select(c => c.Path).Distinct(StringComparer.Ordinal).Count() ?? 0,
            Ahead = status is { Upstream.Length: > 0 } ? status.Ahead : -1,
            RunningItems = sessions,
        };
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

    public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => ListAgentsAsync(rescan: false);

    public async Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(bool rescan, CancellationToken cancellationToken = default)
    {
        if (rescan)
        {
            await _scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
        }
        return await OnUi<IReadOnlyList<AgentMessage>>(() =>
        {
            var agents = _settings.Current.Agents;
            var list = new List<AgentMessage>();
            foreach (var installation in _scanner.Current.Installations)
            {
                if (_catalog.Find(installation.AgentId) is not { } definition || !agents.ProfileOf(definition.Id).Enabled) continue;
                var profile = agents.ProfileOf(definition.Id);
                var capabilities = definition.Capabilities;
                list.Add(new AgentMessage
                {
                    Id = definition.Id,
                    Name = definition.Name,
                    Models = [.. _agentModels.GetModels(definition, installation.Path, profile)
                        .Select(option => new AgentChoiceMessage { Id = option.Id, Label = option.DisplayLabel })],
                    DefaultModel = profile.Model,
                    AllowCustomModel = capabilities.Model?.AllowCustom ?? false,
                    EffortLabel = capabilities.Effort is null ? null : capabilities.Effort.Label ?? "Effort",
                    Efforts = [.. (capabilities.Effort?.Options ?? []).Select(option => new AgentChoiceMessage { Id = option.Id, Label = option.DisplayLabel })],
                    TakesPrompt = capabilities.Prompt is not null,
                    IsDefault = definition.Id == agents.DefaultAgentId,
                    SupportsAcp = definition.SupportsAcp,
                    DefaultSurface = definition.SupportsAcp && AgentSurfaceResolver.Resolve(definition, agents) == AgentSurface.Gui
                        ? ItemSurfaces.Gui
                        : ItemSurfaces.Terminal,
                    DefaultBackend = profile.DefaultBackend,
                    Providers = HostProviderSettingsHelper.BuildAgentProviders(_providers, definition),
                });
            }
            return list;
        }).ConfigureAwait(false);
    }

    public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom: null, supportsClipboardWrite: false, tunnelProvider: null);

    public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink, ulong? resumeFrom) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom, supportsClipboardWrite: false, tunnelProvider: null);

    public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink, ulong? resumeFrom, bool supportsClipboardWrite) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom, supportsClipboardWrite, tunnelProvider: null);

    public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink, ulong? resumeFrom, bool supportsClipboardWrite, LlmTunnelProviderMessage? tunnelProvider) => OnUi<ISessionAttachment>(() =>
    {
        var (project, item) = FindItem(itemId, reopenClosedBotChat: true, requireGui: false);
        ApplyTunnelProvider(item, tunnelProvider);
        ApplyEnforcedAgentLaunchPolicy(project, item);
        var size = new TerminalSize(columns, rows, 0, 0);
        TerminalSession session;
        try
        {
            var dark = IsDark();
            session = _sessions.GetOrStart(item.Id, leaseId => _launcher.PlanLaunch(project, item, leaseId: leaseId), _factory, size, TerminalPalettes.For(dark),
                TerminalPalettes.SchemeFor(dark), Math.Max(100, _settings.Current.Terminal.ScrollbackLines), out var created, advertiseOsc52: supportsClipboardWrite);
            if (created)
            {
                // No tab reports for it yet: its title and its end feed the activity of the item from here.
                session.TitleChanged += title => _activity.ReportTitle(item.Id, title);
                session.Exited += _ => _activity.ReportExit(item.Id);
                Changed?.Invoke();
            }
        }
        catch (Exception e) when (e is not RemoteException)
        {
            throw new RemoteException(RemoteMethods.StartFailed, e.Message);
        }
        return new SessionAttachment(session, sink, nativeSnapshot, claimSize, size, resumeFrom);
    });

    public Task RestartAsync(string itemId) => RestartAsync(itemId, tunnelProvider: null, teamProxy: null);

    public Task RestartAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider) =>
        RestartAsync(itemId, tunnelProvider, teamProxy: null);

    public async Task RestartAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider, TeamSessionProxyContext? teamProxy)
    {
        var session = await OnUi(() =>
        {
            var (project, item) = FindItem(itemId, reopenClosedBotChat: false, requireGui: false);
            if (teamProxy is not null)
            {
                EnsureProjectTeamId(project, teamProxy.TeamId);
                ApplyTeamSessionProxy(item, teamProxy);
            }
            else
            {
                ApplyTunnelProvider(item, tunnelProvider);
            }
            ApplyEnforcedAgentLaunchPolicy(project, item);
            return _sessions.Find(itemId) ?? throw new RemoteException(RemoteMethods.NotFound, "The item has no terminal yet.");
        }).ConfigureAwait(false);
        await OnUiAsync(session.RestartAsync).ConfigureAwait(false);
    }

    // ---- GUI conversations (AcpMessages.cs) ----

    public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated) =>
        AttachConversationAsync(itemId, updated, tunnelProvider: null, reconnect: false);

    public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated, LlmTunnelProviderMessage? tunnelProvider) =>
        AttachConversationAsync(itemId, updated, tunnelProvider, reconnect: false);

    public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated, LlmTunnelProviderMessage? tunnelProvider, bool reconnect) => OnUi(() =>
    {
        var (project, item) = FindConversation(itemId, reopenClosedBotChat: true);
        var workingDirectory = item.WorkingDirectory ?? project.Path;
        var tunnelUpdated = ApplyTunnelProvider(item, tunnelProvider);
        ApplyEnforcedAgentLaunchPolicy(project, item);
        var attachment = _conversations.Attach(
            project,
            item,
            update =>
            {
                _readablePaths.RecordFromUpdate(update, workingDirectory, ResolveRealPath);
                updated(update);
            },
            reconnect: reconnect,
            tunnelUpdated: tunnelUpdated);
        _readablePaths.RecordFromSnapshot(attachment.Snapshot, workingDirectory, ResolveRealPath);
        return attachment;
    });

    internal static void ApplyTeamSessionProxy(ProjectItem item, TeamSessionProxyContext? teamProxy)
    {
        if (item.Kind != ProjectItemKind.Agent || teamProxy is null)
        {
            return;
        }

        item.Launch ??= new AgentLaunchOptions();
        // Host-managed TeamGatewayLoopbackProxy always overrides any controller tunnel or local personal backend.
        item.Launch.TunnelProvider = null;
        item.Launch.TunnelLoopbackBaseUrl = null;
        item.Launch.BackendPinned = true;
        item.Launch.BackendRef = null;
        item.Launch.Env ??= new Dictionary<string, string>(StringComparer.Ordinal);
        var placeholderKey = "oct-team-" + teamProxy.GrantToken;
        item.Launch.Env["ANTHROPIC_BASE_URL"] = teamProxy.AnthropicBaseUrl;
        item.Launch.Env["ANTHROPIC_API_KEY"] = placeholderKey;
        item.Launch.Env["OPENAI_BASE_URL"] = teamProxy.OpenAiBaseUrl;
        item.Launch.Env["OPENAI_API_KEY"] = placeholderKey;
        item.Launch.Env["OCTOPUS_TEAM_ID"] = teamProxy.TeamId;
        item.Launch.Env["OCTOPUS_TEAM_ACCOUNT_ID"] = teamProxy.AccountId;
        item.Launch.Env["CLAUDE_CODE_AUTO_MODE_SERVER"] = "0";
    }

    internal IReadOnlyList<McpServerRecord> ResolveEffectiveMcpServers(Project project, string? activeWorkspacePath = null)
    {
        EnsureProjectTeamId(project);
        return _teamConfig is not null
            ? _teamConfig.ResolveEffectiveMcpServers(project, activeWorkspacePath)
            : _settings.Current.Agents.McpServers;
    }

    internal void ApplyEnforcedAgentLaunchPolicy(Project project, ProjectItem item)
    {
        if (item.Kind != ProjectItemKind.Agent || _teamConfig is null)
        {
            return;
        }

        EnsureProjectTeamId(project);
        var agentId = item.AgentId ?? "";
        var cwd = AgentLaunchPaths.EffectiveWorkingDirectory(project, item);
        var enforced = ResolveActiveEnforcedPolicy(project);
        var effective = _teamConfig.ResolveEffectiveAgentDefaults(project, agentId, cwd, item.Launch);

        item.Launch ??= new AgentLaunchOptions();
        // Apply Layer 3/4 defaults first when not explicitly set on the launch request.
        if (string.IsNullOrWhiteSpace(item.Launch.Model) && !string.IsNullOrWhiteSpace(effective.Model))
        {
            item.Launch.Model = effective.Model;
        }
        if (string.IsNullOrWhiteSpace(item.Launch.Effort) && !string.IsNullOrWhiteSpace(effective.Effort))
        {
            item.Launch.Effort = effective.Effort;
        }
        if (string.IsNullOrWhiteSpace(item.Launch.Permission) && !string.IsNullOrWhiteSpace(effective.Permission))
        {
            item.Launch.Permission = effective.Permission;
        }
        if (item.Launch.Fast is null && effective.Fast is not null)
        {
            item.Launch.Fast = effective.Fast;
        }

        if (enforced is not null)
        {
            // Enforce Layer 6 guardrails unconditionally after defaults so forged client options can never bypass
            // MaxPermissionMode, ForcedModel, AllowedModels, or BlockedModels on either Terminal or ACP paths.
            if (!string.IsNullOrWhiteSpace(enforced.MaxPermissionMode))
            {
                item.Launch.Permission = effective.Permission;
            }
            if (!string.IsNullOrWhiteSpace(enforced.ForcedModel)
                || enforced.BlockedModels is { Count: > 0 }
                || enforced.AllowedModels is { Count: > 0 })
            {
                item.Launch.Model = effective.Model;
                item.Launch.ModelPinned = true;
            }
        }
    }

    public bool IsWorkspaceExportDisallowed(string? projectId = null)
    {
        if (_teamConfig is null) return false;
        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var project = _projects.Projects.FirstOrDefault(p => p.Id == projectId && ProjectLocation.IsOnThisComputer(p));
            if (project is not null)
            {
                return ResolveActiveEnforcedPolicy(project)?.DisallowWorkspaceExport == true;
            }
        }
        if (ResolveActiveEnforcedPolicy()?.DisallowWorkspaceExport == true) return true;
        return _projects.Projects.Any(p =>
            ProjectLocation.IsOnThisComputer(p)
            && _teamConfig.ResolveEnforcedPolicy(p)?.DisallowWorkspaceExport == true);
    }

    public bool IsHostConfigExportDisallowed()
    {
        if (_teamConfig is null) return false;
        if (ResolveActiveEnforcedPolicy()?.DisallowHostConfigExport == true) return true;
        return _projects.Projects.Any(p =>
            ProjectLocation.IsOnThisComputer(p)
            && _teamConfig.ResolveEnforcedPolicy(p)?.DisallowHostConfigExport == true);
    }

    private TeamEnforcedPolicy? ResolveActiveEnforcedPolicy(Project? project = null)
    {
        if (_teamConfig is null) return null;
        if (project is not null)
        {
            EnsureProjectTeamId(project);
            if (_teamConfig.ResolveEnforcedPolicy(project) is { } projectPolicy)
            {
                return projectPolicy;
            }
        }
        return !string.IsNullOrWhiteSpace(HostTeamId)
            ? _teamConfig.GetTeamCloudConfig(HostTeamId)?.EnforcedPolicy
            : null;
    }

    private void EnsureProjectTeamId(Project project, string? explicitTeamId = null)
    {
        if (!string.IsNullOrWhiteSpace(project.TeamId)) return;
        var effectiveTeamId = !string.IsNullOrWhiteSpace(explicitTeamId) ? explicitTeamId.Trim() : HostTeamId?.Trim();
        if (!string.IsNullOrWhiteSpace(effectiveTeamId))
        {
            project.TeamId = effectiveTeamId;
        }
    }

    private void ValidateConversationOptionAgainstPolicy(Project project, ProjectItem item, AcpSetOptionMessage option)
    {
        var enforced = ResolveActiveEnforcedPolicy(project);
        if (enforced is null || string.IsNullOrWhiteSpace(option.Value))
        {
            return;
        }

        var value = option.Value.Trim();
        if (option.Kind is AcpOptionKinds.Permission or AcpOptionKinds.Mode
            && !string.IsNullOrWhiteSpace(enforced.MaxPermissionMode)
            && PermissionRank(value, unknownAsMax: true) > PermissionRank(enforced.MaxPermissionMode, unknownAsMax: false))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "policy_permission_denied");
        }

        if (option.Kind == AcpOptionKinds.Model)
        {
            if (!string.IsNullOrWhiteSpace(enforced.ForcedModel)
                && !string.Equals(value, enforced.ForcedModel.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "policy_model_denied");
            }
            if (enforced.BlockedModels is { Count: > 0 } blocked
                && blocked.Any(b => string.Equals(b?.Trim(), value, StringComparison.OrdinalIgnoreCase)))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "policy_model_denied");
            }
            if (enforced.AllowedModels is { Count: > 0 } allowed
                && !allowed.Any(a => string.Equals(a?.Trim(), value, StringComparison.OrdinalIgnoreCase)))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "policy_model_denied");
            }
        }
    }

    private static int PermissionRank(string mode, bool unknownAsMax = false) => mode.Trim().ToLowerInvariant() switch
    {
        "plan" => 0,
        "default" => 1,
        "acceptedits" => 2,
        "auto" => 3,
        "dontask" => 4,
        "full" => 5,
        _ => unknownAsMax ? 5 : 1,
    };

    private static bool ApplyTunnelProvider(ProjectItem item, LlmTunnelProviderMessage? tunnel)
    {
        if (item.Kind != ProjectItemKind.Agent
            || tunnel is null
            || string.IsNullOrWhiteSpace(tunnel.LoopbackBaseUrl))
        {
            return false;
        }
        var previousLoopback = item.Launch?.TunnelLoopbackBaseUrl;
        var previousGrant = item.Launch?.TunnelProvider?.GrantToken;
        var changed = item.Launch?.TunnelProvider is null
            || !string.Equals(previousLoopback, tunnel.LoopbackBaseUrl, StringComparison.Ordinal)
            || !string.Equals(previousGrant, tunnel.GrantToken, StringComparison.Ordinal);
        item.Launch ??= new AgentLaunchOptions();
        item.Launch.TunnelLoopbackBaseUrl = tunnel.LoopbackBaseUrl;
        item.Launch.TunnelProvider = ToTunnelSpec(tunnel);
        return changed;
    }

    private static RemoteTunnelProviderSpec ToTunnelSpec(LlmTunnelProviderMessage tp) => new()
    {
        GrantToken = tp.GrantToken,
        DisplayName = tp.DisplayName,
        Protocol = ParseTunnelProtocol(tp.Protocol),
        AuthEnvPreference = tp.AuthEnvPreference,
        IsolateConfigDir = tp.IsolateConfigDir,
        EnableAutoModeServer = tp.EnableAutoModeServer,
        Models =
        [
            .. tp.Models.Select(m => new ManagedModelSpec
            {
                Id = m.Id,
                DisplayName = m.DisplayName,
                Enabled = true,
                Tier = Enum.TryParse<ModelSlotTier>(m.Tier, ignoreCase: true, out var tier) ? tier : ModelSlotTier.None,
                SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
            }),
        ],
    };

    public Task<AcpHistoryMessage> ReadConversationHistoryAsync(AcpHistoryRequestMessage request) => OnUi(() =>
    {
        var (project, item) = FindConversation(request.ItemId);
        var history = _conversations.ReadHistory(project, item, request);
        _readablePaths.RecordFromHistory(history, item.WorkingDirectory ?? project.Path, ResolveRealPath);
        return history;
    });

    public Task PromptAsync(AcpPromptMessage prompt) => PromptAsync(prompt, sender: null);

    public async Task PromptAsync(AcpPromptMessage prompt, PromptSenderContext? sender)
    {
        // Validate surface and capture allowed attachment roots BEFORE any reopen, so invalid surface or attachment
        // requests never reopen a closed bot chat.
        var (roots, wasClosed) = await OnUi(() => PeekConversationRoots(prompt.ItemId)).ConfigureAwait(false);
        // What is attached must be inside the conversation's project or the host's session upload folder.
        var uploadFolder = Path.GetFullPath(ClipboardImages.DefaultFolder);
        var paths = new List<string>();
        foreach (var path in prompt.Attachments ?? [])
        {
            string full;
            try { full = Path.GetFullPath(ExpandHome(path.Trim())); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
            if (!roots.Any(root => IsWithin(root, full)) && !IsWithin(uploadFolder, full))
                throw new RemoteException(RemoteMethods.NotAllowed, "Only files of the conversation's project or uploaded attachments can be attached.");
            if (!File.Exists(full)) throw new RemoteException(RemoteMethods.NotFound, $"The file '{full}' does not exist on the host.");
            paths.Add(full);
        }
        await OnUiAsync(() =>
        {
            var (currentProject, currentItem) = FindConversation(prompt.ItemId, reopenClosedBotChat: wasClosed);
            return _conversations.PromptAsync(
                currentProject,
                currentItem,
                prompt.Text,
                paths,
                prompt.Mentions,
                prompt.Immediate,
                prompt.CollabDeliveryId,
                collabSenderDevice: sender?.DeviceName);
        }).ConfigureAwait(false);
    }

    public Task<AcpMentionTargetsMessage> ListMentionTargetsAsync(AcpMentionTargetsRequestMessage request) => OnUi(() =>
    {
        var (project, item) = FindConversation(request.ItemId);
        return _conversations.ListMentionTargets(project, item, request.Query ?? "");
    });

    public async Task CancelTurnAsync(string itemId)
    {
        var (project, item) = await OnUi(() => FindConversation(itemId)).ConfigureAwait(false);
        await OnUiAsync(() => _conversations.CancelAsync(project, item)).ConfigureAwait(false);
    }

    public async Task CancelTurnAsync(AcpCancelMessage request)
    {
        var (project, item) = await OnUi(() => FindConversation(request.ItemId)).ConfigureAwait(false);
        await OnUiAsync(() => _conversations.CancelAsync(
            project,
            item,
            request.CollabThreadId,
            request.CollabTaskId,
            request.CollabDeliveryId)).ConfigureAwait(false);
    }

    public Task RespondAsync(AcpRespondMessage answer) => OnUi(() =>
    {
        var (project, item) = FindConversation(answer.ItemId);
        _conversations.Respond(project, item, answer);
        return true;
    });

    public Task SetConversationOptionAsync(AcpSetOptionMessage option) => OnUi(() =>
    {
        var (project, item) = FindConversation(option.ItemId);
        ValidateConversationOptionAgainstPolicy(project, item, option);
        _conversations.SetOption(project, item, option);
        return true;
    });

    public async Task SwitchConversationAgentAsync(AcpSwitchAgentMessage request)
    {
        var (project, item) = await OnUi(() =>
        {
            var found = FindConversation(request.ItemId);
            ApplyEnforcedAgentLaunchPolicy(found.Project, found.Item);
            return found;
        }).ConfigureAwait(false);
        await OnUiAsync(() => _conversations.SwitchAgentAsync(project, item, request)).ConfigureAwait(false);
        await OnUi(() =>
        {
            ApplyEnforcedAgentLaunchPolicy(project, item);
            return true;
        }).ConfigureAwait(false);
    }

    public async Task ManageQueueAsync(AcpQueueActionMessage action)
    {
        var (project, item) = await OnUi(() => FindConversation(action.ItemId)).ConfigureAwait(false);
        await OnUiAsync(() => _conversations.ManageQueueAsync(project, item, action)).ConfigureAwait(false);
    }

    private (Project Project, ProjectItem Item) FindConversation(string itemId, bool reopenClosedBotChat = false) =>
        FindItem(itemId, reopenClosedBotChat, requireGui: true);

    // ---- files and git of the projects' folders ----

    /// <summary>How long changes under a watched folder collect before the device is told once.</summary>
    private static readonly TimeSpan WatchDelay = TimeSpan.FromMilliseconds(600);

    public async Task<string> ResolveAsync(string path)
    {
        var full = await InsideProjectAsync(path).ConfigureAwait(false);
        return Directory.Exists(full) ? full : throw new RemoteException(RemoteMethods.NotFound, $"The folder '{full}' does not exist on the host.");
    }

    public async Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory)
    {
        var full = await InsideProjectAsync(directory).ConfigureAwait(false);
        return await IoAsync<IReadOnlyList<FileEntryMessage>>(() =>
            [.. _files.List(full).Select(entry => new FileEntryMessage { Name = entry.Name, Path = entry.FullPath, IsDirectory = entry.IsDirectory, IsHidden = entry.IsHidden })]).ConfigureAwait(false);
    }

    public async Task<bool> ExistsAsync(string path)
    {
        var full = await InsideProjectAsync(path, allowReadOnly: true).ConfigureAwait(false);
        return File.Exists(full) || Directory.Exists(full);
    }

    public async Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length)
    {
        var full = await InsideProjectAsync(path, allowReadOnly: true).ConfigureAwait(false);
        return await IoAsync(() =>
        {
            if (!File.Exists(full)) throw new RemoteException(RemoteMethods.NotFound, $"The file '{full}' does not exist on the host.");
            using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var size = stream.Length;
            if (offset >= size) return (Array.Empty<byte>(), size);
            stream.Position = offset;
            var data = new byte[(int)Math.Min(length, size - offset)];
            stream.ReadExactly(data);
            return (data, size);
        }).ConfigureAwait(false);
    }

    private sealed class ActiveWrite(string requestedPath, string fullPath, string tempPath)
    {
        public string RequestedPath { get; } = requestedPath;
        public string FullPath { get; } = fullPath;
        public string TempPath { get; } = tempPath;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public FileStream? Stream { get; set; }
        public bool Closed { get; set; }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ActiveWrite> _activeWrites = new(StringComparer.Ordinal);

    public Task WriteAsync(string path, string upload, byte[] data, bool last) =>
        WriteAsync(path, upload, (ReadOnlyMemory<byte>)data, last);

    public async Task WriteAsync(string path, string upload, ReadOnlyMemory<byte> data, bool last)
    {
        if (string.IsNullOrEmpty(upload) || !upload.All(char.IsAsciiLetterOrDigit))
            throw new RemoteException(RemoteProtocol.InvalidParams, "The upload id may only have letters and digits.");

        if (!_activeWrites.TryGetValue(upload, out var active))
        {
            // Verify project boundary once per upload (avoids marshaling to the UI thread on every 64 KB chunk).
            var full = await InsideProjectAsync(path).ConfigureAwait(false);
            var temporary = full + ".octopus-" + upload + ".tmp";
            var candidate = new ActiveWrite(path, full, temporary);
            active = _activeWrites.GetOrAdd(upload, candidate);
            if (!ReferenceEquals(active, candidate))
            {
                candidate.Gate.Dispose();
            }
        }

        if (!string.Equals(active.RequestedPath, path, StringComparison.Ordinal))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Upload path does not match active write.");
        }

        await active.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (active.Closed)
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "Upload is no longer active.");
            }

            if (active.Stream is null)
            {
                try
                {
                    active.Stream = await IoAsync(() =>
                    {
                        var dir = Path.GetDirectoryName(active.TempPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        return new FileStream(active.TempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    }).ConfigureAwait(false);
                }
                catch
                {
                    active.Closed = true;
                    _activeWrites.TryRemove(new KeyValuePair<string, ActiveWrite>(upload, active));
                    throw;
                }
            }

            if (!data.IsEmpty)
            {
                await active.Stream.WriteAsync(data).ConfigureAwait(false);
            }
            if (!last) return;

            active.Closed = true;
            _activeWrites.TryRemove(new KeyValuePair<string, ActiveWrite>(upload, active));
            var stream = active.Stream;
            active.Stream = null;
            try
            {
                await stream.FlushAsync().ConfigureAwait(false);
                await stream.DisposeAsync().ConfigureAwait(false);
                if (!OperatingSystem.IsWindows() && File.Exists(active.FullPath))
                {
                    try { File.SetUnixFileMode(active.TempPath, File.GetUnixFileMode(active.FullPath)); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                if (OperatingSystem.IsWindows() && File.Exists(active.FullPath))
                {
                    try
                    {
                        var attributes = File.GetAttributes(active.FullPath);
                        if (attributes.HasFlag(FileAttributes.ReadOnly))
                        {
                            File.SetAttributes(active.FullPath, attributes & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                File.Move(active.TempPath, active.FullPath, overwrite: true);
            }
            catch
            {
                try { await stream.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { }
                TryDeleteFile(active.TempPath);
                throw;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, e.Message);
        }
        finally
        {
            active.Gate.Release();
        }
    }

    public async Task AbortWriteAsync(string path, string upload)
    {
        if (string.IsNullOrEmpty(upload) || !upload.All(char.IsAsciiLetterOrDigit)) return;
        if (_activeWrites.TryRemove(upload, out var active))
        {
            await active.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                active.Closed = true;
                if (active.Stream is { } stream)
                {
                    active.Stream = null;
                    try { await stream.DisposeAsync().ConfigureAwait(false); }
                    catch (IOException) { }
                }
                TryDeleteFile(active.TempPath);
            }
            finally
            {
                active.Gate.Release();
            }
            return;
        }
        string full;
        try { full = await InsideProjectAsync(path).ConfigureAwait(false); }
        catch (RemoteException) { return; }
        var temporary = full + ".octopus-" + upload + ".tmp";
        TryDeleteFile(temporary);
    }

    public async Task<string?> UploadAsync(string itemId, string upload, string name, byte[] data, bool last)
    {
        // Terminal sessions take pictures (path pasted into the PTY); GUI conversations take both pictures and files.
        var isGui = await OnUi(() => IsGui(FindItem(itemId).Item)).ConfigureAwait(false);
        if (string.IsNullOrEmpty(upload) || !upload.All(char.IsAsciiLetterOrDigit))
            throw new RemoteException(RemoteProtocol.InvalidParams, "The upload id may only have letters and digits.");
        var imageExtension = ClipboardImages.ImageExtension(name);
        if (!isGui && imageExtension is null)
            throw new RemoteException(RemoteProtocol.InvalidParams, "Only pictures (png, jpg, gif or webp) can be uploaded.");
        var safeFileName = isGui && imageExtension is null ? SanitizeUploadedFileName(name) : null;
        return await IoAsync(() =>
        {
            var folder = ClipboardImages.DefaultFolder;
            Directory.CreateDirectory(folder);
            var partial = Path.Combine(folder, $"upload-{upload}.part");
            using (var stream = new FileStream(partial, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                if (stream.Length + data.Length > RemoteMethods.UploadMaxBytes)
                {
                    stream.Dispose();
                    File.Delete(partial);
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The file is too large.");
                }
                stream.Write(data);
            }
            if (!last) return null;
            ClipboardImages.Cleanup(folder);
            var path = imageExtension is not null
                ? ClipboardImages.NewPath(folder, imageExtension)
                : Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}-{safeFileName}");
            try
            {
                File.Move(partial, path);
            }
            catch
            {
                TryDeleteFile(partial);
                throw;
            }
            return path;
        }).ConfigureAwait(false);
    }

    public Task AbortUploadAsync(string uploadId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(uploadId) || !uploadId.All(char.IsAsciiLetterOrDigit)) return Task.CompletedTask;
        var partial = Path.Combine(ClipboardImages.DefaultFolder, $"upload-{uploadId}.part");
        TryDeleteFile(partial);
        return Task.CompletedTask;
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static string SanitizeUploadedFileName(string name)
    {
        var raw = Path.GetFileName(name?.Trim() ?? "");
        if (string.IsNullOrEmpty(raw)) return "attachment.bin";
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new char[Math.Min(raw.Length, 120)];
        var count = 0;
        foreach (var ch in raw)
        {
            if (count >= cleaned.Length) break;
            if (ch is '/' or '\\' or '\0' || Array.IndexOf(invalid, ch) >= 0) continue;
            cleaned[count++] = ch;
        }
        var result = new string(cleaned, 0, count).Trim('.', ' ');
        return result.Length > 0 ? result : "attachment.bin";
    }

    public async Task CreateFileAsync(string path) => await Wrap(_files.CreateFileAsync(await InsideProjectAsync(path).ConfigureAwait(false))).ConfigureAwait(false);

    public async Task CreateDirectoryAsync(string path) => await Wrap(_files.CreateDirectoryAsync(await InsideProjectAsync(path).ConfigureAwait(false))).ConfigureAwait(false);

    public async Task RenameAsync(string path, string newPath) =>
        await Wrap(_files.RenameAsync(await InsideProjectAsync(path).ConfigureAwait(false), await InsideProjectAsync(newPath).ConfigureAwait(false))).ConfigureAwait(false);

    public async Task DeleteAsync(string path, bool isDirectory)
    {
        var full = await InsideProjectAsync(path).ConfigureAwait(false);
        var realFull = ResolveRealPath(full);
        var roots = await OnUi(LocalRoots).ConfigureAwait(false);
        if (roots.Any(root => _paths.Equals(root, full) || _paths.Equals(ResolveRealPath(root), realFull)))
            throw new RemoteException(RemoteMethods.NotAllowed, "A project's own folder is not deleted from another device.");
        await Wrap(_files.DeleteAsync(full, isDirectory)).ConfigureAwait(false);
    }

    public async Task<IDisposable> WatchAsync(string folder, Action changed) =>
        _files.WatchChanges(await InsideProjectAsync(folder).ConfigureAwait(false), changed, WatchDelay);

    public async Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request)
    {
        var projects = await OnUi<IReadOnlyList<Octopus.FileSystem.FolderBrowseProject>>(() =>
            [.. _projects.Projects.Where(ProjectLocation.IsOnThisComputer).Select(p => new Octopus.FileSystem.FolderBrowseProject(p.Name, p.Path))]).ConfigureAwait(false);
        var browser = new Octopus.FileSystem.LocalFolderBrowser(Environment.MachineName, () => projects, _paths);
        try
        {
            var page = await browser.BrowseAsync(request.Path, request.ListRoots, request.FallbackToParent).ConfigureAwait(false);
            return new BrowseFolderResultMessage
            {
                Path = page.CurrentPath,
                Parent = page.ParentPath,
                Separator = page.Separator,
                Home = page.HomePath,
                Roots = [.. page.Roots.Select(ToBrowseEntry)],
                Entries = [.. page.Entries.Select(ToBrowseEntry)],
            };
        }
        catch (DirectoryNotFoundException e) { throw new RemoteException(RemoteMethods.NotFound, e.Message); }
        catch (ArgumentException e) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
    }

    public async Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request)
    {
        var browser = new Octopus.FileSystem.LocalFolderBrowser(Environment.MachineName, pathComparer: _paths);
        try
        {
            return await browser.CreateFolderAsync(request.ParentPath, request.Name).ConfigureAwait(false);
        }
        catch (DirectoryNotFoundException e) { throw new RemoteException(RemoteMethods.NotFound, e.Message); }
        catch (ArgumentException e) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
    }

    private static BrowseEntryMessage ToBrowseEntry(Octopus.FileSystem.FolderBrowseEntry entry) => new()
    {
        Name = entry.Name,
        Path = entry.Path,
        IsHidden = entry.IsHidden,
        IsExistingProject = entry.IsExistingProject,
        Kind = entry.Kind switch
        {
            Octopus.FileSystem.FolderEntryKind.Drive => "drive",
            Octopus.FileSystem.FolderEntryKind.Home => "home",
            _ => "folder",
        },
    };

    public async Task<string> GitAsync(string method, string arguments)
    {
        // The repository a project sits in may be above the project's folder (a subfolder of a larger repository): what
        // is asked for must be a project folder or the repository root of one.
        var root = RemoteGitDispatcher.RootOf(arguments);
        if (!await IsProjectOrItsRepositoryAsync(root).ConfigureAwait(false)) throw new RemoteException(RemoteMethods.NotAllowed, "That folder is not a project of the host.");
        return await RemoteGitDispatcher.CallAsync(_git, method, arguments).ConfigureAwait(false);
    }

    private List<string> LocalRoots()
    {
        var roots = new List<string>(
            _projects.Projects
                .Where(ProjectLocation.IsOnThisComputer)
                .SelectMany(p => p.Workspaces.Select(w => w.Path).Prepend(p.Path)));
        if (_bots is not null)
        {
            foreach (var bot in _bots.Bots)
            {
                roots.Add(_bots.GetHomePath(bot));
            }
        }
        return roots;
    }

    /// <summary>The full path, when it is a project's folder or lies in one; read-only calls may also reach agent artifacts and conversation-referenced files (design/12 §5.4).</summary>
    private async Task<string> InsideProjectAsync(string path, bool allowReadOnly = false)
    {
        string full;
        try { full = Path.GetFullPath(ExpandHome(path.Trim())); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
        var realFull = ResolveRealPath(full);
        var roots = await OnUi(LocalRoots).ConfigureAwait(false);
        return roots.Any(root => IsWithin(ResolveRealPath(root), realFull))
            || (allowReadOnly && _readablePaths.IsReadOnlyAllowed(realFull, ResolveRealPath))
            ? full
            : throw new RemoteException(RemoteMethods.NotAllowed, "Only the folders of the host's projects can be reached.");
    }

    private bool IsWithin(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        path = Path.TrimEndingDirectorySeparator(path);
        if (_paths.Equals(root, path)) return true;
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && _paths.Equals(prefix, path[..prefix.Length]);
    }

    /// <summary>Resolves all symbolic links along existing ancestors (and any dangling leaf link) to prevent symlink escapes.</summary>
    private static string ResolveRealPath(string fullPath)
    {
        const int maxSymlinkHops = 40;
        var normalized = Path.GetFullPath(fullPath);
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root)) return normalized;

        var remaining = new Stack<string>();
        PushSegments(remaining, normalized[root.Length..]);

        var current = root;
        var hops = 0;

        while (remaining.Count > 0)
        {
            var segment = remaining.Pop();
            if (segment is "" or ".") continue;
            if (segment == "..")
            {
                var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(current));
                if (!string.IsNullOrEmpty(parent)) current = parent;
                continue;
            }

            var next = Path.Combine(current, segment);
            string? target = null;
            try
            {
                FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                var rawTarget = info.LinkTarget;
                if (rawTarget is { Length: > 0 })
                {
                    try
                    {
                        var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                        target = resolved?.FullName;
                    }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // Dangling symlink: resolve its raw target relative to the link's parent directory.
                    }

                    target ??= Path.IsPathRooted(rawTarget)
                        ? Path.GetFullPath(rawTarget)
                        : Path.GetFullPath(Path.Combine(current, rawTarget));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                throw new RemoteException(RemoteMethods.NotAllowed, $"Unable to resolve path: {e.Message}");
            }

            if (target is not null)
            {
                if (++hops > maxSymlinkHops)
                {
                    throw new RemoteException(RemoteMethods.NotAllowed, "Too many levels of symbolic links.");
                }
                if (target.StartsWith(@"\\?\UNC\", StringComparison.Ordinal))
                {
                    target = @"\\" + target[8..];
                }
                else if (target.StartsWith(@"\\?\", StringComparison.Ordinal) || target.StartsWith(@"\??\", StringComparison.Ordinal))
                {
                    target = target[4..];
                }
                target = Path.GetFullPath(target);
                var targetRoot = Path.GetPathRoot(target);
                if (!string.IsNullOrEmpty(targetRoot))
                {
                    current = targetRoot;
                    PushSegments(remaining, target[targetRoot.Length..]);
                    continue;
                }
            }

            current = next;
        }

        return Path.GetFullPath(current);
    }

    private static void PushSegments(Stack<string> target, string relativePath)
    {
        var parts = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 1; i >= 0; i--)
        {
            target.Push(parts[i]);
        }
    }

    private async Task<bool> IsProjectOrItsRepositoryAsync(string root)
    {
        string full;
        try { full = Path.GetFullPath(root); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        var roots = await OnUi(LocalRoots).ConfigureAwait(false);
        if (roots.Any(project => IsWithin(project, full))) return true;
        foreach (var project in roots.Where(project => IsWithin(full, Path.TrimEndingDirectorySeparator(project))))
        {
            if (await _git.FindRepositoryRootAsync(project).ConfigureAwait(false) is { } repository && _paths.Equals(Path.TrimEndingDirectorySeparator(repository), Path.TrimEndingDirectorySeparator(full))) return true;
        }
        return false;
    }

    // File work off the UI thread, with what the system says about a failure sent back as the reason.
    private static async Task<T> IoAsync<T>(Func<T> action)
    {
        try { return await Task.Run(action).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
    }

    private static async Task Wrap(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
    }

    public void Dispose()
    {
        _agentScanLoopStop.Cancel();
        _scanner.Changed -= OnAgentScanChanged;
        _projects.Changed -= OnProjectsChanged;
        _activity.Changed -= OnActivityChanged;
        _bots?.Changed -= OnBotsChanged;
        _botGroups?.Changed -= OnBotGroupsChanged;
        _scanner.Changed -= OnAgentsStateChanged;
        _catalog.Changed -= OnAgentsStateChanged;
        _settings.Changed -= OnAgentsStateChanged;
        _conversations.Dispose();
        _agentModels.Dispose();
        foreach (var uploadId in _activeWrites.Keys)
        {
            if (_activeWrites.TryRemove(uploadId, out var active))
            {
                var entered = active.Gate.Wait(TimeSpan.FromSeconds(1));
                try
                {
                    active.Closed = true;
                    if (active.Stream is { } stream)
                    {
                        active.Stream = null;
                        try { stream.Dispose(); }
                        catch (IOException) { }
                    }
                    TryDeleteFile(active.TempPath);
                }
                finally
                {
                    if (entered) active.Gate.Release();
                }
            }
        }
    }

    private async Task AgentRescanLoopAsync()
    {
        using var timer = new PeriodicTimer(AgentRescanInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(_agentScanLoopStop.Token).ConfigureAwait(false))
            {
                if (_scanner.IsScanning) continue;
                try { await _scanner.ScanAsync(_agentScanLoopStop.Token).ConfigureAwait(false); }
                catch (Exception) when (!_agentScanLoopStop.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void OnAgentsStateChanged(object? sender, EventArgs e)
    {
        if (_scanner.IsScanning) return;
        var signature = ComputeExposedAgentsSignature();
        var changed = false;
        lock (_agentsSignatureGate)
        {
            if (!string.Equals(_lastExposedAgentsSignature, signature, StringComparison.Ordinal))
            {
                _lastExposedAgentsSignature = signature;
                changed = true;
            }
        }
        if (changed)
        {
            _conversations.NotifyAgentsChanged();
            Changed?.Invoke();
        }
    }

    private string ComputeExposedAgentsSignature()
    {
        var agents = _settings.Current.Agents;
        var sb = new System.Text.StringBuilder();
        foreach (var installation in _scanner.Current.Installations)
        {
            if (_catalog.Find(installation.AgentId) is not { } definition || !agents.ProfileOf(definition.Id).Enabled) continue;
            var isDefault = definition.Id == agents.DefaultAgentId;
            var surface = definition.SupportsAcp && AgentSurfaceResolver.Resolve(definition, agents) == AgentSurface.Gui
                ? ItemSurfaces.Gui
                : ItemSurfaces.Terminal;
            sb.Append(definition.Id).Append('|')
                .Append(definition.Name).Append('|')
                .Append(isDefault ? '1' : '0').Append('|')
                .Append(definition.SupportsAcp ? '1' : '0').Append('|')
                .Append(surface).Append('\n');
        }
        return sb.ToString();
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind is BotChangeKind.Bots or BotChangeKind.Chats or BotChangeKind.Items or BotChangeKind.Connectors)
        {
            Changed?.Invoke();
        }
    }

    private void OnBotGroupsChanged(object? sender, BotGroupChangedEventArgs e)
    {
        // Ignore streaming message/selection churn so bot replies do not broadcast WorkspaceChanged at 120ms to every peer.
        if (e.Kind is BotGroupChangeKind.Groups or BotGroupChangeKind.Approvals)
        {
            Changed?.Invoke();
        }
    }

    private void OnAgentScanChanged(object? sender, EventArgs e)
    {
        if (!_scanner.IsScanning) UiContext.Run(() => AgentCatalogChanged?.Invoke());
    }


    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        // Only local projects and local groups are exported by HostWorkspace; mirrored remote/SSH changes must not
        // trigger spurious notifications or bidirectional sync loops.
        if (e.RemoteHost is not null) return;
        if (e.Project is not null && !ProjectLocation.IsOnThisComputer(e.Project)) return;

        switch (e.Kind)
        {
            case ProjectChangeKind.Projects
                or ProjectChangeKind.Groups
                or ProjectChangeKind.Items
                or ProjectChangeKind.Order
                or ProjectChangeKind.Workspaces:
                Changed?.Invoke();
                break;
            case ProjectChangeKind.ItemTitle when e.Item is { } item && e.Project is { } project && IsSession(item):
                ItemChanged?.Invoke(ToMessage(project, item));
                break;
        }
    }

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_projects.FindProjectOf(itemId) is { } project && _projects.FindItem(itemId) is { } item && IsSession(item))
        {
            // Only local projects are exported by HostWorkspace; mirrored remote/SSH project activity must not
            // be echoed back to peers (which causes bidirectional Working <-> Idle oscillation loops).
            if (!ProjectLocation.IsOnThisComputer(project)) return;
            ItemChanged?.Invoke(ToMessage(project, item));
            return;
        }
        if (_bots is not null)
        {
            foreach (var bot in _bots.Bots)
            {
                if (bot.Chats.Any(c => c.Id == itemId))
                {
                    var backing = _bots.GetBackingProject(bot);
                    if (backing.Items.FirstOrDefault(i => i.Id == itemId) is { } botItem)
                    {
                        ItemChanged?.Invoke(ToMessage(backing, botItem));
                    }
                    Changed?.Invoke();
                    return;
                }
            }
        }
    }

    private static bool IsSession(ProjectItem item) => item.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent;

    /// <summary>An agent that runs as an ACP conversation in a GUI tab: it has no terminal a device could attach to.</summary>
    private static bool IsGui(ProjectItem item) => item.Kind == ProjectItemKind.Agent && item.Surface == Octopus.Core.Agents.AgentSurface.Gui;

    private static RemoteException NoTerminal() =>
        new(RemoteMethods.NotAllowed, "This agent runs as a GUI conversation on the host; it has no terminal to show.");

    private static RemoteException NoConversation() =>
        new(RemoteMethods.NotAllowed, "This item runs in a terminal on the host; it has no GUI conversation to show.");

    private static void ValidateSurface(bool isGui, bool? requireGui)
    {
        if (requireGui is { } expectedGui && isGui != expectedGui)
        {
            throw expectedGui ? NoConversation() : NoTerminal();
        }
    }

    private bool IsBotChatGui(BotDefinition bot, BotChat chat, ProjectItem? backingItem)
    {
        if (backingItem is not null)
        {
            return IsGui(backingItem);
        }
        if (chat.Surface is { } surface)
        {
            return surface == AgentSurface.Gui;
        }
        var agentId = ResolveBotAgentId(chat.AgentId ?? bot.AgentId);
        var definition = _catalog.Find(agentId);
        return definition is not null
            && AgentSurfaceResolver.Resolve(definition, _settings.Current.Agents, null, acpAvailable: true) == AgentSurface.Gui;
    }

    private string ResolveBotAgentId(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested) && _catalog.Find(requested) is not null)
        {
            return requested;
        }
        var def = _settings.Current.Agents.DefaultAgentId;
        if (!string.IsNullOrWhiteSpace(def) && _catalog.Find(def) is not null)
        {
            return def;
        }
        var installed = _scanner.Current.Installations
            .Select(i => i.AgentId)
            .FirstOrDefault(id => _catalog.Find(id) is not null);
        return installed ?? _catalog.Definitions.FirstOrDefault()?.Id ?? "claude";
    }

    private bool TryFindProjectSessionItem(string itemId, out Project project, out ProjectItem item)
    {
        if (_projects.FindProjectOf(itemId) is { } foundProject
            && ProjectLocation.IsOnThisComputer(foundProject)
            && _projects.FindItem(itemId) is { } foundItem
            && IsSession(foundItem))
        {
            project = foundProject;
            item = foundItem;
            return true;
        }
        project = null!;
        item = null!;
        return false;
    }

    private (BotDefinition? Bot, BotChat? Chat) FindOpenBotChat(string itemId)
    {
        if (_bots is null) return (null, null);
        foreach (var bot in _bots.Bots)
        {
            if (bot.Chats.FirstOrDefault(c => c.Id == itemId) is { IsOpen: true } chat
                && chat.Status != BotChatStatus.Closed)
            {
                return (bot, chat);
            }
        }
        return (null, null);
    }

    private (List<string> Roots, bool WasClosed) PeekConversationRoots(string itemId)
    {
        if (TryFindProjectSessionItem(itemId, out var project, out var item))
        {
            ValidateSurface(IsGui(item), requireGui: true);
            return (project.Workspaces.Select(w => w.Path).Prepend(project.Path).ToList(), false);
        }
        if (_bots is not null)
        {
            foreach (var bot in _bots.Bots)
            {
                var chat = bot.Chats.FirstOrDefault(c => c.Id == itemId);
                if (chat is null) continue;
                var backing = _bots.GetBackingProject(bot);
                var backingItem = backing.Items.FirstOrDefault(i => i.Id == itemId);
                ValidateSurface(IsBotChatGui(bot, chat, backingItem), requireGui: true);
                var isClosed = !chat.IsOpen || chat.Status == BotChatStatus.Closed || backingItem is null;
                return (backing.Workspaces.Select(w => w.Path).Prepend(backing.Path).ToList(), isClosed);
            }
        }
        throw new RemoteException(RemoteMethods.NotFound, "The item does not exist on the host.");
    }

    private Project FindProject(string projectId) =>
        _projects.Projects.FirstOrDefault(p => p.Id == projectId && ProjectLocation.IsOnThisComputer(p))
        ?? throw new RemoteException(RemoteMethods.NotFound, "The project does not exist on the host.");

    private (Project Project, ProjectItem Item) FindItem(string itemId, bool reopenClosedBotChat = false, bool? requireGui = null)
    {
        if (TryFindProjectSessionItem(itemId, out var project, out var item))
        {
            ValidateSurface(IsGui(item), requireGui);
            return (project, item);
        }
        if (_bots is not null)
        {
            foreach (var bot in _bots.Bots)
            {
                var chat = bot.Chats.FirstOrDefault(c => c.Id == itemId);
                if (chat is null) continue;
                var backing = _bots.GetBackingProject(bot);
                var backingItem = backing.Items.FirstOrDefault(i => i.Id == itemId);
                var isClosed = !chat.IsOpen || chat.Status == BotChatStatus.Closed;
                // Validate the requested surface BEFORE any reopen so wrong-surface requests never reopen a closed chat.
                ValidateSurface(IsBotChatGui(bot, chat, backingItem), requireGui);
                if (!isClosed && backingItem is not null)
                {
                    return (backing, backingItem);
                }
                if (!reopenClosedBotChat)
                {
                    // Passive lookup with closed state or missing backing must preserve closed state.
                    break;
                }
                _bots.OpenChat(bot.Id, chat.Id);
                // Re-resolve authoritative owner, open state, and backing item after OpenChat callbacks.
                if (TryFindProjectSessionItem(itemId, out var currentProject, out var currentItem))
                {
                    ValidateSurface(IsGui(currentItem), requireGui);
                    return (currentProject, currentItem);
                }
                var (updatedBot, updatedChat) = FindOpenBotChat(itemId);
                if (updatedBot is null || updatedChat is null)
                {
                    break;
                }
                backing = _bots.GetBackingProject(updatedBot);
                backingItem = backing.Items.FirstOrDefault(i => i.Id == itemId);
                if (backingItem is null)
                {
                    break;
                }
                ValidateSurface(IsGui(backingItem), requireGui);
                return (backing, backingItem);
            }
        }
        throw new RemoteException(RemoteMethods.NotFound, "The item does not exist on the host.");
    }

    // ---- Bots RPC bridge (BotMessages.cs) ----

    public Task<IReadOnlyList<BotMessage>> ListBotsAsync() => OnUi<IReadOnlyList<BotMessage>>(() =>
        _bots is null ? [] : [.. _bots.Bots.Select(ToBotMessage)]);

    public async Task<ProjectIconMessage> GetBotAvatarAsync(string botId)
    {
        var imageName = await OnUi(() => FindBot(RequireBots(), botId).Image).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(imageName) || _icons is null) return new ProjectIconMessage();
        var bytes = await Task.Run(() => _icons.ReadBytes(imageName)).ConfigureAwait(false);
        return bytes is { Length: > 0 } && bytes.Length <= RemoteMethods.ProjectIconMaxBytes
            ? new ProjectIconMessage { Image = imageName, Data = Convert.ToBase64String(bytes) }
            : new ProjectIconMessage();
    }

    public Task<BotMessage> CreateBotAsync(CreateBotMessage request) => OnUi(() =>
    {
        var bots = RequireBots();
        var bot = bots.CreateBot(new NewBotRequest(
            request.Name,
            request.AgentId ?? "",
            request.Color ?? "",
            request.TemplateId,
            request.Soul,
            HostDeviceKey: "local",
            Model: request.Model,
            Surface: request.Surface,
            BackendRef: HostProviderSettingsHelper.NormalizeHostBackendRef(request.BackendRef)));
        return ToBotMessage(bot);
    });

    public Task<BotMessage> ImportBotAsync(ImportBotMessage request) => OnUi(() =>
    {
        var bots = RequireBots();
        if (!BotShareCodec.TryDecodeString(request.ShareLink, out var payload, out var error) || payload is null)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, error ?? "Invalid octopus://bot/import link.");
        }
        var imported = bots.ImportBot(payload, hostDeviceKey: "local");
        return ToBotMessage(imported);
    });

    public async Task<BotDefaultModelsMessage> ListBotDefaultModelsAsync(BotDefaultModelsRequest request, CancellationToken cancellationToken)
    {
        var requestedAgentId = request.AgentId.Trim();
        if (requestedAgentId.Length > 0
            && _catalog.Find(requestedAgentId) is { } requestedDef
            && _settings.Current.Agents.ProfileOf(requestedDef.Id).Enabled
            && _scanner.Find(requestedDef.Id) is null)
        {
            try { await _scanner.ScanAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
        }

        var snapshot = await OnUi(() =>
        {
            var bot = FindBot(RequireBots(), request.BotId);
            var agentId = request.AgentId.Trim();
            var definition = _catalog.Find(agentId);
            if (!NewBotDialogViewModel.IsLocalHostKey(bot.HostDeviceKey) || definition is null)
                throw new RemoteException(RemoteProtocol.InvalidParams, "The selected harness is not available on this host.");

            var profile = _settings.Current.Agents.ProfileOf(definition.Id);
            if (!profile.Enabled || (_scanner.Find(definition.Id) is null
                && !string.Equals(bot.AgentId, definition.Id, StringComparison.OrdinalIgnoreCase)))
            {
                throw new RemoteException(RemoteProtocol.InvalidParams, "The selected harness is not available on this host.");
            }

            var canDiscover = NewBotDialogViewModel.CanDiscoverModels(definition, _scanner, bot.HostDeviceKey, out var executable, profile);
            var environment = NewBotDialogViewModel.BuildDiscoveryEnvironmentOverrides(definition, profile);
            var providers = _providers?.ListCompatibleProviders(definition);
            var currentModel = string.Equals(bot.AgentId, definition.Id, StringComparison.OrdinalIgnoreCase) ? bot.Model : null;
            return (definition, profile, canDiscover, executable, environment, providers, currentModel);
        }).ConfigureAwait(false);

        IReadOnlyList<Octopus.Core.Agents.AgentOption>? found = null;
        if (snapshot.canDiscover && _modelDiscovery is not null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                found = await _modelDiscovery.DiscoverAsync(snapshot.definition, snapshot.executable, false, deadline.Token, snapshot.environment)
                    .WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // A slow harness must not prevent using the same configured options the desktop already has.
            }
        }

        var options = NewBotDialogViewModel.BuildModelSelectOptions(
            snapshot.definition, snapshot.profile, found, snapshot.currentModel, snapshot.providers);
        return new BotDefaultModelsMessage
        {
            Models = [.. options.Where(o => o.Value is string { Length: > 0 })
                .Select(o => new AgentChoiceMessage { Id = (string)o.Value!, Label = o.Label })],
        };
    }

    public async Task<BotMessage> UpdateBotAsync(UpdateBotMessage request)
    {
        var agent = request.AgentId?.Trim();
        var model = (request.DefaultModelId ?? request.Model)?.Trim();
        if (request.Model is not null && string.IsNullOrEmpty(agent))
            agent = await OnUi(() => FindBot(RequireBots(), request.BotId).AgentId).ConfigureAwait(false);
        if (request.DefaultModelId is not null && model is not null)
        {
            if (string.IsNullOrEmpty(agent))
                throw new RemoteException(RemoteProtocol.InvalidParams, "Choose a harness before updating its default model.");
            var choices = await ListBotDefaultModelsAsync(new BotDefaultModelsRequest { BotId = request.BotId, AgentId = agent },
                CancellationToken.None).ConfigureAwait(false);
            if (model.Length > 0 && !choices.Models.Any(m => string.Equals(m.Id, model, StringComparison.Ordinal)))
                throw new RemoteException(RemoteProtocol.InvalidParams, "The selected model is not available for this harness.");
        }
        if (model is { Length: > 256 } || model?.Any(char.IsControl) == true)
            throw new RemoteException(RemoteProtocol.InvalidParams, "Invalid model identifier.");
        return await OnUi(() => ApplyBotUpdate(request, agent, model)).ConfigureAwait(false);
    }

    private BotMessage ApplyBotUpdate(UpdateBotMessage request, string? agent, string? model)
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        if (request.PermissionMode is { } permission && permission is not ("same_as_chat" or "ask" or "read_only" or "auto"))
            throw new RemoteException(RemoteProtocol.InvalidParams, "Unknown bot permission mode.");
        if (request.WhoCanAsk is { } scope && scope is not ("only_you" or "members" or "anyone"))
            throw new RemoteException(RemoteProtocol.InvalidParams, "Unknown bot access scope.");
        if (request.LookAroundIntervalHours is < 1 or > 168 || request.StaleAfterDays is < 1 or > 365)
            throw new RemoteException(RemoteProtocol.InvalidParams, "Bot intervals are outside the supported range.");
        if (model is not null && !NewBotDialogViewModel.IsLocalHostKey(bot.HostDeviceKey))
            throw new RemoteException(RemoteProtocol.InvalidParams, "The default model can only be edited on the Bot's running host.");
        if (!string.IsNullOrWhiteSpace(request.Name))
        {
            bots.RenameBot(bot.Id, request.Name);
        }
        if (request.IsPaused.HasValue)
        {
            bots.SetBotPaused(bot.Id, request.IsPaused.Value);
        }
        if (request.LookAroundEnabled.HasValue || request.TidyUpMemoryEnabled.HasValue || !string.IsNullOrWhiteSpace(agent)
            || model is not null || request.BackendRef is not null || request.PermissionMode is not null || request.WhoCanAsk is not null
            || request.LookAroundIntervalHours.HasValue || request.StaleAfterDays.HasValue
            || request.NotifyNeedsPermission.HasValue || request.NotifyTaskCompleted.HasValue || request.NotifyUnableToComplete.HasValue)
        {
            bots.UpdateBotSettings(bot.Id, target =>
            {
                if (request.LookAroundEnabled.HasValue) target.LookAroundEnabled = request.LookAroundEnabled.Value;
                if (request.TidyUpMemoryEnabled.HasValue) target.TidyUpMemoryEnabled = request.TidyUpMemoryEnabled.Value;
                if (!string.IsNullOrWhiteSpace(agent)) target.AgentId = agent;
                if (model is not null) target.Model = model.Length == 0 ? null : model;
                if (request.BackendRef is not null) target.BackendRef = HostProviderSettingsHelper.NormalizeHostBackendRef(request.BackendRef);
                if (request.PermissionMode is not null) target.PermissionMode = request.PermissionMode;
                if (request.WhoCanAsk is not null) target.WhoCanAsk = request.WhoCanAsk;
                if (request.LookAroundIntervalHours is { } hours) target.LookAroundIntervalHours = hours;
                if (request.StaleAfterDays is { } days) target.StaleAfterDays = days;
                if (request.NotifyNeedsPermission is { } needs) target.NotifyNeedsPermission = needs;
                if (request.NotifyTaskCompleted is { } completed) target.NotifyTaskCompleted = completed;
                if (request.NotifyUnableToComplete is { } unable) target.NotifyUnableToComplete = unable;
            }, modelExplicit: model is not null);
        }
        return ToBotMessage(FindBot(bots, bot.Id));
    }

    public Task DeleteBotAsync(string botId)
    {
        IBotService? bots = null;
        return RetireBotItemsAsync(
            prepareIds: () =>
            {
                bots = RequireBots();
                var bot = FindBot(bots, botId);
                HashSet<string> ids = [with(StringComparer.Ordinal)];
                foreach (var chat in bot.Chats) ids.Add(chat.Id);
                foreach (var item in bots.GetBackingProject(bot).Items) ids.Add(item.Id);
                return [.. ids];
            },
            mutate: () => bots!.DeleteBot(botId),
            isPermanentlyDeleted: _ => bots!.Bots.All(b => b.Id != botId));
    }

    public Task WriteBotFileAsync(WriteBotFileMessage request) => OnUi(() =>
    {
        if (request.FileName is not ("SOUL.md" or "MEMORY.md") || request.Content is null
            || Encoding.UTF8.GetByteCount(request.Content) > BotFileLimits.MaxBytes
            || request.ExpectedSha256 is not { Length: 64 } || !request.ExpectedSha256.All(Uri.IsHexDigit))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "A valid SOUL/MEMORY file, SHA-256 and content up to 128 KiB are required.");
        }
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        var root = Path.GetFullPath(bots.GetHomePath(bot));
        var path = Path.Combine(root, request.FileName);
        if (!IsWithin(Path.GetFullPath(bots.Home.BotsRootDirectory), root)
            || !IsWithin(root, path) || !LocalRoots().Any(allowed => IsWithin(allowed, path)))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The file is outside the Bot's home directory.");
        }
        string? temporary = null;
        try
        {
            if (!Directory.Exists(root)) throw new RemoteException(RemoteMethods.NotFound, "The Bot home directory does not exist.");
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0
                || (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "Linked Bot directories or files cannot be replaced remotely.");
            }
            var exists = File.Exists(path);
            byte[] current;
            using (var original = exists ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete) : null)
            {
                if (original is not null && original.Length > BotFileLimits.MaxBytes)
                    throw new RemoteException(RemoteProtocol.InvalidParams, "The existing Bot file exceeds 128 KiB.");
                current = original is null ? [] : new byte[(int)original.Length];
                original?.ReadExactly(current);
            }
            var currentHash = Convert.ToHexString(SHA256.HashData(current));
            if (!string.Equals(currentHash, request.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new RemoteException(RemoteMethods.Conflict, $"{request.FileName} changed on the host or another device. Reload it and merge your edits before saving.");
            // This synchronous UI-thread operation serializes the comparison and replacement for every remote
            // editor. A complete temporary file is moved into place so readers never see a half-written file.
            temporary = Path.Combine(root, $".octopus-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = exists ? File.GetUnixFileMode(path) : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(Encoding.UTF8.GetBytes(request.Content));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            temporary = null;
            Changed?.Invoke();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, e.Message);
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    });

    public Task<BotChatMessage> CreateBotChatAsync(CreateBotChatMessage request) => OnUi(() =>
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        var chat = bots.CreateChat(bot.Id, request.AgentId, request.Title, activate: false)
            ?? throw new RemoteException(RemoteMethods.NotFound, "The bot does not exist on the host.");
        return ToBotChatMessage(bot, chat);
    });

    public Task<BotChatMessage> OpenBotChatAsync(string botId, string chatId) => OnUi(() =>
    {
        var bots = RequireBots();
        var bot = FindBot(bots, botId);
        if (bot.Chats.All(c => c.Id != chatId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The bot chat does not exist on the host.");
        }
        bots.OpenChat(bot.Id, chatId);
        var updated = FindBot(bots, botId);
        return ToBotChatMessage(updated, updated.Chats.First(c => c.Id == chatId));
    });

    public Task CloseBotChatAsync(string botId, string chatId) =>
        CloseOrDeleteBotChatAsync(botId, chatId, delete: false);

    public Task RenameBotChatAsync(string botId, string chatId, string? title) => OnUi(() =>
    {
        var bots = RequireBots();
        var bot = FindBot(bots, botId);
        if (bot.Chats.All(c => c.Id != chatId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The bot chat does not exist on the host.");
        }
        bots.RenameChat(bot.Id, chatId, title);
        return true;
    });

    public Task DeleteBotChatAsync(string botId, string chatId) =>
        CloseOrDeleteBotChatAsync(botId, chatId, delete: true);

    private Task CloseOrDeleteBotChatAsync(string botId, string chatId, bool delete)
    {
        IBotService? bots = null;
        return RetireBotItemsAsync(
            prepareIds: () =>
            {
                bots = RequireBots();
                var bot = FindBot(bots, botId);
                var chat = bot.Chats.FirstOrDefault(c => c.Id == chatId)
                    ?? throw new RemoteException(RemoteMethods.NotFound, "The bot chat does not exist on the host.");
                if (delete && chat.Kind == BotChatKind.Home)
                {
                    throw new RemoteException(RemoteMethods.NotAllowed, "Home Chat cannot be deleted.");
                }
                return [chatId];
            },
            mutate: () =>
            {
                if (delete) bots!.DeleteChat(botId, chatId);
                else bots!.CloseChat(botId, chatId);
            },
            isPermanentlyDeleted: delete
                ? id => bots!.Bots.FirstOrDefault(b => b.Id == botId)?.Chats.All(c => c.Id != id) ?? true
                : null);
    }

    private async Task RetireBotItemsAsync(
        Func<IReadOnlyList<string>> prepareIds,
        Action mutate,
        Func<string, bool>? isPermanentlyDeleted = null)
    {
        var (cleanupTask, error) = await OnUi(() =>
        {
            var itemIds = prepareIds();
            var originalSessions = new Dictionary<string, TerminalSession>(StringComparer.Ordinal);
            foreach (var itemId in itemIds)
            {
                if (_sessions.Find(itemId) is { } existing)
                {
                    originalSessions[itemId] = existing;
                }
            }

            var capturedTabs = new List<Func<Task>>(itemIds.Count);
            List<TerminalSession> fallbackSessions = [with(capacity: itemIds.Count)];
            ExceptionDispatchInfo? capturedError = null;
            try
            {
                foreach (var itemId in itemIds)
                {
                    if (_tabs.CaptureForRelease(itemId) is { } capturedTab)
                    {
                        capturedTabs.Add(capturedTab);
                    }
                    else if (originalSessions.TryGetValue(itemId, out var original)
                        && _sessions.TakeDetached(itemId, only: original) is { } detached)
                    {
                        // Reached only when ITabContentRegistry does not share _sessions (e.g., custom test registry).
                        fallbackSessions.Add(detached);
                        _sessions.NotifyChanged(itemId);
                    }
                }
                mutate();
            }
            catch (Exception ex)
            {
                capturedError = ExceptionDispatchInfo.Capture(ex);
            }

            if (isPermanentlyDeleted is not null)
            {
                foreach (var itemId in itemIds)
                {
                    if (!isPermanentlyDeleted(itemId)) continue;
                    try
                    {
                        if (_tabs.CaptureForRelease(itemId) is { } residualTab)
                        {
                            capturedTabs.Add(residualTab);
                        }
                        else if (_sessions.TakeDetached(itemId) is { } residualSession)
                        {
                            fallbackSessions.Add(residualSession);
                            _sessions.NotifyChanged(itemId);
                        }
                    }
                    catch when (capturedError is not null)
                    {
                    }
                }
            }

            var cleanupTasks = new List<Task>(capturedTabs.Count + itemIds.Count + fallbackSessions.Count);
            var swallowSync = capturedError is not null;
            foreach (var handle in capturedTabs) AddCleanupTask(cleanupTasks, handle, swallowSync);
            foreach (var itemId in itemIds)
            {
                var id = itemId;
                AddCleanupTask(cleanupTasks, () => _tabs.WaitForReleaseAsync(id), swallowSync);
            }
            foreach (var session in fallbackSessions)
            {
                var detached = session;
                AddCleanupTask(cleanupTasks, () => detached.DisposeAsync().AsTask(), swallowSync);
            }

            var cleanup = cleanupTasks.Count switch
            {
                0 => Task.CompletedTask,
                1 => cleanupTasks[0],
                _ => Task.WhenAll(cleanupTasks),
            };
            return (cleanup, capturedError);
        }).ConfigureAwait(false);

        if (error is not null)
        {
            try { await cleanupTask.ConfigureAwait(false); }
            catch { }
            error.Throw();
        }
        await cleanupTask.ConfigureAwait(false);
    }

    private static void AddCleanupTask(List<Task> tasks, Func<Task> start, bool swallowSyncError)
    {
        Task task;
        try { task = start(); }
        catch when (swallowSyncError) { return; }
        if (!task.IsCompletedSuccessfully && !tasks.Contains(task))
        {
            tasks.Add(task);
        }
    }

    public Task<BotWorkItemMessage> CreateBotItemAsync(CreateBotItemMessage request) => OnUi(() =>
    {
        var bots = RequireBots();
        FindBot(bots, request.BotId);
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Work item title is required.");
        }
        var status = ParseWorkItemStatusOrThrow(request.Status, defaultStatus: BotWorkItemStatus.Planned);
        var created = bots.AddWorkItem(request.BotId, request.Title, status, request.Question, request.Options, request.ChatId, request.Meta)
            ?? throw new RemoteException(RemoteProtocol.InvalidParams, "The work item could not be created.");
        return ToBotWorkItemMessage(created);
    });

    public Task<BotWorkItemMessage> UpdateBotItemAsync(UpdateBotItemMessage request) => OnUi(() =>
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        if (bot.Items.All(i => i.Id != request.ItemId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The work item does not exist on the host.");
        }
        if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Work item title cannot be empty.");
        }
        BotWorkItemStatus? status = string.IsNullOrWhiteSpace(request.Status)
            ? null
            : ParseWorkItemStatusOrThrow(request.Status);
        var updated = bots.UpdateWorkItem(
            request.BotId,
            request.ItemId,
            title: request.Title,
            status: status,
            question: request.Question,
            updateQuestion: request.UpdateQuestion,
            options: request.Options,
            updateOptions: request.UpdateOptions,
            meta: request.Meta,
            updateMeta: request.UpdateMeta)
            ?? throw new RemoteException(RemoteMethods.NotFound, "The work item does not exist on the host.");
        return ToBotWorkItemMessage(updated);
    });

    public Task DeleteBotItemAsync(DeleteBotItemMessage request) => OnUi(() =>
    {
        var bots = RequireBots();
        var bot = FindBot(bots, request.BotId);
        if (bot.Items.All(i => i.Id != request.ItemId))
        {
            throw new RemoteException(RemoteMethods.NotFound, "The work item does not exist on the host.");
        }
        bots.DeleteWorkItem(request.BotId, request.ItemId);
        return true;
    });

    public Task ResolveBotItemAsync(ResolveBotItemMessage request) => OnUi(() =>
    {
        var bots = RequireBots();
        FindBot(bots, request.BotId);
        bots.ResolveWorkItem(request.BotId, request.ItemId, request.ChosenOption);
        return true;
    });

    private static BotWorkItemStatus ParseWorkItemStatusOrThrow(string? value, BotWorkItemStatus? defaultStatus = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultStatus ?? throw new RemoteException(RemoteProtocol.InvalidParams, "Work item status is required.");
        }
        return value.Trim().ToLowerInvariant() switch
        {
            "planned" => BotWorkItemStatus.Planned,
            "working" => BotWorkItemStatus.Working,
            "needsyou" or "needs_you" or "needs-you" => BotWorkItemStatus.NeedsYou,
            "done" => BotWorkItemStatus.Done,
            "canceled" or "cancelled" => BotWorkItemStatus.Canceled,
            _ => throw new RemoteException(RemoteProtocol.InvalidParams, $"Unknown work item status '{value}'."),
        };
    }

    private static BotWorkItemMessage ToBotWorkItemMessage(BotWorkItem item) => new()
    {
        Id = item.Id,
        Number = item.Number,
        Title = item.Title,
        Status = item.Status switch
        {
            BotWorkItemStatus.Working => "working",
            BotWorkItemStatus.NeedsYou => "needsYou",
            BotWorkItemStatus.Done => "done",
            BotWorkItemStatus.Canceled => "canceled",
            _ => "planned",
        },
        Question = item.Question,
        Options = [.. item.Options],
        ChatId = item.ChatId,
        Meta = item.Meta,
    };

    public Task ToggleBotConnectorAsync(ToggleBotConnectorMessage request) => OnUi(() =>
    {
        var bots = RequireBots();
        FindBot(bots, request.BotId);
        bots.SetConnectorEnabled(request.BotId, request.ConnectorId, request.Enabled);
        return true;
    });

    public async Task<BotMessage> ConfigureBotConnectorAsync(ConfigureBotConnectorMessage request)
    {
        var bots = RequireBots();
        var app = BotCatalog.FindConnectorApp(request.AppId)
            ?? throw new RemoteException(RemoteProtocol.InvalidParams, "Unknown connector.");
        // A browser sign-in (OAuth) can only be completed on the host's own screen.
        if (string.Equals(app.AuthMode, "oauth", StringComparison.OrdinalIgnoreCase))
            throw new RemoteException(RemoteProtocol.InvalidParams, "This connector needs a sign-in on the computer.");
        var token = request.BearerToken?.Trim();
        if (token is { Length: > 4096 })
            throw new RemoteException(RemoteProtocol.InvalidParams, "The token is too long.");
        var variable = request.VariableValue?.Trim();
        if (variable is { Length: > 2048 })
            throw new RemoteException(RemoteProtocol.InvalidParams, "The value is too long.");
        await OnUi(() => { FindBot(bots, request.BotId); return true; }).ConfigureAwait(false);
        var binding = await bots.AddConnectorWithConfigAsync(request.BotId, app.Id, variable, string.IsNullOrEmpty(token) ? null : token).ConfigureAwait(false)
            ?? throw new RemoteException(RemoteProtocol.InvalidParams, "The connector could not be set up.");
        return await OnUi(() => ToBotMessage(FindBot(bots, request.BotId))).ConfigureAwait(false);
    }

    private IBotService RequireBots() =>
        _bots ?? throw new RemoteException(RemoteProtocol.MethodNotFound, "Bots are not supported by this host.");

    // ---- Bot Groups RPC bridge (BotGroupMessages.cs) ----

    public bool SupportsBotGroups => _botGroups is not null;

    public Task<IReadOnlyList<BotGroupMessageDto>> ListBotGroupsAsync() => OnUi<IReadOnlyList<BotGroupMessageDto>>(() =>
        _botGroups is null ? [] : [.. _botGroups.Groups.Select(ToBotGroupDto)]);

    public async Task<BotGroupMessageDto> CreateBotGroupAsync(CreateBotGroupMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var references = await ResolveGroupMembersAsync(request.BotIds, null).ConfigureAwait(false);
            return await OnUi(() => ToBotGroupDto(groups.CreateGroup(new CreateBotGroupRequest(
                request.Name, request.BotIds, ParseReplyMode(request.ReplyModeKind, request.ReplyModeBotId),
                WorkingDirectory: request.WorkingDirectory, Members: references)))).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task<BotGroupMessageDto> UpdateBotGroupAsync(UpdateBotGroupMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var references = await ResolveGroupMembersAsync(request.BotIds, request.GroupId).ConfigureAwait(false);
            var updated = await OnUiAsync(() => groups.UpdateGroupAsync(new UpdateBotGroupRequest(
                request.GroupId, request.Revision, request.Name, request.BotIds,
                ParseReplyMode(request.ReplyModeKind, request.ReplyModeBotId),
                request.MaxHops, WorkingDirectory: request.WorkingDirectory,
                UpdateWorkingDirectory: request.UpdateWorkingDirectory, Members: references))).ConfigureAwait(false);
            return await OnUi(() => ToBotGroupDto(updated)).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task DeleteBotGroupAsync(string groupId)
    {
        var groups = RequireBotGroups();
        try
        {
            await OnUiAsync(() => groups.DeleteGroupAsync(groupId)).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public Task<BotGroupRoomSnapshotMessage> ReadBotGroupRoomAsync(BotGroupRoomReadRequestMessage request) => OnUi(() =>
    {
        var groups = RequireBotGroups();
        try
        {
            var limit = request.Limit <= 0 ? 60 : request.Limit;
            var page = groups.ReadRoom(request.GroupId, Blank(request.ThreadId), request.BeforeSequence, limit);
            return new BotGroupRoomSnapshotMessage
            {
                Group = ToBotGroupDto(page.Group),
                ThreadId = page.ThreadId,
                Messages = [.. page.Messages.Select(ToBotGroupEntryDto)],
                Approvals = [.. page.Approvals.Select(ToBotGroupApprovalDto)],
                HasEarlier = page.HasEarlier,
            };
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    });

    public async Task<BotGroupEntryDto> SendBotGroupMessageAsync(BotGroupSendMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var entry = await OnUiAsync(() => groups.SendMessageAsync(
                request.GroupId,
                request.Revision,
                request.Text,
                Blank(request.ThreadId),
                Blank(request.MessageId))).ConfigureAwait(false);
            return await OnUi(() => ToBotGroupEntryDto(entry)).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task StopBotGroupAsync(BotGroupStopMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            await OnUiAsync(() => groups.StopAsync(request.GroupId, Blank(request.ThreadId), Blank(request.BotId))).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task ContinueBotGroupHandoffAsync(BotGroupContinueHandoffMessage request)
    {
        var groups = RequireBotGroups();
        try
        {
            var extraHops = request.ExtraHops <= 0 ? 3 : request.ExtraHops;
            await OnUiAsync(() => groups.ContinueHandoffAsync(request.GroupId, request.MessageId, extraHops)).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public async Task<BotGroupThreadDto> CreateBotGroupThreadAsync(string groupId)
    {
        var groups = RequireBotGroups();
        try
        {
            var thread = await OnUiAsync(() => groups.CreateThreadAsync(groupId)).ConfigureAwait(false);
            return await OnUi(() => ToBotGroupThreadDto(thread)).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw ToBotGroupRemoteException(e);
        }
    }

    public Task RespondBotGroupApprovalAsync(BotGroupApprovalRespondMessage request) => OnUi(() =>
    {
        var groups = RequireBotGroups();
        groups.RespondApproval(request.ApprovalId, Blank(request.OptionId));
        return true;
    });

    private IBotGroupService RequireBotGroups() =>
        _botGroups ?? throw new RemoteException(RemoteProtocol.MethodNotFound, "Bot Groups are not supported by this host.");

    private static RemoteException ToBotGroupRemoteException(InvalidOperationException e) =>
        e.Message.Contains("not found", StringComparison.OrdinalIgnoreCase)
            ? new RemoteException(RemoteMethods.NotFound, e.Message)
            : new RemoteException(RemoteProtocol.InvalidParams, e.Message);

    private static BotGroupReplyMode? ParseReplyMode(string? kind, string? botId)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }
        var parsedKind = kind.Trim().ToLowerInvariant() switch
        {
            "bot" => BotGroupReplyModeKind.Bot,
            "all" => BotGroupReplyModeKind.All,
            _ => BotGroupReplyModeKind.Mentions,
        };
        return new BotGroupReplyMode
        {
            Kind = parsedKind,
            BotId = Blank(botId),
        };
    }

    private BotGroupMessageDto ToBotGroupDto(BotGroupDefinition group)
    {
        var groups = _botGroups!;
        return new BotGroupMessageDto
        {
            Id = group.Id,
            Name = group.Name,
            Revision = group.Revision,
            ReplyModeKind = group.ReplyMode.Kind switch
            {
                BotGroupReplyModeKind.Bot => "bot",
                BotGroupReplyModeKind.All => "all",
                _ => "mentions",
            },
            ReplyModeBotId = group.ReplyMode.BotId,
            MaxHops = group.MaxHops,
            WorkingDirectory = group.WorkingDirectory,
            IsUnread = group.IsUnread,
            LatestAuthorName = group.Latest?.AuthorName,
            LatestText = group.Latest?.Text,
            LatestAt = group.Latest?.At,
            PendingApprovalCount = groups.GetPendingApprovals(group.Id).Count,
            IsWorking = groups.IsGroupWorking(group.Id),
            Members = [.. group.Members.Select(ToBotGroupMemberDto)],
            Threads = [.. group.Threads.Select(ToBotGroupThreadDto)],
            CreatedAt = group.CreatedAt,
        };
    }

    private BotGroupMemberDto ToBotGroupMemberDto(BotGroupMember member)
    {
        var bot = _bots?.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
        return new BotGroupMemberDto
        {
            BotId = member.BotId,
            ChatId = member.ChatId,
            SourceHostId = member.Source?.HostId,
            SourceBotId = member.Source?.BotId,
            HostName = member.Source?.HostId is { } host ? _groupPeers?.HostName(host) ?? host : _groupPeers?.Description.Name,
            SourceChatId = member.Source is { HostId: { } sourceHost } source
                ? _groupMemberRuntime?.ResolveChatId(sourceHost, source.BotId, member.ChatId) : member.ChatId,
            BotIcon = bot?.Icon ?? member.Source?.BotIcon,
            BotName = bot?.Name ?? member.Source?.BotName ?? member.BotId,
            BotColor = bot?.Color ?? member.Source?.BotColor ?? "#5b5bd6",
            AgentId = bot?.AgentId ?? member.Source?.AgentId ?? "claude",
            IsPaused = bot?.IsPaused ?? false,
        };
    }

    private BotGroupThreadDto ToBotGroupThreadDto(BotGroupThread thread) => new()
    {
        Id = thread.Id,
        Title = thread.Title,
        Members = [.. thread.Members.Select(ToBotGroupMemberDto)],
        CreatedAt = thread.CreatedAt,
    };

    private BotGroupEntryDto ToBotGroupEntryDto(BotGroupMessage entry) => new()
    {
        Id = entry.Id,
        GroupId = entry.GroupId,
        ThreadId = entry.ThreadId,
        Sequence = entry.Sequence,
        IsOwner = entry.IsOwner,
        AuthorBotId = entry.AuthorBotId,
        AuthorBotName = entry.AuthorBotName,
        Text = entry.Text,
        RequesterBotName = entry.RequesterBotName,
        IsMentionHandoff = entry.IsMentionHandoff,
        PausedByHopLimit = entry.PausedByHopLimit,
        HopDepth = entry.HopDepth,
        Turns = [.. entry.Turns.Select(ToBotGroupTurnDto)],
        CreatedAt = entry.CreatedAt,
    };

    private BotGroupTurnDto ToBotGroupTurnDto(BotGroupTurn turn) => new()
    {
        OperationId = turn.OperationId,
        BotId = turn.BotId,
        BotName = turn.BotName,
        BotColor = string.IsNullOrWhiteSpace(turn.BotColor) ? "#5b5bd6" : turn.BotColor,
        AgentId = string.IsNullOrWhiteSpace(turn.AgentId) ? "claude" : turn.AgentId,
        ChatId = turn.ChatId,
        Status = turn.Status switch
        {
            BotGroupTurnStatus.Running => "running",
            BotGroupTurnStatus.Completed => "completed",
            BotGroupTurnStatus.Stopped => "stopped",
            BotGroupTurnStatus.Failed => "failed",
            _ => "queued",
        },
        Reply = turn.Reply,
        StreamingPreview = _botGroups?.GetStreamingPreview(turn.OperationId),
        Error = turn.Error,
        CreatedAt = turn.CreatedAt,
        CompletedAt = turn.CompletedAt,
    };

    private static BotGroupApprovalDto ToBotGroupApprovalDto(BotGroupPendingApproval approval) => new()
    {
        ApprovalId = approval.ApprovalId,
        GroupId = approval.GroupId,
        ThreadId = approval.ThreadId,
        BotId = approval.BotId,
        BotName = approval.BotName,
        ChatId = approval.ChatId,
        Title = approval.Title,
        Detail = approval.Detail,
        WarningMessage = approval.WarningMessage,
        Options = [.. approval.Options.Select(o => new AcpOptionMessage
        {
            Id = o.OptionId,
            Label = o.Name,
            Detail = o.Kind,
        })],
    };

    private static BotDefinition FindBot(IBotService bots, string botId) =>
        bots.Bots.FirstOrDefault(b => b.Id == botId)
        ?? throw new RemoteException(RemoteMethods.NotFound, "The bot does not exist on the host.");

    private BotMessage ToBotMessage(BotDefinition bot)
    {
        var home = _bots!.Home;
        string? shareLink = null;
        try
        {
            shareLink = BotShareCodec.Encode(BotShareCodec.BuildPayload(bot, home, includeMemory: false));
        }
        catch
        {
        }
        return new BotMessage
        {
            Id = bot.Id,
            Name = bot.Name,
            Slug = bot.Slug,
            AgentId = bot.AgentId,
            Model = bot.Model,
            BackendRef = bot.BackendRef,
            SettingsVersion = 1,
            PermissionMode = bot.PermissionMode,
            WhoCanAsk = bot.WhoCanAsk,
            NotifyNeedsPermission = bot.NotifyNeedsPermission,
            NotifyTaskCompleted = bot.NotifyTaskCompleted,
            NotifyUnableToComplete = bot.NotifyUnableToComplete,
            DefaultModelId = bot.Model,
            CanEditDefaultModel = NewBotDialogViewModel.IsLocalHostKey(bot.HostDeviceKey),
            Color = bot.Color,
            Icon = bot.Icon,
            Image = bot.Image,
            SoulSummary = home.ReadSoulSummary(bot),
            MemoryFileCount = home.CountMemoryFiles(bot),
            SkillCount = home.CountSkillEntries(bot),
            HomePath = home.GetHomePath(bot),
            IsPaused = bot.IsPaused,
            LookAroundEnabled = bot.LookAroundEnabled,
            LookAroundIntervalHours = bot.LookAroundIntervalHours,
            TidyUpMemoryEnabled = bot.TidyUpMemoryEnabled,
            StaleAfterDays = bot.StaleAfterDays,
            HomeChatId = bot.HomeChatId,
            ShareLink = shareLink,
            Chats = [.. bot.Chats.Select(c => ToBotChatMessage(bot, c))],
            Connectors = [.. bot.Connectors.Select(c => new BotConnectorMessage
            {
                Id = c.Id,
                AppId = c.AppId,
                DisplayName = c.DisplayName,
                Url = c.Url,
                Transport = c.Transport,
                AuthMode = c.AuthMode,
                HasSecret = c.HasSecret,
                Enabled = c.Enabled,
            })],
            Items = [.. bot.Items.Select(ToBotWorkItemMessage)],
        };
    }

    private BotChatMessage ToBotChatMessage(BotDefinition bot, BotChat chat)
    {
        var live = _activity.Of(chat.Id);
        var activity = live switch
        {
            ItemActivity.Working => ItemActivities.Working,
            ItemActivity.Waiting => ItemActivities.Waiting,
            ItemActivity.Error => ItemActivities.Error,
            _ => chat.Status switch
            {
                BotChatStatus.Working => ItemActivities.Working,
                BotChatStatus.NeedsYou => ItemActivities.Waiting,
                _ => ItemActivities.Idle,
            },
        };
        return new BotChatMessage
        {
            Id = chat.Id,
            BotId = bot.Id,
            Kind = chat.Kind switch
            {
                BotChatKind.Home => "home",
                BotChatKind.Automation => "automation",
                BotChatKind.Connector => "connector",
                BotChatKind.Channel => "channel",
                _ => "chat",
            },
            Title = chat.DisplayTitle,
            AgentId = chat.AgentId ?? bot.AgentId,
            Subtitle = chat.Subtitle,
            Activity = activity,
            Surface = chat.Surface == AgentSurface.Terminal ? ItemSurfaces.Terminal : ItemSurfaces.Gui,
            IsOpen = chat.IsOpen,
            LastActivityAt = chat.LastActivityAt,
            ClosedAt = chat.ClosedAt,
        };
    }

    private static ProjectGroupMessage ToGroupMessage(ProjectGroup group) => new()
    {
        Id = group.Id,
        Name = group.Name,
        Color = group.Color,
        MergeWorkspaces = group.MergeWorkspaces,
    };

    private static ProjectMessage ToMessage(Project project)
    {
        var (isGit, defaultBranch) = InspectGitRepository(project.Path);
        return new ProjectMessage
        {
            Id = project.Id,
            Name = project.Name,
            Path = project.Path,
            Color = project.Color,
            Icon = project.Icon,
            Image = project.Image,
            GroupId = project.GroupId,
            IsGitRepository = isGit,
            DefaultBranch = defaultBranch,
            Workspaces = project.Workspaces.Count > 0 ? [.. project.Workspaces.Select(ToWorkspaceMessage)] : null,
            OriginUrl = isGit ? Octopus.Git.RepoIdentity.ReadOriginUrl(project.Path) : null,
            RepoKey = isGit ? Octopus.Git.RepoIdentity.KeyOf(project.Path) : null,
            ItemSortMode = project.ItemSortMode == ProjectItemSortMode.Manual ? "manual" : "auto",
            PinnedItemIds = [.. project.PinnedItemIds],
            ManualItemOrder = project.ItemSortMode == ProjectItemSortMode.Manual ? [.. project.ManualItemOrder] : [],
        };
    }

    private static WorkspaceMessage ToWorkspaceMessage(ProjectWorkspace workspace) => new()
    {
        Id = workspace.Id,
        Name = workspace.Name,
        Branch = workspace.Branch,
        Path = workspace.Path,
        BaseRef = workspace.BaseRef,
        IsDelegated = workspace.IsDelegated,
        OriginDevice = workspace.OriginDeviceName,
        OriginDeviceId = workspace.OriginDeviceId,
        OriginSession = workspace.OriginSessionTitle,
        DeviceHostId = workspace.Device?.HostId,
        DeviceHostName = workspace.Device?.HostName,
        DeviceIsCloud = workspace.Device?.IsCloud == true,
        SyncState = WorkspaceSyncStates.ToKey(workspace.SyncState),
        FetchedLocalBranch = workspace.FetchedLocalBranch,
        OriginFetchedHeadSha = workspace.OriginFetchedHeadSha,
        CreatedAt = workspace.CreatedAt,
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
    };

    private static (bool IsGit, string? Branch) InspectGitRepository(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return (false, null);
        try
        {
            for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
            {
                var dotGit = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(dotGit))
                {
                    return (true, ReadHeadBranch(Path.Combine(dotGit, "HEAD")));
                }
                if (File.Exists(dotGit))
                {
                    // Linked worktree / submodule pointer file: "gitdir: <path>"
                    var first = File.ReadLines(dotGit).FirstOrDefault()?.Trim();
                    if (first is not null && first.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                    {
                        var gitDir = first["gitdir:".Length..].Trim();
                        if (!Path.IsPathRooted(gitDir)) gitDir = Path.GetFullPath(Path.Combine(dir.FullName, gitDir));
                        return (true, ReadHeadBranch(Path.Combine(gitDir, "HEAD")));
                    }
                    return (true, null);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return (false, null);
    }

    private static string? ReadHeadBranch(string headFile)
    {
        try
        {
            if (!File.Exists(headFile)) return null;
            var line = File.ReadLines(headFile).FirstOrDefault()?.Trim();
            const string prefix = "ref: refs/heads/";
            return line is not null && line.StartsWith(prefix, StringComparison.Ordinal)
                ? line[prefix.Length..].Trim()
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private ItemMessage ToMessage(Project project, ProjectItem item)
    {
        var workspace = item.WorkspaceId is null ? null : project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId);
        var device = workspace?.Device;
        var isCloud = device is not null && (device.IsCloud || _groupPeers?.IsCloudHost(device.HostId) == true);
        return new ItemMessage
        {
            Id = item.Id,
            ProjectId = project.Id,
            Kind = item.Kind == ProjectItemKind.Agent ? ItemKinds.Agent : ItemKinds.Terminal,
            Title = item.DisplayTitle,
            AgentId = item.AgentId,
            Model = item.Launch?.Model,
            Effort = item.Launch?.Effort,
            WorkspaceId = item.WorkspaceId,
            WorkspaceBranch = workspace?.DisplayName,
            Activity = _activity.Of(item.Id) switch
            {
                ItemActivity.Working => ItemActivities.Working,
                ItemActivity.Waiting => ItemActivities.Waiting,
                ItemActivity.Error => ItemActivities.Error,
                _ => ItemActivities.Idle,
            },
            IsRunning = _sessions.Find(item.Id)?.IsRunning == true,
            Surface = IsGui(item) ? ItemSurfaces.Gui : item.Kind == ProjectItemKind.Agent ? ItemSurfaces.Terminal : null,
            // Only a parent of the same host means anything to a device; a cross-computer parent is told by OriginDevice.
            ParentItemId = item.ParentItemId is { } parent && project.Items.Any(i => i.Id == parent) ? parent : null,
            OriginDevice = item.CollabOriginDevice,
            OriginDeviceId = item.CollabOriginDeviceId,
            OriginSession = item.CollabOriginSession,
            OriginSessionId = item.CollabOriginSessionId,
            ExecutionHostId = device?.HostId,
            ExecutionHostName = device?.HostName,
            ExecutionHostIsCloud = isCloud,
            IsPinned = ProjectItemOrder.IsPinned(project, item.Id),
            CreatedAt = item.CreatedAt,
            LastActivityAt = item.LastActivityAt,
            LastCompletedAt = item.LastCompletedAt,
            LastOutcome = item.LastOutcome switch
            {
                SessionOutcome.Completed => ItemOutcomes.Completed,
                SessionOutcome.Error => ItemOutcomes.Error,
                SessionOutcome.Cancelled => ItemOutcomes.Cancelled,
                _ => null,
            },
        };
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string ExpandHome(string path) =>
        path == "~" ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        : path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path[2..])
            : path;

    public async Task<SystemMetricsSnapshotMessage> GetSystemMetricsAsync(SystemMetricsRequestMessage request, CancellationToken cancellationToken = default)
    {
        if (_metrics is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "System metrics collector is not configured.");
        var snapshot = await _metrics.CollectAsync(new SystemMetricsRequest
        {
            IncludeCpu = request.IncludeCpu,
            IncludeMemory = request.IncludeMemory,
            IncludeDisk = request.IncludeDisk,
            IncludeNetwork = request.IncludeNetwork,
            IncludeProcesses = request.IncludeProcesses,
            ProcessLimit = Math.Clamp(request.ProcessLimit, 1, 200),
            ProcessSort = request.ProcessSort,
            ProcessFilter = request.ProcessFilter,
        }, cancellationToken).ConfigureAwait(false);

        return new SystemMetricsSnapshotMessage
        {
            SampledAtMs = snapshot.SampledAtMs,
            DurationMs = snapshot.DurationMs,
            Host = new SystemHostMessage
            {
                Hostname = snapshot.Host.Hostname,
                Os = snapshot.Host.Os,
                OsVersion = snapshot.Host.OsVersion,
                Arch = snapshot.Host.Arch,
                Kernel = snapshot.Host.Kernel,
                UptimeSeconds = snapshot.Host.UptimeSeconds,
            },
            Cpu = snapshot.Cpu is null ? null : new CpuMetricsMessage
            {
                UsagePercent = snapshot.Cpu.UsagePercent,
                UserPercent = snapshot.Cpu.UserPercent,
                SystemPercent = snapshot.Cpu.SystemPercent,
                IdlePercent = snapshot.Cpu.IdlePercent,
                Cores = snapshot.Cpu.Cores,
                Model = snapshot.Cpu.Model,
                LoadAvg1 = snapshot.Cpu.LoadAvg1,
                LoadAvg5 = snapshot.Cpu.LoadAvg5,
                LoadAvg15 = snapshot.Cpu.LoadAvg15,
                PerCore = snapshot.Cpu.PerCore,
            },
            Memory = snapshot.Memory is null ? null : new MemoryMetricsMessage
            {
                TotalBytes = snapshot.Memory.TotalBytes,
                UsedBytes = snapshot.Memory.UsedBytes,
                AvailableBytes = snapshot.Memory.AvailableBytes,
                CachedBytes = snapshot.Memory.CachedBytes,
                UsedPercent = snapshot.Memory.UsedPercent,
                SwapTotalBytes = snapshot.Memory.SwapTotalBytes,
                SwapUsedBytes = snapshot.Memory.SwapUsedBytes,
                SwapPercent = snapshot.Memory.SwapPercent,
            },
            Disks = snapshot.Disks?.Select(d => new DiskMetricsMessage
            {
                Mount = d.Mount,
                Filesystem = d.Filesystem,
                TotalBytes = d.TotalBytes,
                UsedBytes = d.UsedBytes,
                AvailableBytes = d.AvailableBytes,
                UsedPercent = d.UsedPercent,
                ReadBytesPerSec = d.ReadBytesPerSec,
                WriteBytesPerSec = d.WriteBytesPerSec,
            }).ToList(),
            Network = snapshot.Network?.Select(n => new NetworkInterfaceMessage
            {
                Name = n.Name,
                RxBytesPerSec = n.RxBytesPerSec,
                TxBytesPerSec = n.TxBytesPerSec,
                RxTotalBytes = n.RxTotalBytes,
                TxTotalBytes = n.TxTotalBytes,
                Ipv4 = n.Ipv4,
            }).ToList(),
            Processes = snapshot.Processes?.Select(p => new ProcessMetricsMessage
            {
                Pid = p.Pid,
                Ppid = p.Ppid,
                Name = p.Name,
                User = p.User,
                State = p.State,
                CpuPercent = p.CpuPercent,
                MemPercent = p.MemPercent,
                RssBytes = p.RssBytes,
                Threads = p.Threads,
                Command = p.Command,
            }).ToList(),
        };
    }

    public async Task<bool> SignalProcessAsync(SignalProcessMessage request, CancellationToken cancellationToken = default)
    {
        if (_metrics is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "System metrics collector is not configured.");
        var kind = (request.Signal ?? "TERM").ToUpperInvariant() switch
        {
            "KILL" => ProcessSignalKind.Kill,
            "INT" => ProcessSignalKind.Int,
            "HUP" => ProcessSignalKind.Hup,
            _ => ProcessSignalKind.Term,
        };
        try
        {
            return await _metrics.SignalProcessAsync(request.Pid, kind, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentOutOfRangeException e) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
        catch (UnauthorizedAccessException e) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
        catch (InvalidOperationException e) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
    }

    public async Task<RemoteProcessRunResultMessage> RunProcessAsync(RemoteProcessRunMessage request, CancellationToken cancellationToken = default)
    {
        if (_locator is null || _login is null) throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote process execution is not configured.");
        var command = (request.Command ?? "").Trim();
        if (command.Length == 0 || command.IndexOfAny(['/', '\\']) >= 0)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Command must be a plain executable name.");
        }
        var cwd = string.IsNullOrWhiteSpace(request.Cwd) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : ExpandHome(request.Cwd.Trim());
        if (!Directory.Exists(cwd)) throw new RemoteException(RemoteMethods.NotFound, $"Working directory '{cwd}' does not exist.");

        var env = await _login.GetAsync(cancellationToken).ConfigureAwait(false);
        var executable = _locator.FindAll(command, env.GetValueOrDefault("PATH")).FirstOrDefault()
            ?? throw new RemoteException(RemoteMethods.NotFound, $"{command} is not installed (not on PATH).");
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(request.TimeoutMs, 100, 600_000));

        var start = new System.Diagnostics.ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in request.Args ?? []) start.ArgumentList.Add(arg);
        start.Environment.Clear();
        foreach (var (k, v) in env)
        {
            if (!k.StartsWith("OCTOPUS_", StringComparison.Ordinal)) start.Environment[k] = v;
        }
        if (request.Env is not null)
        {
            foreach (var (k, v) in request.Env)
            {
                if (!k.StartsWith("OCTOPUS_", StringComparison.Ordinal)) start.Environment[k] = v;
            }
        }

        using var process = System.Diagnostics.Process.Start(start)
            ?? throw new RemoteException(RemoteMethods.StartFailed, $"{command} did not start.");
        var stdoutTask = ReadCappedStreamAsync(process.StandardOutput.BaseStream, 4 * 1024 * 1024);
        var stderrTask = ReadCappedStreamAsync(process.StandardError.BaseStream, 4 * 1024 * 1024);
        try
        {
            if (!string.IsNullOrEmpty(request.Stdin)) await process.StandardInput.WriteAsync(request.Stdin.AsMemory(), cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException) { }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            timedOut = true;
            try { process.Kill(entireProcessTree: true); } catch { }
        }
        return new RemoteProcessRunResultMessage
        {
            ExitCode = timedOut ? -1 : process.ExitCode,
            StandardOutput = await stdoutTask.ConfigureAwait(false),
            StandardError = await stderrTask.ConfigureAwait(false),
            TimedOut = timedOut,
        };
    }

    private static async Task<string> ReadCappedStreamAsync(Stream stream, int maxBytes)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length < maxBytes) buffer.Write(chunk, 0, (int)Math.Min(read, maxBytes - buffer.Length));
        }
        return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static Task<T> OnUi<T>(Func<T> action) =>
        Dispatcher.UIThread.CheckAccess() ? Run(action) : Dispatcher.UIThread.InvokeAsync(action).GetTask();

    private static Task<T> Run<T>(Func<T> action)
    {
        try { return Task.FromResult(action()); }
        catch (Exception e) { return Task.FromException<T>(e); }
    }

    private static Task OnUiAsync(Func<Task> action) =>
        Dispatcher.UIThread.CheckAccess() ? action() : Dispatcher.UIThread.InvokeAsync(action);

    private static Task<T> OnUiAsync<T>(Func<Task<T>> action) =>
        Dispatcher.UIThread.CheckAccess() ? action() : Dispatcher.UIThread.InvokeAsync(action);

    /// <summary>One device's view of one session: the session's output and events go to the sink, the device's input and size requests come in.</summary>
    private sealed class SessionAttachment : ISessionAttachment, ITerminalTap
    {
        private readonly TerminalSession _session;
        private readonly ISessionSink _sink;
        private readonly IDisposable _tap;
        // The size this view last asked for: applied again when the say comes back to it.
        private TerminalSize _wanted;
        private int _disposed;

        public SessionAttachment(TerminalSession session, ISessionSink sink, bool native, bool claimSize, TerminalSize size, ulong? resumeFrom = null)
        {
            _session = session;
            _sink = sink;
            _wanted = size;
            // First the size, then the snapshot: what the device gets is already laid out for its view.
            if (claimSize) session.ClaimSize(this, size);
            _tap = session.Tap(this, native ? TerminalSnapshotFormat.Native : TerminalSnapshotFormat.Vt, resumeFrom, out var start);
            Position = start.Position;
            IsNative = start.Format == TerminalSnapshotFormat.Native;
            Resumed = start.Resumed;
            _snapshot = start.Snapshot;
            SnapshotLength = start.Snapshot.Length;
            (Columns, Rows) = (start.Size.Columns, start.Size.Rows);
            Title = start.Title;
            IsRunning = session.IsRunning;
            ExitCode = CodeOf(session.LastExit);
            session.Exited += OnExited;
            session.SizeOwnerChanged += OnSizeOwnerChanged;
        }

        private byte[]? _snapshot;

        public ulong Position { get; }
        public bool IsNative { get; }
        public bool Resumed { get; }
        public int SnapshotLength { get; }
        public byte[] TakeSnapshot() => Interlocked.Exchange(ref _snapshot, null) ?? [];
        public int Columns { get; }
        public int Rows { get; }
        public string? Title { get; }
        public bool IsRunning { get; }
        public int? ExitCode { get; }
        public bool OwnsSize => ReferenceEquals(_session.SizeOwner, this);

        public void Input(ReadOnlySpan<byte> bytes) => _session.Send(bytes);

        public (bool Applied, int Columns, int Rows) Resize(int columns, int rows, bool claim)
        {
            var size = new TerminalSize(columns, rows, 0, 0);
            _wanted = size;
            var applied = true;
            if (claim) _session.ClaimSize(this, size);
            else applied = _session.Resize(size, this);
            var now = _session.Size;
            return (applied, now.Columns, now.Rows);
        }

        public (int Columns, int Rows) ReleaseSize()
        {
            _session.ReleaseSize(this);
            var now = _session.Size;
            return (now.Columns, now.Rows);
        }

        public void OnOutput(ulong position, ReadOnlySpan<byte> bytes) => _sink.Output(position, bytes);
        public void OnResize(ulong position, TerminalSize size) => _sink.Resized(position, size.Columns, size.Rows);
        public void OnReset(ulong position) => _sink.Reset(position);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _session.Exited -= OnExited;
            _session.SizeOwnerChanged -= OnSizeOwnerChanged;
            _tap.Dispose();
            // The window's own view decides the size again.
            _session.ReleaseSize(this);
        }

        private void OnExited(Octopus.Core.Terminals.TerminalExit exit) => _sink.Exited(CodeOf(exit));

        // The view that had the say left and it came back to this one: the terminal takes this view's size again.
        private void OnSizeOwnerChanged()
        {
            if (OwnsSize) _session.Resize(_wanted, this);
        }

        private static int? CodeOf(Octopus.Core.Terminals.TerminalExit? exit) =>
            exit is { } ended ? ended.ExitCode ?? (ended.Signal is { } signal ? 128 + signal : null) : null;
    }

    private static ProviderProtocol ParseTunnelProtocol(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "openairesponses" => ProviderProtocol.OpenAIResponses,
        "openaichat" => ProviderProtocol.OpenAIChat,
        "gemini" => ProviderProtocol.Gemini,
        "geminiofficialkey" => ProviderProtocol.GeminiOfficialKey,
        _ => ProviderProtocol.Anthropic,
    };
}
