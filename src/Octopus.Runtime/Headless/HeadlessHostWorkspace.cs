using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Groups;
using Octopus.App.Collab;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Core.Terminals;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Platform.SystemMetrics;
using Octopus.Plugins.Catalog;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Usage;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;
using Octopus.Runtime.Services;
using Octopus.Ssh;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.Runtime.Headless;

/// <summary>
/// Pure .NET implementation of <see cref="IHostWorkspaceRuntime"/> for headless hosts (<c>Octopus.Host</c> cloud
/// sandboxes and <c>octopus</c> CLI daemon). Serves local projects, PTY terminal &amp; coding-agent sessions,
/// ACP GUI conversations, files, folder browsing, git, system metrics, SSH tunnels, and Team Mode policies
/// without any Avalonia, Skia, Arc, or UI-thread dependency.
/// </summary>
public sealed partial class HeadlessHostWorkspace : IHostWorkspaceRuntime, IAsyncDisposable
{
    private const long MaxUploadBytes = 20 * 1024 * 1024;
    private static readonly TimeSpan WatchDelay = TimeSpan.FromMilliseconds(600);

    private readonly IProjectStore _projectsStore;
    private readonly ISettingsStore _settings;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly IAgentCommandCompiler _compiler;
    private readonly ITerminalLaunchPlanner _planner;
    private readonly ITerminalConnectionFactory _terminalFactory;
    private readonly IFileTreeService _files;
    private readonly IGitService _git;
    private readonly HeadlessAcpManager _conversations;
    private readonly IShellResolver _shells;
    private readonly IModelProviderService? _providers;
    private readonly IConfigBackupService? _configBackup;
    private readonly IProjectService? _projectService;
    private readonly IItemLaunchService? _launchService;
    private readonly ITeamConfigService? _teamConfig;
    private readonly ILocalSystemMetricsCollector? _metrics;
    private readonly IExecutableLocator? _locator;
    private readonly ILoginEnvironment? _login;
    private readonly ITunnelService? _tunnels;
    private readonly ISshHostCatalog? _sshHosts;
    private readonly ISshHostTester? _sshTester;
    private readonly CoWorkIntegrationService? _cowork;
    private readonly IModelDiscovery? _modelDiscovery;
    private readonly IBotService? _bots;
    private readonly IBotGroupService? _botGroups;
    private readonly RemoteClientRuntime? _groupPeers;
    private readonly IBotGroupRemoteRuntime? _groupMemberRuntime;
    private readonly IHeadlessIconReader? _icons;
    private readonly IItemActivityService? _activity;
    private readonly ISubagentService? _subagents;
    private readonly BotChannelRuntime? _channels;
    private readonly IBotChannelStore? _channelStore;
    private readonly UsageRegistry? _usage;
    private readonly IAgentAccountService? _accounts;
    private readonly IPluginCatalog? _pluginCatalog;
    private readonly PluginManager? _pluginManager;
    private readonly IGitHubTaskProvider? _taskProvider;
    private readonly HostAgentModels _agentModels;
    private readonly HeadlessTerminalRegistry _sessions = new();
    private readonly Lock _projectsGate = new();
    private sealed class ActiveFileUpload(string requestedPath, string resolvedPath, string tempPath)
    {
        public string RequestedPath { get; } = requestedPath;
        public string ResolvedPath { get; } = resolvedPath;
        public string TempPath { get; } = tempPath;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public FileStream? Stream { get; set; }
        public bool Closed { get; set; }
    }
    private readonly ConcurrentDictionary<string, ActiveFileUpload> _uploads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SessionUpload> _sessionUploads = new(StringComparer.Ordinal);
    private readonly string _uploadRoot = Path.Combine(Path.GetTempPath(), "octopus-headless-uploads", Guid.NewGuid().ToString("N")[..8]);
    private readonly HostReadablePaths _readablePaths;
    private List<Project> _projects = [];
    private AgentScanResult _scannedAgents = new();

    public HeadlessHostWorkspace(
        IProjectStore projectsStore,
        ISettingsStore settings,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        IAgentCommandCompiler compiler,
        ITerminalLaunchPlanner planner,
        ITerminalConnectionFactory terminalFactory,
        IFileTreeService files,
        IGitService git,
        HeadlessAcpManager conversations,
        IShellResolver shells,
        IModelProviderService? providers = null,
        IConfigBackupService? configBackup = null,
        IProjectService? projectService = null,
        IItemLaunchService? launchService = null,
        ITeamConfigService? teamConfig = null,
        ILocalSystemMetricsCollector? metrics = null,
        IExecutableLocator? locator = null,
        ILoginEnvironment? login = null,
        ITunnelService? tunnels = null,
        ISshHostCatalog? sshHosts = null,
        ISshHostTester? sshTester = null,
        IModelDiscovery? modelDiscovery = null,
        CoWorkIntegrationService? cowork = null,
        IBotService? bots = null,
        IBotGroupService? botGroups = null,
        RemoteClientRuntime? groupPeers = null,
        IBotGroupRemoteRuntime? groupMemberRuntime = null,
        IHeadlessIconReader? icons = null,
        IItemActivityService? activity = null,
        UsageRegistry? usage = null,
        IAgentAccountService? accounts = null,
        IPluginCatalog? pluginCatalog = null,
        PluginManager? pluginManager = null,
        IGitHubTaskProvider? taskProvider = null,
        ISubagentService? subagents = null,
        BotChannelRuntime? channels = null,
        IBotChannelStore? channelStore = null)
    {
        _projectsStore = projectsStore;
        _settings = settings;
        _catalog = catalog;
        _scanner = scanner;
        _compiler = compiler;
        _planner = planner;
        _terminalFactory = terminalFactory;
        _files = files;
        _git = git;
        _conversations = conversations;
        _shells = shells;
        _providers = providers;
        _configBackup = configBackup;
        _projectService = projectService;
        _launchService = launchService;
        _teamConfig = teamConfig;
        _metrics = metrics;
        _locator = locator;
        _login = login;
        _tunnels = tunnels;
        _sshHosts = sshHosts;
        _sshTester = sshTester;
        _modelDiscovery = modelDiscovery;
        _cowork = cowork;
        _bots = bots;
        _botGroups = botGroups;
        _groupPeers = groupPeers;
        _groupMemberRuntime = groupMemberRuntime;
        _icons = icons;
        _activity = activity;
        _subagents = subagents;
        _usage = usage;
        _accounts = accounts;
        _pluginCatalog = pluginCatalog;
        _pluginManager = pluginManager;
        _taskProvider = taskProvider;
        _channels = channels;
        _channelStore = channelStore;
        _readablePaths = new HostReadablePaths([_uploadRoot]);
        _agentModels = new HostAgentModels(modelDiscovery, () => AgentCatalogChanged?.Invoke());
        _conversations.ActivityChanged += OnConversationActivityChanged;
        _conversations.TitleChanged += OnConversationTitleChanged;
        _conversations.SwitchableAgentsProvider = BuildSwitchableAgentsForConversation;
        _scanner.Changed += OnScannerChanged;
        _bots?.Changed += OnBotsChanged;
        _channels?.StatusChanged += OnChannelStatusChanged;
        _botGroups?.Changed += OnBotGroupsChanged;
        _subagents?.Changed += OnSubagentsChanged;
    }

    private void OnScannerChanged(object? sender, EventArgs e)
    {
        _scannedAgents = _scanner.Current;
        AgentCatalogChanged?.Invoke();
        _conversations.RefreshSwitchableAgents();
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind is BotChangeKind.Bots or BotChangeKind.Chats or BotChangeKind.Items or BotChangeKind.Connectors or BotChangeKind.Channels)
        {
            Changed?.Invoke();
        }
    }

    private void OnChannelStatusChanged(ChannelRuntimeStatus _) => Changed?.Invoke();

    private void OnBotGroupsChanged(object? sender, BotGroupChangedEventArgs e)
    {
        // Ignore streaming message/selection churn so bot replies do not broadcast WorkspaceChanged to every peer.
        if (e.Kind is BotGroupChangeKind.Groups or BotGroupChangeKind.Approvals)
        {
            Changed?.Invoke();
        }
    }

    internal Func<Task>? CaptureTerminalForRelease(string itemId) =>
        _sessions.Find(itemId) is not null ? () => _sessions.CloseAsync(itemId) : null;

    internal bool IsTerminalRunning(string itemId) => _sessions.Find(itemId)?.IsRunning == true;

    internal bool IsAttachmentPathAllowed(string path) =>
        !string.IsNullOrWhiteSpace(path) && (IsUnderDirectory(path, _uploadRoot) || IsWithinAnyAllowedRoot(path));

    private bool IsWithinAnyAllowedRoot(string path)
    {
        List<string> roots;
        lock (_projectsGate)
        {
            roots =
            [
                .. ActiveProjectsLocked()
                    .SelectMany(static p => p.Workspaces.Select(static w => w.Path).Prepend(p.Path))
                    .Where(static p => !string.IsNullOrWhiteSpace(p)),
            ];
            AppendBotAllowedRoots(roots);
        }
        var realPath = ResolveRealPath(path);
        for (var i = 0; i < roots.Count; i++)
        {
            if (IsUnderDirectory(realPath, ResolveRealPath(roots[i]))) return true;
        }
        return false;
    }

    public int SessionCount => _sessions.Count + _conversations.Count;
    public int ActiveSessionCount => _sessions.ActiveCount + _conversations.ActiveCount;
    public bool HasActiveAgentTurns => _conversations.HasActiveAgentTurns;
    public string? HostTeamId { get; set; }
    public Func<bool> IsDark { get; set; } = static () => true;

    private static string ResolveAppVersion() =>
        (Assembly.GetEntryAssembly() ?? typeof(HeadlessHostWorkspace).Assembly).GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}"
            : "0.0.0";

    public HostInfoMessage Info => new()
    {
        Name = ResolveDeviceName(),
        Os = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "linux",
        AppVersion = ResolveAppVersion(),
        Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    };

    public event Action? Changed;
    public event Action? AgentCatalogChanged;
    public event Action<ItemMessage>? ItemChanged;

    private IReadOnlyList<Project> ActiveProjectsLocked() =>
        _projectService is not null ? _projectService.Projects : _projects;

    public Task InitializeAsync(CancellationToken cancellationToken = default) =>
        InitializeAsync(deferAgentScan: false, cancellationToken);

    public async Task InitializeAsync(bool deferAgentScan, CancellationToken cancellationToken = default)
    {
        if (_projectService is not null)
        {
            await _projectService.LoadAsync().ConfigureAwait(false);
        }
        else
        {
            var loaded = await _projectsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
            lock (_projectsGate)
            {
                _projects = [.. loaded.Projects];
            }
        }

        _bots?.Load();
        _botGroups?.Load();

        try
        {
            await _scanner.LoadCacheAsync(cancellationToken).ConfigureAwait(false);
            _scannedAgents = _scanner.Current;
            if (_scannedAgents.Installations.Count > 0)
            {
                AgentCatalogChanged?.Invoke();
            }
        }
        catch (Exception)
        {
            _scannedAgents = new AgentScanResult();
        }

        if (!deferAgentScan)
        {
            await RefreshAgentScanAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RefreshAgentScanAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _scannedAgents = await _scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
            AgentCatalogChanged?.Invoke();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            // Keep cached scan results if a live scan fails.
        }
    }

    public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync()
    {
        lock (_projectsGate)
        {
            IReadOnlyList<ProjectMessage> list = [.. ActiveProjectsLocked().Where(ProjectLocation.IsOnThisComputer).Select(ToProjectMessage)];
            return Task.FromResult(list);
        }
    }

    public async Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request)
    {
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Project path is required.");
        }

        var fullPath = Path.GetFullPath(ExpandHome(request.Path.Trim()));
        if (!Directory.Exists(fullPath))
        {
            if (!request.CreateFolder)
            {
                throw new RemoteException(RemoteMethods.NotFound, $"Directory does not exist: {fullPath}");
            }
            try { Directory.CreateDirectory(fullPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new RemoteException(RemoteMethods.NotAllowed, e.Message);
            }
        }

        Project project;
        var added = false;
        lock (_projectsGate)
        {
            var existing = ActiveProjectsLocked().FirstOrDefault(p => ProjectLocation.IsOnThisComputer(p) && PathsEqual(p.Path, fullPath));
            if (existing is not null)
            {
                project = existing;
                EnsureProjectTeamId(project);
            }
            else if (_projectService is not null)
            {
                project = _projectService.AddProject(fullPath, string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim(), activate: false);
                EnsureProjectTeamId(project);
                added = true;
            }
            else
            {
                var name = string.IsNullOrWhiteSpace(request.Name)
                    ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    : request.Name.Trim();
                if (string.IsNullOrWhiteSpace(name)) name = fullPath;

                project = new Project
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Name = name,
                    Path = fullPath,
                    Items = [],
                };
                EnsureProjectTeamId(project);
                _projects.Add(project);
                added = true;
            }
        }

        if (added)
        {
            await SaveProjectsAsync().ConfigureAwait(false);
            Changed?.Invoke();
        }

        return ToProjectMessage(project);
    }

    public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId)
    {
        lock (_projectsGate)
        {
            var project = ActiveProjectsLocked().FirstOrDefault(p => p.Id == projectId)
                ?? throw new RemoteException(RemoteMethods.NotFound, $"Project not found: {projectId}");
            IReadOnlyList<ItemMessage> items = [.. ProjectItemOrder.OrderSessionItems(project).Select(item => ToItemMessage(project, item))];
            return Task.FromResult(items);
        }
    }

    public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) =>
        CreateItemAsync(request, teamProxy: null);

    public async Task<ItemMessage> CreateItemAsync(CreateItemMessage request, TeamSessionProxyContext? teamProxy)
    {
        var isAgent = string.Equals(request.Kind, ItemKinds.Agent, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(request.AgentId);

        if (isAgent
            && _catalog.Find(request.AgentId!) is { } requestedAgent
            && !_scannedAgents.Installations.Any(i => string.Equals(i.AgentId, requestedAgent.Id, StringComparison.OrdinalIgnoreCase)))
        {
            try { _scannedAgents = await _scanner.ScanAsync().ConfigureAwait(false); }
            catch { }
        }

        ProjectItem item;
        Project itemProject;
        lock (_projectsGate)
        {
            var project = ActiveProjectsLocked().FirstOrDefault(p => p.Id == request.ProjectId)
                ?? throw new RemoteException(RemoteMethods.NotFound, $"Project not found: {request.ProjectId}");
            itemProject = project;
            EnsureProjectTeamId(project, teamProxy?.TeamId);

            if (isAgent)
            {
                var agent = _catalog.Find(request.AgentId!);
                AgentSurface? requestedSurface = request.Surface switch
                {
                    ItemSurfaces.Gui when agent is { SupportsAcp: true } => AgentSurface.Gui,
                    ItemSurfaces.Gui => throw new RemoteException(
                        RemoteMethods.NotAllowed,
                        $"The agent '{agent?.Name ?? request.AgentId}' does not support GUI conversations."),
                    ItemSurfaces.Terminal => AgentSurface.Terminal,
                    _ => null,
                };

                var requestedBackendRef = teamProxy is null
                    ? HostProviderSettingsHelper.NormalizeHostBackendRef(request.BackendRef)
                    : null;
                item = new ProjectItem
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Kind = ProjectItemKind.Agent,
                    Title = string.IsNullOrWhiteSpace(request.Title) ? (agent?.Name ?? request.AgentId!) : request.Title.Trim(),
                    AgentId = request.AgentId,
                    Surface = requestedSurface,
                    Launch = new AgentLaunchOptions
                    {
                        Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model.Trim(),
                        Effort = string.IsNullOrWhiteSpace(request.Effort) ? null : request.Effort.Trim(),
                        Permission = request.Permission,
                        Prompt = string.IsNullOrWhiteSpace(request.Prompt) ? null : request.Prompt.Trim(),
                        Surface = requestedSurface,
                        BackendRef = requestedBackendRef,
                        BackendPinned = requestedBackendRef is not null,
                    },
                };
                ApplyTeamSessionProxy(item, teamProxy);
                ApplyEnforcedAgentLaunchPolicy(project, item);
            }
            else
            {
                item = new ProjectItem
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Kind = ProjectItemKind.Terminal,
                    Title = string.IsNullOrWhiteSpace(request.Title) ? "Terminal" : request.Title.Trim(),
                };
            }

            project.Items.Add(item);
        }

        await SaveProjectsAsync().ConfigureAwait(false);
        var message = ToItemMessage(itemProject, item);
        Changed?.Invoke();
        ItemChanged?.Invoke(message);
        return message;
    }

    public async Task RemoveItemAsync(string itemId)
    {
        var removed = false;
        lock (_projectsGate)
        {
            foreach (var project in ActiveProjectsLocked())
            {
                if (project.Items.RemoveAll(i => i.Id == itemId) > 0)
                {
                    removed = true;
                    break;
                }
            }
        }

        if (!removed)
        {
            throw new RemoteException(RemoteMethods.NotFound, $"Item not found: {itemId}");
        }

        await _sessions.CloseAsync(itemId).ConfigureAwait(false);
        await _conversations.CloseAsync(itemId).ConfigureAwait(false);
        CleanupItemUploads(itemId);
        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
    }

    public async Task RenameItemAsync(string itemId, string? title)
    {
        ItemMessage message;
        lock (_projectsGate)
        {
            var (project, item) = FindItemLocked(itemId);
            item.Title = string.IsNullOrWhiteSpace(title) ? item.Title : title.Trim();
            message = ToItemMessage(project, item);
        }

        await SaveProjectsAsync().ConfigureAwait(false);
        Changed?.Invoke();
        ItemChanged?.Invoke(message);
    }

    public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => ListAgentsAsync(rescan: false);

    public async Task<IReadOnlyList<AgentMessage>> ListAgentsAsync(bool rescan, CancellationToken cancellationToken = default)
    {
        if (rescan || _scannedAgents.Installations.Count == 0)
        {
            _scannedAgents = await _scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
            AgentCatalogChanged?.Invoke();
        }

        var agents = _settings.Current.Agents;
        var defaultAgentId = agents.DefaultAgentId;
        var result = new List<AgentMessage>();
        foreach (var scan in _scannedAgents.Installations)
        {
            var def = _catalog.Find(scan.AgentId);
            if (def is null)
            {
                continue;
            }
            var profile = agents.ProfileOf(def.Id);
            if (!profile.Enabled)
            {
                continue;
            }
            var capabilities = def.Capabilities;
            var models = _agentModels.GetModels(def, scan.Path ?? "", profile);
            result.Add(new AgentMessage
            {
                Id = def.Id,
                Name = def.Name,
                Models = [.. models.Select(static option => new AgentChoiceMessage { Id = option.Id, Label = option.DisplayLabel })],
                DefaultModel = profile.Model,
                AllowCustomModel = capabilities.Model?.AllowCustom ?? false,
                EffortLabel = capabilities.Effort is null ? null : capabilities.Effort.Label ?? "Effort",
                Efforts = [.. (capabilities.Effort?.Options ?? []).Select(static option => new AgentChoiceMessage { Id = option.Id, Label = option.DisplayLabel })],
                TakesPrompt = capabilities.Prompt is not null,
                IsDefault = string.Equals(def.Id, defaultAgentId, StringComparison.OrdinalIgnoreCase),
                SupportsAcp = def.SupportsAcp,
                DefaultSurface = def.SupportsAcp && AgentSurfaceResolver.Resolve(def, agents) == AgentSurface.Gui
                    ? ItemSurfaces.Gui
                    : ItemSurfaces.Terminal,
                DefaultBackend = profile.DefaultBackend,
                Providers = HostProviderSettingsHelper.BuildAgentProviders(_providers, def),
            });
        }

        return result;
    }

    public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom: null, supportsClipboardWrite: false, tunnelProvider: null);

    public Task<ISessionAttachment> AttachAsync(
        string itemId,
        int columns,
        int rows,
        bool nativeSnapshot,
        bool claimSize,
        ISessionSink sink,
        ulong? resumeFrom) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom, supportsClipboardWrite: false, tunnelProvider: null);

    public Task<ISessionAttachment> AttachAsync(
        string itemId,
        int columns,
        int rows,
        bool nativeSnapshot,
        bool claimSize,
        ISessionSink sink,
        ulong? resumeFrom,
        bool supportsClipboardWrite) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom, supportsClipboardWrite, tunnelProvider: null);

    public Task<ISessionAttachment> AttachAsync(
        string itemId,
        int columns,
        int rows,
        bool nativeSnapshot,
        bool claimSize,
        ISessionSink sink,
        ulong? resumeFrom,
        bool supportsClipboardWrite,
        LlmTunnelProviderMessage? tunnelProvider)
    {
        _ = supportsClipboardWrite;
        Project project;
        ProjectItem item;
        lock (_projectsGate)
        {
            (project, item) = FindItemLocked(itemId);
            if (IsGui(item))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "This item is a GUI conversation.");
            }
            ApplyTunnelProvider(item, tunnelProvider);
            ApplyEnforcedAgentLaunchPolicy(project, item);
        }

        var session = _sessions.GetOrCreate(
            itemId,
            () => PlanItemLaunch(project, item),
            _terminalFactory,
            columns,
            rows);

        var attachment = session.Attach(columns, rows, claimSize, sink, resumeFrom);
        ItemChanged?.Invoke(ToItemMessage(project, item));
        return Task.FromResult(attachment);
    }

    public Task RestartAsync(string itemId) => RestartAsync(itemId, tunnelProvider: null, teamProxy: null);

    public Task RestartAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider) =>
        RestartAsync(itemId, tunnelProvider, teamProxy: null);

    public async Task RestartAsync(string itemId, LlmTunnelProviderMessage? tunnelProvider, TeamSessionProxyContext? teamProxy)
    {
        lock (_projectsGate)
        {
            if (TryFindItemLocked(itemId, out var project, out var item))
            {
                ApplyTeamSessionProxy(item, teamProxy);
                ApplyTunnelProvider(item, tunnelProvider);
                ApplyEnforcedAgentLaunchPolicy(project, item);
            }
        }

        var session = _sessions.Find(itemId);
        if (session is not null)
        {
            await session.RestartAsync().ConfigureAwait(false);
        }
    }

    public Task<string> ResolveAsync(string path)
    {
        var resolved = EnsureAllowedPath(path);
        return Task.FromResult(resolved);
    }

    public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory)
    {
        var resolved = EnsureAllowedPath(directory);
        var entries = _files.List(resolved);
        IReadOnlyList<FileEntryMessage> list = [.. entries.Select(static e => new FileEntryMessage
        {
            Name = e.Name,
            Path = e.FullPath,
            IsDirectory = e.IsDirectory,
            IsHidden = e.IsHidden,
        })];
        return Task.FromResult(list);
    }

    public Task<bool> ExistsAsync(string path)
    {
        var resolved = EnsureAllowedPath(path, allowReadOnly: true);
        return Task.FromResult(File.Exists(resolved) || Directory.Exists(resolved));
    }

    public async Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length)
    {
        var resolved = EnsureAllowedPath(path, allowReadOnly: true);
        if (!File.Exists(resolved))
        {
            throw new RemoteException(RemoteMethods.NotFound, $"File not found: {path}");
        }

        var info = new FileInfo(resolved);
        if (offset < 0 || offset >= info.Length || length <= 0)
        {
            return ([], info.Length);
        }

        var toRead = (int)Math.Min(length, info.Length - offset);
        var buffer = new byte[toRead];
        await using var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        stream.Seek(offset, SeekOrigin.Begin);
        var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
        if (read < toRead) Array.Resize(ref buffer, read);
        return (buffer, info.Length);
    }

    public Task<(Stream Stream, long Size)?> OpenReadStreamAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var resolved = EnsureAllowedPath(path, allowReadOnly: true);
        if (!File.Exists(resolved))
        {
            throw new RemoteException(RemoteMethods.NotFound, $"File not found: {path}");
        }
        try
        {
            var stream = new FileStream(
                resolved,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult<(Stream Stream, long Size)?>((stream, stream.Length));
        }
        catch (FileNotFoundException)
        {
            throw new RemoteException(RemoteMethods.NotFound, $"File not found: {path}");
        }
        catch (DirectoryNotFoundException)
        {
            throw new RemoteException(RemoteMethods.NotFound, $"File not found: {path}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, e.Message);
        }
    }

    public Task WriteAsync(string path, string upload, byte[] data, bool last) =>
        WriteAsync(path, upload, (ReadOnlyMemory<byte>)data, last);

    public async Task WriteAsync(string path, string upload, ReadOnlyMemory<byte> data, bool last)
    {
        if (string.IsNullOrEmpty(upload) || !upload.All(char.IsAsciiLetterOrDigit))
            throw new RemoteException(RemoteProtocol.InvalidParams, "The upload id may only have letters and digits.");

        if (!_uploads.TryGetValue(upload, out var active))
        {
            // Validate project boundary once per upload instead of taking _projectsGate and normalizing paths per 64 KB chunk.
            var resolved = EnsureAllowedPath(path);
            var tempPath = resolved + ".octopus-upload-" + upload;
            var candidate = new ActiveFileUpload(path, resolved, tempPath);
            active = _uploads.GetOrAdd(upload, candidate);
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
                    var dir = Path.GetDirectoryName(active.TempPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    active.Stream = new FileStream(active.TempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                }
                catch
                {
                    active.Closed = true;
                    _uploads.TryRemove(new KeyValuePair<string, ActiveFileUpload>(upload, active));
                    throw;
                }
            }

            if (!data.IsEmpty)
            {
                await active.Stream.WriteAsync(data).ConfigureAwait(false);
            }
            if (!last) return;

            active.Closed = true;
            _uploads.TryRemove(new KeyValuePair<string, ActiveFileUpload>(upload, active));
            var stream = active.Stream;
            active.Stream = null;
            try
            {
                await stream.FlushAsync().ConfigureAwait(false);
                await stream.DisposeAsync().ConfigureAwait(false);
                if (!OperatingSystem.IsWindows() && File.Exists(active.ResolvedPath))
                {
                    try { File.SetUnixFileMode(active.TempPath, File.GetUnixFileMode(active.ResolvedPath)); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                if (OperatingSystem.IsWindows() && File.Exists(active.ResolvedPath))
                {
                    try
                    {
                        var attributes = File.GetAttributes(active.ResolvedPath);
                        if (attributes.HasFlag(FileAttributes.ReadOnly))
                        {
                            File.SetAttributes(active.ResolvedPath, attributes & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
                File.Move(active.TempPath, active.ResolvedPath, overwrite: true);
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
        if (_uploads.TryRemove(upload, out var active))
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
        string resolved;
        try { resolved = EnsureAllowedPath(path); }
        catch (RemoteException) { return; }
        var tempPath = resolved + ".octopus-upload-" + upload;
        TryDeleteFile(tempPath);
    }

    public Task CreateFileAsync(string path)
    {
        var resolved = EnsureAllowedPath(path);
        var dir = Path.GetDirectoryName(resolved);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var _ = File.Create(resolved);
        return Task.CompletedTask;
    }

    public Task CreateDirectoryAsync(string path)
    {
        var resolved = EnsureAllowedPath(path);
        Directory.CreateDirectory(resolved);
        return Task.CompletedTask;
    }

    public Task RenameAsync(string path, string newPath)
    {
        var from = EnsureAllowedPath(path);
        var to = EnsureAllowedPath(newPath);
        if (Directory.Exists(from)) Directory.Move(from, to);
        else if (File.Exists(from)) File.Move(from, to, overwrite: false);
        else throw new RemoteException(RemoteMethods.NotFound, $"Path not found: {path}");
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string path, bool isDirectory)
    {
        var resolved = EnsureAllowedPath(path);
        if (isDirectory)
        {
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
        else if (File.Exists(resolved))
        {
            File.Delete(resolved);
        }
        return Task.CompletedTask;
    }

    public Task<IDisposable> WatchAsync(string folder, Action changed) =>
        WatchAsync(folder, _ => changed());

    public Task<IDisposable> WatchAsync(string folder, Action<IReadOnlyList<string>?> changedWithPaths)
    {
        var resolved = EnsureAllowedPath(folder);
        if (!Directory.Exists(resolved))
        {
            return Task.FromResult<IDisposable>(NoopDisposable.Instance);
        }

        return Task.FromResult(_files.WatchChanges(
            resolved,
            (paths, _) => changedWithPaths(paths.Count > 0 ? paths : null),
            WatchDelay));
    }

    public async Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request)
    {
        IReadOnlyList<FolderBrowseProject> projects;
        lock (_projectsGate)
        {
            projects = [.. ActiveProjectsLocked()
                .Where(ProjectLocation.IsOnThisComputer)
                .Select(static p => new FolderBrowseProject(p.Name, p.Path))];
        }
        var browser = new LocalFolderBrowser(Environment.MachineName, () => projects);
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
        var browser = new LocalFolderBrowser(Environment.MachineName);
        try
        {
            return await browser.CreateFolderAsync(request.ParentPath, request.Name).ConfigureAwait(false);
        }
        catch (DirectoryNotFoundException e) { throw new RemoteException(RemoteMethods.NotFound, e.Message); }
        catch (ArgumentException e) { throw new RemoteException(RemoteProtocol.InvalidParams, e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RemoteException(RemoteMethods.NotAllowed, e.Message); }
    }

    private static BrowseEntryMessage ToBrowseEntry(FolderBrowseEntry entry) => new()
    {
        Name = entry.Name,
        Path = entry.Path,
        IsHidden = entry.IsHidden,
        IsExistingProject = entry.IsExistingProject,
        Kind = entry.Kind switch
        {
            FolderEntryKind.Drive => "drive",
            FolderEntryKind.Home => "home",
            _ => "folder",
        },
    };

    public async Task<string> GitAsync(string method, string arguments)
    {
        var root = RemoteGitDispatcher.RootOf(arguments);
        if (string.IsNullOrWhiteSpace(root))
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, "Git repository root is required.");
        }
        EnsureAllowedPath(root);
        return await RemoteGitDispatcher.CallAsync(_git, method, arguments).ConfigureAwait(false);
    }

    public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated) =>
        AttachConversationAsync(itemId, updated, tunnelProvider: null, reconnect: false);

    public async Task<ProjectIconMessage?> GetProjectIconAsync(string projectId)
    {
        if (_icons is null) return null;
        string? imageName;
        lock (_projectsGate)
        {
            imageName = ActiveProjectsLocked().FirstOrDefault(p => p.Id == projectId && ProjectLocation.IsOnThisComputer(p))?.Image;
        }
        if (string.IsNullOrWhiteSpace(imageName)) return null;
        var bytes = await Task.Run(() => _icons.ReadBytes(imageName)).ConfigureAwait(false);
        return bytes is { Length: > 0 } && bytes.Length <= RemoteMethods.ProjectIconMaxBytes
            ? new ProjectIconMessage { Image = imageName, Data = Convert.ToBase64String(bytes) }
            : null;
    }

    public async Task<HostUsageSummaryMessage> GetUsageSummaryAsync(UsageSummaryRequestMessage request, CancellationToken cancellationToken = default)
    {
        if (request.ForceRefresh && _pluginManager is not null)
        {
            try
            {
                await _pluginManager.ExecuteCommandAsync("octopus.agent-usage.refresh", null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        var now = DateTimeOffset.Now;
        var summary = new HostUsageSummaryMessage { UpdatedAt = now };

        if (_usage is not null)
        {
            foreach (var state in _usage.All)
            {
                var def = _catalog.Find(state.AgentId);
                var card = new AgentUsageCardMessage
                {
                    AgentId = state.AgentId,
                    AgentName = def?.Name ?? state.AgentId,
                    Account = state.Account ?? JsonStr(state.Snapshot["account"]),
                    Plan = JsonStr(state.Snapshot["plan"]),
                    UpdatedAt = state.UpdatedAt,
                    IsStale = state.IsStale(now),
                };
                if (state.Snapshot["unavailable"] is JsonObject unavailable)
                {
                    card.UnavailableReason = JsonStr(unavailable["reason"]);
                    card.UnavailableHint = JsonStr(unavailable["hint"]);
                }
                if (state.Snapshot["session"] is JsonObject sessionObj)
                {
                    card.SessionCostUsd = JsonNum(sessionObj["costUsd"]);
                    card.ContextPercent = JsonNum(sessionObj["contextPercent"]);
                    card.SessionModel = JsonStr(sessionObj["model"]);
                }
                if (state.Snapshot["credits"] is JsonObject creditsObj)
                {
                    card.CreditsBalance = creditsObj["balance"]?.ToString();
                    card.CreditsUnlimited = JsonBool(creditsObj["unlimited"]);
                }
                if (state.Snapshot["windows"] is JsonArray windows)
                {
                    foreach (var item in windows)
                    {
                        if (item is not JsonObject win) continue;
                        card.Windows.Add(new UsageWindowMessage
                        {
                            Id = JsonStr(win["id"]) ?? "",
                            Label = JsonStr(win["label"]) ?? JsonStr(win["id"]) ?? "",
                            UsedPercent = JsonNum(win["usedPercent"]) ?? 0,
                            ResetsAt = JsonDate(win["resetsAt"]),
                            Reset = JsonBool(win["reset"]),
                            Tag = JsonStr(win["tag"]),
                        });
                    }
                }
                summary.Agents.Add(card);
            }
        }

        if (_accounts is not null)
        {
            foreach (var def in _catalog.Definitions)
            {
                var activeId = _accounts.GetActiveGlobalAccountId(def.Id);
                foreach (var account in _accounts.GetAccounts(def))
                {
                    summary.Accounts.Add(new AgentAccountSummaryMessage
                    {
                        Id = account.Id,
                        AgentId = account.AgentId,
                        Label = account.Label,
                        Identity = account.Identity,
                        PlanTier = account.PlanTier,
                        Origin = account.Origin.ToString().ToLowerInvariant(),
                        IsActive = string.Equals(account.Id, activeId, StringComparison.Ordinal),
                    });
                }
            }
        }

        return summary;
    }

    private static string? JsonStr(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
    private static double? JsonNum(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;
    private static bool JsonBool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static DateTimeOffset? JsonDate(JsonNode? node) =>
        JsonStr(node) is { } s && DateTimeOffset.TryParse(s, out var parsed) ? parsed : null;

    public async Task<IAcpAttachment> AttachConversationAsync(
        string itemId,
        Action<AcpUpdateMessage> updated,
        LlmTunnelProviderMessage? tunnelProvider,
        bool reconnect = false)
    {
        string? workingDirectory;
        lock (_projectsGate)
        {
            var (project, item) = FindItemLocked(itemId);
            workingDirectory = item.WorkingDirectory ?? project.Path;
            ApplyTunnelProvider(item, tunnelProvider);
            ApplyEnforcedAgentLaunchPolicy(project, item);
        }
        var conversation = GetOrCreateConversation(itemId);
        if (reconnect && !conversation.IsConnected)
        {
            await conversation.ReconnectAsync().ConfigureAwait(false);
        }
        var attachment = conversation.Attach(update =>
        {
            _readablePaths.RecordFromUpdate(update, workingDirectory, ResolveRealPath);
            updated(update);
        });
        _readablePaths.RecordFromSnapshot(attachment.Snapshot, workingDirectory, ResolveRealPath);
        return attachment;
    }

    public Task<AcpHistoryMessage> ReadConversationHistoryAsync(AcpHistoryRequestMessage request)
    {
        string? workingDirectory = null;
        lock (_projectsGate)
        {
            if (TryFindItemLocked(request.ItemId, out var project, out var item))
            {
                workingDirectory = item.WorkingDirectory ?? project.Path;
            }
        }
        var conversation = GetOrCreateConversation(request.ItemId);
        var history = conversation.ReadHistory(request);
        _readablePaths.RecordFromHistory(history, workingDirectory, ResolveRealPath);
        return Task.FromResult(history);
    }

    public Task PromptAsync(AcpPromptMessage prompt) => PromptAsync(prompt, sender: null);

    public Task PromptAsync(AcpPromptMessage prompt, PromptSenderContext? sender)
    {
        _ = sender;
        // Sending a prompt is unmistakable user intent: reopen the chat first, mirroring the desktop host.
        // Passive operations (attach, cancel, respond, options) never resurrect closed chats (#391).
        if (_bots?.FindBotByChatId(prompt.ItemId) is { } promptBot
            && promptBot.Chats.FirstOrDefault(c => c.Id == prompt.ItemId) is { } promptChat
            && (!promptChat.IsOpen || promptChat.Status == BotChatStatus.Closed))
        {
            _bots.OpenChat(promptBot.Id, promptChat.Id);
        }
        // Inline @session / @agent mentions become a context block for the model; the visible user turn keeps the text
        // the person wrote. The desktop host does the same in HostConversations.PromptAsync.
        var context = BuildMentionContext(prompt);
        var conversation = GetOrCreateConversation(prompt.ItemId);
        return conversation.EnqueuePromptAsync(prompt, string.IsNullOrEmpty(context) ? null : prompt.Text + context);
    }

    /// <summary>
    /// Resolves the prompt's inline mentions into the shared <c>&lt;octopus-mentions&gt;</c> block, or null when there is
    /// nothing to add. Only mentions that point at a session/agent and whose token appears verbatim in the text count.
    /// </summary>
    private string? BuildMentionContext(AcpPromptMessage prompt)
    {
        if (prompt.Mentions is not { Count: > 0 } mentions) return null;
        var text = prompt.Text ?? "";
        var entries = new List<CollabMentionContextEntry>(mentions.Count);
        lock (_projectsGate)
        {
            foreach (var mention in mentions)
            {
                if (!CollabMentionKinds.IsCollab(mention.Kind)
                    || string.IsNullOrWhiteSpace(mention.TargetId)
                    || !mention.Text.StartsWith('@')
                    || !text.Contains(mention.Text, StringComparison.Ordinal))
                {
                    continue;
                }

                switch (mention.Kind)
                {
                    case CollabMentionKinds.Session:
                        if (!TryFindItemLocked(mention.TargetId, out var project, out var item)
                            || !IsMentionProject(project) || item.TabClosed || item.Id == prompt.ItemId
                            || item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal))
                        {
                            continue;
                        }
                        var workspace = item.WorkspaceId is { } workspaceId
                            ? project.Workspaces.FirstOrDefault(w => w.Id == workspaceId)
                            : null;
                        entries.Add(new CollabMentionContextEntry(
                            mention.Kind,
                            mention.TargetId,
                            mention.Text,
                            AgentId: mention.AgentId ?? item.AgentId ?? "terminal",
                            Surface: IsGui(item) ? "gui" : "terminal",
                            Status: DescribeMentionStatusLocked(item),
                            Branch: workspace?.Branch));
                        break;
                    case CollabMentionKinds.Agent:
                        entries.Add(new CollabMentionContextEntry(mention.Kind, mention.TargetId, mention.Text));
                        break;
                    case CollabMentionKinds.DeviceAgent when CollabMentionKinds.TryParseDeviceAgent(mention.TargetId, out _, out _):
                        entries.Add(new CollabMentionContextEntry(mention.Kind, mention.TargetId, mention.Text));
                        break;
                }
            }
        }
        return CollabMentionContext.Build(entries);
    }

    public Task CancelTurnAsync(string itemId) =>
        _conversations.Find(itemId)?.CancelTurnAsync() ?? Task.CompletedTask;

    public async Task CancelTurnAsync(AcpCancelMessage request)
    {
        var conversation = _conversations.Find(request.ItemId);
        if (conversation is null) return;
        var target = new CollabTurnRef(request.CollabThreadId, request.CollabTaskId, request.CollabDeliveryId);
        if (target.HasIdentity)
        {
            conversation.CancelQueuedCollabPrompts(target);
            await conversation.CancelActiveTurnAsync(target).ConfigureAwait(false);
            return;
        }
        await conversation.CancelTurnAsync().ConfigureAwait(false);
    }

    public Task RespondAsync(AcpRespondMessage answer)
    {
        var conversation = GetOrCreateConversation(answer.ItemId);
        return conversation.RespondAsync(answer);
    }

    public Task SetConversationOptionAsync(AcpSetOptionMessage option)
    {
        lock (_projectsGate)
        {
            var (project, item) = FindItemLocked(option.ItemId);
            ValidateConversationOptionAgainstPolicy(project, item, option);
        }
        var conversation = GetOrCreateConversation(option.ItemId);
        return conversation.SetOptionAsync(option);
    }

    public Task ManageQueueAsync(AcpQueueActionMessage action)
    {
        var conversation = GetOrCreateConversation(action.ItemId);
        return conversation.ManageQueueAsync(action);
    }

    public async Task<AcpForkResponseMessage> ForkConversationAsync(string itemId, CancellationToken cancellationToken = default)
    {
        var conversation = GetOrCreateConversation(itemId);
        var forked = await conversation.ForkSessionAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(forked.SessionId))
        {
            throw new RemoteException(RemoteMethods.StartFailed, "The agent did not return a forked session identifier.");
        }

        if (_bots?.FindBotByChatId(itemId) is { } ownerBot)
        {
            var sourceChat = ownerBot.Chats.FirstOrDefault(c => string.Equals(c.Id, itemId, StringComparison.Ordinal));
            var agentId = string.IsNullOrWhiteSpace(sourceChat?.AgentId) ? ownerBot.AgentId : sourceChat.AgentId;
            var launch = new AgentLaunchOptions
            {
                Surface = AgentSurface.Gui,
                Model = sourceChat?.Model ?? ownerBot.Model,
                Effort = sourceChat?.Effort,
                Permission = sourceChat?.Permission,
                Fast = sourceChat?.Fast,
                BackendRef = sourceChat?.BackendRef ?? ownerBot.BackendRef,
                AccountId = sourceChat?.AccountId,
                SessionId = forked.SessionId,
            };
            var created = _bots.CreateChat(ownerBot.Id, agentId, title: null, activate: false, launch: launch)
                ?? throw new RemoteException(RemoteMethods.StartFailed, "Could not create a forked bot chat.");
            var refreshedBot = FindBot(_bots, ownerBot.Id);
            return new AcpForkResponseMessage
            {
                ItemId = created.Id,
                Title = created.DisplayTitle,
                BotId = ownerBot.Id,
                BotChat = ToBotChatMessage(refreshedBot, created),
            };
        }

        Project project;
        ProjectItem sourceItem;
        lock (_projectsGate)
        {
            (project, sourceItem) = FindItemLocked(itemId);
            var forkedItem = new ProjectItem
            {
                Kind = ProjectItemKind.Agent,
                AgentId = sourceItem.AgentId,
                Title = sourceItem.DisplayTitle,
                WorkspaceId = sourceItem.WorkspaceId,
                WorkingDirectory = sourceItem.WorkingDirectory,
                Surface = AgentSurface.Gui,
                AcpSessionId = forked.SessionId,
                Launch = new AgentLaunchOptions
                {
                    Surface = AgentSurface.Gui,
                    Model = sourceItem.Launch?.Model,
                    Effort = sourceItem.Launch?.Effort,
                    Permission = sourceItem.Launch?.Permission,
                    Fast = sourceItem.Launch?.Fast,
                    BackendRef = sourceItem.Launch?.BackendRef,
                    AccountId = sourceItem.Launch?.AccountId,
                    SessionId = forked.SessionId,
                },
            };
            if (_projectService is not null) _projectService.AddItem(project, forkedItem, activate: false);
            else project.Items.Add(forkedItem);
            Changed?.Invoke();
            return new AcpForkResponseMessage
            {
                ItemId = forkedItem.Id,
                Title = forkedItem.DisplayTitle,
            };
        }
    }

    public Task<AcpSessionListMessage> ListConversationSessionsAsync(string itemId, CancellationToken cancellationToken = default)
    {
        var conversation = GetOrCreateConversation(itemId);
        return conversation.ListSessionsAsync(cancellationToken);
    }

    public Task LoadConversationSessionAsync(AcpSessionLoadRequestMessage request, CancellationToken cancellationToken = default)
    {
        var conversation = GetOrCreateConversation(request.ItemId);
        return conversation.LoadSessionAsync(request.SessionId, cancellationToken);
    }

    public bool SupportsLsp => _locator is not null && _login is not null;

    public Task<ILspProcessAttachment> StartLspAsync(
        LspStartMessage request,
        Action<ReadOnlyMemory<byte>> onStdout,
        Action onClosed,
        CancellationToken cancellationToken = default) =>
        StartLspAsync(
            request,
            (data, _) =>
            {
                onStdout(data);
                return ValueTask.CompletedTask;
            },
            onClosed,
            cancellationToken);

    public async Task<ILspProcessAttachment> StartLspAsync(
        LspStartMessage request,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onStdout,
        Action onClosed,
        CancellationToken cancellationToken = default)
    {
        if (_locator is null || _login is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote language servers are not available on this host.");
        }
        var workingDir = EnsureAllowedPath(request.WorkingDirectory, allowReadOnly: true);
        return await Octopus.Runtime.Remote.HostLspProcess.StartAsync(
            request,
            workingDir,
            _locator,
            _login,
            onStdout,
            onClosed,
            cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<PendingApprovalMessage>> ListPendingApprovalsAsync() =>
        Task.FromResult(_conversations.ListPendingApprovals());

    public async Task<HostSettingsSnapshotMessage> GetHostSettingsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var providerSecrets = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (_providers is not null)
        {
            foreach (var p in _providers.ListProviders())
            {
                try
                {
                    providerSecrets[p.Id] = await _providers.HasSecretAsync(p.Id).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    providerSecrets[p.Id] = false;
                }
            }
        }

        return BuildHostSettingsSnapshot(providerSecrets);
    }

    public async Task<HostSettingsSnapshotMessage> UpdateHostSettingsAsync(UpdateHostSettingsMessage request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _settings.Update(model =>
        {
            if (request.Theme is "system" or "light" or "dark") model.Appearance.Theme = request.Theme;
            if (UiDensityValues.IsKnown(request.Density)) model.Appearance.Density = request.Density!;
            // GUI-only OS auto-start registration is ignored on headless CLI hosts, while preserving the setting value if sent.
            if (request.LaunchAtLogin is { } launchAtLogin) model.Startup.LaunchAtLogin = launchAtLogin;
            if (request.CloseToTray is { } closeToTray)
            {
                model.Tray.CloseToTray = closeToTray;
                model.Tray.CloseAction = closeToTray ? TrayCloseActions.MinimizeToTray : TrayCloseActions.Quit;
            }
            if (request.TerminalFontSize is { } fontSize) model.Terminal.FontSize = Math.Clamp(fontSize, 8, 28);
            if (request.RestoreItemsOnStartup is { } restore) model.Terminal.RestoreItemsOnStartup = restore;
            if (request.ResumeAgentsOnRestart is { } resume) model.Terminal.ResumeAgentsOnRestart = resume;
            if (request.ConfirmMultilinePaste is { } confirmPaste) model.Terminal.ConfirmMultilinePaste = confirmPaste;
            if (request.DefaultAgentId is { } defaultAgent) model.Agents.DefaultAgentId = string.IsNullOrWhiteSpace(defaultAgent) ? null : defaultAgent;
            if (request.DefaultSurface is { } surface)
            {
                model.Agents.DefaultSurface = string.Equals(surface, "gui", StringComparison.OrdinalIgnoreCase) ? AgentSurface.Gui : AgentSurface.Terminal;
            }
            if (request.DefaultPermission is { Length: > 0 } perm) model.Agents.DefaultPermission = perm;
            if (request.UseSystemProxy is { } proxy) model.Agents.UseSystemProxy = proxy;
            if (request.CollabEnabled is { } collab) model.Agents.Collab.Enabled = collab;
            if (request.AllowRemoteHosts is { } allowRemote) model.Agents.Collab.AllowRemoteHosts = allowRemote;
            if (request.CleanupDeleteMerged is { } delMerged) model.WorkspaceCleanup.DeleteMerged = delMerged;
            if (request.CleanupDeleteUnchanged is { } delUnchanged) model.WorkspaceCleanup.DeleteUnchanged = delUnchanged;
            if (request.CleanupDeleteInactive is { } delInactive) model.WorkspaceCleanup.DeleteInactive = delInactive;
            if (request.CleanupInactiveDays is { } days)
            {
                model.WorkspaceCleanup.InactiveDays = Math.Clamp(days, WorkspaceCleanupSettings.MinInactiveDays, WorkspaceCleanupSettings.MaxInactiveDays);
            }
            if (!string.IsNullOrWhiteSpace(request.ToggleAgentId) && request.ToggleAgentEnabled is { } agentEnabled)
            {
                if (!model.Agents.Profiles.TryGetValue(request.ToggleAgentId, out var profile))
                {
                    model.Agents.Profiles[request.ToggleAgentId] = profile = new AgentProfile();
                }
                profile.Enabled = agentEnabled;
            }
            if (!string.IsNullOrWhiteSpace(request.SetAgentModelId))
            {
                if (!model.Agents.Profiles.TryGetValue(request.SetAgentModelId, out var profile))
                {
                    model.Agents.Profiles[request.SetAgentModelId] = profile = new AgentProfile();
                }
                var nextModel = request.SetAgentModelValue?.Trim();
                profile.Model = string.IsNullOrWhiteSpace(nextModel) ? null : nextModel;
            }
            if (!string.IsNullOrWhiteSpace(request.SetAgentBackendId))
            {
                if (!model.Agents.Profiles.TryGetValue(request.SetAgentBackendId, out var profile))
                {
                    model.Agents.Profiles[request.SetAgentBackendId] = profile = new AgentProfile();
                }
                profile.DefaultBackend = HostProviderSettingsHelper.NormalizeHostBackendRef(request.SetAgentBackendValue);
            }
        });
        _settings.Flush();

        var agentDefaultsChanged = !string.IsNullOrWhiteSpace(request.ToggleAgentId)
            || !string.IsNullOrWhiteSpace(request.SetAgentModelId)
            || !string.IsNullOrWhiteSpace(request.SetAgentBackendId);
        var providersChanged = await HostProviderSettingsHelper.ApplyProviderUpdatesAsync(
            _providers,
            request,
            cancellationToken).ConfigureAwait(false);
        if (request.SyncCoWorkProviders == true && _cowork is not null)
        {
            try
            {
                await _cowork.SyncProvidersAsync(cancellationToken).ConfigureAwait(false);
                providersChanged = true;
            }
            catch (Exception)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(request.TogglePluginId) && request.TogglePluginEnabled is { } pluginEnabled && _pluginManager is not null)
        {
            await _pluginManager.SetEnabledAsync(request.TogglePluginId, pluginEnabled).ConfigureAwait(false);
        }

        if (providersChanged || agentDefaultsChanged)
        {
            AgentCatalogChanged?.Invoke();
            _conversations.RefreshSwitchableAgents();
        }

        return await GetHostSettingsAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigPreviewResponseMessage> PreviewConfigImportAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        if (_configBackup is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote configuration sync is unavailable on this host.");
        }

        var inspected = await _configBackup.InspectBackupAsync(archivePath, cancellationToken).ConfigureAwait(false);
        return new ConfigPreviewResponseMessage
        {
            IsValid = inspected.IsValid,
            ChecksumValid = inspected.ChecksumValid,
            ValidationError = inspected.ValidationError,
            SchemaVersion = inspected.SchemaVersion,
            CreatedAtUtc = inspected.CreatedAtUtc,
            SourceDeviceName = inspected.SourceDeviceName,
            Counts = ToCountsMessage(inspected.Counts),
            MachineLocalPaths = [.. inspected.MachineLocalPaths.Select(static p => new ConfigLocalPathMessage
            {
                Section = p.Section,
                ItemName = p.ItemName,
                Path = p.Path,
                Kind = p.Kind,
            })],
            ReauthorizationItems = [.. inspected.ReauthorizationItems.Select(static r => new ConfigReauthItemMessage
            {
                Category = r.Category,
                Id = r.Id,
                DisplayName = r.DisplayName,
                Reason = r.Reason,
            })],
        };
    }

    public async Task<ConfigApplyResponseMessage> ApplyConfigImportAsync(
        string archivePath,
        ConfigApplyRequestMessage request,
        CancellationToken cancellationToken = default)
    {
        if (_configBackup is null)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote configuration sync is unavailable on this host.");
        }

        var mode = string.Equals(request.Mode, "overwrite", StringComparison.OrdinalIgnoreCase)
            ? BackupRestoreMode.Overwrite
            : BackupRestoreMode.Merge;
        var filter = request.Sections is null
            ? BackupSectionFilter.PortableDefaults
            : new BackupSectionFilter(
                Settings: request.Sections.Settings,
                Providers: request.Sections.Providers,
                AgentDefinitions: request.Sections.AgentDefinitions,
                Plugins: request.Sections.Plugins,
                Projects: request.Sections.Projects,
                Accounts: request.Sections.Accounts,
                Sandboxes: request.Sections.Sandboxes,
                Bots: request.Sections.Bots,
                BotGroups: request.Sections.BotGroups);

        // Always enforce PreserveHostIdentity = true on remote/headless config push.
        var result = await _configBackup.RestoreBackupAsync(
            archivePath,
            new BackupRestoreOptions(mode, filter, PreserveHostIdentity: true),
            cancellationToken).ConfigureAwait(false);

        if (result.Success)
        {
            if (filter.Projects)
            {
                var loaded = await _projectsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
                lock (_projectsGate)
                {
                    _projects = [.. loaded.Projects];
                }
            }
            if (filter.Settings || filter.AgentDefinitions || filter.Providers)
            {
                AgentCatalogChanged?.Invoke();
            }
            Changed?.Invoke();
        }

        return new ConfigApplyResponseMessage
        {
            Success = result.Success,
            Mode = mode == BackupRestoreMode.Overwrite ? "overwrite" : "merge",
            Error = result.Error,
            RestoredCounts = ToCountsMessage(result.RestoredCounts),
            MachineLocalPaths = [.. result.MachineLocalPaths.Select(static p => new ConfigLocalPathMessage
            {
                Section = p.Section,
                ItemName = p.ItemName,
                Path = p.Path,
                Kind = p.Kind,
            })],
            ReauthorizationItems = [.. result.ReauthorizationItems.Select(static r => new ConfigReauthItemMessage
            {
                Category = r.Category,
                Id = r.Id,
                DisplayName = r.DisplayName,
                Reason = r.Reason,
            })],
        };
    }

    private static ConfigSectionCountsMessage ToCountsMessage(BackupSectionCounts counts) => new()
    {
        Projects = counts.Projects,
        ProjectGroups = counts.ProjectGroups,
        Workspaces = counts.Workspaces,
        Tunnels = counts.Tunnels,
        AgentDefinitions = counts.AgentDefinitions,
        Providers = counts.Providers,
        PinnedPresets = counts.PinnedPresets,
        Accounts = counts.Accounts,
        Bots = counts.Bots,
        BotConnectors = counts.BotConnectors,
        BotGroups = counts.BotGroups,
        Plugins = counts.Plugins,
        Sandboxes = counts.Sandboxes,
        McpServers = counts.McpServers,
        AcpMcpServers = counts.AcpMcpServers,
    };

    private HostSettingsSnapshotMessage BuildHostSettingsSnapshot(Dictionary<string, bool> providerSecrets)
    {
        var cfg = _settings.Current;
        var snapshot = new HostSettingsSnapshotMessage
        {
            Theme = cfg.Appearance.Theme,
            Density = cfg.Appearance.Density,
            Language = cfg.Appearance.Language,
            LaunchAtLogin = cfg.Startup.LaunchAtLogin,
            CloseToTray = cfg.Tray.EffectiveCloseAction() == TrayCloseActions.MinimizeToTray,
            UpdateMode = cfg.Updates.Mode,
            UpdateChannel = cfg.Updates.Channel ?? "stable",
            UpdateDeferDays = cfg.Updates.DeferDays,
            TerminalFontSize = cfg.Terminal.FontSize,
            ScrollbackLines = cfg.Terminal.ScrollbackLines,
            Shell = cfg.Terminal.Shell ?? _shells.GetDefaultShell().Name,
            AvailableShells = [.. _shells.GetAvailableShells().Select(s => s.Name)],
            RestoreItemsOnStartup = cfg.Terminal.RestoreItemsOnStartup,
            ResumeAgentsOnRestart = cfg.Terminal.ResumeAgentsOnRestart,
            ConfirmMultilinePaste = cfg.Terminal.ConfirmMultilinePaste,
            DefaultAgentId = cfg.Agents.DefaultAgentId,
            DefaultSurface = cfg.Agents.DefaultSurface == AgentSurface.Gui ? "gui" : "terminal",
            DefaultPermission = cfg.Agents.DefaultPermission,
            UseSystemProxy = cfg.Agents.UseSystemProxy,
            CollabEnabled = cfg.Agents.Collab.Enabled,
            AllowRemoteHosts = cfg.Agents.Collab.AllowRemoteHosts,
            CleanupDeleteMerged = cfg.WorkspaceCleanup.DeleteMerged,
            CleanupDeleteUnchanged = cfg.WorkspaceCleanup.DeleteUnchanged,
            CleanupDeleteInactive = cfg.WorkspaceCleanup.DeleteInactive,
            CleanupInactiveDays = cfg.WorkspaceCleanup.InactiveDays,
            CleanupCandidateCount = 0,
            CleanupLastSummary = null,
            Plugins = [],
        };

        foreach (var def in _catalog.Definitions)
        {
            var inst = _scannedAgents.Installations.FirstOrDefault(i => string.Equals(i.AgentId, def.Id, StringComparison.OrdinalIgnoreCase))
                ?? _scanner.Find(def.Id);
            var profile = cfg.Agents.ProfileOf(def.Id);
            snapshot.Agents.Add(new HostAgentSettingMessage
            {
                Id = def.Id,
                Name = def.Name,
                Installed = inst is not null,
                Version = inst?.Version,
                Enabled = profile.Enabled,
                DefaultModel = profile.Model,
                DefaultBackend = profile.DefaultBackend,
                DefaultEffort = profile.Effort,
                Surface = profile.Surface?.ToString().ToLowerInvariant(),
                SupportsAcp = def.SupportsAcp,
            });
        }

        if (_providers is not null)
        {
            foreach (var p in _providers.ListProviders())
            {
                snapshot.Providers.Add(HostProviderSettingsHelper.ToSummary(p, providerSecrets.GetValueOrDefault(p.Id)));
            }
        }

        if (_pluginCatalog is not null)
        {
            foreach (var pkg in _pluginCatalog.Packages)
            {
                var host = _pluginManager?.Find(pkg.Id);
                snapshot.Plugins.Add(new HostPluginSummaryMessage
                {
                    Id = pkg.Id,
                    Name = pkg.Manifest?.Name ?? pkg.Id,
                    Version = pkg.Manifest?.Version ?? "",
                    Source = pkg.Source.ToString().ToLowerInvariant(),
                    Enabled = pkg.Status == PluginStatus.Enabled,
                    State = host?.State.ToString().ToLowerInvariant() ?? pkg.Status.ToString().ToLowerInvariant(),
                    LastError = host?.LastError,
                });
            }
        }

        return snapshot;
    }

    public async Task<string?> UploadAsync(string itemId, string upload, string name, byte[] data, bool last)
    {
        lock (_projectsGate)
        {
            _ = FindItemLocked(itemId);
        }

        if (string.IsNullOrWhiteSpace(upload))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Upload id is required.");
        }

        var safeName = SanitizeUploadFileName(name);
        var key = $"{itemId}:{upload}";
        var state = _sessionUploads.GetOrAdd(key, _ =>
        {
            var uploadDir = Path.Combine(_uploadRoot, itemId, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(uploadDir);
            var path = Path.Combine(uploadDir, safeName);
            return new SessionUpload(uploadDir, path, new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
        });

        try
        {
            if (state.WrittenBytes + data.Length > MaxUploadBytes)
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "Uploaded file exceeds 20 MiB limit.");
            }
            if (data.Length > 0)
            {
                await state.Stream.WriteAsync(data).ConfigureAwait(false);
                state.WrittenBytes += data.Length;
            }
        }
        catch
        {
            if (_sessionUploads.TryRemove(key, out var failed))
            {
                try { await failed.Stream.DisposeAsync().ConfigureAwait(false); } catch { }
                TryDeleteFile(failed.Path);
            }
            throw;
        }

        if (!last)
        {
            return null;
        }

        if (_sessionUploads.TryRemove(key, out var completed))
        {
            await completed.Stream.FlushAsync().ConfigureAwait(false);
            await completed.Stream.DisposeAsync().ConfigureAwait(false);
            return completed.Path;
        }

        return state.Path;
    }

    public async Task AbortUploadAsync(string uploadId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(uploadId)) return;
        var suffix = ":" + uploadId;
        foreach (var key in _sessionUploads.Keys)
        {
            if (key.EndsWith(suffix, StringComparison.Ordinal) && _sessionUploads.TryRemove(key, out var pending))
            {
                try { await pending.Stream.DisposeAsync().ConfigureAwait(false); }
                catch (Exception) { }
                TryDeleteFile(pending.Path);
                try
                {
                    if (Directory.Exists(pending.UploadDir) && !Directory.EnumerateFileSystemEntries(pending.UploadDir).Any())
                    {
                        Directory.Delete(pending.UploadDir, recursive: false);
                    }
                }
                catch (Exception) { }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _conversations.ActivityChanged -= OnConversationActivityChanged;
        _conversations.TitleChanged -= OnConversationTitleChanged;
        _scanner.Changed -= OnScannerChanged;
        _bots?.Changed -= OnBotsChanged;
        _channels?.StatusChanged -= OnChannelStatusChanged;
        _botGroups?.Changed -= OnBotGroupsChanged;
        _subagents?.Changed -= OnSubagentsChanged;

        foreach (var uploadId in _uploads.Keys)
        {
            if (_uploads.TryRemove(uploadId, out var active))
            {
                await active.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    active.Closed = true;
                    if (active.Stream is { } stream)
                    {
                        active.Stream = null;
                        try { await stream.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception) { }
                    }
                    TryDeleteFile(active.TempPath);
                }
                finally
                {
                    active.Gate.Release();
                }
            }
        }

        foreach (var (_, upload) in _sessionUploads)
        {
            try { await upload.Stream.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _sessionUploads.Clear();

        await _conversations.DisposeAsync().ConfigureAwait(false);
        await _sessions.DisposeAsync().ConfigureAwait(false);
        _agentModels.Dispose();
        try { if (Directory.Exists(_uploadRoot)) Directory.Delete(_uploadRoot, recursive: true); } catch { }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private LaunchSpec PlanItemLaunch(Project project, ProjectItem item)
    {
        if (_launchService is not null)
        {
            return _launchService.PlanLaunch(project, item).Spec;
        }

        if (item.Kind == ProjectItemKind.Agent && !string.IsNullOrWhiteSpace(item.AgentId))
        {
            var agent = _catalog.Find(item.AgentId);
            if (agent is not null)
            {
                var installation = _scannedAgents.Installations.FirstOrDefault(i => string.Equals(i.AgentId, agent.Id, StringComparison.OrdinalIgnoreCase))
                    ?? _scanner.Find(agent.Id);
                var agents = _settings.Current.Agents;
                var command = _compiler.Compile(new AgentCompileRequest(
                    Definition: agent,
                    Profile: agents.ProfileOf(agent.Id),
                    Launch: item.Launch,
                    GlobalPermission: agents.DefaultPermission,
                    InstalledPath: installation?.Path));
                return _planner.PlanAgent(command, AgentLaunchPaths.EffectiveWorkingDirectory(project, item), _settings.Current.Terminal.Shell);
            }
        }

        return _planner.PlanShell(AgentLaunchPaths.EffectiveWorkingDirectory(project, item), _settings.Current.Terminal.Shell);
    }

    private (Project Project, ProjectItem Item) FindItemLocked(string itemId)
    {
        if (TryFindItemLocked(itemId, out var project, out var item))
        {
            return (project, item);
        }
        throw new RemoteException(RemoteMethods.NotFound, $"Item not found: {itemId}");
    }

    private bool TryFindItemLocked(string itemId, out Project project, out ProjectItem item)
    {
        foreach (var candidate in ActiveProjectsLocked())
        {
            var found = candidate.Items.FirstOrDefault(i => i.Id == itemId);
            if (found is not null)
            {
                project = candidate;
                item = found;
                return true;
            }
        }
        if (TryFindBotItem(itemId, out project, out item))
        {
            return true;
        }
        project = null!;
        item = null!;
        return false;
    }

    private string EnsureAllowedPath(string path, bool allowReadOnly = false)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Empty path.");
        }

        string full;
        try { full = Path.GetFullPath(ExpandHome(path.Trim())); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, e.Message);
        }

        var realFull = ResolveRealPath(full);
        List<string> projectRoots;
        lock (_projectsGate)
        {
            projectRoots =
            [
                .. ActiveProjectsLocked()
                    .SelectMany(static p => p.Workspaces.Select(static w => w.Path).Prepend(p.Path))
                    .Where(static p => !string.IsNullOrWhiteSpace(p)),
            ];
            AppendBotAllowedRoots(projectRoots);
        }
        var allowed = projectRoots.Any(root => IsUnderDirectory(realFull, ResolveRealPath(root)))
            || (allowReadOnly && _readablePaths.IsReadOnlyAllowed(realFull, ResolveRealPath));
        if (!allowed)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, $"Path is outside all registered projects: {path}");
        }
        return full;
    }

    private static bool IsUnderDirectory(string candidate, string root)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (string.Equals(fullCandidate, fullRoot, comparison)) return true;
        var prefix = fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar;
        return fullCandidate.StartsWith(prefix, comparison);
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

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static bool PathsEqual(string a, string b)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    private async Task SaveProjectsAsync()
    {
        if (_projectService is not null)
        {
            await _projectService.FlushAsync().ConfigureAwait(false);
            return;
        }
        List<Project> snapshot;
        lock (_projectsGate)
        {
            snapshot = [.. _projects];
        }
        var existing = await _projectsStore.LoadAsync().ConfigureAwait(false);
        existing.Projects = snapshot;
        await _projectsStore.SaveAsync(existing).ConfigureAwait(false);
    }

    private ProjectMessage ToProjectMessage(Project project) => new()
    {
        Id = project.Id,
        Name = project.Name,
        Path = project.Path,
        GroupId = project.GroupId,
    };

    private ItemMessage ToItemMessage(Project project, ProjectItem item, bool includeEmptySubagents = false)
    {
        var workspace = item.WorkspaceId is null ? null : project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId);
        var isGui = IsGui(item);
        bool isRunning;
        string activity;
        if (isGui)
        {
            var conv = _conversations.Find(item.Id);
            isRunning = conv?.IsRunning == true;
            activity = conv?.Activity ?? ItemActivities.Idle;
        }
        else
        {
            isRunning = _sessions.Find(item.Id)?.IsRunning == true;
            activity = isRunning ? ItemActivities.Working : ItemActivities.Idle;
        }

        List<ItemSubagentMessage>? subagents = null;
        if (_subagents is not null)
        {
            var runs = _subagents.Of(item.Id);
            if (runs.Count > 0 || includeEmptySubagents)
            {
                subagents = runs.Select(static r => new ItemSubagentMessage
                {
                    Id = r.Id,
                    Type = r.Type,
                    Description = r.Description,
                    Status = r.State switch
                    {
                        SubagentState.Running => "running",
                        SubagentState.Done => "done",
                        SubagentState.Failed => "failed",
                        _ => "interrupted",
                    },
                    StartedAt = r.StartedAt,
                    EndedAt = r.EndedAt,
                    ToolCount = r.ToolCount,
                    LastAction = r.LastAction,
                    IsBackground = r.Background,
                }).ToList();
            }
        }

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
            Surface = isGui ? ItemSurfaces.Gui : ItemSurfaces.Terminal,
            IsRunning = isRunning,
            Activity = activity,
            ParentItemId = item.ParentItemId,
            OriginDevice = item.CollabOriginDevice,
            OriginDeviceId = item.CollabOriginDeviceId,
            OriginSession = item.CollabOriginSession,
            OriginSessionId = item.CollabOriginSessionId,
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
            Subagents = subagents,
        };
    }

    private HeadlessAcpConversation GetOrCreateConversation(string itemId)
    {
        Project project;
        ProjectItem item;
        lock (_projectsGate)
        {
            (project, item) = FindItemLocked(itemId);
            if (!IsGui(item))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "This item is not a GUI conversation.");
            }
        }

        var installation = _scannedAgents.Installations.FirstOrDefault(i =>
            string.Equals(i.AgentId, item.AgentId, StringComparison.OrdinalIgnoreCase));
        var itemUploadDir = Path.Combine(_uploadRoot, item.Id);
        return _conversations.GetOrCreate(
            project,
            item,
            installation,
            path => IsUnderDirectory(path, project.Path) || IsUnderDirectory(path, itemUploadDir));
    }

    private void OnSubagentsChanged(object? sender, string itemId)
    {
        ItemMessage? message = null;
        lock (_projectsGate)
        {
            if (TryFindItemLocked(itemId, out var project, out var item))
            {
                message = ToItemMessage(project, item, includeEmptySubagents: true);
            }
        }
        if (message is not null)
        {
            ItemChanged?.Invoke(message);
        }
    }

    private void OnConversationActivityChanged(string itemId)
    {
        ItemMessage? message = null;
        lock (_projectsGate)
        {
            if (TryFindItemLocked(itemId, out var project, out var item))
            {
                message = ToItemMessage(project, item);
            }
        }
        if (message is not null)
        {
            ItemChanged?.Invoke(message);
        }
    }

    private void OnConversationTitleChanged(string itemId, string title)
    {
        ItemMessage? message = null;
        var isProjectItem = false;
        lock (_projectsGate)
        {
            if (TryFindItemLocked(itemId, out var project, out var item))
            {
                item.Title = title;
                message = ToItemMessage(project, item);
                isProjectItem = ActiveProjectsLocked().Any(p => p.Items.Contains(item));
            }
        }
        if (message is not null)
        {
            ItemChanged?.Invoke(message);
            if (isProjectItem)
            {
                _ = SaveProjectsAsync();
            }
        }
    }

    private void CleanupItemUploads(string itemId)
    {
        var prefix = itemId + ":";
        foreach (var key in _sessionUploads.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal) && _sessionUploads.TryRemove(key, out var pending))
            {
                try { pending.Stream.Dispose(); } catch { }
            }
        }
        var itemDir = Path.Combine(_uploadRoot, itemId);
        try { if (Directory.Exists(itemDir)) Directory.Delete(itemDir, recursive: true); } catch { }
    }

    private static bool IsGui(ProjectItem item) =>
        item.Kind == ProjectItemKind.Agent && item.Surface == AgentSurface.Gui;

    private static string SanitizeUploadFileName(string? name)
    {
        var fileName = Path.GetFileName((name ?? "").Trim());
        if (string.IsNullOrWhiteSpace(fileName)) return "attachment";
        var cleaned = new string(fileName.Select(static c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "attachment" : cleaned;
    }

    private sealed class SessionUpload(string uploadDir, string path, FileStream stream)
    {
        public string UploadDir { get; } = uploadDir;
        public string Path { get; } = path;
        public FileStream Stream { get; } = stream;
        public long WrittenBytes { get; set; }
    }

    private string ResolveDeviceName() =>
        string.IsNullOrWhiteSpace(_settings.Current.Remote.DeviceName)
            ? $"{Environment.MachineName} (cli)"
            : _settings.Current.Remote.DeviceName!.Trim();

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
