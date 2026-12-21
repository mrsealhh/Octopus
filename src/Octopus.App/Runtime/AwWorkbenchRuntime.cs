using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI.UI;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Engine;
using Octopus.Agents.Mcp;
using Octopus.Agents.Providers;
using Octopus.Agents.Sessions;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.AgentGui.Live;
using Octopus.App.Appearance;
using Octopus.App.Bots;
using Octopus.App.Bots.Channels;
using Octopus.App.Bots.Live;
using Octopus.App.Bots.Remote;
using Octopus.App.Collab;
using Octopus.App.Common.Icons;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Explorer;
using Octopus.App.Files;
using Octopus.App.Files.Live;
using Octopus.App.Localization;
using Octopus.App.Onboarding;
using Octopus.App.Platform;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Live;
using Octopus.App.Preview;
using Octopus.App.Remote;
using Octopus.App.RunConfigs;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.App.Sidebar;
using Octopus.App.Terminals;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;
using Octopus.Core.Plugins;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Core.Settings;
using Octopus.Core.Terminals;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Plugins.Customizations;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Security;
using Octopus.Remote.Client;
using Octopus.Remote.Relay;
using Octopus.Runtime.Headless;
using Octopus.Sandbox;
using Octopus.Ssh;
using Octopus.Storage;
using Octopus.Terminal;
using Octopus.Terminal.AwAUI;
using Octopus.Updates;

namespace Octopus.App.Runtime;

/// <summary>
/// Live desktop workbench runtime coordinator for <c>Octopus.App</c>.
/// Connects <see cref="OctopusAwShell"/> to the real DI services (<see cref="IProjectService"/>,
/// <see cref="ISettingsStore"/>, <see cref="IAgentCatalog"/>, <see cref="AgentCustomizationService"/>,
/// <see cref="ITerminalLaunchPlanner"/>, <see cref="ITerminalConnectionFactory"/>, <see cref="IGitService"/>,
/// <see cref="IFileTreeService"/>, <see cref="IFileAccessService"/>, <see cref="IFileSearchService"/>,
/// <see cref="IBotStore"/>, and <see cref="IUpdateService"/>).
/// </summary>
public sealed class AwWorkbenchRuntime : IDisposable
{
    private const int InitialFileTreeDepth = 3;
    private const int MaxFileTreeEntriesPerDirectory = 200;
    private const int MaxSearchMatches = 120;
    private const int MaxQuickJumpIndexedFiles = 1000;
    private const int MaxQuickJumpHistoricalSessions = 25;

    private static readonly HashSet<string> QuickJumpSkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        "dist",
        "out",
    };

    private readonly IProjectService _projects;
    private readonly ISettingsStore _settings;
    private readonly IAgentCatalog _agentCatalog;
    private readonly AgentCustomizationService _customizations;
    private readonly ITerminalLaunchPlanner _terminalPlanner;
    private readonly ITerminalConnectionFactory _terminalConnections;
    private readonly IGitService _git;
    private readonly IFileTreeService _fileTree;
    private readonly IFileAccessService _fileAccess;
    private readonly IFileSearchService _fileSearch;
    private readonly IAppPaths _paths;
    private readonly AwThemeService _themeService;
    private readonly AwPlatformServices _platformServices;
    private readonly IBotStore? _botStore;
    private readonly IUpdateService? _updateService;
    private readonly IAgentScanner? _agentScanner;
    private readonly AwBotRuntimeBridge? _botBridge;
    private readonly AwPluginRuntimeHost? _pluginHost;
    private readonly AwRemoteHostBridge? _remoteHost;
    private readonly AwDevicePairingBridge? _devicePairing;
    private readonly AwLspHostBridge? _lspHost;
    private readonly AwRemoteFileWatchBridge? _fileWatchBridge;
    private readonly AwCollabBridge? _collabBridge;
    private readonly IAwAgentTransportFactory? _agentTransportFactory;
    private readonly IAccountStore? _accountStore;
    private readonly RelayAccess? _relayAccess;
    private readonly ITunnelService? _tunnelService;
    private readonly ISshHostCatalog? _sshHostCatalog;
    private readonly ISecretStore? _secretStore;
    private readonly IItemLaunchService? _itemLaunchService;
    private readonly IItemActivityService? _activityService;
    private readonly TerminalSessionRegistry? _terminalSessionRegistry;
    private readonly ISandboxManager? _sandboxManager;
    private IItemActivityService? _subscribedActivityService;
    private readonly Dictionary<string, AwProjectDockController> _projectDocks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AwBotDockController> _botDocksByBotId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string OriginalText, string ModifiedText, bool CanEdit)> _pendingDiffPayloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AwAcpSessionController> _agentSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AwPluginLiveSurface> _pluginSurfaces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AwPluginPanelHost> _explorerPluginPanels = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string ProjectId, string ItemId)> _runConfigTabs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AwLspAttachmentHandle> _lspAttachments = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IDisposable> _fileWatchHandles = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AwFileTabState> _fileTabStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _previewedBackendsByTab = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _modelDiscoveryVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IReadOnlyList<IndexedQuickJumpFile>> _quickJumpFileIndexCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _quickJumpFileIndexInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IReadOnlyList<AwSessionItemRow>> _quickJumpHistoryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _quickJumpHistoryInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AwTerminalTabState> _terminalStates = [];
    private readonly Lock _projectWatcherGate = new();
    private readonly Lock _remoteBridgesGate = new();
    private readonly Stack<ReplaceUndoEntry> _replaceUndoStack = new();
    private AwRemoteProjectsBridge? _remoteProjectsBridge;
    private AwCloudAutoStartService? _cloudAutoStartService;
    private AwTeamSyncBridge? _teamSyncBridge;
    private FileSystemWatcher? _projectFileWatcher;
    private Timer? _projectWatchDebounceTimer;
    private CancellationTokenSource? _relayKeepFreshCts;
    private string? _watchedProjectRoot;
    private int _watcherRefreshRunning;
    private IEngineCatalog? _engineCatalog;
    private bool _initialized;
    private bool _backgroundCoreServicesStarted;
    private bool _pluginHostStarted;
    private bool _syncingSidebar;
    private bool _syncingRunConfigs;
    private bool _lastSidebarBotMode;
    private bool _signingOut;
    private bool _signedOutOverride;
    private bool _disposed;

    public AwWorkbenchRuntime(
        IProjectService projects,
        ISettingsStore settings,
        IAgentCatalog agentCatalog,
        AgentCustomizationService customizations,
        ITerminalLaunchPlanner terminalPlanner,
        ITerminalConnectionFactory terminalConnections,
        IGitService git,
        IFileTreeService fileTree,
        IFileAccessService fileAccess,
        IFileSearchService fileSearch,
        IAppPaths paths,
        AwThemeService themeService,
        AwPlatformServices platformServices,
        AwSidebarState? sidebarState = null,
        LayoutCustomizerState? layoutState = null,
        QuickJumpPaletteState? quickJumpState = null,
        AwDialogCoordinator? dialogs = null,
        AwExplorerPanelState? explorerState = null,
        AwWarmAgentDocking? warmDocking = null,
        IBotStore? botStore = null,
        IUpdateService? updateService = null,
        IAgentScanner? agentScanner = null,
        AwBotRuntimeBridge? botBridge = null,
        AwPluginRuntimeHost? pluginHost = null,
        AwRemoteHostBridge? remoteHost = null,
        AwDevicePairingBridge? devicePairing = null,
        AwLspHostBridge? lspHost = null,
        AwRemoteFileWatchBridge? fileWatchBridge = null,
        AwCollabBridge? collabBridge = null,
        IAwAgentTransportFactory? agentTransportFactory = null,
        IAccountStore? accountStore = null,
        RelayAccess? relayAccess = null,
        ITunnelService? tunnelService = null,
        ISshHostCatalog? sshHostCatalog = null,
        ISecretStore? secretStore = null,
        IItemLaunchService? itemLaunchService = null,
        IItemActivityService? activityService = null,
        TerminalSessionRegistry? terminalSessionRegistry = null,
        ISandboxManager? sandboxManager = null)
    {
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _agentCatalog = agentCatalog ?? throw new ArgumentNullException(nameof(agentCatalog));
        _customizations = customizations ?? throw new ArgumentNullException(nameof(customizations));
        _terminalPlanner = terminalPlanner ?? throw new ArgumentNullException(nameof(terminalPlanner));
        _terminalConnections = terminalConnections ?? throw new ArgumentNullException(nameof(terminalConnections));
        _git = git ?? throw new ArgumentNullException(nameof(git));
        _fileTree = fileTree ?? throw new ArgumentNullException(nameof(fileTree));
        _fileAccess = fileAccess ?? throw new ArgumentNullException(nameof(fileAccess));
        _fileSearch = fileSearch ?? throw new ArgumentNullException(nameof(fileSearch));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _themeService = themeService ?? throw new ArgumentNullException(nameof(themeService));
        _platformServices = platformServices ?? throw new ArgumentNullException(nameof(platformServices));
        _botStore = botStore ?? botBridge?.BotStore;
        _updateService = updateService;
        _agentScanner = agentScanner;
        _botBridge = botBridge;
        _pluginHost = pluginHost;
        _remoteHost = remoteHost;
        _devicePairing = devicePairing;
        _lspHost = lspHost;
        _fileWatchBridge = fileWatchBridge;
        _collabBridge = collabBridge;
        _agentTransportFactory = agentTransportFactory;
        _accountStore = accountStore;
        _relayAccess = relayAccess;
        _tunnelService = tunnelService;
        _sshHostCatalog = sshHostCatalog;
        _secretStore = secretStore;
        _itemLaunchService = itemLaunchService;
        _activityService = activityService;
        _terminalSessionRegistry = terminalSessionRegistry;
        _sandboxManager = sandboxManager;

        SidebarState = sidebarState ?? new AwSidebarState();
        LayoutState = layoutState ?? new LayoutCustomizerState(_settings);
        QuickJumpState = quickJumpState ?? new QuickJumpPaletteState();
        Dialogs = dialogs ?? new AwDialogCoordinator();
        ExplorerState = explorerState ?? new AwExplorerPanelState();
        WarmDocking = warmDocking ?? new AwWarmAgentDocking(maxWarmHiddenViews: 3);
        TabRegistry = new AwTabContentRegistry(CreateTabContent);
        CloseConfirmation = new AwCloseConfirmation(TabRegistry, Dialogs);
    }

    public IProjectService ProjectService => _projects;

    public ISettingsStore Settings => _settings;

    public IAgentCatalog AgentCatalog => _agentCatalog;

    public IAgentScanner? AgentScanner => _agentScanner;

    public AgentCustomizationService CustomizationService => _customizations;

    public AwThemeService ThemeService => _themeService;

    public AwPlatformServices PlatformServices => _platformServices;

    public AwSidebarState SidebarState { get; }

    public LayoutCustomizerState LayoutState { get; }

    public QuickJumpPaletteState QuickJumpState { get; }

    public AwDialogCoordinator Dialogs { get; }

    public AwExplorerPanelState ExplorerState { get; }

    public AwWarmAgentDocking WarmDocking { get; }

    public IAwTabContentRegistry TabRegistry { get; }

    public AwCloseConfirmation CloseConfirmation { get; }

    public AwBotDockController BotDock => GetOrCreateBotDock(_botBridge?.SelectedBotId ?? Bots.FirstOrDefault()?.Id);

    /// <summary>Returns the isolated dock controller for <paramref name="botId"/>, creating it lazily.</summary>
    public AwBotDockController GetBotDock(string? botId) => GetOrCreateBotDock(botId);

    /// <summary>Disposes and removes the cached dock controller for a deleted Bot.</summary>
    public void ReleaseBotDock(string? botId)
    {
        if (string.IsNullOrWhiteSpace(botId))
        {
            return;
        }

        if (_botDocksByBotId.Remove(botId.Trim(), out var dock))
        {
            dock.Dispose();
        }
    }

    public event EventHandler<string>? SessionDetachRequested;

    public event EventHandler? ExternalImportRequested;

    public IItemActivityService? ActivityService =>
        _activityService ?? AwAppHost.TryGetExisting<IItemActivityService>();

    public TerminalSessionRegistry? TerminalSessionRegistry =>
        _terminalSessionRegistry ?? AwAppHost.TryGetExisting<TerminalSessionRegistry>();

    public IItemLaunchService? ItemLaunchService =>
        _itemLaunchService ?? AwAppHost.TryGetExisting<IItemLaunchService>();

    private ISandboxManager? EffectiveSandboxManager =>
        _sandboxManager ?? AwAppHost.TryGetExisting<ISandboxManager>();

    private IProjectScheduleStore? EffectiveProjectScheduleStore =>
        AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<IProjectScheduleStore>() : null;

    private ISandboxStore? EffectiveSandboxStore =>
        AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<ISandboxStore>() : null;

    private ISecretStore? EffectiveSecretStore =>
        _secretStore ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<ISecretStore>() : null);

    /// <summary>Latest worktree convergence status or error summary for UI/diagnostic display.</summary>
    public string? LastConvergenceStatus { get; private set; }

    /// <summary>URL of the most recently created Pull Request via <c>gh pr create</c>, if any.</summary>
    public string? LastCreatedPullRequestUrl { get; private set; }

    /// <summary>Latest Pull Request creation error, if any.</summary>
    public string? LastPullRequestError { get; private set; }

    /// <summary>Whether the last global replace operation can be undone.</summary>
    public bool CanUndoLastReplace => _replaceUndoStack.Count > 0;

    /// <summary>Latest content search error message, if any.</summary>
    public string? LastSearchError => ExplorerState.SearchError;

    /// <summary>Whether the latest content search was truncated at the result cap.</summary>
    public bool LastSearchTruncated => ExplorerState.IsSearchTruncated;

    public AwBotRuntimeBridge? BotBridge => _botBridge;

    public AwPluginRuntimeHost? PluginHost => _pluginHost;

    public AwRemoteHostBridge? RemoteHost => _remoteHost;

    public AwDevicePairingBridge? DevicePairing => _devicePairing;

    public AwRemoteProjectsBridge? RemoteProjectsBridge => EnsureRemoteProjectsBridge();

    public AwCloudAutoStartService? CloudAutoStartService => EnsureCloudAutoStartService();

    public AwTeamSyncBridge? TeamSyncBridge => EnsureTeamSyncBridge();

    public AwLspHostBridge? LspHost => _lspHost;

    public AwRemoteFileWatchBridge? FileWatchBridge => _fileWatchBridge;

    public AwCollabBridge? CollabBridge => _collabBridge;

    public IAccountStore? AccountStore => _accountStore;

    public IUpdateService? UpdateService => _updateService;

    public RelayAccess? RelayAccess => _relayAccess;

    public ITunnelService? TunnelService => _tunnelService;

    public ISshHostCatalog? SshHostCatalog => _sshHostCatalog;

    public int ActiveAgentSessionCount => _agentSessions.Count;

    public bool IsAccountSignedIn { get; private set; }

    public string AccountDisplayName { get; private set; } = "Octopus";

    public string AccountEmail { get; private set; } = string.Empty;

    public string? AccountAvatarUrl { get; private set; }

    public string AccountRelayState { get; private set; } = "offline";

    public AwProjectDockController? ActiveProjectDock { get; private set; }

    public Project? CurrentProject => _projects.Current;

    public IReadOnlyList<Project> Projects => _projects.Projects;

    public IReadOnlyList<BotDefinition> Bots => _botBridge?.Bots ?? _botStore?.Current.Bots ?? [];

    public bool IsInitialized => _initialized;

    public bool IsPluginHostStarted => _pluginHostStarted;

    /// <summary>Returns the live <see cref="AwAcpSessionController"/> tracked for an open AgentGui tab, if any.</summary>
    public AwAcpSessionController? FindAgentSession(string itemId) =>
        string.IsNullOrWhiteSpace(itemId) ? null : _agentSessions.GetValueOrDefault(itemId);

    /// <summary>Returns the active <see cref="AwLspAttachmentHandle"/> tracked for an open file tab, if any.</summary>
    public AwLspAttachmentHandle? FindLspAttachment(string itemId) =>
        string.IsNullOrWhiteSpace(itemId) ? null : _lspAttachments.GetValueOrDefault(itemId);

    public bool IsSettingsOpen { get; private set; }

    public bool IsPluginMarketplaceMode { get; private set; }

    public string SettingsSection { get; private set; } = "general";

    public bool IsLauncherOpen { get; private set; }

    public bool IsAgentLaunchPanelOpen { get; private set; }

    public bool IsRunConfigsOpen { get; private set; }

    public string LauncherAgentId { get; private set; } = "claude";

    public bool IsOnboardingOpen { get; private set; }

    public bool IsAccountMenuOpen { get; private set; }

    public bool IsQrPairingOpen { get; private set; }

    public bool IsUpdateCardOpen { get; private set; }

    public bool IsUpdateNotesOpen { get; private set; }

    public string UpdateVersion { get; private set; } = string.Empty;

    public string UpdateCardState { get; private set; } = "available";

    public string UpdateReleaseNotes { get; private set; } = string.Empty;

    /// <summary>Raised whenever shell-visible runtime state changes (active project, overlays, explorer, theme, language).</summary>
    public event EventHandler? StateChanged;

    /// <summary>
    /// Loads persisted projects, bots, settings, language, and Wave 4 live bridges (<see cref="PluginHost"/>,
    /// <see cref="BotBridge"/>, <see cref="RemoteHost"/>, <see cref="DevicePairing"/>, <see cref="LspHost"/>,
    /// <see cref="FileWatchBridge"/>, <see cref="CollabBridge"/>), subscribes to runtime events, and synchronizes
    /// the sidebar, active workspace dock, Explorer, and Quick Jump palette.
    /// Startup always defaults to Project mode (<see cref="AwSidebarState.IsBotMode"/> = <see langword="false"/>).
    /// </summary>
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_initialized)
        {
            return;
        }

        _initialized = true;

        if (!string.IsNullOrWhiteSpace(_settings.Current.Appearance.Language))
        {
            AppLangResources.TrySetLanguage(_settings.Current.Appearance.Language);
        }

        _themeService.ApplyCurrent();

        await _projects.LoadAsync().ConfigureAwait(false);
        _accountStore?.Load();
        await LoadAgentScannerCacheSafelyAsync(cancellationToken).ConfigureAwait(false);
        await LoadRelayAccountSafelyAsync(cancellationToken).ConfigureAwait(false);
        _tunnelService?.Initialize();

        if (_botBridge is not null)
        {
            _botBridge.Load();
            if (_botBridge.IsBotMode)
            {
                _botBridge.SetBotMode(false);
            }
        }
        else
        {
            _botStore?.Load();
        }

        // Startup ALWAYS defaults to Project mode so an empty workspace never lands in Bot mode.
        SidebarState.IsBotMode = false;
        _lastSidebarBotMode = false;
        SidebarState.IsPluginMarketplacePinned = _settings.Current.Sidebar.IsPluginMarketplacePinned;
        SidebarState.BotCount = Bots.Count;

        SubscribeEvents();

        await StartPluginHostSafelyAsync(cancellationToken).ConfigureAwait(false);
        SyncExplorerPluginPanels();
        if (_platformServices.Platform is null)
        {
            await EnsureRemoteIdentitySafelyAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Avoid deadlocking synchronous UI-thread startup callers (e.g. OctopusAwApplication.Initialize)
            // because AwRemoteHostBridge.EnsureIdentityAsync marshals snapshot updates back onto the UI dispatcher.
            _ = Task.Run(() => EnsureRemoteIdentitySafelyAsync(CancellationToken.None), CancellationToken.None);
        }

        SyncFromProjectService();
        SyncAccountState();
        SyncUpdateSnapshot();

        if (_projects.Current is { } current)
        {
            await RefreshExplorerAsync(current.Path, cancellationToken).ConfigureAwait(false);
            await NotifyPluginProjectOpenedSafelyAsync(current.Path, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RefreshExplorerCollab();
            RefreshExplorerSchedules();
        }

        SidebarState.IsBotMode = false;
        _lastSidebarBotMode = false;
        SidebarState.BotCount = Bots.Count;
        StartBackgroundCoreServicesIfLive();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    /// <summary>Adds a local project to <see cref="IProjectService"/>, persists it, and activates its dock &amp; explorer.</summary>
    public async Task<Project> AddProjectAsync(
        string path,
        string? name = null,
        bool activate = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var project = _projects.AddProject(path, name, sshHost: null, activate: activate);
        SyncFromProjectService();
        await _projects.FlushAsync().ConfigureAwait(false);

        if (activate)
        {
            await RefreshExplorerAsync(project.Path, cancellationToken).ConfigureAwait(false);
            await NotifyPluginProjectOpenedSafelyAsync(project.Path, cancellationToken).ConfigureAwait(false);
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
        return project;
    }

    /// <summary>Switches the active project and refreshes the Explorer tree and Git repository status.</summary>
    public async Task SelectProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        var previousProjectId = _projects.Current?.Id;
        var previousDock = ActiveProjectDock;
        _projects.SetCurrent(projectId);
        if (!string.Equals(previousProjectId, projectId, StringComparison.Ordinal))
        {
            previousDock?.SetProjectVisible(false);
            TrimHiddenWarmViews();
        }

        SyncFromProjectService();

        if (_projects.Current is { } current)
        {
            await RefreshExplorerAsync(current.Path, cancellationToken).ConfigureAwait(false);
            await NotifyPluginProjectOpenedSafelyAsync(current.Path, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            RefreshExplorerCollab();
            RefreshExplorerSchedules();
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    /// <summary>Removes a project from <see cref="IProjectService"/> and releases its dock controller.</summary>
    public async Task RemoveProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(projectId))
        {
            return;
        }

        var removedProject = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (_projectDocks.Remove(projectId, out var dock))
        {
            if (ReferenceEquals(ActiveProjectDock, dock))
            {
                ActiveProjectDock = null;
            }

            dock.Dispose();
        }

        if (removedProject is not null && !string.IsNullOrWhiteSpace(removedProject.Path) && _lspHost is not null)
        {
            await _lspHost.StopWorkspaceAsync(removedProject.Path, cancellationToken).ConfigureAwait(false);
        }

        _projects.RemoveProject(projectId);
        SyncFromProjectService();
        await _projects.FlushAsync().ConfigureAwait(false);

        if (_projects.Current is { } current)
        {
            await RefreshExplorerAsync(current.Path, cancellationToken).ConfigureAwait(false);
            await NotifyPluginProjectOpenedSafelyAsync(current.Path, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            ClearExplorer();
            RefreshExplorerCollab();
            RefreshExplorerSchedules();
            await NotifyPluginProjectOpenedSafelyAsync(null, cancellationToken).ConfigureAwait(false);
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    /// <summary>
    /// Creates a real Git branch worktree for <paramref name="projectId"/> using <see cref="IGitService"/>,
    /// persists the <see cref="ProjectWorkspace"/>, and refreshes the sidebar tree.
    /// </summary>
    public async Task<ProjectWorkspace?> CreateWorktreeAsync(
        string projectId,
        string branchName,
        string? baseBranch = null,
        bool useExistingBranch = false,
        string? worktreesRoot = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);

        var project = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal));
        if (project is null || string.IsNullOrWhiteSpace(project.Path))
        {
            return null;
        }

        var repoRoot = await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoRoot))
        {
            return null;
        }

        var baseRoot = string.IsNullOrWhiteSpace(worktreesRoot)
            ? Path.Combine(_paths.DataDirectory, "workspaces")
            : worktreesRoot;
        var targetPath = WorkspacePaths.BuildWorkspacePath(
            project.Name,
            project.Path,
            branchName,
            rootDirectory: baseRoot);
        var parentDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var result = await _git.AddWorktreeAsync(
            repoRoot,
            targetPath,
            branchName,
            baseRef: string.IsNullOrWhiteSpace(baseBranch) ? null : baseBranch,
            createBranch: !useExistingBranch,
            isRemote: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!result.Succeeded)
        {
            return null;
        }

        var headHash = await _git.GetHeadHashAsync(targetPath, cancellationToken).ConfigureAwait(false);
        var workspace = _projects.AddWorkspace(project, new ProjectWorkspace
        {
            Name = branchName,
            Branch = branchName,
            BaseRef = baseBranch,
            Path = targetPath,
            InitialHead = headHash,
        });

        SyncFromProjectService();
        await _projects.FlushAsync().ConfigureAwait(false);
        RefreshQuickJumpSources();
        NotifyStateChanged();
        return workspace;
    }

    /// <summary>Opens a new real MiniPty-backed terminal tab running a <see cref="ProjectRunConfiguration"/>.</summary>
    public DockPane? OpenRunConfigurationTab(
        ProjectRunConfiguration config,
        string? workingDirectory = null,
        string? workspaceId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(config);

        var project = _projects.Current;
        if (project is null || string.IsNullOrWhiteSpace(config.Command))
        {
            return null;
        }

        var resolvedEnv = BuildRunConfigurationEnvironment(project, config, preResolvedSecrets: null);
        return OpenRunConfigurationTabCore(project, config, workingDirectory, workspaceId, resolvedEnv);
    }

    /// <summary>
    /// Asynchronously resolves keychain-backed secret environment variables for <paramref name="config"/>
    /// and opens a new MiniPty-backed terminal tab running it.
    /// </summary>
    public async Task<DockPane?> OpenRunConfigurationTabAsync(
        ProjectRunConfiguration config,
        string? workingDirectory = null,
        string? workspaceId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(config);

        var project = _projects.Current;
        if (project is null || string.IsNullOrWhiteSpace(config.Command))
        {
            return null;
        }

        var preResolvedSecrets = await ResolveRunConfigurationSecretsAsync(project, config, cancellationToken).ConfigureAwait(false);
        if (_disposed)
        {
            return null;
        }

        var resolvedEnv = BuildRunConfigurationEnvironment(project, config, preResolvedSecrets);
        if (_platformServices.Dispatcher.CheckAccess())
        {
            return OpenRunConfigurationTabCore(project, config, workingDirectory, workspaceId, resolvedEnv);
        }

        DockPane? opened = null;
        await _platformServices.Dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                opened = OpenRunConfigurationTabCore(project, config, workingDirectory, workspaceId, resolvedEnv);
            }
        }, cancellationToken).ConfigureAwait(false);
        return opened;
    }

    private DockPane? OpenRunConfigurationTabCore(
        Project project,
        ProjectRunConfiguration config,
        string? workingDirectory,
        string? workspaceId,
        Dictionary<string, string>? resolvedEnv)
    {
        if (_runConfigTabs.TryRemove(config.Id, out var existing))
        {
            if (_projectDocks.TryGetValue(existing.ProjectId, out var existingDock))
            {
                _ = existingDock.CloseTabAsync(existing.ItemId, force: true);
            }

            _projects.RemoveItem(existing.ItemId);
        }

        var resolvedWorkspaceId = !string.IsNullOrWhiteSpace(workspaceId)
            ? workspaceId
            : ResolveRunConfigWorkspaceId();
        var effectiveCwd = !string.IsNullOrWhiteSpace(workingDirectory)
            ? workingDirectory
            : ExplorerState.RunConfigs.ResolveWorkingDirectory(config.WorkingDirectory);
        if (string.IsNullOrWhiteSpace(effectiveCwd))
        {
            effectiveCwd = ResolveWorkingDirectory(project, resolvedWorkspaceId, explicitWorkingDirectory: null);
        }

        var item = new ProjectItem
        {
            Id = "run-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Terminal,
            Title = string.IsNullOrWhiteSpace(config.Name) ? config.Command : config.Name,
            WorkingDirectory = effectiveCwd,
            WorkspaceId = resolvedWorkspaceId,
            RunConfigurationId = config.Id,
            RunCommand = config.Command,
            RunEnvironment = resolvedEnv,
        };

        _runConfigTabs[config.Id] = (project.Id, item.Id);
        return OpenProjectItem(project, item);
    }

    private Dictionary<string, string>? BuildRunConfigurationEnvironment(
        Project project,
        ProjectRunConfiguration config,
        Dictionary<string, string>? preResolvedSecrets)
    {
        Dictionary<string, string>? resolvedEnv = null;
        if (config.Env is { Count: > 0 })
        {
            resolvedEnv = new Dictionary<string, string>(config.Env, StringComparer.Ordinal);
        }

        if (preResolvedSecrets is { Count: > 0 })
        {
            resolvedEnv ??= new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in preResolvedSecrets)
            {
                if (!string.IsNullOrEmpty(value))
                {
                    resolvedEnv[key] = value;
                }
            }

            return resolvedEnv;
        }

        var secretStore = EffectiveSecretStore;
        if (secretStore is { IsAvailable: true } && config.SecretEnvKeys is { Count: > 0 })
        {
            foreach (var rawKey in config.SecretEnvKeys)
            {
                if (string.IsNullOrWhiteSpace(rawKey))
                {
                    continue;
                }

                var key = rawKey.Trim();
                var secretName = RunConfigSecrets.SecretName(project.Id, config.Id, key);
                var value = TryGetSecretSynchronously(secretStore, RunConfigSecrets.SecretServiceName, secretName);
                if (!string.IsNullOrEmpty(value))
                {
                    resolvedEnv ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    resolvedEnv[key] = value;
                }
            }
        }

        return resolvedEnv;
    }

    private async Task<Dictionary<string, string>?> ResolveRunConfigurationSecretsAsync(
        Project project,
        ProjectRunConfiguration config,
        CancellationToken cancellationToken)
    {
        var secretStore = EffectiveSecretStore;
        if (secretStore is not { IsAvailable: true } || config.SecretEnvKeys is not { Count: > 0 })
        {
            return null;
        }

        Dictionary<string, string>? resolved = null;
        foreach (var rawKey in config.SecretEnvKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                continue;
            }

            var key = rawKey.Trim();
            var secretName = RunConfigSecrets.SecretName(project.Id, config.Id, key);
            try
            {
                var value = await secretStore.GetAsync(RunConfigSecrets.SecretServiceName, secretName, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(value))
                {
                    resolved ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    resolved[key] = value;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e) when (e is IOException
                or UnauthorizedAccessException
                or InvalidOperationException
                or NotSupportedException
                or ObjectDisposedException)
            {
            }
        }

        return resolved;
    }

    private static string? TryGetSecretSynchronously(ISecretStore secretStore, string service, string name)
    {
        try
        {
            var task = secretStore.GetAsync(service, name);
            if (task.IsCompletedSuccessfully)
            {
                return task.GetAwaiter().GetResult();
            }

            return Task.Run(async () => await task.ConfigureAwait(false))
                .WaitAsync(TimeSpan.FromSeconds(5))
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception e) when (e is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or NotSupportedException
            or TimeoutException
            or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>Starts or stops an SSH tunnel row in <see cref="ExplorerState"/> via <see cref="ITunnelService"/>.</summary>
    public void ToggleTunnel(AwTunnelRow row)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);

        var project = _projects.Current;
        if (_tunnelService is not null && project is { SshHost.Length: > 0 })
        {
            var run = _tunnelService.RunOf(row.Spec.Id);
            if (run.Status.IsActive || row.IsRunning)
            {
                _tunnelService.Stop(row.Spec.Id);
                row.IsRunning = false;
                row.StatusText = "Stopped";
            }
            else
            {
                _tunnelService.Start(project, row.Spec);
                var updated = _tunnelService.RunOf(row.Spec.Id).Status;
                row.IsRunning = updated.IsActive;
                row.StatusText = FormatTunnelStatus(updated);
            }
        }
        else
        {
            row.IsRunning = !row.IsRunning;
            row.StatusText = row.IsRunning ? "Connected" : "Stopped";
        }

        NotifyStateChanged();
    }

    /// <summary>Opens a live <see cref="AwWebPreviewTabView"/> tab targeting a forwarded tunnel URL.</summary>
    public DockPane? OpenTunnelPreview(string url)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        return OpenWebPreviewTab(url: trimmed, title: trimmed);
    }

    /// <summary>Opens the Tunnel form dialog, persists the new <see cref="TunnelSpec"/> on the active project, and starts it if AutoStart is enabled.</summary>
    public async Task<TunnelSpec?> AddTunnelAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var result = await Dialogs.ShowTunnelFormAsync(
            new AwTunnelFormRequest(
                IsEdit: false,
                HostAlias: project.SshHost),
            cancellationToken).ConfigureAwait(false);
        if (result is null || _disposed)
        {
            return null;
        }

        var spec = new TunnelSpec
        {
            Name = string.IsNullOrWhiteSpace(result.Name) ? null : result.Name.Trim(),
            Kind = TunnelKind.Local,
            BindAddress = "127.0.0.1",
            ListenPort = result.LocalPort,
            TargetHost = string.IsNullOrWhiteSpace(result.RemoteHost) ? "127.0.0.1" : result.RemoteHost.Trim(),
            TargetPort = result.RemotePort,
            AutoStart = result.AutoStart,
        };

        _projects.AddTunnel(project, spec);
        await _projects.FlushAsync().ConfigureAwait(false);

        if (spec.AutoStart && _tunnelService is not null && !string.IsNullOrWhiteSpace(project.SshHost))
        {
            _tunnelService.Start(project, spec);
        }

        RunOnUi(() =>
        {
            SyncTunnelsForCurrentProject();
            NotifyStateChanged();
        });
        return spec;
    }

    /// <summary>Opens the Tunnel form dialog to edit <paramref name="row"/>, persists changes, and restarts if it was active.</summary>
    public async Task<TunnelSpec?> EditTunnelAsync(AwTunnelRow row, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);

        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var wasRunning = _tunnelService is not null && !string.IsNullOrWhiteSpace(project.SshHost)
            ? _tunnelService.RunOf(row.Spec.Id).Status.IsActive
            : row.IsRunning;

        var result = await Dialogs.ShowTunnelFormAsync(
            new AwTunnelFormRequest(
                IsEdit: true,
                HostAlias: project.SshHost,
                InitialName: row.Spec.Name ?? string.Empty,
                InitialLocalPort: row.Spec.ListenPort > 0 ? row.Spec.ListenPort : null,
                InitialRemoteHost: string.IsNullOrWhiteSpace(row.Spec.TargetHost) ? "127.0.0.1" : row.Spec.TargetHost,
                InitialRemotePort: row.Spec.TargetPort > 0 ? row.Spec.TargetPort : null,
                InitialAutoStart: row.Spec.AutoStart),
            cancellationToken).ConfigureAwait(false);
        if (result is null || _disposed)
        {
            return null;
        }

        var updated = row.Spec.Clone();
        updated.Name = string.IsNullOrWhiteSpace(result.Name) ? null : result.Name.Trim();
        updated.ListenPort = result.LocalPort;
        updated.TargetHost = string.IsNullOrWhiteSpace(result.RemoteHost) ? "127.0.0.1" : result.RemoteHost.Trim();
        updated.TargetPort = result.RemotePort;
        updated.AutoStart = result.AutoStart;

        _projects.UpdateTunnel(project, updated);
        await _projects.FlushAsync().ConfigureAwait(false);

        if (wasRunning && _tunnelService is not null && !string.IsNullOrWhiteSpace(project.SshHost))
        {
            _tunnelService.Start(project, updated);
        }

        RunOnUi(() =>
        {
            SyncTunnelsForCurrentProject();
            NotifyStateChanged();
        });
        return updated;
    }

    /// <summary>Confirms and deletes <paramref name="row"/> from the active project, stopping any running tunnel process first.</summary>
    public async Task<bool> DeleteTunnelAsync(AwTunnelRow row, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);

        var project = _projects.Current;
        if (project is null)
        {
            return false;
        }

        var label = !string.IsNullOrWhiteSpace(row.Spec.Name) ? row.Spec.Name : row.MappingLabel;
        var confirmed = await Dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.TunnelsDeleteTitle, label),
            AppLangResources.Get(AppLangResourceKind.TunnelsDeleteDescription),
            AppLangResources.Get(AppLangResourceKind.TunnelsDelete),
            isDanger: true,
            ct: cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return false;
        }

        _tunnelService?.Stop(row.Spec.Id);
        _projects.RemoveTunnel(project, row.Spec.Id);
        await _projects.FlushAsync().ConfigureAwait(false);

        RunOnUi(() =>
        {
            SyncTunnelsForCurrentProject();
            NotifyStateChanged();
        });
        return true;
    }

    /// <summary>Starts all configured SSH tunnels for the current project via <see cref="ITunnelService"/>.</summary>
    public void StartAllTunnels()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return;
        }

        if (_tunnelService is not null && !string.IsNullOrWhiteSpace(project.SshHost))
        {
            foreach (var spec in project.Tunnels)
            {
                if (!_tunnelService.RunOf(spec.Id).Status.IsActive)
                {
                    _tunnelService.Start(project, spec);
                }
            }

            SyncTunnelsForCurrentProject();
        }
        else
        {
            foreach (var row in ExplorerState.Tunnels)
            {
                row.IsRunning = true;
                row.StatusText = "Connected";
            }
        }

        NotifyStateChanged();
    }

    /// <summary>Stops all running SSH tunnels for the current project via <see cref="ITunnelService"/>.</summary>
    public void StopAllTunnels()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return;
        }

        if (_tunnelService is not null && !string.IsNullOrWhiteSpace(project.SshHost))
        {
            foreach (var spec in project.Tunnels)
            {
                _tunnelService.Stop(spec.Id);
            }

            SyncTunnelsForCurrentProject();
        }
        else
        {
            foreach (var row in ExplorerState.Tunnels)
            {
                row.IsRunning = false;
                row.StatusText = "Stopped";
            }
        }

        NotifyStateChanged();
    }

    /// <summary>
    /// Renders (or retrieves the cached live) <see cref="AwPluginPanelHost"/> for a plugin-contributed
    /// Explorer right-side panel backed by <see cref="PluginHost"/>.
    /// </summary>
    public Node? RenderExplorerPluginPanel(string panelId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(panelId) || _pluginHost is null)
        {
            return null;
        }

        var descriptor = _pluginHost.Panels.Find(panelId);
        if (descriptor is null)
        {
            return null;
        }

        if (_explorerPluginPanels.TryGetValue(panelId, out var existing))
        {
            existing.Title = descriptor.DisplayTitle;
            return existing;
        }

        var panelHost = new AwPluginPanelHost
        {
            PanelId = panelId,
            Title = descriptor.DisplayTitle,
            IsLoading = true,
        };

        if (!_explorerPluginPanels.TryAdd(panelId, panelHost))
        {
            return _explorerPluginPanels.TryGetValue(panelId, out var concurrent) ? concurrent : panelHost;
        }

        var surfaceKey = "explorer-panel:" + panelId;
        _ = LoadPluginPanelSurfaceAsync(
            surfaceKey,
            panelId,
            isView: false,
            panelHost,
            () => _disposed || !_explorerPluginPanels.ContainsKey(panelId),
            _ => { });

        return panelHost;
    }

    /// <summary>
    /// Initiates sign-in for the Octopus relay account (signing in directly with an access key when provided,
    /// or opening the Account &amp; Devices settings section for interactive browser/device login).
    /// </summary>
    public async Task<bool> SignInAsync(string? accessKey = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!string.IsNullOrWhiteSpace(accessKey) && _relayAccess is not null)
        {
            var deviceName = _remoteHost?.DeviceName
                ?? (!string.IsNullOrWhiteSpace(_settings.Current.Remote.DeviceName)
                    ? _settings.Current.Remote.DeviceName!
                    : Environment.MachineName);
            await _relayAccess.SignInWithKeyAsync(accessKey.Trim(), deviceName, cancellationToken).ConfigureAwait(false);
            _signedOutOverride = false;
            SyncAccountState();
            NotifyStateChanged();
            return IsAccountSignedIn;
        }

        OpenSettings("account-devices");
        return IsAccountSignedIn;
    }

    /// <summary>Signs out the current account immediately and clears cached account state.</summary>
    public void SignOut()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ApplyLocalSignOut();
        if (_relayAccess?.Account is not null)
        {
            _ = SignOutRelaySafelyAsync();
        }
    }

    /// <summary>Asynchronously signs out of the relay account and clears cached account state.</summary>
    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        ApplyLocalSignOut();
        await SignOutRelaySafelyAsync().ConfigureAwait(false);
        SyncAccountState();
        NotifyStateChanged();
    }

    /// <summary>Opens a new real MiniPty-backed terminal tab in the active project dock.</summary>
    public DockPane? OpenTerminalTab(string? workingDirectory = null, string? workspaceId = null, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var effectiveCwd = ResolveWorkingDirectory(project, workspaceId, workingDirectory);
        var item = new ProjectItem
        {
            Id = "term-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Terminal,
            Title = string.IsNullOrWhiteSpace(title) ? AppLangResources.Get(AppLangResourceKind.Terminals) : title,
            WorkingDirectory = effectiveCwd,
            WorkspaceId = workspaceId,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>Opens a new AgentGui tab wired to <see cref="IAgentCatalog"/> and <see cref="AgentCustomizationService"/>.</summary>
    public DockPane? OpenAgentTab(
        string agentId = "claude",
        string? workingDirectory = null,
        string? workspaceId = null,
        string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var resolvedId = string.IsNullOrWhiteSpace(agentId) ? "claude" : agentId;
        var def = _agentCatalog.Find(resolvedId);
        var effectiveTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : (def?.Name ?? resolvedId);
        var effectiveCwd = ResolveWorkingDirectory(project, workspaceId, workingDirectory);

        var item = new ProjectItem
        {
            Id = "agent-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Agent,
            Title = effectiveTitle,
            AgentId = def?.Id ?? resolvedId,
            Surface = AgentSurface.Gui,
            WorkingDirectory = effectiveCwd,
            WorkspaceId = workspaceId,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>Opens a real local file tab (CodeEditor, Markdown, Image, SVG, or Media) reading content from disk.</summary>
    public DockPane? OpenFileTab(string filePath, int? line = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var fullPath = Path.GetFullPath(filePath);
        var existing = project.Items.FirstOrDefault(i =>
            i.Kind == ProjectItemKind.File
            && !string.Equals(i.ViewId, "diff", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(i.FilePath)
            && string.Equals(Path.GetFullPath(i.FilePath), fullPath, StringComparison.OrdinalIgnoreCase));

        DockPane? pane;
        if (existing is not null)
        {
            pane = OpenProjectItem(project, existing);
        }
        else
        {
            var item = new ProjectItem
            {
                Id = "file-" + Guid.NewGuid().ToString("N")[..8],
                Kind = ProjectItemKind.File,
                Title = Path.GetFileName(fullPath),
                FilePath = fullPath,
                WorkingDirectory = project.Path,
            };
            pane = OpenProjectItem(project, item);
        }

        if (line is { } targetLine && pane?.Content is AwFileTabView fileView)
        {
            fileView.State.RequestGoToLine(targetLine);
        }

        return pane;
    }

    /// <summary>Opens a real Git diff tab backed by <see cref="IGitService.GetFileDiffPairAsync"/>.</summary>
    public async Task<DockPane?> OpenGitDiffTabAsync(
        string repositoryRoot,
        GitChange change,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(change);

        var pair = await _git.GetFileDiffPairAsync(
            repositoryRoot,
            change.Path,
            change.IsStaged,
            change.OriginalPath,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string original;
        string modified;
        var canEdit = !change.IsStaged;
        if (pair is not null)
        {
            original = pair.OriginalText;
            modified = pair.ModifiedText;
            canEdit = pair.CanEditModified;
        }
        else
        {
            var baseObj = await _git.ReadObjectTextAsync(repositoryRoot, "HEAD", change.OriginalPath ?? change.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
            original = baseObj.Status == GitObjectReadStatus.Found ? baseObj.Text ?? string.Empty : string.Empty;
            modified = File.Exists(change.FullPath)
                ? SafeReadText(change.FullPath)
                : string.Empty;
        }

        return OpenDiffTab(change.FullPath, original, modified, canEdit);
    }

    /// <summary>Opens an interactive <see cref="AwDiffTabView"/> for explicit original/modified texts.</summary>
    public DockPane? OpenDiffTab(string filePath, string originalText, string modifiedText, bool canEditModified = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var fullPath = Path.GetFullPath(filePath);
        var id = "diff-" + Guid.NewGuid().ToString("N")[..8];
        _pendingDiffPayloads[id] = (originalText ?? string.Empty, modifiedText ?? string.Empty, canEditModified);

        var item = new ProjectItem
        {
            Id = id,
            Kind = ProjectItemKind.File,
            Title = $"{Path.GetFileName(fullPath)} (Diff)",
            FilePath = fullPath,
            ViewId = "diff",
            WorkingDirectory = project.Path,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>Opens an <see cref="AwWebPreviewTabView"/> with <c>AutoFreezeOnOverlay = true</c>.</summary>
    public DockPane? OpenWebPreviewTab(string? url = null, string? localFilePath = null, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var effectiveTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : !string.IsNullOrWhiteSpace(localFilePath)
                ? Path.GetFileName(localFilePath)
                : (!string.IsNullOrWhiteSpace(url) ? url : AppLangResources.Get(AppLangResourceKind.WebPreviewEmptyTitle));

        var item = new ProjectItem
        {
            Id = "preview-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.WebPreview,
            Title = effectiveTitle,
            PreviewUrl = url,
            PreviewFilePath = localFilePath,
            WorkingDirectory = project.Path,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>Opens a plugin-contributed view or panel tab backed by <see cref="AwPluginRuntimeHost"/>.</summary>
    public DockPane? OpenPluginViewTab(string viewId, string? title = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewId);
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        var resolvedTitle = !string.IsNullOrWhiteSpace(title)
            ? title
            : _pluginHost?.Views.Find(viewId)?.DisplayTitle
                ?? _pluginHost?.Panels.Find(viewId)?.DisplayTitle
                ?? viewId;

        var item = new ProjectItem
        {
            Id = "plugin-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Plugin,
            Title = resolvedTitle,
            ViewId = viewId,
            WorkingDirectory = project.Path,
        };

        return OpenProjectItem(project, item);
    }

    /// <summary>
    /// Sends a user prompt to the live <see cref="AwAcpSessionController"/> for <paramref name="itemId"/>,
    /// lazily starting the ACP/CLI transport if needed and degrading gracefully with an actionable install-hint
    /// error turn if the agent binary is unavailable.
    /// </summary>
    public async Task<bool> SendAgentPromptAsync(
        string itemId,
        AwComposerSendPayload payload,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentNullException.ThrowIfNull(payload);

        if (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0)
        {
            return false;
        }

        if (!_agentSessions.TryGetValue(itemId, out var controller))
        {
            return false;
        }

        return await SendAgentPromptCoreAsync(controller, payload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reconnects the ACP session for <paramref name="itemId"/> to refresh live models and config options.</summary>
    public async Task<bool> RefreshAgentModelsAsync(string itemId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(itemId) || !_agentSessions.TryGetValue(itemId, out var controller))
        {
            return false;
        }

        try
        {
            await controller.RefreshModelsAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Switches the active ACP agent in place on an open agent tab (<paramref name="itemId"/>), updating the
    /// persisted <see cref="ProjectItem.AgentId"/>, account badge/env, composer models, sidebar icon, and live
    /// ACP session transport (optionally applying <paramref name="modelId"/>).
    /// </summary>
    public async Task SwitchAgentOnTabAsync(
        string itemId,
        string agentId,
        string? modelId = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(itemId)
            || string.IsNullOrWhiteSpace(agentId)
            || !_agentSessions.TryGetValue(itemId, out var controller))
        {
            return;
        }

        await SwitchAgentCoreAsync(controller, itemId, agentId, modelId, throwOnConnectError: false, ct).ConfigureAwait(false);
    }

    /// <summary>Lists past sessions (live ACP + local transcripts) available for the open agent tab <paramref name="itemId"/>.</summary>
    public async Task<IReadOnlyList<AcpSessionInfo>> ListAgentHistorySessionsAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(itemId) || !_agentSessions.TryGetValue(itemId, out var controller))
        {
            return [];
        }

        var sessionService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentSessionService>() : null;
        return await controller.ListHistorySessionsAsync(sessionService, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads a saved conversation <paramref name="sessionId"/> into the open agent tab <paramref name="itemId"/>.</summary>
    public async Task<bool> LoadAgentHistorySessionAsync(
        string itemId,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(itemId)
            || string.IsNullOrWhiteSpace(sessionId)
            || !_agentSessions.TryGetValue(itemId, out var controller))
        {
            return false;
        }

        var sessionService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentSessionService>() : null;
        var loaded = await controller.LoadHistorySessionAsync(sessionId, sessionService, cancellationToken).ConfigureAwait(false);
        if (loaded)
        {
            _projects.SetItemSessionId(itemId, controller.SessionId ?? sessionId, isAcp: true);
        }

        return loaded;
    }

    /// <summary>
    /// Refreshes <see cref="ExplorerState"/> from the real local file system (<see cref="IFileTreeService"/>)
    /// and discovers all Git repositories (<see cref="IGitService"/>) under <paramref name="rootPath"/>.
    /// </summary>
    public async Task RefreshExplorerAsync(string? rootPath = null, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(rootPath)
            && _projects.Current is { RemoteHost.Length: > 0 } remoteProject
            && EnsureRemoteProjectsBridge() is { } remoteBridge)
        {
            await remoteBridge.RefreshRemoteExplorerAsync(remoteProject.RemoteHost, remoteProject.Path, cancellationToken).ConfigureAwait(false);
            RefreshQuickJumpSources();
            NotifyStateChanged();
            return;
        }

        var effectiveRoot = string.IsNullOrWhiteSpace(rootPath) ? _projects.Current?.Path : rootPath;
        if (string.IsNullOrWhiteSpace(effectiveRoot) || !Directory.Exists(effectiveRoot))
        {
            ClearExplorer();
            return;
        }

        var fullRoot = Path.GetFullPath(effectiveRoot);
        _quickJumpFileIndexCache.TryRemove(fullRoot, out _);
        ExplorerState.ProjectPath = fullRoot;
        ExplorerState.ProjectName = _projects.Current?.Name ?? Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        ExplorerState.IsLoadingFiles = true;
        ExplorerState.IsLoadingGit = true;
        NotifyStateChanged();

        try
        {
            // 1. Discover Git repositories (root repo + immediate nested child repos for multi-repo support #362).
            var repoRoots = await DiscoverGitRepositoryRootsAsync(fullRoot, cancellationToken).ConfigureAwait(false);
            var statusByFullPath = new Dictionary<string, string>(
                OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            var groups = new List<AwGitRepositoryGroup>(repoRoots.Count);

            foreach (var repoRoot in repoRoots)
            {
                var status = await _git.GetStatusAsync(repoRoot, cancellationToken).ConfigureAwait(false);
                var commits = await _git.GetLogAsync(repoRoot, count: 10, cancellationToken).ConfigureAwait(false);
                var stashCount = await _git.GetStashCountAsync(repoRoot, cancellationToken).ConfigureAwait(false);
                var conflictedPaths = status?.Changes
                    .Where(static c => c.Kind == GitChangeKind.Conflicted)
                    .Select(static c => c.Path)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var opState = await _git.GetOperationStateAsync(repoRoot, conflictedPaths, cancellationToken).ConfigureAwait(false);
                var repoName = Path.GetFileName(repoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                var group = new AwGitRepositoryGroup(
                    repoId: repoRoot,
                    displayName: string.IsNullOrWhiteSpace(repoName) ? repoRoot : repoName,
                    rootPath: repoRoot,
                    branch: status?.Branch ?? "HEAD")
                {
                    Ahead = status?.Ahead ?? 0,
                    Behind = status?.Behind ?? 0,
                    StashCount = stashCount,
                    OperationState = opState.Kind == GitOperationKind.None ? null : opState.Kind.ToString(),
                    OperationDetail = opState.TargetRef,
                    CanLoadMoreCommits = commits.Count >= 10,
                };

                if (status is not null)
                {
                    foreach (var change in status.Changes)
                    {
                        if (change.IsStaged)
                        {
                            group.StagedChanges.Add(change);
                        }
                        else
                        {
                            group.UnstagedChanges.Add(change);
                        }

                        statusByFullPath[Path.GetFullPath(change.FullPath)] = GitChangeLetter(change.Kind);
                    }
                }

                foreach (var commit in commits)
                {
                    group.RecentCommits.Add(commit);
                }

                groups.Add(group);
            }

            ExplorerState.GitRepositories.Clear();
            foreach (var group in groups)
            {
                ExplorerState.GitRepositories.Add(group);
            }

            ExplorerState.WorkspaceBranchBanner = groups.FirstOrDefault()?.Branch;
            ExplorerState.IsLoadingGit = false;

            // 2. Scan real local file tree via IFileTreeService.
            var expandedPaths = CollectExpandedDirectoryPaths(ExplorerState.RootFiles);
            var nodes = BuildFileTreeNodes(fullRoot, fullRoot, depth: 0, statusByFullPath, expandedPaths);
            ExplorerState.RootFiles.Clear();
            foreach (var node in nodes)
            {
                ExplorerState.RootFiles.Add(node);
            }

            UpdateProjectFileWatcher(fullRoot);

            SyncRunConfigsForCurrentProject();
            SyncTunnelsForCurrentProject();
            ExplorerState.Sessions.SelectedAgentId = null;
            RefreshExplorerCollab();
            RefreshExplorerSchedules();
            if (ExplorerState.ActiveTab == AwExplorerTabKind.Sessions)
            {
                _ = RefreshExplorerSessionsSafelyAsync();
            }

            RefreshQuickJumpSources();
        }
        finally
        {
            ExplorerState.IsLoadingFiles = false;
            ExplorerState.IsLoadingGit = false;
            NotifyStateChanged();
        }
    }

    /// <summary>Rescans the current project's file tree and Git repositories into <see cref="ExplorerState"/>.</summary>
    public Task RefreshExplorerFilesAsync(CancellationToken cancellationToken = default) =>
        RefreshExplorerAsync(rootPath: null, cancellationToken);

    /// <summary>
    /// Lazily loads real directory children for <paramref name="node"/> at any nesting depth (without the depth-3 cutoff),
    /// populating child directories with <see cref="AwFileTreeNode.HasUnloadedChildren"/> when non-empty.
    /// </summary>
    public async Task ExpandExplorerDirectoryAsync(AwFileTreeNode node, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(node);

        if (_projects.Current is { RemoteHost.Length: > 0 } remoteProject
            && EnsureRemoteProjectsBridge() is { } remoteBridge)
        {
            await remoteBridge.ExpandRemoteDirectoryAsync(remoteProject.RemoteHost, node, cancellationToken).ConfigureAwait(false);
            NotifyStateChanged();
            return;
        }

        if (!node.IsDirectory || string.IsNullOrWhiteSpace(node.FullPath) || !Directory.Exists(node.FullPath))
        {
            return;
        }

        var rootPath = !string.IsNullOrWhiteSpace(ExplorerState.ProjectPath)
            ? ExplorerState.ProjectPath
            : (_projects.Current?.Path ?? Path.GetDirectoryName(node.FullPath) ?? node.FullPath);

        RunOnUi(() =>
        {
            if (!_disposed)
            {
                node.IsLoadingChildren = true;
            }
        });

        try
        {
            var statusByFullPath = BuildCurrentGitStatusMap();
            var entries = await _fileTree.ListDirectoryAsync(node.FullPath, cancellationToken).ConfigureAwait(false)
                ?? await Task.Run(() => _fileTree.List(node.FullPath), cancellationToken).ConfigureAwait(false);

            var built = new List<AwFileTreeNode>(Math.Min(entries.Count, MaxFileTreeEntriesPerDirectory));
            var count = 0;
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > MaxFileTreeEntriesPerDirectory)
                {
                    break;
                }

                var full = Path.GetFullPath(entry.FullPath);
                var rel = Path.GetRelativePath(rootPath, full).Replace('\\', '/');
                statusByFullPath.TryGetValue(full, out var statusLetter);
                var child = new AwFileTreeNode(full, entry.Name, rel, entry.IsDirectory, node.Depth + 1, statusLetter);
                if (entry.IsDirectory)
                {
                    child.HasUnloadedChildren = HasAnyDirectoryEntries(full);
                }

                built.Add(child);
            }

            await _platformServices.Dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                node.Children.Clear();
                foreach (var child in built)
                {
                    node.Children.Add(child);
                }

                node.HasUnloadedChildren = false;
                node.IsLoadingChildren = false;
                node.IsExpanded = true;
                NotifyStateChanged();
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!_disposed && node.IsLoadingChildren)
            {
                RunOnUi(() => node.IsLoadingChildren = false);
            }
        }
    }

    /// <summary>Prompts for a file name, creates the file inside <paramref name="parentDir"/>, refreshes the tree, and opens it.</summary>
    public async Task<string?> CreateExplorerFileAsync(string? parentDir, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var targetDir = ResolveExplorerTargetDirectory(parentDir);
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            return null;
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var name = await Dialogs.PromptNameAsync(
            new AwNameInputDialogRequest(
                Title: AppLangResources.Get(AppLangResourceKind.ExplorerNewFileTitle),
                Placeholder: isZh ? "输入文件名（例如 notes.md）" : "File name (e.g. notes.md)",
                ConfirmLabel: AppLangResources.Get(AppLangResourceKind.FolderBrowserCreate),
                Validate: raw => ValidateNewExplorerEntryName(targetDir, raw, allowSubpath: true)),
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(name) || _disposed)
        {
            return null;
        }

        var relative = name.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(targetDir, relative));
        var parentOfFile = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parentOfFile) && !Directory.Exists(parentOfFile))
        {
            Directory.CreateDirectory(parentOfFile);
        }

        try
        {
            await _fileTree.CreateFileAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            await File.WriteAllTextAsync(fullPath, string.Empty, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
        }

        await RefreshExplorerAsync(ExplorerState.ProjectPath, cancellationToken).ConfigureAwait(false);
        RunOnUi(() => OpenFileTab(fullPath));
        return fullPath;
    }

    /// <summary>Prompts for a folder name, creates the folder inside <paramref name="parentDir"/>, and refreshes the tree.</summary>
    public async Task<string?> CreateExplorerFolderAsync(string? parentDir, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var targetDir = ResolveExplorerTargetDirectory(parentDir);
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            return null;
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var name = await Dialogs.PromptNameAsync(
            new AwNameInputDialogRequest(
                Title: AppLangResources.Get(AppLangResourceKind.ExplorerNewFolderTitle),
                Placeholder: isZh ? "输入文件夹名称" : "Folder name",
                ConfirmLabel: AppLangResources.Get(AppLangResourceKind.FolderBrowserCreate),
                Validate: raw => ValidateNewExplorerEntryName(targetDir, raw, allowSubpath: false)),
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(name) || _disposed)
        {
            return null;
        }

        var fullPath = Path.GetFullPath(Path.Combine(targetDir, name.Trim()));
        try
        {
            await _fileTree.CreateDirectoryAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            Directory.CreateDirectory(fullPath);
        }

        await RefreshExplorerAsync(ExplorerState.ProjectPath, cancellationToken).ConfigureAwait(false);
        return fullPath;
    }

    /// <summary>Prompts for a new name and renames <paramref name="node"/> on disk, refreshing the Explorer tree.</summary>
    public async Task<string?> RenameExplorerNodeAsync(AwFileTreeNode node, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(node);

        if (string.IsNullOrWhiteSpace(node.FullPath))
        {
            return null;
        }

        var parentDir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(node.FullPath));
        if (string.IsNullOrWhiteSpace(parentDir))
        {
            return null;
        }

        var newName = await Dialogs.PromptNameAsync(
            new AwNameInputDialogRequest(
                Title: AppLangResources.Get(AppLangResourceKind.ExplorerRenameTitle),
                Placeholder: node.Name,
                InitialValue: node.Name,
                ConfirmLabel: AppLangResources.Get(AppLangResourceKind.ExplorerRenameConfirm),
                Validate: raw =>
                {
                    var trimmed = (raw ?? string.Empty).Trim();
                    if (string.Equals(trimmed, node.Name, StringComparison.Ordinal))
                    {
                        return null;
                    }

                    return ValidateNewExplorerEntryName(parentDir, trimmed, allowSubpath: false);
                }),
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(newName) || _disposed)
        {
            return null;
        }

        var trimmedNew = newName.Trim();
        if (string.Equals(trimmedNew, node.Name, StringComparison.Ordinal))
        {
            return node.FullPath;
        }

        var targetPath = Path.GetFullPath(Path.Combine(parentDir, trimmedNew));
        try
        {
            await _fileTree.RenameAsync(node.FullPath, targetPath, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            if (node.IsDirectory)
            {
                Directory.Move(node.FullPath, targetPath);
            }
            else
            {
                File.Move(node.FullPath, targetPath);
            }
        }

        await RefreshExplorerAsync(ExplorerState.ProjectPath, cancellationToken).ConfigureAwait(false);
        return targetPath;
    }

    /// <summary>Confirms deletion via <see cref="AwDialogCoordinator.ConfirmAsync"/> and deletes <paramref name="node"/>.</summary>
    public async Task<bool> DeleteExplorerNodeAsync(AwFileTreeNode node, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(node);

        if (string.IsNullOrWhiteSpace(node.FullPath))
        {
            return false;
        }

        var displayName = node.IsDirectory
            ? node.Name + AppLangResources.Get(AppLangResourceKind.ExplorerDeleteFolderSuffix)
            : node.Name;
        var confirmed = await Dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.ExplorerDeleteTitle, displayName),
            AppLangResources.Format(AppLangResourceKind.ExplorerDeleteLocalBody, node.RelativePath),
            AppLangResources.Get(AppLangResourceKind.ExplorerDeleteConfirm),
            isDanger: true,
            ct: cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return false;
        }

        try
        {
            await _fileTree.DeleteAsync(node.FullPath, node.IsDirectory, cancellationToken).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            if (node.IsDirectory && Directory.Exists(node.FullPath))
            {
                Directory.Delete(node.FullPath, recursive: true);
            }
            else if (File.Exists(node.FullPath))
            {
                File.Delete(node.FullPath);
            }
        }

        await RefreshExplorerAsync(ExplorerState.ProjectPath, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Opens <paramref name="node"/> with the OS default application via <see cref="IFileOpener"/> or launcher.</summary>
    public async Task OpenExplorerNodeExternalAsync(AwFileTreeNode node, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(node);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(node.FullPath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(node.FullPath);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return;
        }

        try
        {
            var opener = AwAppHost.IsInitialized ? AwAppHost.TryGet<IFileOpener>() : null;
            if (opener is not null)
            {
                opener.Open(fullPath);
                return;
            }

            if (_platformServices.Launcher.IsSupported && Uri.TryCreate(fullPath, UriKind.Absolute, out var uri))
            {
                await _platformServices.Launcher.LaunchUriAsync(uri, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Attaches <paramref name="filePath"/> to the active AgentGui composer as an <see cref="AwAttachmentChip"/>,
    /// or inserts a shell-quoted path into the active terminal tab when a terminal is focused.
    /// </summary>
    public bool AttachFileToActiveSession(string filePath)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var fullPath = Path.GetFullPath(filePath.Trim());
        var activePane = ActiveProjectDock?.ActivePane;
        if (activePane?.Content is AwAgentGuiTabView agentView)
        {
            AddFileAttachmentToComposer(agentView.State, fullPath);
            return true;
        }

        if (activePane?.Content is AwTerminalTabView terminalView)
        {
            terminalView.Terminal.SendText(QuoteShellPathForTerminal(fullPath) + " ");
            return true;
        }

        if (activePane is not null && _agentSessions.TryGetValue(activePane.Id, out var controller))
        {
            AddFileAttachmentToComposer(controller.State, fullPath);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Appends a file path and code snippet to the active (or most recent) AgentGui session composer
    /// in the current project so the user can continue discussing or editing it in chat.
    /// </summary>
    public bool SendSelectionToActiveAgentSession(string displayPath, string content)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(displayPath) && string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var trimmedPath = displayPath?.Trim() ?? string.Empty;
        var snippet = content ?? string.Empty;
        var block = string.IsNullOrWhiteSpace(snippet)
            ? $"@{trimmedPath}"
            : string.IsNullOrWhiteSpace(trimmedPath)
                ? $"```\n{snippet}\n```"
                : $"@{trimmedPath}\n```\n{snippet}\n```";

        AwAgentGuiTabState? targetState = null;
        DockPane? targetPane = null;
        var dock = ActiveProjectDock;
        if (dock?.ActivePane?.Content is AwAgentGuiTabView activeAgentView)
        {
            targetState = activeAgentView.State;
            targetPane = dock.ActivePane;
        }
        else if (dock?.ActivePane is { } ap && _agentSessions.TryGetValue(ap.Id, out var activeCtrl))
        {
            targetState = activeCtrl.State;
            targetPane = ap;
        }
        else if (dock is not null)
        {
            foreach (var group in dock.Workspace.AllGroups())
            {
                foreach (var pane in group.Panes)
                {
                    if (pane.Content is AwAgentGuiTabView openAgentView)
                    {
                        targetState = openAgentView.State;
                        targetPane = pane;
                        break;
                    }

                    if (_agentSessions.TryGetValue(pane.Id, out var openCtrl))
                    {
                        targetState = openCtrl.State;
                        targetPane = pane;
                        break;
                    }
                }

                if (targetState is not null)
                {
                    break;
                }
            }
        }

        if (targetState is null)
        {
            if (_projects.Current is null)
            {
                return false;
            }

            var defaultAgentId = _agentCatalog.Definitions.FirstOrDefault()?.Id ?? "claude";
            var opened = OpenAgentTab(defaultAgentId);
            if (opened is null)
            {
                return false;
            }

            targetPane = opened;
            if (_agentSessions.TryGetValue(opened.Id, out var createdCtrl))
            {
                targetState = createdCtrl.State;
            }
            else if (opened.Content is AwAgentGuiTabView createdView)
            {
                targetState = createdView.State;
            }
        }

        if (targetState is null)
        {
            return false;
        }

        targetState.Composer.InputText = string.IsNullOrWhiteSpace(targetState.Composer.InputText)
            ? block
            : $"{targetState.Composer.InputText.TrimEnd()}\n\n{block}";

        if (targetPane is not null && dock is not null)
        {
            dock.ActivatePane(targetPane);
        }

        return true;
    }

    private async Task<AwInlineAiResult> RunInlineAiForFileAsync(
        string projectPath,
        AwInlineAiRequest request,
        CancellationToken cancellationToken)
    {
        var client = AwAppHost.IsInitialized ? AwAppHost.TryGet<IInlineAiClient>() : null;
        if (client is null)
        {
            return new AwInlineAiResult(
                Succeeded: false,
                ErrorMessage: AppLangResources.Get(AppLangResourceKind.InlineAiNoProviderHint));
        }

        var isAsk = string.Equals(request.Mode, "ask", StringComparison.OrdinalIgnoreCase);
        var fullText = request.FullText ?? string.Empty;
        var selected = request.SelectedText ?? string.Empty;
        var hasSelection = !string.IsNullOrEmpty(selected);
        var prefix = string.Empty;
        var suffix = string.Empty;
        var selectionIndex = hasSelection ? fullText.IndexOf(selected, StringComparison.Ordinal) : -1;
        if (selectionIndex >= 0)
        {
            prefix = fullText[..selectionIndex];
            suffix = fullText[(selectionIndex + selected.Length)..];
        }

        var startLine = Math.Max(1, request.CursorLine);
        var endLine = startLine + Math.Max(0, selected.Count(static c => c == '\n'));
        var inlineSettings = _settings.Current.InlineAi;
        var aiRequest = new InlineAiRequest(
            Mode: isAsk ? InlineAiMode.Ask : InlineAiMode.Edit,
            Prompt: request.Prompt,
            FilePath: request.FilePath,
            LanguageId: string.IsNullOrWhiteSpace(request.LanguageId) ? "plaintext" : request.LanguageId,
            Prefix: prefix,
            SelectedText: hasSelection ? selected : fullText,
            Suffix: suffix,
            StartLine: startLine,
            EndLine: endLine,
            ProjectPath: projectPath,
            PreferredProviderId: inlineSettings?.ProviderId,
            PreferredModelId: inlineSettings?.ModelId);

        try
        {
            var sb = new StringBuilder();
            await foreach (var chunk in client.StreamAsync(aiRequest, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(chunk.TextDelta))
                {
                    sb.Append(chunk.TextDelta);
                    request.OnStreamChunk?.Invoke(chunk.TextDelta);
                }
            }

            var raw = sb.ToString();
            if (isAsk)
            {
                return new AwInlineAiResult(Succeeded: true, ResponseText: raw);
            }

            var editedSegment = InlineAiResponseParser.StripCodeFences(raw);
            var proposedContent = selectionIndex >= 0
                ? string.Concat(prefix, editedSegment, suffix)
                : editedSegment;
            return new AwInlineAiResult(
                Succeeded: true,
                ResponseText: raw,
                ProposedContent: proposedContent);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InlineAiException ex)
        {
            return new AwInlineAiResult(Succeeded: false, ErrorMessage: ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            return new AwInlineAiResult(Succeeded: false, ErrorMessage: ex.Message);
        }
    }

    private async Task<string?> RunInlineCompletionForFileAsync(
        string projectPath,
        AwInlineCompletionRequest request,
        CancellationToken cancellationToken)
    {
        var client = AwAppHost.IsInitialized ? AwAppHost.TryGet<IInlineAiClient>() : null;
        if (client is null)
        {
            return null;
        }

        var inlineSettings = _settings.Current.InlineAi;
        var completionRequest = new InlineAiCompletionRequest(
            FilePath: request.FilePath,
            LanguageId: string.IsNullOrWhiteSpace(request.LanguageId) ? "plaintext" : request.LanguageId,
            Prefix: request.Prefix,
            Suffix: request.Suffix,
            CursorLine: Math.Max(1, request.CursorLine),
            CursorColumn: Math.Max(1, request.CursorColumn),
            ProjectPath: projectPath,
            PreferredProviderId: inlineSettings?.ProviderId,
            PreferredModelId: inlineSettings?.ModelId,
            CandidateIndex: Math.Max(0, request.CandidateIndex),
            PreviousCandidates: request.PreviousCandidates);

        try
        {
            var completion = await client.CompleteAsync(completionRequest, cancellationToken).ConfigureAwait(false);
            return string.IsNullOrEmpty(completion) ? null : completion;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InlineAiException)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return null;
        }
    }

    private async Task<string> RunEditorChatForFileAsync(
        string projectPath,
        AwEditorChatRequest request,
        CancellationToken cancellationToken)
    {
        var client = (AwAppHost.IsInitialized ? AwAppHost.TryGet<IInlineAiClient>() : null)
            ?? throw new InvalidOperationException(AppLangResources.Get(AppLangResourceKind.InlineAiNoProviderHint));

        var history = new List<InlineAiChatTurn>(request.History.Count);
        foreach (var turn in request.History)
        {
            if (!string.IsNullOrWhiteSpace(turn.Content))
            {
                history.Add(new InlineAiChatTurn(turn.Role, turn.Content));
            }
        }

        var cursorLine = Math.Max(1, request.CursorLine);
        var selectedText = request.SelectedText ?? string.Empty;
        var selectionEndLine = string.IsNullOrEmpty(selectedText)
            ? cursorLine
            : cursorLine + Math.Max(0, selectedText.Count(static c => c == '\n'));

        var inlineSettings = _settings.Current.InlineAi;
        var chatRequest = new InlineAiChatRequest(
            History: history,
            UserMessage: request.UserMessage,
            FilePath: request.FilePath,
            LanguageId: string.IsNullOrWhiteSpace(request.LanguageId) ? "plaintext" : request.LanguageId,
            DocumentText: request.DocumentText ?? string.Empty,
            SelectedText: selectedText,
            CursorLine: cursorLine,
            SelectionStartLine: cursorLine,
            SelectionEndLine: selectionEndLine,
            IncludeFileContext: request.IncludeFileContext,
            ProjectPath: projectPath,
            PreferredProviderId: inlineSettings?.ProviderId,
            PreferredModelId: inlineSettings?.ModelId);

        var sb = new StringBuilder(256);
        await foreach (var chunk in client.StreamChatAsync(chatRequest, cancellationToken).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(chunk.TextDelta))
            {
                sb.Append(chunk.TextDelta);
                request.OnStreamChunk?.Invoke(chunk.TextDelta);
            }
        }

        return sb.ToString();
    }

    /// <summary>Counts active project items and bot chats currently working or waiting for user input.</summary>
    public (int WorkingCount, int WaitingCount) GetActiveActivityCounts()
    {
        var working = 0;
        var waiting = 0;
        var activity = ActivityService;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        if (activity is not null)
        {
            foreach (var project in _projects.Projects)
            {
                foreach (var item in project.Items)
                {
                    if (!seenIds.Add(item.Id))
                    {
                        continue;
                    }

                    switch (activity.Of(item.Id))
                    {
                        case ItemActivity.Working:
                            working++;
                            break;
                        case ItemActivity.Waiting:
                            waiting++;
                            break;
                    }
                }
            }
        }

        foreach (var (itemId, session) in _agentSessions)
        {
            if (!seenIds.Add(itemId))
            {
                continue;
            }

            if (session.IsBusy)
            {
                working++;
            }
        }

        if (_botBridge is { Bots: { Count: > 0 } bots })
        {
            foreach (var bot in bots)
            {
                foreach (var chat in bot.Chats)
                {
                    if (!seenIds.Add(chat.Id))
                    {
                        continue;
                    }

                    if (activity is not null)
                    {
                        switch (activity.Of(chat.Id))
                        {
                            case ItemActivity.Working:
                                working++;
                                continue;
                            case ItemActivity.Waiting:
                                waiting++;
                                continue;
                        }
                    }

                    if (chat.Status == BotChatStatus.Working)
                    {
                        working++;
                    }
                }
            }
        }

        return (working, waiting);
    }

    /// <summary>Resolves the connected <see cref="RemoteHostClient"/> for a Bot's <see cref="BotDefinition.HostDeviceKey"/>, if online.</summary>
    public RemoteHostClient? ResolveRemoteHostClient(string? hostDeviceKey)
    {
        var remoteClientRuntime = _remoteHost?.ClientRuntime
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null);
        if (remoteClientRuntime is null || string.IsNullOrWhiteSpace(hostDeviceKey))
        {
            return null;
        }

        var trimmed = hostDeviceKey.Trim();
        if (string.Equals(trimmed, "local", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (remoteClientRuntime.ClientOf(trimmed) is { } direct)
        {
            return direct;
        }

        var normalizedId = NormalizeRemoteHostId(trimmed);
        return !string.Equals(normalizedId, trimmed, StringComparison.Ordinal)
            ? remoteClientRuntime.ClientOf(normalizedId)
            : null;
    }

    /// <summary>Resolves a human-friendly display name for a remote host device key.</summary>
    public string ResolveRemoteHostDisplayName(string? hostDeviceKey)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceKey))
        {
            return string.Empty;
        }

        var trimmed = hostDeviceKey.Trim();
        var normalizedId = NormalizeRemoteHostId(trimmed);
        var remoteClientRuntime = _remoteHost?.ClientRuntime
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null);
        if (remoteClientRuntime is not null)
        {
            var peer = remoteClientRuntime.Hosts.Peers.FirstOrDefault(p =>
                string.Equals(p.Id, trimmed, StringComparison.Ordinal)
                || string.Equals(p.Id, normalizedId, StringComparison.Ordinal));
            if (peer is not null && !string.IsNullOrWhiteSpace(peer.Name))
            {
                return peer.Name;
            }
        }

        return AwBotUiHelpers.FormatHostLabel(trimmed);
    }

    internal static string NormalizeRemoteHostId(string? hostDeviceKey)
    {
        if (string.IsNullOrWhiteSpace(hostDeviceKey))
        {
            return string.Empty;
        }

        var trimmed = hostDeviceKey.Trim();
        return trimmed.StartsWith("remote:", StringComparison.OrdinalIgnoreCase) && trimmed.Length > "remote:".Length
            ? trimmed["remote:".Length..]
            : trimmed;
    }

    private bool TryResolveBotForProject(Project project, out string botId, out BotDefinition? bot)
    {
        botId = string.Empty;
        bot = null;
        if (string.IsNullOrWhiteSpace(project.Id)
            || !project.Id.StartsWith("bot:", StringComparison.Ordinal)
            || project.Id.Length <= "bot:".Length)
        {
            return false;
        }

        botId = project.Id["bot:".Length..];
        var resolvedId = botId;
        bot = Bots.FirstOrDefault(b => string.Equals(b.Id, resolvedId, StringComparison.Ordinal));
        return true;
    }

    private int? ResolveActivePullRequestNumber(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(repoPath))
        {
            return null;
        }

        string normalized;
        try
        {
            normalized = Path.GetFullPath(repoPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        foreach (var repo in ExplorerState.GitRepositories)
        {
            if (repo.ActivePullRequest is not { Number: > 0 } pr || string.IsNullOrWhiteSpace(repo.RootPath))
            {
                continue;
            }

            try
            {
                var candidate = Path.GetFullPath(repo.RootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    return pr.Number;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return null;
    }

    /// <summary>Reveals <paramref name="path"/> in the OS file manager safely without throwing on missing or invalid paths.</summary>
    public void RevealPathInFileManager(string? path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string fullPath;
        try
        {
            var trimmed = path.Trim();
            fullPath = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : (!string.IsNullOrWhiteSpace(_projects.Current?.Path)
                    ? Path.GetFullPath(Path.Combine(_projects.Current.Path, trimmed))
                    : Path.GetFullPath(trimmed));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return;
        }

        try
        {
            var opener = AwAppHost.IsInitialized ? AwAppHost.TryGet<IFileOpener>() : null;
            if (opener is not null && _platformServices.Platform is not null)
            {
                opener.Reveal(fullPath);
                return;
            }

            if (_platformServices.Launcher.IsSupported)
            {
                var folder = Directory.Exists(fullPath) ? fullPath : Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(folder) && Uri.TryCreate(folder, UriKind.Absolute, out var uri))
                {
                    _ = _platformServices.Launcher.LaunchUriAsync(uri);
                    return;
                }
            }

            opener?.Reveal(fullPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
        }
    }

    /// <summary>Locates the active open File tab inside the Explorer Files tree and switches to the Files tab.</summary>
    public void LocateActiveFileInExplorer()
    {
        if (_disposed)
        {
            return;
        }

        string? filePath = null;
        var activePane = ActiveProjectDock?.ActivePane;
        if (activePane?.Content is AwFileTabView fileView)
        {
            filePath = fileView.State.Location.FilePath;
        }
        else if (activePane?.Content is AwDiffTabView diffView)
        {
            filePath = diffView.State.Location.FilePath;
        }
        else if (activePane is not null
            && _projects.FindItem(activePane.Id) is { Kind: ProjectItemKind.File, FilePath.Length: > 0 } paneItem)
        {
            filePath = paneItem.FilePath;
        }
        else if (!string.IsNullOrWhiteSpace(_projects.Current?.ActiveItemId)
            && _projects.FindItem(_projects.Current.ActiveItemId) is { Kind: ProjectItemKind.File, FilePath.Length: > 0 } activeItem)
        {
            filePath = activeItem.FilePath;
        }

        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(filePath);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        RunOnUi(() =>
        {
            ExpandTreeToFile(ExplorerState.RootFiles, fullPath);
            ExplorerState.SelectedFilePath = fullPath;
            ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Files);
            NotifyStateChanged();
        });
    }

    /// <summary>Lists saved CLI sessions for the current project via <see cref="IAgentSessionService"/> into <see cref="ExplorerState.Sessions"/>.</summary>
    public async Task RefreshExplorerSessionsAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var project = _projects.Current;
        if (project is null || string.IsNullOrWhiteSpace(project.Path))
        {
            await _platformServices.Dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                ExplorerState.Sessions.Agents.Clear();
                ExplorerState.Sessions.QuietAgents.Clear();
                ExplorerState.Sessions.InstalledCount = 0;
                ExplorerState.Sessions.NotInstalledCount = 0;
                ExplorerState.Sessions.SelectedAgentId = null;
                ExplorerState.Sessions.IsLoading = false;
                NotifyStateChanged();
            }, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _platformServices.Dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                ExplorerState.Sessions.IsLoading = true;
            }
        }, cancellationToken).ConfigureAwait(false);

        try
        {
            var sessionService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentSessionService>() : null;
            var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

            var workspaceEntries = new List<(string Path, string? Label, bool IsWorktree)>
            {
                (project.Path, null, false),
            };
            foreach (var ws in project.Workspaces)
            {
                if (!string.IsNullOrWhiteSpace(ws.Path)
                    && !string.Equals(ws.Path, project.Path, StringComparison.OrdinalIgnoreCase))
                {
                    workspaceEntries.Add((ws.Path, ws.DisplayName, true));
                }
            }

            var liveSessionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var controller in _agentSessions.Values)
            {
                var sid = controller.SessionId ?? controller.ConfiguredResumeSessionId;
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    liveSessionKeys.Add($"{controller.AgentId}:{sid}");
                }
            }

            var activeAgents = new List<(DateTimeOffset LatestAt, AwSessionAgentRow Row)>();
            var quietAgents = new List<AwSessionAgentRow>();
            var installedCount = 0;

            foreach (var def in _agentCatalog.Definitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var isInstalled = _agentScanner?.Find(def.Id) is not null;
                if (isInstalled)
                {
                    installedCount++;
                }

                var canRead = sessionService?.CanRead(def.Id) == true;
                if (!canRead)
                {
                    if (isInstalled)
                    {
                        quietAgents.Add(new AwSessionAgentRow(
                            def.Id,
                            def.Name,
                            isZh ? "已安装" : "Installed",
                            AccountCount: 1));
                    }

                    continue;
                }

                var mergedById = new Dictionary<string, (AgentSessionInfo Info, string AccountLabel, string? WorkspaceLabel, bool IsWorktree)>(StringComparer.Ordinal);
                var accountLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var (wsPath, wsLabel, isWorktree) in workspaceEntries)
                {
                    try
                    {
                        var group = await sessionService!.ListAsync(def, wsPath, cancellationToken).ConfigureAwait(false);
                        foreach (var account in group.Accounts)
                        {
                            accountLabels.Add(account.Label);
                            foreach (var info in account.Sessions)
                            {
                                if (!mergedById.TryGetValue(info.SessionId, out var existing)
                                    || info.UpdatedAt > existing.Info.UpdatedAt)
                                {
                                    mergedById[info.SessionId] = (info, account.Label, wsLabel, isWorktree);
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                    {
                    }
                }

                if (mergedById.Count > 0)
                {
                    var ordered = mergedById.Values
                        .OrderByDescending(static x => x.Info.UpdatedAt)
                        .ToList();
                    var sessionRows = new List<AwSessionItemRow>(ordered.Count);
                    foreach (var (info, accountLabel, wsLabel, isWorktree) in ordered)
                    {
                        var metaParts = new List<string>(4);
                        if (!string.IsNullOrWhiteSpace(info.Model))
                        {
                            metaParts.Add(info.Model);
                        }

                        if (info.MessageCount > 0)
                        {
                            metaParts.Add(isZh ? $"{info.MessageCount} 条消息" : $"{info.MessageCount} msgs");
                        }

                        if (!string.IsNullOrWhiteSpace(info.GitBranch))
                        {
                            metaParts.Add(info.GitBranch);
                        }

                        if (!string.IsNullOrWhiteSpace(wsLabel))
                        {
                            metaParts.Add(wsLabel);
                        }

                        var isLive = liveSessionKeys.Contains($"{def.Id}:{info.SessionId}");
                        sessionRows.Add(new AwSessionItemRow(
                            SessionId: info.SessionId,
                            AgentId: def.Id,
                            Title: string.IsNullOrWhiteSpace(info.Title) ? info.SessionId : info.Title,
                            WhenText: FormatSessionWhen(info.UpdatedAt),
                            MetaText: metaParts.Count > 0 ? string.Join(" · ", metaParts) : accountLabel,
                            AccountLabel: accountLabel,
                            WorkspaceLabel: wsLabel,
                            IsWorktree: isWorktree,
                            IsLive: isLive));
                    }

                    var latestAt = ordered[0].Info.UpdatedAt;
                    var summary = isZh
                        ? $"{sessionRows.Count} 个会话 · {FormatSessionWhen(latestAt)}"
                        : $"{sessionRows.Count} {(sessionRows.Count == 1 ? "session" : "sessions")} · {FormatSessionWhen(latestAt)}";
                    activeAgents.Add((latestAt, new AwSessionAgentRow(
                        def.Id,
                        def.Name,
                        summary,
                        AccountCount: Math.Max(1, accountLabels.Count),
                        Sessions: sessionRows)));
                }
                else if (isInstalled)
                {
                    quietAgents.Add(new AwSessionAgentRow(
                        def.Id,
                        def.Name,
                        isZh ? "当前目录暂无会话" : "No sessions in this folder",
                        AccountCount: Math.Max(1, accountLabels.Count)));
                }
            }

            activeAgents.Sort((a, b) =>
            {
                var cmp = b.LatestAt.CompareTo(a.LatestAt);
                return cmp != 0 ? cmp : string.Compare(a.Row.Name, b.Row.Name, StringComparison.OrdinalIgnoreCase);
            });
            quietAgents.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            var effectiveInstalled = Math.Max(installedCount, activeAgents.Count + quietAgents.Count);
            var notInstalled = Math.Max(0, _agentCatalog.Definitions.Count - effectiveInstalled);

            await _platformServices.Dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                ExplorerState.Sessions.Agents.Clear();
                foreach (var (_, row) in activeAgents)
                {
                    ExplorerState.Sessions.Agents.Add(row);
                }

                ExplorerState.Sessions.QuietAgents.Clear();
                foreach (var row in quietAgents)
                {
                    ExplorerState.Sessions.QuietAgents.Add(row);
                }

                ExplorerState.Sessions.InstalledCount = effectiveInstalled;
                ExplorerState.Sessions.NotInstalledCount = notInstalled;
                ExplorerState.Sessions.IsLoading = false;
                NotifyStateChanged();
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!_disposed && ExplorerState.Sessions.IsLoading)
            {
                RunOnUi(() => ExplorerState.Sessions.IsLoading = false);
            }
        }
    }

    /// <summary>Opens or resumes an Agent tab in the current project for a saved Explorer session row.</summary>
    public void ContinueExplorerSession(AwSessionItemRow session)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(session);

        var project = _projects.Current;
        if (project is null)
        {
            return;
        }

        var requestedAgentId = string.IsNullOrWhiteSpace(session.AgentId) ? "claude" : session.AgentId.Trim();
        var def = _agentCatalog.Find(requestedAgentId);
        var resolvedAgentId = def?.Id ?? requestedAgentId;

        if (!string.IsNullOrWhiteSpace(session.SessionId))
        {
            var existing = project.Items.FirstOrDefault(i =>
                i.Kind == ProjectItemKind.Agent
                && string.Equals(i.AgentId, resolvedAgentId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(i.AcpSessionId, session.SessionId, StringComparison.Ordinal));
            if (existing is not null)
            {
                OpenProjectItem(project, existing);
                return;
            }
        }

        ProjectWorkspace? matchedWorkspace = null;
        if (!string.IsNullOrWhiteSpace(session.WorkspaceLabel))
        {
            matchedWorkspace = project.Workspaces.FirstOrDefault(w =>
                string.Equals(w.DisplayName, session.WorkspaceLabel, StringComparison.OrdinalIgnoreCase)
                || string.Equals(w.ShortBranchName, session.WorkspaceLabel, StringComparison.OrdinalIgnoreCase));
        }

        var effectiveCwd = ResolveWorkingDirectory(project, matchedWorkspace?.Id, explicitWorkingDirectory: null);
        var item = new ProjectItem
        {
            Id = "agent-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Agent,
            Title = !string.IsNullOrWhiteSpace(session.Title) ? session.Title : (def?.Name ?? resolvedAgentId),
            AgentId = resolvedAgentId,
            Surface = AgentSurface.Gui,
            AcpSessionId = string.IsNullOrWhiteSpace(session.SessionId) ? null : session.SessionId,
            WorkingDirectory = effectiveCwd,
            WorkspaceId = matchedWorkspace?.Id,
        };

        OpenProjectItem(project, item);
    }

    /// <summary>Projects live registered sessions and collaboration tasks from <see cref="CollabBridge"/> into <see cref="ExplorerState.Collab"/>.</summary>
    public void RefreshExplorerCollab()
    {
        if (_disposed)
        {
            return;
        }

        var approvals = new List<AwCollabApprovalRow>();
        var standaloneTasks = new List<AwCollabTaskRow>();
        var groupedByParent = new Dictionary<string, List<AwCollabTaskRow>>(StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var runningCount = 0;
        var wakeupCount = 0;

        foreach (var controller in _agentSessions.Values)
        {
            seenIds.Add(controller.ItemId);
            if (controller.IsBusy)
            {
                runningCount++;
            }

            if (controller.IsConnected || controller.IsBusy)
            {
                wakeupCount++;
            }

            foreach (var msg in controller.State.Messages)
            {
                if (msg.Approval is { IsResolved: false } approval)
                {
                    approvals.Add(new AwCollabApprovalRow(
                        Id: approval.Id,
                        ChildTitle: controller.DisplayTitle,
                        ChildAgentId: controller.AgentId,
                        Detail: !string.IsNullOrWhiteSpace(approval.Title) ? approval.Title : approval.Description));
                }
            }

            var statusLabel = controller.IsBusy
                ? "Running"
                : (controller.IsConnected ? "Connected" : "Idle");
            var summary = !string.IsNullOrWhiteSpace(controller.CurrentStatusDetail)
                ? controller.CurrentStatusDetail
                : controller.ReadRecentSummary(maxTurns: 1);
            var row = new AwCollabTaskRow(
                TaskId: controller.ItemId,
                Title: controller.DisplayTitle,
                AgentId: controller.AgentId,
                StatusLabel: statusLabel,
                SummaryPreview: string.IsNullOrWhiteSpace(summary) ? null : summary,
                CanFocus: true,
                CanCancel: controller.IsBusy);

            var projectItem = _projects.FindItem(controller.ItemId);
            if (!string.IsNullOrWhiteSpace(projectItem?.ParentItemId))
            {
                if (!groupedByParent.TryGetValue(projectItem.ParentItemId, out var members))
                {
                    members = [];
                    groupedByParent[projectItem.ParentItemId] = members;
                }

                members.Add(row);
            }
            else
            {
                standaloneTasks.Add(row);
            }

            foreach (var wfTask in controller.State.ActivityTray.WorkflowTasks)
            {
                if (wfTask.IsInProgress)
                {
                    runningCount++;
                }

                standaloneTasks.Add(new AwCollabTaskRow(
                    TaskId: controller.ItemId,
                    Title: wfTask.HasDisplayTitle ? wfTask.DisplayTitle : wfTask.Id,
                    AgentId: !string.IsNullOrWhiteSpace(wfTask.Owner) ? wfTask.Owner : controller.AgentId,
                    StatusLabel: wfTask.Status,
                    SummaryPreview: wfTask.ActiveForm,
                    CanFocus: true,
                    CanCancel: false));
            }
        }

        if (_collabBridge is not null)
        {
            foreach (var peer in _collabBridge.ListPeers(callerItemId: string.Empty, scope: "global"))
            {
                if (!seenIds.Add(peer.ItemId))
                {
                    continue;
                }

                var isRunning = string.Equals(peer.Status, "running", StringComparison.OrdinalIgnoreCase);
                if (isRunning)
                {
                    runningCount++;
                }

                var row = new AwCollabTaskRow(
                    TaskId: peer.ItemId,
                    Title: peer.Title,
                    AgentId: peer.AgentId,
                    StatusLabel: peer.Status,
                    SummaryPreview: peer.Summary ?? peer.Branch,
                    CanFocus: true,
                    CanCancel: isRunning);

                if (!string.IsNullOrWhiteSpace(peer.ParentItemId))
                {
                    if (!groupedByParent.TryGetValue(peer.ParentItemId, out var members))
                    {
                        members = [];
                        groupedByParent[peer.ParentItemId] = members;
                    }

                    members.Add(row);
                }
                else
                {
                    standaloneTasks.Add(row);
                }
            }
        }

        var batches = new List<AwCollabBatchRow>(groupedByParent.Count);
        foreach (var (parentId, members) in groupedByParent)
        {
            var parentTitle = _projects.FindItem(parentId)?.DisplayTitle ?? parentId;
            var activeMembers = members.Count(static m => string.Equals(m.StatusLabel, "Running", StringComparison.OrdinalIgnoreCase));
            batches.Add(new AwCollabBatchRow(
                BatchId: parentId,
                Title: parentTitle,
                StateLabel: activeMembers > 0 ? "Running" : "Idle",
                ProgressText: $"{members.Count - activeMembers}/{members.Count}",
                JoinPolicyText: "all",
                Members: members));
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            ExplorerState.Collab.PendingApprovals.Clear();
            foreach (var approval in approvals)
            {
                ExplorerState.Collab.PendingApprovals.Add(approval);
            }

            ExplorerState.Collab.Batches.Clear();
            foreach (var batch in batches)
            {
                ExplorerState.Collab.Batches.Add(batch);
            }

            ExplorerState.Collab.StandaloneTasks.Clear();
            foreach (var task in standaloneTasks)
            {
                ExplorerState.Collab.StandaloneTasks.Add(task);
            }

            ExplorerState.Collab.ActiveTaskCount = runningCount;
            ExplorerState.Collab.PendingExpectationCount = approvals.Count;
            ExplorerState.Collab.ActiveWakeupCount = wakeupCount;
            ExplorerState.Collab.CanOpenFanOut = _projects.Current is not null;
            ExplorerState.Collab.CanOpenConvergence = batches.Count > 0;
            _collabBridge?.ProjectDiagnosticsTo(ExplorerState.Collab);
            NotifyStateChanged();
        });
    }

    /// <summary>Routes an approval decision from Explorer's Collab panel to the owning live agent session and refreshes Collab state.</summary>
    public void HandleCollabApprovalDecision(AwCollabApprovalRow row, bool approve)
    {
        if (_disposed || row is null || string.IsNullOrWhiteSpace(row.Id))
        {
            return;
        }

        var handled = _collabBridge?.HandleCollabApprovalDecision(row, approve) == true;
        if (!handled)
        {
            foreach (var controller in _agentSessions.Values)
            {
                if (approve ? controller.Bridge.TryApprove(row.Id) : controller.Bridge.TryReject(row.Id))
                {
                    handled = true;
                    break;
                }

                foreach (var msg in controller.State.Messages)
                {
                    if (msg.Approval is not { IsResolved: false } approval
                        || !string.Equals(approval.Id, row.Id, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    RunOnUi(() =>
                    {
                        if (approve)
                        {
                            if (approval.OnApprove is not null)
                            {
                                approval.OnApprove.Invoke(approval);
                            }
                            else
                            {
                                approval.IsResolved = true;
                                approval.ResolutionText = AppLangResources.Get(AppLangResourceKind.CollabBubbleAllow);
                            }
                        }
                        else
                        {
                            if (approval.OnReject is not null)
                            {
                                approval.OnReject.Invoke(approval);
                            }
                            else
                            {
                                approval.IsResolved = true;
                                approval.ResolutionText = AppLangResources.Get(AppLangResourceKind.CollabBubbleDeny);
                            }
                        }
                    });
                    handled = true;
                    break;
                }

                if (handled)
                {
                    break;
                }
            }
        }

        RefreshExplorerCollab();
    }

    /// <summary>Activates the workspace tab (switching projects if needed) for a collaboration task row.</summary>
    public void FocusCollabTask(AwCollabTaskRow task)
    {
        if (_disposed || task is null || string.IsNullOrWhiteSpace(task.TaskId))
        {
            return;
        }

        var taskId = task.TaskId.Trim();
        _collabBridge?.FocusCollabTask(task);

        if (ActiveProjectDock?.ActivateTab(taskId) == true)
        {
            NotifyStateChanged();
            return;
        }

        var ownerProject = _projects.FindProjectOf(taskId);
        var ownerItem = _projects.FindItem(taskId);
        if (ownerProject is not null && ownerItem is not null)
        {
            if (!string.Equals(ownerProject.Id, _projects.Current?.Id, StringComparison.Ordinal))
            {
                _projects.SetCurrent(ownerProject.Id);
                SyncFromProjectService();
            }

            OpenProjectItem(ownerProject, ownerItem);
            return;
        }

        FocusTabOrItem(taskId);
    }

    /// <summary>Cancels queued collaboration prompts and stops the active turn for a collaboration task row.</summary>
    public void CancelCollabTask(AwCollabTaskRow task)
    {
        if (_disposed || task is null || string.IsNullOrWhiteSpace(task.TaskId))
        {
            return;
        }

        var taskId = task.TaskId.Trim();
        if (_agentSessions.TryGetValue(taskId, out var controller))
        {
            controller.ClearQueue();
            _ = CancelCollabControllerTurnSafelyAsync(controller);
            return;
        }

        if (_collabBridge?.CancelCollabTask(task) == true)
        {
            RefreshExplorerCollab();
        }
    }

    private async Task CancelCollabControllerTurnSafelyAsync(AwAcpSessionController controller)
    {
        try
        {
            await controller.CancelTurnAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            if (!_disposed)
            {
                RefreshExplorerCollab();
            }
        }
    }

    /// <summary>Projects live project schedules (<see cref="IProjectScheduleStore"/>) and bot schedules into <see cref="ExplorerState.Schedules"/>.</summary>
    public void RefreshExplorerSchedules()
    {
        if (_disposed)
        {
            return;
        }

        var rows = new List<AwScheduleRow>();
        var tzLabel = TimeZoneInfo.Local.Id;
        var currentProjectId = _projects.Current?.Id;

        if (EffectiveProjectScheduleStore is { } scheduleStore && !string.IsNullOrWhiteSpace(currentProjectId))
        {
            foreach (var schedule in scheduleStore.Current.Schedules)
            {
                if (!string.Equals(schedule.ProjectId, currentProjectId, StringComparison.Ordinal))
                {
                    continue;
                }

                var title = !string.IsNullOrWhiteSpace(schedule.Title)
                    ? schedule.Title.Trim()
                    : FirstNonEmptyLine(schedule.Prompt) ?? schedule.Kind.ToString();
                var triggerSummary = schedule.Kind switch
                {
                    ProjectScheduleKind.Cron => schedule.Cron ?? "cron",
                    ProjectScheduleKind.Once => schedule.RunAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "once",
                    ProjectScheduleKind.Weekly => $"weekly · {schedule.TimeOfDay ?? "09:00"}",
                    _ => $"daily · {schedule.TimeOfDay ?? "09:00"}",
                };
                var nextRunSummary = schedule.NextRunAt is { } nextAt
                    ? nextAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : string.Empty;

                var row = new AwScheduleRow(
                    id: "proj:" + schedule.Id,
                    title: title,
                    agentLabel: string.IsNullOrWhiteSpace(schedule.AgentId) ? "claude" : schedule.AgentId,
                    triggerSummary: triggerSummary,
                    nextRunSummary: nextRunSummary,
                    promptPreview: schedule.Prompt ?? string.Empty,
                    isEnabled: schedule.Enabled && !schedule.IsCompleted,
                    modelLabel: schedule.Model,
                    timeZoneLabel: string.IsNullOrWhiteSpace(schedule.TimeZoneId) ? tzLabel : schedule.TimeZoneId,
                    lastStatusLabel: schedule.LastRunStatus?.ToString());

                for (var i = schedule.RecentRuns.Count - 1; i >= 0 && row.RecentRuns.Count < 10; i--)
                {
                    var run = schedule.RecentRuns[i];
                    row.RecentRuns.Add(new AwScheduleRunRow(
                        RunId: run.Id,
                        StatusLabel: run.Status.ToString(),
                        TimeText: run.ExecutedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                        DetailText: !string.IsNullOrWhiteSpace(run.Error) ? run.Error : run.Summary,
                        CanOpenSession: !string.IsNullOrWhiteSpace(run.SessionItemId)));
                }

                rows.Add(row);
            }
        }

        foreach (var bot in Bots)
        {
            foreach (var schedule in bot.Schedules)
            {
                var title = !string.IsNullOrWhiteSpace(schedule.Title)
                    ? schedule.Title.Trim()
                    : FirstNonEmptyLine(schedule.Prompt) ?? schedule.Kind;
                var agentLabel = !string.IsNullOrWhiteSpace(bot.Name)
                    ? $"{bot.Name} · {bot.AgentId}"
                    : bot.AgentId;
                var triggerSummary = !string.IsNullOrWhiteSpace(schedule.Cron)
                    ? schedule.Cron.Trim()
                    : (schedule.RunAt is { } runAt
                        ? runAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                        : schedule.Kind);
                var nextRunSummary = schedule.NextRunAt is { } nextAt
                    ? nextAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture)
                    : string.Empty;

                var row = new AwScheduleRow(
                    id: $"{bot.Id}:{schedule.Id}",
                    title: title,
                    agentLabel: agentLabel,
                    triggerSummary: triggerSummary,
                    nextRunSummary: nextRunSummary,
                    promptPreview: schedule.Prompt ?? string.Empty,
                    isEnabled: schedule.Enabled && !schedule.IsCompleted,
                    modelLabel: bot.Model,
                    timeZoneLabel: tzLabel,
                    lastStatusLabel: schedule.LastRunStatus);

                for (var i = schedule.RecentRuns.Count - 1; i >= 0 && row.RecentRuns.Count < 10; i--)
                {
                    var run = schedule.RecentRuns[i];
                    row.RecentRuns.Add(new AwScheduleRunRow(
                        RunId: $"{schedule.Id}-{i}",
                        StatusLabel: run.Status,
                        TimeText: run.ExecutedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
                        DetailText: !string.IsNullOrWhiteSpace(run.Error) ? run.Error : run.Summary,
                        CanOpenSession: !string.IsNullOrWhiteSpace(schedule.ChatId)));
                }

                rows.Add(row);
            }
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            ExplorerState.Schedules.Schedules.Clear();
            foreach (var row in rows)
            {
                ExplorerState.Schedules.Schedules.Add(row);
            }

            NotifyStateChanged();
        });
    }

    /// <summary>Executes a scheduled task immediately, launching a session with its prompt and recording the run.</summary>
    public async Task<bool> RunExplorerScheduleNowAsync(AwScheduleRow row, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);

        var now = DateTimeOffset.UtcNow;
        if (row.Id.StartsWith("proj:", StringComparison.Ordinal))
        {
            var scheduleId = row.Id["proj:".Length..];
            var store = EffectiveProjectScheduleStore;
            var target = store?.Current.Schedules.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal));
            var agentId = target?.AgentId ?? row.AgentLabel;
            var prompt = target?.Prompt ?? row.PromptPreview;
            var title = !string.IsNullOrWhiteSpace(row.Title) ? $"[Scheduled] {row.Title}" : "[Scheduled]";

            DockPane? pane = null;
            await _platformServices.Dispatcher.InvokeAsync(() =>
            {
                pane = OpenAgentTab(agentId: string.IsNullOrWhiteSpace(agentId) ? "claude" : agentId, title: title);
            }, cancellationToken).ConfigureAwait(false);

            store?.TryUpdate(doc =>
            {
                var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, scheduleId, StringComparison.Ordinal));
                if (s is null)
                {
                    return false;
                }

                s.LastRunAt = now;
                s.LastRunStatus = ProjectScheduleRunStatus.Started;
                s.LastSessionItemId = pane?.Id;
                s.RunCount++;
                s.RecentRuns.Add(new ProjectScheduleRunRecord
                {
                    ScheduledAt = now,
                    ExecutedAt = now,
                    Status = ProjectScheduleRunStatus.Started,
                    SessionItemId = pane?.Id,
                });
                return true;
            });

            if (pane is not null && !string.IsNullOrWhiteSpace(prompt))
            {
                var payload = new AwComposerSendPayload(
                    prompt,
                    [],
                    "default",
                    target?.Model,
                    "default",
                    string.Empty,
                    0,
                    false,
                    false);
                _ = SendAgentPromptAsync(pane.Id, payload, cancellationToken);
            }

            RefreshExplorerSchedules();
            return true;
        }

        if (TrySplitBotScheduleId(row.Id, out var botId, out var botScheduleId) && _botBridge is not null)
        {
            var bot = Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
            var existing = bot?.Schedules.FirstOrDefault(s => string.Equals(s.Id, botScheduleId, StringComparison.Ordinal));
            if (existing is not null)
            {
                existing.LastRunAt = now;
                existing.LastRunStatus = "started";
                existing.RecentRuns.Add(new BotScheduleRunRecord
                {
                    ExecutedAt = now,
                    Status = "started",
                    Summary = FirstNonEmptyLine(existing.Prompt),
                });
                _botBridge.UpsertSchedule(botId, existing);
            }

            if (_projects.Current is not null && !string.IsNullOrWhiteSpace(row.PromptPreview))
            {
                DockPane? pane = null;
                await _platformServices.Dispatcher.InvokeAsync(() =>
                {
                    pane = OpenAgentTab(agentId: bot?.AgentId ?? "claude", title: $"[Scheduled] {row.Title}");
                }, cancellationToken).ConfigureAwait(false);
                if (pane is not null)
                {
                    var payload = new AwComposerSendPayload(
                        row.PromptPreview,
                        [],
                        "default",
                        bot?.Model,
                        "default",
                        string.Empty,
                        0,
                        false,
                        false);
                    _ = SendAgentPromptAsync(pane.Id, payload, cancellationToken);
                }
            }

            RefreshExplorerSchedules();
            return true;
        }

        return false;
    }

    /// <summary>Toggles a scheduled task's enabled state and persists it to <see cref="IProjectScheduleStore"/> or <see cref="BotBridge"/>.</summary>
    public bool ToggleExplorerScheduleEnabled(AwScheduleRow row)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);

        var nextEnabled = !row.IsEnabled;
        if (row.Id.StartsWith("proj:", StringComparison.Ordinal))
        {
            var scheduleId = row.Id["proj:".Length..];
            var store = EffectiveProjectScheduleStore;
            if (store is not null)
            {
                var updated = store.TryUpdate(doc =>
                {
                    var s = doc.Schedules.FirstOrDefault(x => string.Equals(x.Id, scheduleId, StringComparison.Ordinal));
                    if (s is null)
                    {
                        return false;
                    }

                    s.Enabled = nextEnabled;
                    s.UpdatedAt = DateTimeOffset.UtcNow;
                    if (nextEnabled)
                    {
                        s.IsCompleted = false;
                        s.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(s, DateTimeOffset.UtcNow);
                    }
                    else
                    {
                        s.NextRunAt = null;
                    }

                    return true;
                });
                if (updated)
                {
                    RefreshExplorerSchedules();
                    return true;
                }
            }
        }
        else if (TrySplitBotScheduleId(row.Id, out var botId, out var botScheduleId) && _botBridge is not null)
        {
            if (_botBridge.SetScheduleEnabled(botId, botScheduleId, nextEnabled))
            {
                RefreshExplorerSchedules();
                return true;
            }
        }

        row.IsEnabled = nextEnabled;
        NotifyStateChanged();
        return true;
    }

    /// <summary>Saves the active create/edit schedule form in <see cref="AwExplorerPanelState.Schedules"/> to persistent storage.</summary>
    public bool SaveExplorerScheduleForm()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = ExplorerState.Schedules;
        var title = state.FormTitle.Trim();
        var prompt = state.FormPrompt.Trim();
        if (title.Length == 0)
        {
            return false;
        }

        var agentId = string.IsNullOrWhiteSpace(state.FormAgentId) ? "claude" : state.FormAgentId.Trim();
        var expr = state.FormScheduleExpr.Trim();
        var editingId = state.EditingId;

        if (!string.IsNullOrWhiteSpace(editingId)
            && TrySplitBotScheduleId(editingId, out var botId, out var botScheduleId)
            && _botBridge is not null)
        {
            var bot = Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
            var existing = bot?.Schedules.FirstOrDefault(s => string.Equals(s.Id, botScheduleId, StringComparison.Ordinal));
            var schedule = existing ?? new BotSchedule { Id = botScheduleId };
            schedule.Title = title;
            schedule.Prompt = prompt;
            schedule.Kind = string.IsNullOrWhiteSpace(state.FormKind) ? "cron" : state.FormKind.Trim();
            schedule.Cron = expr;
            _botBridge.UpsertSchedule(botId, schedule);
            state.IsEditing = false;
            state.EditingId = null;
            RefreshExplorerSchedules();
            return true;
        }

        var store = EffectiveProjectScheduleStore;
        var projectId = _projects.Current?.Id;
        if (store is not null && !string.IsNullOrWhiteSpace(projectId))
        {
            var now = DateTimeOffset.UtcNow;
            var isEditProj = !string.IsNullOrWhiteSpace(editingId) && editingId.StartsWith("proj:", StringComparison.Ordinal);
            var targetId = isEditProj ? editingId!["proj:".Length..] : Guid.NewGuid().ToString("N")[..8];
            var kind = ParseProjectScheduleKind(state.FormKind);

            store.Update(doc =>
            {
                var existing = doc.Schedules.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.Ordinal));
                var schedule = existing ?? new ProjectSchedule
                {
                    Id = targetId,
                    ProjectId = projectId,
                    CreatedAt = now,
                    Enabled = true,
                };

                schedule.Title = title;
                schedule.AgentId = agentId;
                schedule.Prompt = prompt;
                schedule.Kind = kind;
                schedule.UpdatedAt = now;
                schedule.IsCompleted = false;

                switch (kind)
                {
                    case ProjectScheduleKind.Cron:
                        schedule.Cron = string.IsNullOrWhiteSpace(expr) ? "0 9 * * *" : expr;
                        schedule.TimeOfDay = null;
                        schedule.RunAt = null;
                        break;
                    case ProjectScheduleKind.Once:
                        schedule.RunAt = ProjectScheduleCalculator.TryParseRunAt(expr, TimeZoneInfo.Local, out var parsedAt)
                            ? parsedAt
                            : now.AddHours(1);
                        schedule.Cron = null;
                        schedule.TimeOfDay = null;
                        break;
                    case ProjectScheduleKind.Weekly:
                        schedule.TimeOfDay = ExtractTimeOfDayOrDefault(expr, "09:00");
                        schedule.DaysOfWeek = schedule.DaysOfWeek is { Count: > 0 } ? schedule.DaysOfWeek : [1];
                        schedule.Cron = null;
                        schedule.RunAt = null;
                        break;
                    default:
                        schedule.TimeOfDay = ExtractTimeOfDayOrDefault(expr, "09:00");
                        schedule.Cron = null;
                        schedule.RunAt = null;
                        break;
                }

                schedule.NextRunAt = ProjectScheduleCalculator.ComputeNextRun(schedule, now);
                if (existing is null)
                {
                    doc.Schedules.Add(schedule);
                }
            });

            state.IsEditing = false;
            state.EditingId = null;
            RefreshExplorerSchedules();
            return true;
        }

        var saved = state.SaveForm();
        if (saved)
        {
            NotifyStateChanged();
        }

        return saved;
    }

    /// <summary>Confirms and deletes a scheduled task from <see cref="IProjectScheduleStore"/> or <see cref="BotBridge"/>.</summary>
    public async Task<bool> DeleteExplorerScheduleAsync(AwScheduleRow row, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(row);

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var confirmed = await Dialogs.ConfirmAsync(
            isZh ? $"删除定时任务「{row.Title}」" : $"Delete Schedule \"{row.Title}\"",
            isZh ? "删除后该定时任务将不再自动触发。" : "This scheduled task will be permanently removed.",
            AppLangResources.Get(AppLangResourceKind.ExplorerDelete),
            isDanger: true,
            ct: cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return false;
        }

        if (row.Id.StartsWith("proj:", StringComparison.Ordinal))
        {
            var scheduleId = row.Id["proj:".Length..];
            EffectiveProjectScheduleStore?.TryUpdate(doc =>
                doc.Schedules.RemoveAll(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal)) > 0);
            RefreshExplorerSchedules();
            return true;
        }

        if (TrySplitBotScheduleId(row.Id, out var botId, out var botScheduleId) && _botBridge is not null)
        {
            _botBridge.RemoveSchedule(botId, botScheduleId);
            RefreshExplorerSchedules();
            return true;
        }

        RunOnUi(() =>
        {
            ExplorerState.Schedules.Schedules.Remove(row);
            NotifyStateChanged();
        });
        return true;
    }

    /// <summary>Stages a single Git change via <see cref="IGitService.StageAsync"/> and refreshes the repository group.</summary>
    public async Task StageGitChangeAsync(
        AwGitRepositoryGroup repo,
        GitChange change,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(change);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "stage",
            async ct =>
            {
                var result = await _git.StageAsync(repo.RootPath, [change.Path], ct).ConfigureAwait(false);
                var errorMessage = result.Succeeded
                    ? null
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerStage);
                await RefreshGitRepositoryCoreAsync(repo, errorMessage, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Unstages a single Git change via <see cref="IGitService.UnstageAsync"/> and refreshes the repository group.</summary>
    public async Task UnstageGitChangeAsync(
        AwGitRepositoryGroup repo,
        GitChange change,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(change);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "stage",
            async ct =>
            {
                var result = await _git.UnstageAsync(repo.RootPath, [change.Path], ct).ConfigureAwait(false);
                var errorMessage = result.Succeeded
                    ? null
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerUnstage);
                await RefreshGitRepositoryCoreAsync(repo, errorMessage, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stages all unstaged changes in <paramref name="repo"/> via <see cref="IGitService.StageAsync"/>.</summary>
    public async Task StageAllGitChangesAsync(
        AwGitRepositoryGroup repo,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "stage",
            async ct =>
            {
                var paths = repo.UnstagedChanges
                    .Select(static c => c.Path)
                    .Where(static p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (paths.Count == 0)
                {
                    await RefreshGitRepositoryCoreAsync(repo, statusMessage: null, statusIsError: false, ct).ConfigureAwait(false);
                    return;
                }

                var result = await _git.StageAsync(repo.RootPath, paths, ct).ConfigureAwait(false);
                var errorMessage = result.Succeeded
                    ? null
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerStageAll);
                await RefreshGitRepositoryCoreAsync(repo, errorMessage, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Unstages all staged changes in <paramref name="repo"/> via <see cref="IGitService.UnstageAsync"/>.</summary>
    public async Task UnstageAllGitChangesAsync(
        AwGitRepositoryGroup repo,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "stage",
            async ct =>
            {
                var paths = repo.StagedChanges
                    .Select(static c => c.Path)
                    .Where(static p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (paths.Count == 0)
                {
                    await RefreshGitRepositoryCoreAsync(repo, statusMessage: null, statusIsError: false, ct).ConfigureAwait(false);
                    return;
                }

                var result = await _git.UnstageAsync(repo.RootPath, paths, ct).ConfigureAwait(false);
                var errorMessage = result.Succeeded
                    ? null
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerUnstageAll);
                await RefreshGitRepositoryCoreAsync(repo, errorMessage, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Discards unstaged changes via <see cref="IGitService.DiscardAsync"/> (or <see cref="IGitService.DeleteUntrackedAsync"/> for untracked items).</summary>
    public async Task DiscardGitChangeAsync(
        AwGitRepositoryGroup repo,
        GitChange change,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(change);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "stage",
            async ct =>
            {
                var result = change.Kind == GitChangeKind.Untracked
                    ? await _git.DeleteUntrackedAsync(repo.RootPath, [change.Path], ct).ConfigureAwait(false)
                    : await _git.DiscardAsync(repo.RootPath, [change.Path], ct).ConfigureAwait(false);
                var errorMessage = result.Succeeded
                    ? null
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerDiscard);
                await RefreshGitRepositoryCoreAsync(repo, errorMessage, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Commits staged changes in <paramref name="repo"/> via <see cref="IGitService.CommitAsync"/> and refreshes status/history.</summary>
    public async Task CommitGitRepositoryAsync(
        AwGitRepositoryGroup repo,
        string message,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var trimmed = message?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 && !repo.IsAmendCommit)
        {
            return;
        }

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "commit",
            async ct =>
            {
                var result = repo.IsAmendCommit
                    ? await _git.AmendAsync(repo.RootPath, trimmed.Length == 0 ? null : trimmed, ct).ConfigureAwait(false)
                    : await _git.CommitAsync(repo.RootPath, trimmed, ct).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    await RefreshGitRepositoryCoreAsync(repo, statusMessage: null, statusIsError: false, ct).ConfigureAwait(false);
                    await _platformServices.Dispatcher.InvokeAsync(() =>
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        var commitLabel = AppLangResources.Get(AppLangResourceKind.ExplorerCommit);
                        repo.CommitMessage = string.Empty;
                        repo.IsAmendCommit = false;
                        repo.StatusIsError = false;
                        repo.StatusMessage = repo.RecentCommits.FirstOrDefault() is { } latest
                            ? $"{commitLabel} · {latest.ShortHash}"
                            : commitLabel;
                        NotifyStateChanged();
                    }, ct).ConfigureAwait(false);
                }
                else
                {
                    await _platformServices.Dispatcher.InvokeAsync(() =>
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        if (string.IsNullOrWhiteSpace(repo.CommitMessage))
                        {
                            repo.CommitMessage = trimmed;
                        }

                        repo.StatusIsError = true;
                        repo.StatusMessage = FormatGitFailure(result.Error, AppLangResourceKind.ExplorerCommit);
                        NotifyStateChanged();
                    }, ct).ConfigureAwait(false);
                }
            },
            cancellationToken,
            onException: async () =>
            {
                await _platformServices.Dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed && string.IsNullOrWhiteSpace(repo.CommitMessage))
                    {
                        repo.CommitMessage = trimmed;
                    }
                }, CancellationToken.None).ConfigureAwait(false);
            }).ConfigureAwait(false);
    }

    /// <summary>Pulls upstream commits for <paramref name="repo"/> via <see cref="IGitService.PullAsync"/> and refreshes status.</summary>
    public async Task PullGitRepositoryAsync(
        AwGitRepositoryGroup repo,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "pull",
            async ct =>
            {
                var result = await _git.PullAsync(repo.RootPath, ct).ConfigureAwait(false);
                var pullLabel = AppLangResources.Get(AppLangResourceKind.ExplorerPull);
                var statusMessage = result.Succeeded
                    ? (string.IsNullOrWhiteSpace(repo.Branch) ? pullLabel : $"{pullLabel} · {repo.Branch}")
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerPull);
                await RefreshGitRepositoryCoreAsync(repo, statusMessage, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Pushes commits for <paramref name="repo"/> via <see cref="IGitService.PushAsync"/> and refreshes status.</summary>
    public async Task PushGitRepositoryAsync(
        AwGitRepositoryGroup repo,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "push",
            async ct =>
            {
                var result = await _git.PushAsync(repo.RootPath, ct).ConfigureAwait(false);
                var pushLabel = AppLangResources.Get(AppLangResourceKind.ExplorerPush);
                var statusMessage = result.Succeeded
                    ? (string.IsNullOrWhiteSpace(repo.Branch) ? pushLabel : $"{pushLabel} · {repo.Branch}")
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerPush);
                await RefreshGitRepositoryCoreAsync(repo, statusMessage, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Refreshes a single <see cref="AwGitRepositoryGroup"/> from <see cref="IGitService"/> in place.</summary>
    public async Task RefreshGitRepositoryAsync(
        AwGitRepositoryGroup repo,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "refresh",
            ct => RefreshGitRepositoryCoreAsync(repo, statusMessage: null, statusIsError: false, ct),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Fetches all remotes (<c>git fetch --all --prune</c>) for <paramref name="repo"/> and refreshes status.</summary>
    public async Task FetchGitAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "fetch",
            async ct =>
            {
                var result = await _git.FetchAsync(repo.RootPath, ct).ConfigureAwait(false);
                var label = AppLangResources.Get(AppLangResourceKind.ExplorerFetch);
                var msg = result.Succeeded ? label : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerFetch);
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Creates a new local branch at HEAD and switches to it, prompting for a name if omitted.</summary>
    public async Task<bool> CreateGitBranchAsync(
        AwGitRepositoryGroup repo,
        string? branchName = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var targetName = branchName?.Trim();
        if (string.IsNullOrWhiteSpace(targetName))
        {
            targetName = await Dialogs.PromptNameAsync(
                new AwNameInputDialogRequest(
                    Title: AppLangResources.Get(AppLangResourceKind.ExplorerNewBranchTitle),
                    Placeholder: AppLangResources.Get(AppLangResourceKind.ExplorerBranchName),
                    ConfirmLabel: AppLangResources.Get(AppLangResourceKind.ExplorerNewBranch)),
                cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(targetName) || _disposed)
        {
            return false;
        }

        var trimmed = targetName.Trim();
        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "branch",
            async ct =>
            {
                var valid = await _git.IsValidBranchNameAsync(repo.RootPath, trimmed, ct).ConfigureAwait(false);
                if (!valid)
                {
                    await RefreshGitRepositoryCoreAsync(repo, $"Invalid branch name '{trimmed}'.", statusIsError: true, ct).ConfigureAwait(false);
                    return;
                }

                var result = await _git.CreateBranchAsync(repo.RootPath, trimmed, ct).ConfigureAwait(false);
                succeeded = result.Succeeded;
                var msg = result.Succeeded
                    ? $"Switched to new branch '{trimmed}'"
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerNewBranch);
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Prompts to choose a non-current local branch and deletes it via <see cref="DeleteGitBranchAsync(AwGitRepositoryGroup, string, bool, CancellationToken)"/>.</summary>
    public async Task<bool> DeleteGitBranchAsync(
        AwGitRepositoryGroup repo,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var branches = await _git.GetBranchesAsync(repo.RootPath, cancellationToken).ConfigureAwait(false);
        var choices = branches
            .Where(static b => !b.IsRemote && !b.IsCurrent)
            .Select(static b => new AwChoiceOption(b.Name, b.Name, b.ShortHash, IsDanger: true))
            .ToList();
        if (choices.Count == 0)
        {
            return false;
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var chosen = await Dialogs.AskChoiceAsync(
            AppLangResources.Get(AppLangResourceKind.ExplorerDeleteBranch),
            isZh ? "选择要删除的本地分支。" : "Select a local branch to delete.",
            choices,
            cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(chosen) || _disposed)
        {
            return false;
        }

        return await DeleteGitBranchAsync(repo, chosen, force: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes a local Git branch with confirmation (offering force delete when unmerged).</summary>
    public async Task<bool> DeleteGitBranchAsync(
        AwGitRepositoryGroup repo,
        string branchName,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(branchName))
        {
            return false;
        }

        var trimmed = branchName.Trim();
        var confirmed = await Dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.ExplorerDeleteBranchTitle, trimmed),
            AppLangResources.Format(AppLangResourceKind.ExplorerDeleteBranchDescription, trimmed),
            AppLangResources.Get(AppLangResourceKind.ExplorerDeleteBranch),
            isDanger: true,
            ct: cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return false;
        }

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "branch",
            async ct =>
            {
                var result = await _git.DeleteBranchAsync(repo.RootPath, trimmed, force, ct).ConfigureAwait(false);
                if (!result.Succeeded && !force)
                {
                    var forceConfirmed = await Dialogs.ConfirmAsync(
                        AppLangResources.Format(AppLangResourceKind.ExplorerDeleteBranchTitle, trimmed),
                        AppLangResources.Format(AppLangResourceKind.ExplorerDeleteBranchUnmerged, trimmed),
                        AppLangResources.Get(AppLangResourceKind.ExplorerDeleteBranch),
                        isDanger: true,
                        ct: ct).ConfigureAwait(false);
                    if (forceConfirmed)
                    {
                        result = await _git.DeleteBranchAsync(repo.RootPath, trimmed, force: true, ct).ConfigureAwait(false);
                    }
                }

                succeeded = result.Succeeded;
                var msg = result.Succeeded
                    ? $"Deleted branch '{trimmed}'"
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerDeleteBranch);
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Merges a branch into HEAD for <paramref name="repo"/>, prompting with a branch choice dialog if omitted.</summary>
    public async Task<bool> MergeGitBranchAsync(
        AwGitRepositoryGroup repo,
        string? branchName = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var target = await ResolveGitTargetBranchAsync(repo, branchName, isRebase: false, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(target) || _disposed)
        {
            return false;
        }

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "merge",
            async ct =>
            {
                var result = await _git.MergeAsync(repo.RootPath, target, ct).ConfigureAwait(false);
                succeeded = result.Succeeded;
                var msg = result.Succeeded
                    ? $"Merged '{target}' into '{repo.Branch}'"
                    : (string.IsNullOrWhiteSpace(result.Error) ? $"Merge '{target}' failed." : result.Error);
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Rebases the current branch onto <paramref name="ontoRef"/>, prompting with a branch choice dialog if omitted.</summary>
    public async Task<bool> RebaseGitBranchAsync(
        AwGitRepositoryGroup repo,
        string? ontoRef = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var target = await ResolveGitTargetBranchAsync(repo, ontoRef, isRebase: true, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(target) || _disposed)
        {
            return false;
        }

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "rebase",
            async ct =>
            {
                var result = await _git.RebaseAsync(repo.RootPath, target, ct).ConfigureAwait(false);
                succeeded = result.Succeeded;
                var msg = result.Succeeded
                    ? $"Rebased '{repo.Branch}' onto '{target}'"
                    : (string.IsNullOrWhiteSpace(result.Error) ? $"Rebase onto '{target}' failed." : result.Error);
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Stashes working-tree and untracked changes in <paramref name="repo"/> via <see cref="IGitService.StashAsync"/>.</summary>
    public async Task<bool> StashGitAsync(
        AwGitRepositoryGroup repo,
        string? message = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "stash",
            async ct =>
            {
                var result = await _git.StashAsync(repo.RootPath, message, ct).ConfigureAwait(false);
                succeeded = result.Succeeded;
                var msg = result.Succeeded
                    ? AppLangResources.Get(AppLangResourceKind.ExplorerStash)
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerStash);
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Applies and drops the latest stash entry in <paramref name="repo"/> via <see cref="IGitService.StashPopAsync"/>.</summary>
    public async Task<bool> StashPopGitAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "stash",
            async ct =>
            {
                var result = await _git.StashPopAsync(repo.RootPath, ct).ConfigureAwait(false);
                succeeded = result.Succeeded;
                var msg = result.Succeeded
                    ? AppLangResources.Get(AppLangResourceKind.ExplorerStashPop)
                    : FormatGitFailure(result.Error, AppLangResourceKind.ExplorerStashPop);
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Continues an in-progress merge, rebase, cherry-pick, or revert in <paramref name="repo"/>.</summary>
    public async Task<bool> ContinueGitOperationAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "continue",
            async ct =>
            {
                var opState = await _git.GetOperationStateAsync(repo.RootPath, ct).ConfigureAwait(false);
                var result = opState.Kind switch
                {
                    GitOperationKind.Merge => await _git.MergeContinueAsync(repo.RootPath, ct).ConfigureAwait(false),
                    GitOperationKind.Rebase => await _git.RebaseContinueAsync(repo.RootPath, ct).ConfigureAwait(false),
                    GitOperationKind.CherryPick => await _git.CherryPickContinueAsync(repo.RootPath, ct).ConfigureAwait(false),
                    GitOperationKind.Revert => await _git.RevertContinueAsync(repo.RootPath, ct).ConfigureAwait(false),
                    _ => new GitCommandResult(false, "No resumable Git operation in progress."),
                };
                succeeded = result.Succeeded;
                var msg = result.Succeeded ? $"Continued {opState.Kind}" : (result.Error ?? $"Failed to continue {opState.Kind}.");
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Aborts an in-progress merge, rebase, cherry-pick, revert, squash-merge, or bisect in <paramref name="repo"/>.</summary>
    public async Task<bool> AbortGitOperationAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "abort",
            async ct =>
            {
                var opState = await _git.GetOperationStateAsync(repo.RootPath, ct).ConfigureAwait(false);
                var result = opState.Kind switch
                {
                    GitOperationKind.Merge => await _git.MergeAbortAsync(repo.RootPath, ct).ConfigureAwait(false),
                    GitOperationKind.Rebase => await _git.RebaseAbortAsync(repo.RootPath, ct).ConfigureAwait(false),
                    GitOperationKind.CherryPick => await _git.CherryPickAbortAsync(repo.RootPath, ct).ConfigureAwait(false),
                    GitOperationKind.Revert => await _git.RevertAbortAsync(repo.RootPath, ct).ConfigureAwait(false),
                    GitOperationKind.SquashMerge => await _git.SquashMergeAbortAsync(repo.RootPath, ct).ConfigureAwait(false),
                    GitOperationKind.Bisect => await _git.BisectResetAsync(repo.RootPath, ct).ConfigureAwait(false),
                    _ => new GitCommandResult(false, "No Git operation in progress to abort."),
                };
                succeeded = result.Succeeded;
                var msg = result.Succeeded ? $"Aborted {opState.Kind}" : (result.Error ?? $"Failed to abort {opState.Kind}.");
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Skips the current commit during an in-progress rebase (<c>git rebase --skip</c>).</summary>
    public async Task<bool> SkipGitRebaseAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "rebase",
            async ct =>
            {
                var result = await _git.RebaseSkipAsync(repo.RootPath, ct).ConfigureAwait(false);
                succeeded = result.Succeeded;
                var msg = result.Succeeded ? "Skipped rebase commit" : (result.Error ?? "Failed to skip rebase commit.");
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Resolves a conflicted file by taking our version and staging it.</summary>
    public async Task<bool> ResolveGitConflictOursAsync(
        AwGitRepositoryGroup repo,
        string path,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "conflict",
            async ct =>
            {
                var result = await _git.ResolveConflictUseOursAsync(repo.RootPath, path, ct).ConfigureAwait(false);
                succeeded = result.Succeeded;
                var msg = result.Succeeded ? $"Resolved '{path}' (Ours)" : (result.Error ?? "Failed to resolve conflict.");
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Resolves a conflicted file by taking their version and staging it.</summary>
    public async Task<bool> ResolveGitConflictTheirsAsync(
        AwGitRepositoryGroup repo,
        string path,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "conflict",
            async ct =>
            {
                var result = await _git.ResolveConflictUseTheirsAsync(repo.RootPath, path, ct).ConfigureAwait(false);
                succeeded = result.Succeeded;
                var msg = result.Succeeded ? $"Resolved '{path}' (Theirs)" : (result.Error ?? "Failed to resolve conflict.");
                await RefreshGitRepositoryCoreAsync(repo, msg, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Opens a conflicted file in an editable diff view comparing Theirs against the current working-tree file.</summary>
    public async Task<DockPane?> OpenGitConflictMergeAsync(
        AwGitRepositoryGroup repo,
        string path,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var fullPath = Path.GetFullPath(Path.Combine(repo.RootPath, path.Replace('/', Path.DirectorySeparatorChar)));
        var versions = await _git.GetConflictVersionsAsync(repo.RootPath, path, cancellationToken).ConfigureAwait(false);
        if (versions is null)
        {
            return OpenFileTab(fullPath);
        }

        return OpenDiffTab(fullPath, versions.TheirsText, versions.WorkingText, canEditModified: true);
    }

    /// <summary>Confirms and discards unstaged changes in <paramref name="repo"/> (tracked, untracked, or both when <paramref name="untrackedOnly"/> is null).</summary>
    public async Task<bool> DiscardGitGroupAsync(
        AwGitRepositoryGroup repo,
        bool? untrackedOnly = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        var matching = untrackedOnly switch
        {
            true => repo.UnstagedChanges.Where(static c => c.Kind == GitChangeKind.Untracked).ToList(),
            false => repo.UnstagedChanges.Where(static c => c.Kind != GitChangeKind.Untracked).ToList(),
            null => repo.UnstagedChanges.ToList(),
        };
        if (matching.Count == 0)
        {
            return false;
        }

        var isUntrackedGroup = untrackedOnly == true;
        var confirmed = await Dialogs.ConfirmAsync(
            AppLangResources.Format(
                isUntrackedGroup ? AppLangResourceKind.ExplorerDeleteUntrackedManyTitle : AppLangResourceKind.ExplorerDiscardManyTitle,
                matching.Count),
            AppLangResources.Get(
                isUntrackedGroup ? AppLangResourceKind.ExplorerDeleteUntrackedDescription : AppLangResourceKind.ExplorerDiscardDescription),
            AppLangResources.Get(
                isUntrackedGroup ? AppLangResourceKind.ExplorerDeleteAllUntracked : AppLangResourceKind.ExplorerDiscardAll),
            isDanger: true,
            ct: cancellationToken).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return false;
        }

        var succeeded = false;
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "discard",
            async ct =>
            {
                var tracked = matching
                    .Where(static c => c.Kind != GitChangeKind.Untracked)
                    .Select(static c => c.Path)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                var untracked = matching
                    .Where(static c => c.Kind == GitChangeKind.Untracked)
                    .Select(static c => c.Path)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                string? error = null;
                if (tracked.Count > 0)
                {
                    var r1 = await _git.DiscardAsync(repo.RootPath, tracked, ct).ConfigureAwait(false);
                    if (!r1.Succeeded)
                    {
                        error = FormatGitFailure(r1.Error, AppLangResourceKind.ExplorerDiscard);
                    }
                }

                if (untracked.Count > 0)
                {
                    var r2 = await _git.DeleteUntrackedAsync(repo.RootPath, untracked, ct).ConfigureAwait(false);
                    if (!r2.Succeeded && error is null)
                    {
                        error = FormatGitFailure(r2.Error, AppLangResourceKind.ExplorerDeleteUntracked);
                    }
                }

                succeeded = error is null;
                await RefreshGitRepositoryCoreAsync(repo, error, statusIsError: error is not null, ct).ConfigureAwait(false);
                await ReloadCleanOpenFileTabsAsync(ct).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return succeeded;
    }

    /// <summary>Loads the list of files changed in <paramref name="commitHash"/> and populates the matching <see cref="AwGitCommitEntry"/>.</summary>
    public async Task<IReadOnlyList<GitCommitFile>> LoadGitCommitFilesAsync(
        AwGitRepositoryGroup repo,
        string commitHash,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(commitHash))
        {
            return [];
        }

        var entry = repo.CommitEntries.FirstOrDefault(c => string.Equals(c.Hash, commitHash, StringComparison.Ordinal));
        if (entry is not null)
        {
            RunOnUi(() => entry.IsLoadingFiles = true);
        }

        try
        {
            var files = await _git.GetCommitFilesAsync(repo.RootPath, commitHash, cancellationToken).ConfigureAwait(false);
            if (entry is not null)
            {
                await _platformServices.Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    entry.ChangedFiles.Clear();
                    foreach (var file in files)
                    {
                        entry.ChangedFiles.Add(AwGitChangeEntry.FromGitCommitFile(file, repo.RootPath));
                    }

                    entry.IsLoadingFiles = false;
                    NotifyStateChanged();
                }, cancellationToken).ConfigureAwait(false);
            }

            return files;
        }
        finally
        {
            if (entry is not null && entry.IsLoadingFiles)
            {
                RunOnUi(() => entry.IsLoadingFiles = false);
            }
        }
    }

    /// <summary>Opens a read-only diff tab for one file changed by <paramref name="commitHash"/>.</summary>
    public async Task<DockPane?> OpenGitCommitFileDiffAsync(
        AwGitRepositoryGroup repo,
        string commitHash,
        GitCommitFile file,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(file);

        var pair = await _git.GetFileDiffPairAsync(
            repo.RootPath,
            file.Path,
            staged: false,
            originalPath: file.OriginalPath,
            commit: commitHash,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        string original;
        string modified;
        if (pair is not null)
        {
            original = pair.OriginalText;
            modified = pair.ModifiedText;
        }
        else
        {
            var before = await _git.ReadObjectTextAsync(repo.RootPath, $"{commitHash}~1", file.OriginalPath ?? file.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
            var after = await _git.ReadObjectTextAsync(repo.RootPath, commitHash, file.Path, cancellationToken: cancellationToken).ConfigureAwait(false);
            original = before.Status == GitObjectReadStatus.Found ? before.Text ?? string.Empty : string.Empty;
            modified = after.Status == GitObjectReadStatus.Found ? after.Text ?? string.Empty : string.Empty;
        }

        var fullPath = Path.GetFullPath(Path.Combine(repo.RootPath, file.Path.Replace('/', Path.DirectorySeparatorChar)));
        return OpenDiffTab(fullPath, original, modified, canEditModified: false);
    }

    /// <summary>Opens a read-only diff tab for one <see cref="AwGitChangeEntry"/> inside a commit.</summary>
    public Task<DockPane?> OpenGitCommitFileDiffAsync(
        AwGitRepositoryGroup repo,
        string commitHash,
        AwGitChangeEntry file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return OpenGitCommitFileDiffAsync(repo, commitHash, new GitCommitFile(file.Path, file.Kind, file.OriginalPath), cancellationToken);
    }

    /// <summary>Appends the next page of commit history onto <paramref name="repo"/> via <see cref="IGitService.GetLogPageAsync"/>.</summary>
    public async Task<int> LoadMoreGitCommitsAsync(
        AwGitRepositoryGroup repo,
        int pageSize = 20,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);

        if (repo.IsLoadingMoreCommits)
        {
            return 0;
        }

        var skip = repo.RecentCommits.Count;
        RunOnUi(() => repo.IsLoadingMoreCommits = true);
        try
        {
            var page = await _git.GetLogPageAsync(repo.RootPath, Math.Max(1, pageSize), skip, cancellationToken).ConfigureAwait(false);
            var added = 0;
            await _platformServices.Dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                var seen = new HashSet<string>(repo.RecentCommits.Select(static c => c.Hash), StringComparer.Ordinal);
                foreach (var commit in page)
                {
                    if (seen.Add(commit.Hash))
                    {
                        repo.RecentCommits.Add(commit);
                        added++;
                    }
                }

                repo.CanLoadMoreCommits = page.Count >= pageSize;
                repo.IsLoadingMoreCommits = false;
                NotifyStateChanged();
            }, cancellationToken).ConfigureAwait(false);
            return added;
        }
        finally
        {
            if (!_disposed && repo.IsLoadingMoreCommits)
            {
                RunOnUi(() => repo.IsLoadingMoreCommits = false);
            }
        }
    }

    /// <summary>Executes real full-text project search via <see cref="IFileSearchService"/> into <see cref="ExplorerState"/>.</summary>
    public async Task SearchInProjectAsync(string query, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ExplorerState.SearchQuery = query ?? string.Empty;
        ExplorerState.SearchResults.Clear();
        ExplorerState.SearchError = null;
        ExplorerState.IsSearchTruncated = false;

        var root = ExplorerState.ProjectPath;
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            ExplorerState.IsSearching = false;
            NotifyStateChanged();
            return;
        }

        if (ExplorerState.SearchUseRegex)
        {
            try
            {
                var testOptions = ExplorerState.SearchCaseSensitive
                    ? RegexOptions.CultureInvariant
                    : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
                _ = new Regex(query, testOptions, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException ex)
            {
                ExplorerState.SearchError = ex.Message;
                ExplorerState.IsSearching = false;
                NotifyStateChanged();
                return;
            }
        }

        ExplorerState.IsSearching = true;
        NotifyStateChanged();

        try
        {
            var excludeRaw = string.IsNullOrWhiteSpace(ExplorerState.SearchExcludeGlob)
                ? null
                : ExplorerState.SearchExcludeGlob.Trim();
            var excludeGlobs = ParseSearchGlobs(excludeRaw);
            var options = new ContentSearchOptions(
                CaseSensitive: ExplorerState.SearchCaseSensitive,
                WholeWord: ExplorerState.SearchWholeWord,
                UseRegex: ExplorerState.SearchUseRegex,
                IncludeGlob: string.IsNullOrWhiteSpace(ExplorerState.SearchIncludeGlob) ? null : ExplorerState.SearchIncludeGlob.Trim(),
                ExcludeGlob: excludeRaw);

            var byFile = new Dictionary<string, List<AwSearchResultMatch>>(StringComparer.OrdinalIgnoreCase);
            var count = 0;
            var truncated = false;

            await foreach (var match in _fileSearch.SearchContentAsync(
                root,
                query,
                options,
                onTruncated: flag =>
                {
                    if (flag)
                    {
                        truncated = true;
                    }
                },
                cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                var rel = Path.GetRelativePath(root, match.FilePath).Replace('\\', '/');
                if (MatchesAnyGlob(excludeGlobs, rel))
                {
                    continue;
                }

                var matchLen = match.MatchLength > 0 ? match.MatchLength : query.Length;
                if (!byFile.TryGetValue(match.FilePath, out var list))
                {
                    list = [];
                    byFile[match.FilePath] = list;
                }

                list.Add(new AwSearchResultMatch(match.FilePath, rel, match.Line, match.Column, match.LineText, match.Column, matchLen));
                if (++count >= MaxSearchMatches)
                {
                    truncated = true;
                    break;
                }
            }

            foreach (var (filePath, matches) in byFile)
            {
                var rel = Path.GetRelativePath(root, filePath).Replace('\\', '/');
                ExplorerState.SearchResults.Add(new AwSearchResultGroup(filePath, rel, matches));
            }

            ExplorerState.IsSearchTruncated = truncated;
        }
        catch (ArgumentException ex)
        {
            ExplorerState.SearchError = ex.Message;
        }
        finally
        {
            ExplorerState.IsSearching = false;
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Searches files by name across the entire workspace on disk (beyond depth 3, skipping <c>.git</c>,
    /// <c>node_modules</c>, <c>bin</c>, and <c>obj</c>) and updates <see cref="AwExplorerPanelState.NameSearchResults"/>.
    /// </summary>
    public async Task<IReadOnlyList<AwFileTreeNode>> SearchFilesByNameAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var root = ExplorerState.ProjectPath;
        var trimmed = query?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
        {
            RunOnUi(() =>
            {
                ExplorerState.NameSearchResults.Clear();
                NotifyStateChanged();
            });
            return [];
        }

        var statusByFullPath = BuildCurrentGitStatusMap();
        var results = new List<AwFileTreeNode>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        await foreach (var entry in _fileSearch.SearchNamesAsync(root, trimmed, cancellationToken).ConfigureAwait(false))
        {
            var full = Path.GetFullPath(entry.FullPath);
            if (!seen.Add(full))
            {
                continue;
            }

            var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
            if (IsIgnoredWorkspaceRelativePath(rel))
            {
                continue;
            }

            statusByFullPath.TryGetValue(full, out var letter);
            results.Add(new AwFileTreeNode(full, entry.Name, rel, entry.IsDirectory, depth: 0, gitStatusLetter: letter));
            if (results.Count >= 200)
            {
                break;
            }
        }

        await _platformServices.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            ExplorerState.NameSearchResults.Clear();
            foreach (var node in results)
            {
                ExplorerState.NameSearchResults.Add(node);
            }

            NotifyStateChanged();
        }, cancellationToken).ConfigureAwait(false);

        return results;
    }

    /// <summary>
    /// Replaces all current Explorer content-search matches across matched files with dry-run confirmation,
    /// dirty-tab skipping, atomic writes, undo capture, and clean open-tab reloads.
    /// </summary>
    public Task<int> ReplaceAllInExplorerAsync(
        string replaceText,
        CancellationToken cancellationToken = default,
        bool confirm = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var targetFiles = ExplorerState.SearchResults
            .Select(static g => g.FilePath)
            .Where(static p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Distinct(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return ExecuteReplaceCoreAsync(targetFiles, replaceText, confirm, cancellationToken);
    }

    /// <summary>
    /// Replaces all matches of the active search query inside a single file <paramref name="filePath"/>
    /// with dry-run confirmation, dirty-tab protection, atomic write, undo capture, and clean tab reload.
    /// </summary>
    public Task<int> ReplaceInFileAsync(
        string filePath,
        string? replaceText = null,
        CancellationToken cancellationToken = default,
        bool confirm = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return Task.FromResult(0);
        }

        return ExecuteReplaceCoreAsync([Path.GetFullPath(filePath)], replaceText ?? ExplorerState.SearchReplaceText, confirm, cancellationToken);
    }

    /// <summary>Restores the pre-replace file contents captured by the most recent global or per-file replace.</summary>
    public async Task<int> UndoLastReplaceAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_replaceUndoStack.Count == 0)
        {
            return 0;
        }

        var entry = _replaceUndoStack.Pop();
        var dirtyPaths = CollectDirtyOpenFilePaths();
        var restoredFiles = new List<(string FilePath, string Content)>();
        var skippedDirty = new List<string>();

        await Task.Run(() =>
        {
            foreach (var (filePath, originalContent) in entry.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(filePath);
                if (dirtyPaths.Contains(full))
                {
                    skippedDirty.Add(Path.GetFileName(full));
                    continue;
                }

                try
                {
                    WriteTextAtomically(full, originalContent);
                    restoredFiles.Add((full, originalContent));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        ReloadCleanOpenFileTabs(restoredFiles);

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        RunOnUi(() =>
        {
            ExplorerState.CanUndoLastReplace = _replaceUndoStack.Count > 0;
            ExplorerState.LastReplaceSummary = skippedDirty.Count > 0
                ? (isZh
                    ? $"已撤销 {restoredFiles.Count} 个文件（跳过 {skippedDirty.Count} 个未保存标签页）。"
                    : $"Restored {restoredFiles.Count} file(s); skipped {skippedDirty.Count} unsaved tab(s).")
                : (isZh
                    ? $"已撤销 {restoredFiles.Count} 个文件的替换。"
                    : $"Restored {restoredFiles.Count} file(s).");
            NotifyStateChanged();
        });

        if (!string.IsNullOrWhiteSpace(ExplorerState.SearchQuery))
        {
            await SearchInProjectAsync(ExplorerState.SearchQuery, cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(ExplorerState.ProjectPath))
        {
            await RefreshExplorerAsync(ExplorerState.ProjectPath, cancellationToken).ConfigureAwait(false);
        }

        return restoredFiles.Count;
    }

    /// <summary>Lists branches for <paramref name="repo"/> via <see cref="IGitService"/> and opens the QuickJump switcher.</summary>
    public async Task OpenGitBranchSwitcherAsync(AwGitRepositoryGroup repo, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(repo);
        if (string.IsNullOrWhiteSpace(repo.RootPath))
        {
            return;
        }

        var branches = await _git.GetBranchesAsync(repo.RootPath, cancellationToken).ConfigureAwait(false);
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var category = isZh ? $"切换分支 · {repo.DisplayName}" : $"Switch Branch · {repo.DisplayName}";
        var items = new List<QuickJumpItem>(branches.Count);

        foreach (var branch in branches)
        {
            var captured = branch;
            items.Add(new QuickJumpItem(
                Id: "git-branch:" + repo.RootPath + ":" + branch.Name,
                Title: branch.Name,
                Subtitle: string.IsNullOrWhiteSpace(branch.ShortHash)
                    ? (branch.IsRemote ? "remote" : "local")
                    : $"{(branch.IsRemote ? "remote" : "local")} · {branch.ShortHash}",
                Category: category,
                Kind: QuickJumpItemKind.Command,
                Badge: branch.IsCurrent ? (isZh ? "当前" : "Current") : null,
                Keywords: $"{branch.Name} {branch.ShortHash} {branch.Upstream}",
                Execute: () =>
                {
                    RefreshQuickJumpSources();
                    _ = SwitchGitBranchCoreAsync(repo, captured);
                }));
        }

        if (items.Count == 0)
        {
            items.Add(new QuickJumpItem(
                Id: "git-branch:empty",
                Title: isZh ? "未检测到可切换分支" : "No branches found",
                Subtitle: repo.RootPath,
                Category: category,
                Kind: QuickJumpItemKind.Command,
                Execute: RefreshQuickJumpSources));
        }

        RunOnUi(() =>
        {
            QuickJumpState.SetItems(items);
            QuickJumpState.Open(commandMode: false);
            NotifyStateChanged();
        });
    }

    private async Task SwitchGitBranchCoreAsync(AwGitRepositoryGroup repo, GitBranch branch)
    {
        if (_disposed || branch.IsCurrent)
        {
            return;
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        await RunGitRepositoryActionAsync(
            repo,
            busyAction: "switch",
            async ct =>
            {
                var result = await _git.SwitchBranchAsync(repo.RootPath, branch.Name, branch.IsRemote, ct).ConfigureAwait(false);
                var message = result.Succeeded
                    ? (isZh ? $"已切换到 {branch.Name}" : $"Switched to {branch.Name}")
                    : (string.IsNullOrWhiteSpace(result.Error) ? "Failed to switch branch." : result.Error);
                await RefreshGitRepositoryCoreAsync(repo, statusMessage: message, statusIsError: !result.Succeeded, ct).ConfigureAwait(false);
                if (result.Succeeded && !string.IsNullOrWhiteSpace(ExplorerState.ProjectPath))
                {
                    await RefreshExplorerFilesAsync(ct).ConfigureAwait(false);
                }
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Opens the native file picker and copies selected files into the active project root.</summary>
    public async Task<int> UploadFilesToProjectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var targetDir = !string.IsNullOrWhiteSpace(ExplorerState.ProjectPath)
            ? ExplorerState.ProjectPath
            : _projects.Current?.Path;
        if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            return 0;
        }

        if (!_platformServices.StoragePicker.IsSupported)
        {
            return 0;
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var picked = await _platformServices.StoragePicker.OpenFilesAsync(
            new AwAUI.Platform.FilePickerOptions
            {
                Title = isZh ? "选择要导入到项目的文件" : "Select files to copy into project",
                AllowMultiple = true,
            },
            cancellationToken).ConfigureAwait(false);

        if (picked.Count == 0)
        {
            return 0;
        }

        var copied = 0;
        foreach (var file in picked)
        {
            var sourcePath = file?.Path;
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            {
                continue;
            }

            try
            {
                var fileName = Path.GetFileName(sourcePath);
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    continue;
                }

                var destPath = Path.Combine(targetDir, fileName);
                if (string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (File.Exists(destPath))
                {
                    var stem = Path.GetFileNameWithoutExtension(fileName);
                    var ext = Path.GetExtension(fileName);
                    var suffix = 1;
                    while (File.Exists(destPath))
                    {
                        destPath = Path.Combine(targetDir, $"{stem}-{suffix++}{ext}");
                    }
                }

                File.Copy(sourcePath, destPath, overwrite: false);
                copied++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (copied > 0)
        {
            await RefreshExplorerAsync(targetDir, cancellationToken).ConfigureAwait(false);
        }

        return copied;
    }

    /// <summary>
    /// Copies dropped local files or folders into <paramref name="targetDir"/>, prompting via
    /// <see cref="AwDialogCoordinator.AskFileConflictAsync"/> on filename collisions (honoring Overwrite,
    /// Skip, Keep Both, Cancel, and Apply to All) and refreshing the Explorer tree afterward.
    /// </summary>
    public async Task<int> UploadDroppedFilesToDirectoryAsync(
        IReadOnlyList<string> paths,
        string targetDir,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (paths is null || paths.Count == 0 || string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
        {
            return 0;
        }

        var pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var fullTargetDir = Path.GetFullPath(targetDir);
        AwFileConflictAction? applyToAllAction = null;
        var copied = 0;

        for (var i = 0; i < paths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourcePath = paths[i];
            if (string.IsNullOrWhiteSpace(sourcePath))
            {
                continue;
            }

            var isDirectory = Directory.Exists(sourcePath);
            if (!isDirectory && !File.Exists(sourcePath))
            {
                continue;
            }

            var trimmedSource = sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var entryName = Path.GetFileName(trimmedSource);
            if (string.IsNullOrWhiteSpace(entryName))
            {
                continue;
            }

            var fullSource = Path.GetFullPath(trimmedSource);
            var destPath = Path.Combine(fullTargetDir, entryName);
            if (string.Equals(fullSource, Path.GetFullPath(destPath), pathComparison))
            {
                continue;
            }

            if (isDirectory && fullTargetDir.StartsWith(fullSource + Path.DirectorySeparatorChar, pathComparison))
            {
                continue;
            }

            var hasCollision = isDirectory ? Directory.Exists(destPath) : File.Exists(destPath);
            var overwrite = false;
            if (hasCollision)
            {
                var action = applyToAllAction;
                if (action is null)
                {
                    var decision = await Dialogs.AskFileConflictAsync(
                        entryName,
                        allowApplyToAll: paths.Count - i > 1,
                        targetFolderDisplay: fullTargetDir,
                        ct: cancellationToken).ConfigureAwait(false);
                    action = decision.Action;
                    if (decision.ApplyToAll && decision.Action != AwFileConflictAction.Cancel)
                    {
                        applyToAllAction = decision.Action;
                    }
                }

                if (action == AwFileConflictAction.Cancel)
                {
                    break;
                }

                if (action == AwFileConflictAction.Skip)
                {
                    continue;
                }

                if (action == AwFileConflictAction.KeepBoth)
                {
                    destPath = BuildNonCollidingDestinationPath(fullTargetDir, entryName, isDirectory);
                }
                else if (action == AwFileConflictAction.Overwrite)
                {
                    overwrite = true;
                }
            }

            try
            {
                if (isDirectory)
                {
                    CopyDirectoryRecursive(fullSource, destPath, overwrite);
                }
                else
                {
                    File.Copy(fullSource, destPath, overwrite);
                }

                copied++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (copied > 0)
        {
            var explorerRoot = !string.IsNullOrWhiteSpace(ExplorerState.ProjectPath)
                ? ExplorerState.ProjectPath
                : fullTargetDir;
            _quickJumpFileIndexCache.TryRemove(Path.GetFullPath(explorerRoot), out _);
            await RefreshExplorerAsync(explorerRoot, cancellationToken).ConfigureAwait(false);
        }

        return copied;
    }

    private static string BuildNonCollidingDestinationPath(string targetDir, string entryName, bool isDirectory)
    {
        var stem = isDirectory ? entryName : Path.GetFileNameWithoutExtension(entryName);
        var ext = isDirectory ? string.Empty : Path.GetExtension(entryName);
        var suffix = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(targetDir, $"{stem}-{suffix++}{ext}");
        }
        while (isDirectory ? Directory.Exists(candidate) : File.Exists(candidate));

        return candidate;
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir, bool overwrite)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var destSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
            CopyDirectoryRecursive(subDir, destSubDir, overwrite);
        }
    }

    /// <summary>Persists language to <see cref="ISettingsStore"/> and updates <see cref="AppLangResources"/> immediately.</summary>
    public void SetLanguage(string language)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(language))
        {
            return;
        }

        AppLangResources.SetLanguage(language);
        var resolved = AppLangResources.CurrentLanguage;
        if (!string.Equals(_settings.Current.Appearance.Language, resolved, StringComparison.Ordinal))
        {
            _settings.Update(s => s.Appearance.Language = resolved);
        }

        NotifyStateChanged();
    }

    /// <summary>Persists theme mode (<c>system</c> / <c>light</c> / <c>dark</c>) via <see cref="AwThemeService"/> &amp; <see cref="ISettingsStore"/>.</summary>
    public void SetTheme(string theme)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _themeService.SetTheme(theme);
        SyncTerminalTheme();
        NotifyStateChanged();
    }

    /// <summary>Persists accent preset via <see cref="AwThemeService"/> &amp; <see cref="ISettingsStore"/>.</summary>
    public void SetAccent(ArcAccentPreset preset)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _themeService.SetAccent(preset);
        NotifyStateChanged();
    }

    /// <summary>Persists UI density (<c>compact</c> / <c>comfortable</c>) via <see cref="AwThemeService"/> &amp; <see cref="ISettingsStore"/>.</summary>
    public void SetDensity(string density)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _themeService.SetDensity(density);
        NotifyStateChanged();
    }

    public void OpenSettings(string section = "general")
    {
        SettingsSection = string.IsNullOrWhiteSpace(section) ? "general" : section;
        IsSettingsOpen = true;
        CloseTransientPopovers();
        NotifyStateChanged();
    }

    public void CloseSettings()
    {
        if (!IsSettingsOpen)
        {
            return;
        }

        IsSettingsOpen = false;
        NotifyStateChanged();
    }

    public void OpenPluginMarketplace()
    {
        IsSettingsOpen = false;
        SidebarState.IsBotMode = false;
        IsPluginMarketplaceMode = true;
        SidebarState.IsPluginMarketplaceActive = true;
        CloseTransientPopovers();
        NotifyStateChanged();
    }

    public void ClosePluginMarketplace()
    {
        if (!IsPluginMarketplaceMode && !SidebarState.IsPluginMarketplaceActive)
        {
            return;
        }

        IsPluginMarketplaceMode = false;
        SidebarState.IsPluginMarketplaceActive = false;
        NotifyStateChanged();
    }

    public void TogglePluginMarketplace()
    {
        if (IsPluginMarketplaceMode)
        {
            ClosePluginMarketplace();
        }
        else
        {
            OpenPluginMarketplace();
        }
    }

    public async Task PromptCustomizeDeviceAppearanceAsync(AwDeviceEntry device, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(device);

        var deviceKey = ResolveDeviceKey(device);
        var current = _projects.GetDeviceAppearance(deviceKey);
        var result = await Dialogs.ShowAppearanceAsync(
            new AwAppearanceDialogRequest(
                EntityName: device.Name,
                Subtitle: AwDeviceSwitcherView.LocalizeSubtitle(device),
                InitialColor: current?.Color ?? device.BackgroundHex,
                InitialIcon: current?.Icon,
                InitialImagePath: ResolveProjectIconPath(current?.Image),
                IsDevice: true),
            cancellationToken).ConfigureAwait(false);

        if (result is null || _disposed)
        {
            return;
        }

        var storedImage = StoreIconImageIfNeeded(result.ImagePath, current?.Image, "device-" + device.Id);
        _projects.SetDeviceAppearance(deviceKey, result.Color, result.Icon, storedImage);
        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            NotifyStateChanged();
        });
    }

    public void OpenLauncher()
    {
        IsLauncherOpen = true;
        IsAccountMenuOpen = false;
        IsRunConfigsOpen = false;
        NotifyStateChanged();
    }

    public void CloseLauncher()
    {
        if (!IsLauncherOpen && !IsAgentLaunchPanelOpen)
        {
            return;
        }

        IsLauncherOpen = false;
        IsAgentLaunchPanelOpen = false;
        NotifyStateChanged();
    }

    public void ToggleRunConfigs()
    {
        IsRunConfigsOpen = !IsRunConfigsOpen;
        if (IsRunConfigsOpen)
        {
            IsLauncherOpen = false;
            IsAccountMenuOpen = false;
        }

        NotifyStateChanged();
    }

    public void CloseRunConfigs()
    {
        if (!IsRunConfigsOpen)
        {
            return;
        }

        IsRunConfigsOpen = false;
        NotifyStateChanged();
    }

    public async Task RescanAgentsAsync(CancellationToken cancellationToken = default)
    {
        if (_agentScanner is null)
        {
            return;
        }

        await _agentScanner.ScanAsync(cancellationToken).ConfigureAwait(false);
        RunOnUi(NotifyStateChanged);
    }

    public async Task PromptAndOpenFileAsync(CancellationToken cancellationToken = default)
    {
        if (!_platformServices.StoragePicker.IsSupported)
        {
            return;
        }

        var file = await _platformServices.StoragePicker.OpenFileAsync(
            new AwAUI.Platform.FilePickerOptions
            {
                Title = AppLangResources.Get(AppLangResourceKind.OpenFileMenu),
                AllowMultiple = false,
            },
            cancellationToken).ConfigureAwait(false);

        if (file?.Path is { Length: > 0 } path)
        {
            RunOnUi(() => OpenFileTab(path));
        }
    }

    public void OpenAgentLaunchPanel(string agentId)
    {
        LauncherAgentId = string.IsNullOrWhiteSpace(agentId) ? "claude" : agentId;
        IsLauncherOpen = false;
        IsAgentLaunchPanelOpen = true;
        NotifyStateChanged();
    }

    public void OpenAccountMenu()
    {
        IsAccountMenuOpen = !IsAccountMenuOpen;
        IsLauncherOpen = false;
        NotifyStateChanged();
    }

    public void CloseAccountMenu()
    {
        if (!IsAccountMenuOpen)
        {
            return;
        }

        IsAccountMenuOpen = false;
        NotifyStateChanged();
    }

    public void OpenQrPairing()
    {
        IsAccountMenuOpen = false;
        IsQrPairingOpen = true;
        NotifyStateChanged();
    }

    public void CloseQrPairing()
    {
        if (!IsQrPairingOpen)
        {
            return;
        }

        IsQrPairingOpen = false;
        NotifyStateChanged();
    }

    public void OpenOnboarding()
    {
        AwOnboardingStyles.EnsureRegistered();
        IsOnboardingOpen = true;
        CloseTransientPopovers();
        NotifyStateChanged();
    }

    public void CloseOnboarding()
    {
        if (!IsOnboardingOpen)
        {
            return;
        }

        IsOnboardingOpen = false;
        NotifyStateChanged();
    }

    public async Task LaunchOnboardingFirstSessionAsync(
        AwOnboardingLaunchRequest request,
        bool closeOnboarding = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_disposed)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(request.LayoutPreset))
        {
            LayoutState.ApplyPreset(request.LayoutPreset);
        }

        var targetProjectId = request.ProjectId;
        if (string.IsNullOrWhiteSpace(targetProjectId)
            && !string.IsNullOrWhiteSpace(request.ProjectPath)
            && Directory.Exists(request.ProjectPath))
        {
            var project = await AddProjectAsync(request.ProjectPath, request.ProjectName, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            targetProjectId = project.Id;
        }

        if (!string.IsNullOrWhiteSpace(targetProjectId))
        {
            await SelectProjectAsync(targetProjectId, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(request.BackendRef) && !string.IsNullOrWhiteSpace(request.AgentId))
            {
                _projects.SetProjectAgentBackend(targetProjectId, request.AgentId, request.BackendRef);
            }
        }

        var agentId = string.IsNullOrWhiteSpace(request.AgentId) ? "claude" : request.AgentId;
        if (_projects.Current is not null)
        {
            if (request.Surface == AgentSurface.Terminal)
            {
                var def = _agentCatalog.Find(agentId);
                OpenTerminalTab(title: def?.Name ?? agentId);
            }
            else
            {
                OpenAgentTab(agentId);
            }
        }

        if (closeOnboarding)
        {
            CloseOnboarding();
        }
    }

    public void ShowUpdateCard(string version, string state = "available", string? releaseNotes = null)
    {
        UpdateVersion = version;
        UpdateCardState = state;
        if (releaseNotes is not null)
        {
            UpdateReleaseNotes = releaseNotes;
        }

        IsUpdateCardOpen = true;
        NotifyStateChanged();
    }

    public void DismissUpdateCard()
    {
        if (!IsUpdateCardOpen)
        {
            return;
        }

        IsUpdateCardOpen = false;
        NotifyStateChanged();
    }

    public void OpenUpdateNotes()
    {
        IsUpdateNotesOpen = true;
        NotifyStateChanged();
    }

    public void CloseUpdateNotes()
    {
        if (!IsUpdateNotesOpen)
        {
            return;
        }

        IsUpdateNotesOpen = false;
        NotifyStateChanged();
    }

    /// <summary>Prompts for a new project via <see cref="AwDialogCoordinator"/> and adds it to <see cref="IProjectService"/>.</summary>
    public async Task<Project?> PromptAndAddProjectAsync(string? initialPath = null, CancellationToken cancellationToken = default)
    {
        var locations = BuildNewProjectLocations();
        var sandboxProfiles = BuildNewProjectSandboxProfiles();
        var useRichRequest = locations.Count > 1 || sandboxProfiles.Count > 0;

        var result = useRichRequest
            ? await Dialogs.ShowNewProjectAsync(
                new AwNewProjectDialogRequest(
                    InitialPath: initialPath ?? string.Empty,
                    Locations: locations,
                    InitialLocation: "local",
                    SandboxProfiles: sandboxProfiles),
                cancellationToken).ConfigureAwait(false)
            : await Dialogs.ShowNewProjectAsync(initialPath, cancellationToken).ConfigureAwait(false);
        if (result is null || string.IsNullOrWhiteSpace(result.Path))
        {
            return null;
        }

        string? sshHost = null;
        string? remoteHost = null;
        if (!string.IsNullOrWhiteSpace(result.Location)
            && !string.Equals(result.Location, "local", StringComparison.OrdinalIgnoreCase))
        {
            var loc = result.Location.Trim();
            if (loc.StartsWith("octopus:", StringComparison.OrdinalIgnoreCase))
            {
                remoteHost = loc["octopus:".Length..].Trim();
                if (string.IsNullOrWhiteSpace(remoteHost))
                {
                    remoteHost = null;
                }
            }
            else
            {
                sshHost = loc.StartsWith(DeviceKeys.SshPrefix, StringComparison.OrdinalIgnoreCase)
                    ? loc[DeviceKeys.SshPrefix.Length..].Trim()
                    : loc;
                if (string.IsNullOrWhiteSpace(sshHost))
                {
                    sshHost = null;
                }
            }
        }

        Project project;
        if (remoteHost is not null)
        {
            var remoteProjectId = "remote-" + Guid.NewGuid().ToString("N")[..8];
            project = _projects.AddRemoteProject(remoteHost, remoteProjectId, result.Path, result.Name);
            SyncFromProjectService();
            await _projects.FlushAsync().ConfigureAwait(false);
            RefreshQuickJumpSources();
            NotifyStateChanged();
            return project;
        }

        if (sshHost is null)
        {
            project = await AddProjectAsync(result.Path, result.Name, activate: true, cancellationToken).ConfigureAwait(false);
            if (result.EnableSandbox)
            {
                var worktreeMode = Enum.TryParse<SandboxWorktreeMode>(result.SandboxWorktreeMode, ignoreCase: true, out var parsedMode)
                    ? parsedMode
                    : SandboxWorktreeMode.PerWorktree;
                _projects.SetProjectSandbox(project.Id, new ProjectSandboxConfig
                {
                    Enabled = true,
                    ProfileId = string.IsNullOrWhiteSpace(result.SandboxProfileId) ? null : result.SandboxProfileId.Trim(),
                    WorktreeMode = worktreeMode,
                });
                await _projects.FlushAsync().ConfigureAwait(false);
                RunOnUi(() =>
                {
                    SyncFromProjectService();
                    NotifyStateChanged();
                });
            }

            return project;
        }

        project = _projects.AddProject(result.Path, result.Name, sshHost: sshHost, activate: true);
        SyncFromProjectService();
        await _projects.FlushAsync().ConfigureAwait(false);
        RefreshQuickJumpSources();
        NotifyStateChanged();
        return project;
    }

    /// <summary>Opens the New Project dialog, persists the created project, and refreshes Sidebar, Explorer, and Quick Jump.</summary>
    public Task<Project?> OpenNewProjectDialogAsync(string? initialPath = null, CancellationToken cancellationToken = default) =>
        PromptAndAddProjectAsync(initialPath, cancellationToken);

    /// <summary>Prompts for a new branch worktree via <see cref="AwDialogCoordinator"/> and creates it.</summary>
    public async Task<ProjectWorkspace?> PromptAndCreateWorktreeAsync(CancellationToken cancellationToken = default)
    {
        var project = _projects.Current;
        if (project is null)
        {
            return null;
        }

        IReadOnlyList<string>? baseBranches = null;
        if (await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false) is { } repoRoot)
        {
            var branches = await _git.GetBranchesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
            if (branches.Count > 0)
            {
                baseBranches = branches.Where(static b => !b.IsRemote).Select(static b => b.Name).ToList();
            }
        }

        var result = await Dialogs.ShowCreateWorkspaceAsync(project.Path, baseBranches, cancellationToken).ConfigureAwait(false);
        if (result is null || string.IsNullOrWhiteSpace(result.BranchName))
        {
            return null;
        }

        return await CreateWorktreeAsync(
            project.Id,
            result.BranchName,
            result.BaseBranch,
            result.UseExistingBranch,
            result.CustomBaseDirectory,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens the Create Workspace dialog, persists the created Git worktree, and refreshes Sidebar, Explorer, and Quick Jump.</summary>
    public Task<ProjectWorkspace?> OpenWorkspaceCreateDialogAsync(CancellationToken cancellationToken = default) =>
        PromptAndCreateWorktreeAsync(cancellationToken);

    /// <summary>Opens the SSH Host dialog, persists the host entry to <see cref="ISshHostCatalog"/>, and refreshes Sidebar &amp; Quick Jump.</summary>
    public async Task<AwSshHostDialogResult?> OpenSshHostDialogAsync(
        AwSshHostDialogResult? initial = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var result = await Dialogs.ShowSshHostFormAsync(initial, cancellationToken).ConfigureAwait(false);
        if (result is null || string.IsNullOrWhiteSpace(result.Alias))
        {
            return null;
        }

        var originalAlias = initial is { Alias.Length: > 0 } ? initial.Alias : null;
        PersistSshHost(result, originalAlias);
        return result;
    }

    /// <summary>Persists an SSH host entry into <see cref="ISshHostCatalog"/> and refreshes Sidebar devices &amp; Quick Jump.</summary>
    public void AddSshHost(AwSshHostDialogResult host, string? existingAlias = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(host);
        PersistSshHost(host, existingAlias);
    }

    /// <summary>Rebuilds the Quick Jump palette items from real projects, sessions, files, bots, devices, and workbench commands.</summary>
    public void RefreshQuickJumpSources()
    {
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var items = new List<QuickJumpItem>();

        var currentBadge = isZh ? "当前" : "Current";
        var activeProjectId = SidebarState.ActiveProjectId;
        var activeSessionId = SidebarState.ActiveSessionId;

        foreach (var project in SidebarState.Projects)
        {
            var capturedProjectId = project.Id;
            var isCurrentProject = string.Equals(capturedProjectId, activeProjectId, StringComparison.Ordinal);
            items.Add(new QuickJumpItem(
                "project:" + capturedProjectId,
                project.Name,
                project.Path,
                isZh ? "项目" : "Project",
                QuickJumpItemKind.Project,
                Badge: isCurrentProject ? currentBadge : null,
                Keywords: $"project {project.Name} {project.Path}",
                Execute: () => _ = SelectProjectAsync(capturedProjectId),
                ColorHex: project.BackgroundHex));

            foreach (var session in SidebarState.GetAllSessions(project.Id))
            {
                var capturedSession = session;
                var isWaiting = capturedSession.Activity == AwSessionActivity.Waiting;
                var isCurrentSession = string.Equals(capturedSession.Id, activeSessionId, StringComparison.Ordinal);
                var kindLabel = capturedSession.Kind == ProjectItemKind.Agent
                    ? "Agent"
                    : (isZh ? "终端" : "Terminal");
                items.Add(new QuickJumpItem(
                    "session:" + capturedSession.Id,
                    capturedSession.Title,
                    $"{project.Name} · {kindLabel}",
                    isZh ? "会话" : "Session",
                    QuickJumpItemKind.Session,
                    Badge: isWaiting ? "Waiting" : (isCurrentSession ? currentBadge : null),
                    IsAttention: isWaiting,
                    Keywords: $"session {capturedSession.Kind} {capturedSession.AgentId} {capturedSession.BranchLabel}",
                    Execute: () => SidebarState.ActivateSession(capturedSession),
                    ColorHex: project.BackgroundHex));
            }
        }

        var seenFilePaths = new HashSet<string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var collectedFiles = 0;
        var fileCategory = isZh ? "文件" : "File";
        CollectQuickJumpFiles(ExplorerState.RootFiles, items, seenFilePaths, ref collectedFiles, limit: 60, category: fileCategory);

        var activeLocalRoot = ResolveQuickJumpLocalProjectRoot();
        if (activeLocalRoot is not null)
        {
            if (_quickJumpFileIndexCache.TryGetValue(activeLocalRoot, out var indexedFiles))
            {
                for (var i = 0; i < indexedFiles.Count && collectedFiles < MaxQuickJumpIndexedFiles; i++)
                {
                    var indexed = indexedFiles[i];
                    if (!seenFilePaths.Add(indexed.FullPath))
                    {
                        continue;
                    }

                    var capturedPath = indexed.FullPath;
                    items.Add(new QuickJumpItem(
                        "file:" + capturedPath,
                        indexed.Name,
                        indexed.RelativePath,
                        fileCategory,
                        QuickJumpItemKind.File,
                        Keywords: $"file {indexed.Name} {indexed.RelativePath}",
                        Execute: () => OpenFileTab(capturedPath)));
                    collectedFiles++;
                }
            }
            else
            {
                TriggerBackgroundQuickJumpFileIndex(activeLocalRoot);
            }

            AppendQuickJumpHistoricalSessions(activeLocalRoot, items, isZh);
        }

        foreach (var bot in Bots)
        {
            var capturedBotId = bot.Id;
            items.Add(new QuickJumpItem(
                "bot:" + capturedBotId,
                bot.Name,
                bot.AgentId,
                "Bot",
                QuickJumpItemKind.Bot,
                Keywords: $"bot {bot.Name} {bot.AgentId}",
                Execute: () =>
                {
                    _botBridge?.SelectBot(capturedBotId);
                    SidebarState.EnterBotMode();
                    NotifyStateChanged();
                }));
        }

        foreach (var device in SidebarState.Devices)
        {
            var capturedDeviceId = device.Id;
            items.Add(new QuickJumpItem(
                "device:" + capturedDeviceId,
                device.Name,
                string.IsNullOrWhiteSpace(device.Subtitle) ? device.StatusText : device.Subtitle,
                isZh ? "设备" : "Device",
                QuickJumpItemKind.Device,
                Badge: device.StatusText,
                Keywords: $"device host {device.Kind} {device.Name} {capturedDeviceId}",
                Execute: () => SidebarState.SelectDevice(capturedDeviceId)));
        }

        var cmdCategory = isZh ? "命令" : "Command";
        items.Add(new QuickJumpItem(
            "cmd:new-terminal",
            AppLangResources.Get(AppLangResourceKind.NewTerminal),
            isZh ? "终端" : "Terminal",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "new terminal shell bash zsh cmd 新建终端",
            Execute: () => OpenTerminalTab()));
        items.Add(new QuickJumpItem(
            "cmd:new-agent",
            AppLangResources.Get(AppLangResourceKind.NewAgent),
            "Agent",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "new agent launcher claude codex gemini 新建代理",
            Execute: () =>
            {
                if (CurrentProject is not null)
                {
                    OpenAgentTab();
                }
                else
                {
                    OpenLauncher();
                }
            }));
        items.Add(new QuickJumpItem(
            "cmd:settings",
            AppLangResources.Get(AppLangResourceKind.Settings),
            "App",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "open settings preferences appearance theme language agents plugins 打开设置",
            Execute: () => OpenSettings()));
        if (CurrentProject is not null)
        {
            items.Add(new QuickJumpItem(
                "cmd:fan-out-dispatch",
                AppLangResources.Get(AppLangResourceKind.CollabFanOutTitle),
                isZh ? "协作" : "Collab",
                cmdCategory,
                QuickJumpItemKind.Command,
                Keywords: "fan out parallel dispatch multi agent 并行派发 多智能体",
                Execute: () => _ = PromptFanOutDispatchAsync()));
            items.Add(new QuickJumpItem(
                "cmd:worktree-convergence",
                AppLangResources.Get(AppLangResourceKind.WorktreeConvergenceTip),
                "Git",
                cmdCategory,
                QuickJumpItemKind.Command,
                Keywords: "worktree merge convergence branch 工作区 收敛 合并 分支",
                Execute: () => _ = PromptWorktreeConvergenceAsync()));
            items.Add(new QuickJumpItem(
                "cmd:create-pr",
                isZh ? "创建 Pull Request" : "Create Pull Request",
                "Git",
                cmdCategory,
                QuickJumpItemKind.Command,
                Keywords: "pull request pr github gitlab 创建 PR",
                Execute: () => _ = PromptCreatePullRequestAsync()));
            items.Add(new QuickJumpItem(
                "cmd:inspect-workspaces",
                isZh ? "巡检工作区" : "Inspect Workspaces",
                isZh ? "工作区" : "Workspaces",
                cmdCategory,
                QuickJumpItemKind.Command,
                Keywords: "inspect workspaces worktrees cleanup 巡检 清理 工作区",
                Execute: () => _ = PromptInspectWorkspacesAsync()));
            items.Add(new QuickJumpItem(
                "cmd:relocate-project",
                AppLangResources.Get(AppLangResourceKind.RelocateProject),
                isZh ? "项目" : "Project",
                cmdCategory,
                QuickJumpItemKind.Command,
                Keywords: "relocate move project folder path 重新定位 项目 目录",
                Execute: () => _ = PromptRelocateProjectAsync()));
            items.Add(new QuickJumpItem(
                "cmd:project-sandbox",
                AppLangResources.Get(AppLangResourceKind.SettingsNavSandboxes),
                isZh ? "沙盒" : "Sandbox",
                cmdCategory,
                QuickJumpItemKind.Command,
                Keywords: "sandbox docker container isolation 沙盒 隔离",
                Execute: () => _ = PromptProjectSandboxAsync()));
        }
        items.Add(new QuickJumpItem(
            "cmd:toggle-sidebar",
            AppLangResources.Get(AppLangResourceKind.ToggleSidebar),
            isZh ? "视图" : "View",
            cmdCategory,
            QuickJumpItemKind.Command,
            Badge: "⌘B",
            Keywords: "toggle sidebar collapse expand left panel 切换侧边栏",
            Execute: () => SidebarState.ToggleSidebarCollapsed()));
        items.Add(new QuickJumpItem(
            "cmd:toggle-right-panel",
            AppLangResources.Get(AppLangResourceKind.ToggleRightPanel),
            isZh ? "视图" : "View",
            cmdCategory,
            QuickJumpItemKind.Command,
            Badge: "⌘⇧E",
            Keywords: "toggle right panel explorer files git search 切换右侧面板",
            Execute: () =>
            {
                LayoutState.ToggleSecondarySidebar();
                NotifyStateChanged();
            }));
        items.Add(new QuickJumpItem(
            "cmd:toggle-theme",
            isZh ? "切换明暗主题" : "Toggle Theme",
            AppLangResources.Get(AppLangResourceKind.SettingsTheme),
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "toggle theme dark light appearance mode 切换主题 深色 浅色",
            Execute: () => SetTheme(_themeService.IsDark ? "light" : "dark")));
        items.Add(new QuickJumpItem(
            "cmd:bots-mode",
            isZh ? "进入 Bot 模式" : "Enter Bots Mode",
            "Bots",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "enter bots mode assistant chat 进入 bot 模式",
            Execute: () =>
            {
                SidebarState.EnterBotMode();
                NotifyStateChanged();
            }));
        items.Add(new QuickJumpItem(
            "cmd:new-project",
            AppLangResources.Get(AppLangResourceKind.NewProject),
            isZh ? "项目" : "Project",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "new project folder add open 新建项目",
            Execute: () => _ = PromptAndAddProjectAsync()));
        items.Add(new QuickJumpItem(
            "cmd:plugins",
            AppLangResources.Get(AppLangResourceKind.PluginMarketplace),
            isZh ? "插件" : "Plugins",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "plugins marketplace extensions 插件市场",
            Execute: () =>
            {
                IsSettingsOpen = false;
                IsPluginMarketplaceMode = true;
                SidebarState.IsPluginMarketplaceActive = true;
                NotifyStateChanged();
            }));
        items.Add(new QuickJumpItem(
            "cmd:layout-customizer",
            isZh ? "自定义布局" : "Customize Layout",
            isZh ? "视图" : "View",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "customize layout preset codex classic focus 布局",
            Execute: () => LayoutState.Open()));
        items.Add(new QuickJumpItem(
            "cmd:launcher",
            isZh ? "打开 Agent 启动器" : "Open Agent Launcher",
            "Agent",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "launcher agent claude codex gemini 启动器",
            Execute: OpenLauncher));
        items.Add(new QuickJumpItem(
            "cmd:qr-pairing",
            AppLangResources.Get(AppLangResourceKind.SettingsRemotePairing),
            isZh ? "账户" : "Account",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "account qr pair mobile remote 配对",
            Execute: OpenQrPairing));
        items.Add(new QuickJumpItem(
            "cmd:onboarding",
            AppLangResources.Get(AppLangResourceKind.OnboardingWelcomeBadge),
            "App",
            cmdCategory,
            QuickJumpItemKind.Command,
            Keywords: "onboarding setup wizard welcome 引导",
            Execute: OpenOnboarding));

        if (_pluginHost?.Manager is { } pluginManager)
        {
            var lang = AppLangResources.CurrentLanguage;
            var seenCommandIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (host, command) in pluginManager.Commands)
            {
                if (host.State is PluginHostState.Failed or PluginHostState.Stopped
                    || string.IsNullOrWhiteSpace(command.Id)
                    || !seenCommandIds.Add(command.Id))
                {
                    continue;
                }

                var capturedCommandId = command.Id;
                var pluginName = AwPluginLiveHelpers.PluginNameOf(host, lang);
                var title = command.Localized.Pick(lang, "title") ?? command.Title;
                if (string.IsNullOrWhiteSpace(title))
                {
                    title = capturedCommandId;
                }

                var category = command.Localized.Pick(lang, "category") ?? command.Category;
                var subtitle = !string.IsNullOrWhiteSpace(category)
                    ? $"{pluginName} · {category}"
                    : pluginName;

                items.Add(new QuickJumpItem(
                    "plugin-cmd:" + capturedCommandId,
                    title,
                    subtitle,
                    cmdCategory,
                    QuickJumpItemKind.Command,
                    Badge: isZh ? "插件" : "Plugin",
                    Keywords: $"plugin command {capturedCommandId} {title} {category} {pluginName} {host.Id}",
                    Execute: () => _ = ExecutePluginQuickJumpCommandSafelyAsync(pluginManager, capturedCommandId)));
            }
        }

        QuickJumpState.SetItems(items);
    }

    private static async Task ExecutePluginQuickJumpCommandSafelyAsync(PluginManager manager, string commandId)
    {
        try
        {
            await manager.ExecuteCommandAsync(commandId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or InvalidOperationException or IOException)
        {
        }
    }

    /// <summary>Flushes all persisted stores managed by this runtime.</summary>
    public async Task FlushAsync()
    {
        await _projects.FlushAsync().ConfigureAwait(false);
        _settings.Flush();
        _botStore?.Flush();
        if (_accountStore is JsonAccountStore jsonAccountStore)
        {
            jsonAccountStore.Flush();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        UnsubscribeEvents();
        DisposeProjectFileWatcher();

        if (Interlocked.Exchange(ref _relayKeepFreshCts, null) is { } relayKeepFreshCts)
        {
            try
            {
                relayKeepFreshCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            relayKeepFreshCts.Dispose();
        }

        DisposeTrackedResources();

        try
        {
            _projects.FlushAsync().GetAwaiter().GetResult();
            _settings.Flush();
            _botStore?.Flush();
            if (_accountStore is JsonAccountStore jsonAccountStore)
            {
                jsonAccountStore.Flush();
            }
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (var dock in _projectDocks.Values.ToArray())
        {
            dock?.Dispose();
        }

        _projectDocks.Clear();
        ActiveProjectDock = null;
        foreach (var botDock in _botDocksByBotId.Values.ToArray())
        {
            botDock?.Dispose();
        }

        _botDocksByBotId.Clear();
        _terminalStates.Clear();
        _pendingDiffPayloads.Clear();
        _explorerPluginPanels.Clear();
        _runConfigTabs.Clear();

        _devicePairing?.ClosePairingSession();
        _devicePairing?.Dispose();
        _teamSyncBridge?.Dispose();
        _teamSyncBridge = null;
        _cloudAutoStartService?.Dispose();
        _cloudAutoStartService = null;
        _remoteProjectsBridge?.Dispose();
        _remoteProjectsBridge = null;
        _remoteHost?.Dispose();
        _botBridge?.Dispose();
        _fileWatchBridge?.Dispose();
        _lspHost?.Dispose();
        _pluginHost?.Dispose();
    }

    private DockPane OpenProjectItem(Project project, ProjectItem item)
    {
        var dock = GetOrCreateProjectDock(project);
        var wasExisting = _projects.FindItem(item.Id) is not null;
        var isCurrentProject = ReferenceEquals(_projects.Current, project);

        _syncingSidebar = true;
        try
        {
            if (!wasExisting)
            {
                _projects.AddItem(project, item, activate: true);
            }
            else
            {
                _projects.ActivateItem(item.Id);
            }
        }
        finally
        {
            _syncingSidebar = false;
        }

        var pane = dock.OpenItem(item, activate: true);
        if (wasExisting && isCurrentProject)
        {
            SidebarState.ActiveSessionId = item.Id;
            NotifyStateChanged();
        }
        else
        {
            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        }

        return pane;
    }

    /// <summary>Evicts hidden warm agent views from inactive projects/tabs while keeping live states intact.</summary>
    public int TrimHiddenWarmViews()
    {
        var evicted = WarmDocking.EvictAllHidden();
        for (var i = 0; i < evicted.Count; i++)
        {
            TabRegistry.Detach(evicted[i]);
        }

        return evicted.Count;
    }

    private AwProjectDockController GetOrCreateProjectDock(Project project)
    {
        if (_projectDocks.TryGetValue(project.Id, out var existing))
        {
            return existing;
        }

        var dock = new AwProjectDockController(
            project,
            TabRegistry,
            CloseConfirmation,
            newTerminalFactory: () => new ProjectItem
            {
                Id = "term-" + Guid.NewGuid().ToString("N")[..8],
                Kind = ProjectItemKind.Terminal,
                Title = AppLangResources.Get(AppLangResourceKind.Terminals),
                WorkingDirectory = project.Path,
            },
            warmDocking: WarmDocking,
            projects: _projects);

        dock.ActivePaneChanged += (_, pane) =>
        {
            if (pane is not null)
            {
                SidebarState.ActiveSessionId = pane.Id;
            }

            NotifyStateChanged();
        };

        _projectDocks[project.Id] = dock;
        return dock;
    }

    private AwBotDockController GetOrCreateBotDock(string? botId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var resolvedId = !string.IsNullOrWhiteSpace(botId)
            ? botId.Trim()
            : (_botBridge?.SelectedBotId ?? Bots.FirstOrDefault()?.Id ?? "default-bot");
        var bot = Bots.FirstOrDefault(b => string.Equals(b.Id, resolvedId, StringComparison.Ordinal));
        var botName = !string.IsNullOrWhiteSpace(bot?.Name) ? bot.Name : "Octopus Bot";
        var botHomePath = ResolveBotHomePath(bot, resolvedId);

        if (_botDocksByBotId.TryGetValue(resolvedId, out var existing))
        {
            existing.UpdateMetadata(botName, botHomePath);
            return existing;
        }

        var created = new AwBotDockController(
            resolvedId,
            botName,
            botHomePath,
            TabRegistry,
            CloseConfirmation,
            warmDocking: WarmDocking);
        _botDocksByBotId[resolvedId] = created;
        return created;
    }

    private string ResolveBotHomePath(BotDefinition? bot, string resolvedId)
    {
        if (bot is not null && _botBridge is not null)
        {
            return _botBridge.Home.GetHomePath(bot);
        }

        if (!string.IsNullOrWhiteSpace(bot?.WorkingDirectory))
        {
            return bot.WorkingDirectory.Trim();
        }

        var folder = !string.IsNullOrWhiteSpace(bot?.Slug) ? bot.Slug.Trim() : resolvedId;
        return Path.Combine(_paths.DataDirectory, "bots", folder);
    }

    private void PruneDeletedBotDocks()
    {
        if (_botBridge is null || _botDocksByBotId.Count == 0)
        {
            return;
        }

        var liveBotIds = new HashSet<string>(_botBridge.Bots.Select(static b => b.Id), StringComparer.Ordinal);
        List<string>? staleIds = null;
        foreach (var botId in _botDocksByBotId.Keys)
        {
            if (string.Equals(botId, "default-bot", StringComparison.Ordinal))
            {
                continue;
            }

            if (!liveBotIds.Contains(botId))
            {
                staleIds ??= [];
                staleIds.Add(botId);
            }
        }

        if (staleIds is null)
        {
            return;
        }

        foreach (var staleId in staleIds)
        {
            if (_botDocksByBotId.Remove(staleId, out var dock))
            {
                dock.Dispose();
            }
        }
    }

    private IAwTabContent CreateTabContent(Project project, ProjectItem item) => item.Kind switch
    {
        ProjectItemKind.Terminal => CreateTerminalTabContent(project, item),
        ProjectItemKind.Agent when item.Surface == AgentSurface.Terminal => CreateTerminalTabContent(project, item),
        ProjectItemKind.Agent => CreateAgentTabContent(project, item),
        ProjectItemKind.File => CreateFileOrDiffTabContent(project, item),
        ProjectItemKind.WebPreview => CreateWebPreviewTabContent(project, item),
        _ => CreatePluginTabContent(project, item),
    };

    private IAwTabContent CreateTerminalTabContent(Project project, ProjectItem item)
    {
        var workingDir = ResolveWorkingDirectory(project, item.WorkspaceId, item.WorkingDirectory);
        var workspace = _projects.FindWorkspace(project, item.WorkspaceId);
        var isRemote = !string.IsNullOrWhiteSpace(project.RemoteHost);
        var isSsh = !isRemote && !string.IsNullOrWhiteSpace(project.SshHost);
        var sandboxes = EffectiveSandboxManager;
        var isSandboxed = !isRemote && !isSsh && sandboxes?.IsSandboxed(project, workspace) == true;

        var effectiveFactory = _terminalConnections;
        string? remoteConnectionError = null;
        if (isRemote && !string.IsNullOrWhiteSpace(project.RemoteHost))
        {
            var remoteClient = AwAppHost.TryGetExisting<RemoteClientRuntime>()?.ClientOf(project.RemoteHost);
            if (remoteClient is not null)
            {
                effectiveFactory = remoteClient.OpenTerminal(item.Id);
            }
            else
            {
                remoteConnectionError = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                    ? $"远程主机 '{project.RemoteHost}' 当前未连接。"
                    : $"Remote host '{project.RemoteHost}' is currently offline.";
            }
        }
        else if (isSandboxed && sandboxes is not null)
        {
            effectiveFactory = new AwSandboxTerminalConnectionFactory(sandboxes, project, workspace);
        }

        var state = new AwTerminalTabState
        {
            TabId = item.Id,
            Title = item.DisplayTitle,
            IsDarkTheme = _themeService.IsDark,
            ConnectionFactory = effectiveFactory,
            SessionRegistry = TerminalSessionRegistry,
            SessionKey = item.Id,
            ActivityService = ActivityService,
        };
        state.ApplySettings(_settings);

        if (!string.IsNullOrWhiteSpace(remoteConnectionError))
        {
            state.Error = remoteConnectionError;
        }

        if (isSandboxed && sandboxes is not null)
        {
            var profile = sandboxes.ResolveProfile(project, workspace);
            state.IsSandboxed = true;
            state.SandboxBadgeText = !string.IsNullOrWhiteSpace(profile?.Name)
                ? profile.Name
                : (profile?.ProviderKind.ToString() ?? "Sandbox");
            state.SandboxBadgeTip = profile is not null && !string.IsNullOrWhiteSpace(profile.Image)
                ? $"{profile.ProviderKind} · {profile.Image}"
                : state.SandboxBadgeText;

            var mappings = workspace?.Sandbox?.PortMappings is { Count: > 0 } wsPorts
                ? wsPorts
                : project.Sandbox?.SharedPortMappings;
            if (mappings is { Count: > 0 })
            {
                foreach (var mapping in mappings)
                {
                    var url = !string.IsNullOrWhiteSpace(mapping.PreviewUrl)
                        ? mapping.PreviewUrl
                        : mapping.HostPort is { } hostPort
                            ? string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{hostPort}")
                            : null;
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        state.SandboxPorts.Add(new AwSandboxPortPill(
                            Label: string.Create(CultureInfo.InvariantCulture, $":{mapping.ContainerPort}"),
                            Url: url));
                    }
                }
            }
        }

        if (isSsh && !string.IsNullOrWhiteSpace(project.SshHost))
        {
            var knownHost = _sshHostCatalog?.Current.Hosts
                .FirstOrDefault(h => string.Equals(h.Alias, project.SshHost, StringComparison.Ordinal));
            state.Connect.Title = knownHost is not null && !string.IsNullOrWhiteSpace(knownHost.HostName)
                ? $"{knownHost.Alias} ({knownHost.HostName})"
                : project.SshHost;
            state.Connect.ProtocolTitle = knownHost?.Protocol.ToString() ?? "SSH";
            state.Connect.Steps.Add(new AwSshConnectStep(
                Key: "host",
                Label: knownHost?.HostName ?? project.SshHost,
                IsDone: true,
                IsCurrent: false));
            state.Connect.Steps.Add(new AwSshConnectStep(
                Key: "shell",
                Label: workingDir,
                IsDone: false,
                IsCurrent: true));
        }

        TerminalLaunch? plannedLaunch = null;
        var launchService = ItemLaunchService;
        var useLaunchService = launchService is not null
            && (isRemote || isSsh || isSandboxed || item.Kind == ProjectItemKind.Agent);
        if (useLaunchService && launchService is not null)
        {
            try
            {
                plannedLaunch = launchService.PlanLaunch(project, item, allowResume: true);
                state.LaunchSpec = plannedLaunch.Spec;
                if (plannedLaunch.McpServers is { Count: > 0 } mcpServers)
                {
                    foreach (var entry in mcpServers)
                    {
                        state.AttachedMcpServers.Add(new Terminals.AwSessionMcpItem(
                            Id: entry.Name,
                            Name: entry.Name,
                            SourceBadgeText: entry.Source.ToString(),
                            TransportBadge: entry.Transport,
                            StateBadgeText: entry.State.ToString(),
                            IsHealthy: entry.State == SessionMcpLoadState.Loaded,
                            EndpointSummary: entry.EndpointSummary));
                    }
                }
            }
            catch (InvalidOperationException ex)
            {
                state.Error = ex.Message;
                if (isSsh)
                {
                    state.Connect.IsVisible = true;
                    state.Connect.IsConnecting = false;
                    state.Connect.RecentLines.Add(ex.Message);
                }
            }
        }

        if (state.LaunchSpec is null && string.IsNullOrWhiteSpace(state.Error))
        {
            if (!string.IsNullOrWhiteSpace(item.RunCommand))
            {
                state.LaunchSpec = _terminalPlanner.PlanCommand(
                    item.RunCommand,
                    workingDir,
                    item.RunEnvironment,
                    _settings.Current.Terminal.Shell);
            }
            else
            {
                var scriptRoot = Path.Combine(_paths.CacheDirectory, "shell-integration");
                state.LaunchSpec = _terminalPlanner.PlanShell(
                    workingDir,
                    _settings.Current.Terminal.Shell,
                    _settings.Current.Terminal.EnableShellIntegration,
                    scriptRoot);
            }
        }

        if (workspace is not null)
        {
            state.HasWorkspaceContext = true;
            state.WorkspaceBranch = workspace.ShortBranchName;
            state.WorkspaceShortPath = WorkspacePaths.FormatHomePath(workspace.Path);
            if (workspace.Task is { } task)
            {
                state.TaskKey = task.Key;
                state.TaskTitle = task.Title;
                state.TaskUrl = task.Url ?? string.Empty;
            }
        }

        _terminalStates.Add(state);

        AwTerminalTabView? latestView = null;
        AwTerminalTabView CreateTerminalView()
        {
            var created = new AwTerminalTabView
            {
                State = state,
                SessionRegistry = TerminalSessionRegistry,
                SessionKey = item.Id,
                ActivityService = ActivityService,
                ReadClipboardTextAsync = () => _platformServices.Clipboard.GetTextAsync(),
                OnRevealWorkspace = () => RevealPathInFileManager(workingDir),
                OnSplitRightRequested = () => ActiveProjectDock?.SplitRight(item.Id),
                OnOpenSandboxPort = url => OpenWebPreviewTab(url: url),
                OnOpenUrl = (url, preferInternal) =>
                {
                    if (preferInternal)
                    {
                        OpenWebPreviewTab(url: url);
                    }
                    else if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    {
                        _ = _platformServices.Launcher.LaunchUriAsync(uri);
                    }
                },
                OnOpenFilePath = (path, line, _) => OpenFileTab(path, line),
                OnOpenTaskUrl = url =>
                {
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    {
                        _ = _platformServices.Launcher.LaunchUriAsync(uri);
                    }
                },
            };
            latestView = created;
            return created;
        }

        var view = CreateTerminalView();

        return new AwTabContentHandle(
            item.Id,
            item.Kind,
            view,
            hasRunningChild: () => (latestView ?? view).Terminal.HasRunningChildAsync(),
            onRelease: async () =>
            {
                _terminalStates.Remove(state);
                if (!string.IsNullOrWhiteSpace(item.RunConfigurationId)
                    && _runConfigTabs.TryGetValue(item.RunConfigurationId, out var tracked)
                    && string.Equals(tracked.ItemId, item.Id, StringComparison.Ordinal))
                {
                    _runConfigTabs.TryRemove(item.RunConfigurationId, out _);
                    if (!_disposed && ExplorerState.RunConfigs.IsRunning(item.RunConfigurationId))
                    {
                        RunOnUi(() => ExplorerState.RunConfigs.Stop(item.RunConfigurationId));
                    }
                }

                try
                {
                    if (TerminalSessionRegistry is { } registry)
                    {
                        await registry.CloseAsync(item.Id).ConfigureAwait(false);
                    }

                    await (latestView ?? view).Terminal.CloseAsync().ConfigureAwait(false);
                }
                finally
                {
                    plannedLaunch?.Dispose();
                }
            },
            viewFactory: CreateTerminalView);
    }

    private IAwTabContent CreateAgentTabContent(Project project, ProjectItem item)
    {
        if (!string.IsNullOrWhiteSpace(project.RemoteHost)
            && EnsureRemoteProjectsBridge() is { } remoteBridge)
        {
            return remoteBridge.CreateRemoteAgentTabContent(
                project,
                item,
                onSwitchToHostDevice: () => OpenSettings("remote"),
                onCopyMessageText: text => { _ = _platformServices.Clipboard.SetTextAsync(text); });
        }

        var isBotProject = TryResolveBotForProject(project, out var botId, out var botDefinition);
        if (isBotProject && botDefinition is not null && AwBotUiHelpers.IsRemote(botDefinition))
        {
            var remoteHostId = NormalizeRemoteHostId(botDefinition.HostDeviceKey);
            var remoteHostName = ResolveRemoteHostDisplayName(botDefinition.HostDeviceKey);
            AwRemoteBotConversationView CreateRemoteBotView() => new()
            {
                Bot = botDefinition,
                Client = ResolveRemoteHostClient(botDefinition.HostDeviceKey),
                RemoteHostId = remoteHostId,
                RemoteItemId = item.Id,
                BotName = botDefinition.Name,
                HostName = remoteHostName,
                MarkdownServices = AwMarkdownServicesFactory.Shared,
                OnCopyMessageText = text =>
                {
                    if (!string.IsNullOrEmpty(text))
                    {
                        _ = _platformServices.Clipboard.SetTextAsync(text);
                    }
                },
            };

            var remoteBotView = CreateRemoteBotView();
            return new AwTabContentHandle(
                item.Id,
                ProjectItemKind.Agent,
                remoteBotView,
                hasRunningChild: () => Task.FromResult(remoteBotView.IsWorking),
                onRelease: () => remoteBotView.DetachAcpAsync(CancellationToken.None),
                viewFactory: CreateRemoteBotView);
        }

        if (isBotProject)
        {
            _botBridge?.EnsureBotScheduleMcpStarted();
        }

        var workingDir = ResolveWorkingDirectory(project, item.WorkspaceId, item.WorkingDirectory);
        var requestedAgentId = string.IsNullOrWhiteSpace(item.AgentId) ? "claude" : item.AgentId.Trim();
        var definition = _agentCatalog.Find(requestedAgentId);

        var state = new AwAgentGuiTabState
        {
            AgentId = definition?.Id ?? requestedAgentId,
            AgentName = definition?.Name ?? item.DisplayTitle,
            AcpProtocolBadgeText = definition?.SupportsAcp == true ? "ACP" : "CLI",
            SourceLabel = definition?.OriginName ?? (definition?.IsCustom == true ? "Custom" : "Built-in"),
            WorkingDirectory = workingDir,
            LocalPathActionsEnabled = string.IsNullOrWhiteSpace(project.RemoteHost) && string.IsNullOrWhiteSpace(project.SshHost),
            StreamRevealEffect = _themeService.StreamRevealEffect,
            StreamRevealUnit = _themeService.StreamRevealUnit,
        };

        PopulateAgentCatalogEngines(state, definition, item);
        PopulateCustomAgentsCached(state, workingDir);
        PopulateMentionSources(state, project, item.Id);

        var (accountBadge, accountEnv, unsetEnv) = ResolveAgentAccountLaunch(state.AgentId, definition, item);
        var resolvedInitialBackendBadge = DescribeConfiguredBackend(definition, item, project);
        if (!string.IsNullOrWhiteSpace(resolvedInitialBackendBadge))
        {
            accountBadge = resolvedInitialBackendBadge;
        }

        if (!string.IsNullOrWhiteSpace(accountBadge))
        {
            state.Composer.AccountBadgeLabel = accountBadge;
            state.Composer.RunningBackendLabel = accountBadge;
        }

        var skipRestoredResume = _projects.WasRestored(item.Id)
            && !_settings.Current.Terminal.ResumeAgentsOnRestart;
        var resumeSessionId = skipRestoredResume
            ? null
            : (!string.IsNullOrWhiteSpace(item.AcpSessionId) ? item.AcpSessionId : item.Launch?.SessionId);

        var userHomePath = AwAppHost.IsInitialized ? AwAppHost.TryGet<UserHome>()?.Path : null;
        var transportFactory = _agentTransportFactory ?? UnavailableAgentTransportFactory.Instance;
        var controller = new AwAcpSessionController(
            state,
            transportFactory,
            catalog: _agentCatalog,
            customizations: _customizations,
            settings: _settings,
            collabBridge: _collabBridge,
            dispatcher: _platformServices.Dispatcher,
            markdownServices: AwMarkdownServicesFactory.Shared,
            itemId: item.Id,
            activityService: ActivityService)
        {
            ConfiguredResumeSessionId = resumeSessionId,
            AccountEnvironment = accountEnv,
            UnsetEnvironment = unsetEnv,
            AppDataDirectory = _paths.DataDirectory,
            UserHomeDirectory = userHomePath,
            HasMultiAgentHistory = item.AgentSegments is { Count: > 1 },
            SessionMcpServerNames = item.Launch?.McpServers,
            McpServerResolver = (agentId, cwd) => ResolveSessionMcpServers(agentId, cwd, project, item),
            BotScheduleMcp = isBotProject ? _botBridge?.BotScheduleMcp : null,
            ExtraMcpServersProvider = isBotProject
                ? () => _botBridge?.BuildBotExtraMcpServers(botId, item.Id) ?? []
                : null,
        };

        // Immediately restore any persisted multi-agent or forked timeline snapshot on open so restored tabs
        // never flash empty while ACP is connecting (or when an adapter doesn't replay prior turns).
        var savedTimeline = AwMultiAgentTimelineLoader.TryLoad(_paths.DataDirectory, item.Id);
        if (savedTimeline is { Entries.Count: > 0 })
        {
            controller.HydrateSavedTimeline(savedTimeline);
        }

        void OnSessionStarted(object? sender, AcpSessionStartResult started)
        {
            if (!_disposed && !string.IsNullOrWhiteSpace(started.SessionId))
            {
                _projects.SetItemSessionId(item.Id, started.SessionId, isAcp: true);
            }
        }

        void OnSessionTitleUpdated(object? sender, string title)
        {
            if (!_disposed && string.IsNullOrWhiteSpace(item.CustomTitle) && !string.IsNullOrWhiteSpace(title))
            {
                _projects.SetItemTitle(item.Id, title);
            }
        }

        controller.SessionStarted += OnSessionStarted;
        controller.SessionTitleUpdated += OnSessionTitleUpdated;

        _agentSessions[item.Id] = controller;
        _collabBridge?.RegisterSession(controller);
        RefreshExplorerCollab();

        AwAgentGuiTabView CreateAgentView()
        {
            var created = new AwAgentGuiTabView
            {
                State = state,
                MarkdownServices = AwMarkdownServicesFactory.Shared,
                PathExistsCheck = rawPath => CheckAgentPathExists(rawPath, workingDir),
                OnActivateCollabParent = () =>
                {
                    if (!string.IsNullOrWhiteSpace(item.ParentItemId))
                    {
                        FocusTabOrItem(item.ParentItemId);
                    }
                },
                OnLinkClicked = target => HandleAgentLinkClicked(target, workingDir),
                OnCopyMessageText = text => _ = _platformServices.Clipboard.SetTextAsync(text),
                OnCopyFilePath = reference => _ = _platformServices.Clipboard.SetTextAsync(reference.Path),
                OnRevealFilePath = reference => RevealPathInFileManager(reference.Path),
                OnOpenFilePath = reference => OpenFileTab(reference.Path, reference.Line),
                OnOpenDiff = step =>
                {
                    if (!string.IsNullOrWhiteSpace(step.DiffFilePath)
                        && step.DiffOriginal is not null
                        && step.DiffModified is not null)
                    {
                        OpenDiffTab(step.DiffFilePath, step.DiffOriginal, step.DiffModified);
                    }
                },
                OnOpenHistory = () => _ = OpenAgentSessionHistoryAsync(controller, item),
                OnRefreshHistorySessions = () => _ = RefreshAgentSessionHistoryIntoStateAsync(controller, item, state),
                OnSelectHistorySession = sessionId => _ = LoadAgentHistorySessionAsync(item.Id, sessionId),
                OnCopySessionId = sessionId =>
                {
                    _ = _platformServices.Clipboard.SetTextAsync(sessionId);
                    var notice = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                        ? "已复制会话 ID"
                        : "Session ID copied";
                    state.StatusText = notice;
                    _ = ClearTemporaryStatusTextAsync(state, notice);
                },
                OnExportConversation = () => _ = ExportAgentConversationAsync(state),
                OnCopyConversation = () => CopyAgentConversation(state),
                OnOpenMcpSettings = () => OpenSettings("mcp"),
                OnOpenCollab = () =>
                {
                    if (!LayoutState.ShowSecondarySidebar)
                    {
                        LayoutState.ToggleSecondarySidebar();
                    }

                    ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Collab);
                    RefreshExplorerCollab();
                    NotifyStateChanged();
                },
                OnForkSession = () => ForkAgentSession(project, item, state),
                OnOpenPlan = () =>
                {
                    if (state.ActivityTray.WorkflowTasks.Count > 0 || state.ActivityTray.HasAny)
                    {
                        state.ActivityTray.IsExpanded = !state.ActivityTray.IsExpanded;
                        return;
                    }

                    if (!LayoutState.ShowSecondarySidebar)
                    {
                        LayoutState.ToggleSecondarySidebar();
                    }

                    ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Schedules);
                    RefreshExplorerSchedules();
                    NotifyStateChanged();
                },
                OnDetachSession = () => SessionDetachRequested?.Invoke(this, item.Id),
                OnOpenImpactedFileDiff = impacted => OpenImpactedFileDiff(impacted, workingDir),
                OnOpenImpactedFilePath = rawPath => OpenFileTab(ResolveAgentFilePath(rawPath, workingDir)),
                OnRetryTurn = msg => RetryAgentTurn(controller, state, msg),
                OnForkTurn = msg => ForkAgentSession(project, item, state, upToMessage: msg),
                OnOpenSettings = () => OpenSettings("agents"),
                OnRefreshModels = () => _ = RefreshAgentModelsOrPreviewAsync(item.Id),
                OnEngineTabSelected = engineId => PreviewEngineInPicker(item.Id, engineId),
                OnBackendSelected = (engineId, backendRef) => PreviewEngineInPicker(item.Id, engineId, backendRef),
                OnReconnect = () => _ = RefreshAgentModelsAsync(item.Id),
                OnSwitchAgent = (engineId, modelId) => _ = SwitchAgentOnTabAsync(item.Id, engineId, modelId),
                OnNewSession = () => OpenAgentTab(state.AgentId, workingDir, item.WorkspaceId),
                OnContinueInTerminal = () => ContinueAgentInTerminal(project, item, controller, state, workingDir),
                OnPickAttachment = () => _ = PickAgentAttachmentsAsync(state),
                OnFocusTaskOwner = FocusTabOrItem,
                OnResumeQueue = () =>
                {
                    state.QueuedPrompts.IsQueuePaused = false;
                    if (!controller.IsBusy && state.QueuedPrompts.QueuedPrompts.Count > 0)
                    {
                        var next = state.QueuedPrompts.QueuedPrompts[0];
                        state.QueuedPrompts.Remove(next.Id);
                        var promptText = !string.IsNullOrWhiteSpace(next.PreviewText) ? next.PreviewText : next.FullTooltip;
                        if (!string.IsNullOrWhiteSpace(promptText))
                        {
                            _ = SendAgentPromptCoreAsync(controller, BuildComposerPayloadForText(state, promptText), CancellationToken.None);
                        }
                    }
                },
                OnClearQueue = () => state.QueuedPrompts.Clear(),
                OnSendQueuedNow = queued =>
                {
                    if (queued is null)
                    {
                        return;
                    }

                    state.QueuedPrompts.Remove(queued.Id);
                    var promptText = !string.IsNullOrWhiteSpace(queued.PreviewText) ? queued.PreviewText : queued.FullTooltip;
                    if (!string.IsNullOrWhiteSpace(promptText))
                    {
                        _ = SendAgentPromptCoreAsync(controller, BuildComposerPayloadForText(state, promptText), CancellationToken.None);
                    }
                },
                OnRemoveQueuedItem = queuedId => state.QueuedPrompts.Remove(queuedId),
                OnOpenFanOutDispatch = () => _ = PromptFanOutDispatchAsync(),
                OnEditCustomAgent = agentName => OpenOrConfigureCustomAgent(agentName, workingDir),
                OnCreateCustomAgent = () => OpenSettings("skills-locations"),
                OnConfigureCustomAgents = () => OpenSettings("skills-locations"),
            };

            controller.BindToTabView(created);
            created.OnSend = payload => _ = SendAgentPromptCoreAsync(controller, payload, CancellationToken.None);
            return created;
        }

        var view = CreateAgentView();

        // If timeline.json did not hydrate messages and a resume session id exists, immediately start hydrating
        // from local CLI transcripts in the background without waiting for EnsureStartedAsync to finish or fail.
        if (state.Messages.Count == 0 && !string.IsNullOrWhiteSpace(resumeSessionId))
        {
            _ = HydrateLocalTranscriptInBackgroundAsync(controller, resumeSessionId);
        }

        if (_agentTransportFactory is not null && definition?.SupportsAcp != false)
        {
            _ = AutoConnectAgentSessionAsync(controller, item, resumeSessionId);
        }

        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.Agent,
            view,
            hasRunningChild: () => Task.FromResult(controller.IsBusy),
            onRelease: async () =>
            {
                controller.SessionStarted -= OnSessionStarted;
                controller.SessionTitleUpdated -= OnSessionTitleUpdated;
                _previewedBackendsByTab.TryRemove(item.Id, out _);
                _modelDiscoveryVersions.TryRemove(item.Id, out _);
                if (_agentSessions.TryRemove(item.Id, out var tracked))
                {
                    await tracked.DisposeAsync().ConfigureAwait(false);
                }

                AwAppHost.TryGetExisting<CollabMcpServer>()?.RevokeToken(item.Id);

                if (!_disposed)
                {
                    RefreshExplorerCollab();
                }
            },
            viewFactory: CreateAgentView,
            onHostVisibleChanged: visible => state.SetHostVisible(visible));
    }

    /// <summary>
    /// Resolves effective MCP servers for an agent session by merging user <see cref="ISettingsStore"/> servers,
    /// trusted team servers from <see cref="ITeamConfigService"/>, legacy ACP servers, and the live loopback
    /// <see cref="CollabMcpServer"/> endpoint when started and enabled.
    /// </summary>
    internal IReadOnlyList<AcpMcpServerConfig> ResolveSessionMcpServers(
        string agentId,
        string workingDirectory,
        Project? project = null,
        ProjectItem? item = null)
    {
        var effectiveProject = project ?? _projects.Current;
        var sessionMcpNames = item?.Launch?.McpServers;
        var results = new List<AcpMcpServerConfig>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var agentSettings = _settings.Current.Agents;
        var teamConfig = AwAppHost.TryGetExisting<ITeamConfigService>();
        var effectiveRecords = teamConfig is not null
            ? teamConfig.ResolveEffectiveMcpServers(effectiveProject, workingDirectory)
            : agentSettings.McpServers;
        var injector = AwAppHost.TryGetExisting<McpConfigInjector>() ?? new McpConfigInjector();
        foreach (var cfg in injector.ResolveForAgent(effectiveRecords, agentId, workingDirectory, sessionMcpNames))
        {
            if (cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.Name) && seen.Add(cfg.Name))
            {
                results.Add(cfg);
            }
        }

        foreach (var cfg in McpConfigInjector.FilterLegacyAcpServers(agentSettings.AcpMcpServers, sessionMcpNames))
        {
            if (cfg.Enabled && !string.IsNullOrWhiteSpace(cfg.Name) && seen.Add(cfg.Name))
            {
                results.Add(cfg);
            }
        }

        if (agentSettings.Collab.Enabled
            && AwAppHost.TryGetExisting<CollabMcpServer>() is { IsRunning: true } collabServer)
        {
            var callerItemId = !string.IsNullOrWhiteSpace(item?.Id) ? item.Id : agentId;
            if (!string.IsNullOrWhiteSpace(callerItemId))
            {
                var forwarder = Octopus.App.Services.ItemLaunchService.ResolveForwarderPath();
                if (collabServer.BuildAcpServerConfig(callerItemId, forwarder) is { } collabCfg
                    && seen.Add(collabCfg.Name))
                {
                    results.Add(collabCfg);
                }
            }
        }

        return results;
    }

    private IAwTabContent CreateFileOrDiffTabContent(Project project, ProjectItem item)
    {
        var filePath = !string.IsNullOrWhiteSpace(item.FilePath)
            ? item.FilePath
            : Path.Combine(project.Path, item.Title);

        if (string.Equals(item.ViewId, "diff", StringComparison.Ordinal))
        {
            var payload = _pendingDiffPayloads.Remove(item.Id, out var pending)
                ? pending
                : (OriginalText: string.Empty, ModifiedText: File.Exists(filePath) ? SafeReadText(filePath) : string.Empty, CanEdit: false);
            var diffState = new AwDiffTabState(AwFileLocation.Of(filePath, project.Path), payload.OriginalText, payload.ModifiedText)
            {
                IsReadOnly = !payload.CanEdit,
            };
            if (payload.CanEdit)
            {
                diffState.SaveHandler = (content, ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    _fileAccess.WriteText(filePath, content, WriteOptions.Default);
                    return Task.CompletedTask;
                };
            }

            if (!string.IsNullOrWhiteSpace(project.Path) && Directory.Exists(project.Path))
            {
                diffState.SubmitPrReviewHandler = (verdict, summary, comments, ct) =>
                {
                    var prNumber = ResolveActivePullRequestNumber(project.Path);
                    var submitter = AwPrReviewSubmitter.CreateHandler(project.Path, prNumber);
                    return submitter(verdict, summary, comments, ct);
                };
            }

            AwDiffTabView CreateDiffView() => new()
            {
                State = diffState,
                OnCopyPath = () => _ = _platformServices.Clipboard.SetTextAsync(filePath),
            };

            var diffView = CreateDiffView();
            return new AwTabContentHandle(
                item.Id,
                ProjectItemKind.File,
                diffView,
                hasUnsavedChanges: () => Task.FromResult(diffState.HasUnsavedChanges),
                onRelease: () =>
                {
                    diffState.Dispose();
                    return Task.CompletedTask;
                },
                viewFactory: CreateDiffView);
        }

        if (_pluginHost?.CustomEditors.MatchFile(filePath) is { Count: > 0 } matchedCustomEditors)
        {
            return CreatePluginCustomEditorTabContent(project, item, filePath, matchedCustomEditors[0]);
        }

        var location = AwFileLocation.Of(filePath, project.Path);
        var inlineAiSettings = _settings.Current.InlineAi;
        var fileState = new AwFileTabState(location)
        {
            AutoCompleteEnabled = inlineAiSettings.AutoCompleteEnabled,
            AutoCompleteAllowRemote = inlineAiSettings.AutoCompleteAllowRemote,
            AutoCompleteDebounceMs = InlineAiSettings.NormalizeDebounceMs(inlineAiSettings.AutoCompleteDebounceMs),
            SaveHandler = (content, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                _fileAccess.WriteText(filePath, content, WriteOptions.Default);
                if (_lspAttachments.TryGetValue(item.Id, out var lspHandle))
                {
                    lspHandle.NotifyDidSave(content);
                }

                return Task.CompletedTask;
            },
            RemoteRefreshHandler = ct =>
            {
                ct.ThrowIfCancellationRequested();
                return Task.FromResult(SafeReadText(filePath));
            },
            InlineAiHandler = (request, ct) => RunInlineAiForFileAsync(project.Path, request, ct),
            InlineCompletionHandler = (request, ct) => RunInlineCompletionForFileAsync(project.Path, request, ct),
            EditorChatHandler = (request, ct) => RunEditorChatForFileAsync(project.Path, request, ct),
        };
        _fileTabStates[item.Id] = fileState;

        LoadLocalFileIntoState(filePath, fileState);

        if (_fileWatchBridge is not null && fileState.Kind is AwFileKind.Code or AwFileKind.Markdown)
        {
            var watchHandle = _fileWatchBridge.WatchFile(
                fileState,
                remotePath: filePath,
                watchedRoot: project.Path);
            _fileWatchHandles[item.Id] = watchHandle;
        }

        var hostKey = string.IsNullOrWhiteSpace(project.RemoteHost) ? "local" : project.RemoteHost;
        AwFileTabView CreateFileView() => new()
        {
            State = fileState,
            OnCopyPath = () => _ = _platformServices.Clipboard.SetTextAsync(filePath),
            OnCopyText = text =>
            {
                if (!string.IsNullOrEmpty(text))
                {
                    _ = _platformServices.Clipboard.SetTextAsync(text);
                }
            },
            OnPreviewHtml = () => OpenWebPreviewTab(localFilePath: filePath),
            OnOpenExternal = () =>
            {
                if (Uri.TryCreate(Path.GetFullPath(filePath), UriKind.Absolute, out var uri))
                {
                    _ = _platformServices.Launcher.LaunchUriAsync(uri);
                }
            },
            OnCodeEditorReady = editor =>
            {
                _pluginHost?.RegisterEditor(item.Id, filePath, editor, fileState.LanguageId, project.Id, fileState.IsReadOnly);
                if (_lspHost is not null)
                {
                    _ = AttachLspToFileTabAsync(item.Id, fileState, editor, project.Path, hostKey);
                }
            },
            OnSendSelectionToAgent = (path, content) => SendSelectionToActiveAgentSession(path, content),
        };

        var fileView = CreateFileView();

        // Populate Git gutter markers and attach LSP asynchronously when applicable.
        if (fileState.Kind is AwFileKind.Code or AwFileKind.Markdown && File.Exists(filePath))
        {
            _ = PopulateFileGitGutterAsync(project.Path, filePath, fileState);
            if (_lspHost is not null)
            {
                _ = AttachLspToFileTabAsync(item.Id, fileState, editor: null, project.Path, hostKey);
            }
        }

        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.File,
            fileView,
            hasUnsavedChanges: () => Task.FromResult(fileState.HasUnsavedChanges),
            onRelease: () =>
            {
                if (_fileWatchHandles.TryRemove(item.Id, out var watch))
                {
                    watch.Dispose();
                }

                if (_lspAttachments.TryRemove(item.Id, out var lsp))
                {
                    lsp.Dispose();
                }

                _pluginHost?.UnregisterEditor(item.Id);
                _fileTabStates.TryRemove(item.Id, out _);
                fileState.Dispose();
                return Task.CompletedTask;
            },
            viewFactory: CreateFileView);
    }

    private IAwTabContent CreateWebPreviewTabContent(Project project, ProjectItem item)
    {
        var isDeferredRestore = _projects.WasRestored(item.Id)
            && (!string.IsNullOrWhiteSpace(item.PreviewUrl) || !string.IsNullOrWhiteSpace(item.PreviewFilePath));
        var previewState = new AwWebPreviewTabState(
            initialUrl: item.PreviewUrl,
            localFilePath: item.PreviewFilePath,
            projectRoot: project.Path,
            clipboard: _platformServices.Clipboard,
            launcher: _platformServices.Launcher,
            isDeferredRestore: isDeferredRestore)
        {
            RevealInFileManagerHandler = RevealPathInFileManager,
        };
        previewState.Controller.AutoFreezeOnOverlay = true;

        void OnPreviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_disposed)
            {
                return;
            }

            if (string.Equals(e.PropertyName, nameof(AwWebPreviewTabState.CurrentUri), StringComparison.Ordinal))
            {
                if (previewState.IsLocalHtmlFile)
                {
                    var localPath = previewState.LocalFilePath;
                    if (!string.Equals(item.PreviewFilePath, localPath, StringComparison.Ordinal)
                        || item.PreviewUrl is not null)
                    {
                        item.PreviewFilePath = localPath;
                        item.PreviewUrl = null;
                        _ = _projects.FlushAsync();
                    }
                }
                else if (previewState.CurrentUri is { } uri)
                {
                    var absoluteUri = uri.AbsoluteUri;
                    if (!string.Equals(item.PreviewUrl, absoluteUri, StringComparison.Ordinal)
                        || item.PreviewFilePath is not null)
                    {
                        item.PreviewUrl = absoluteUri;
                        item.PreviewFilePath = null;
                        _ = _projects.FlushAsync();
                    }
                }
            }
            else if (string.Equals(e.PropertyName, nameof(AwWebPreviewTabState.PageTitle), StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(previewState.PageTitle))
            {
                var trimmedTitle = previewState.PageTitle.Trim();
                if (string.IsNullOrWhiteSpace(item.CustomTitle))
                {
                    _projects.SetItemTitle(item.Id, trimmedTitle);
                    RunOnUi(() =>
                    {
                        if (_projectDocks.TryGetValue(project.Id, out var dock)
                            && dock.Panes.TryGetValue(item.Id, out var pane))
                        {
                            pane.Title = trimmedTitle;
                        }
                    });
                }
            }
        }

        previewState.PropertyChanged += OnPreviewPropertyChanged;

        AwWebPreviewTabView CreatePreviewView() => new()
        {
            State = previewState,
        };

        var previewView = CreatePreviewView();

        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.WebPreview,
            previewView,
            onRelease: () =>
            {
                previewState.PropertyChanged -= OnPreviewPropertyChanged;
                previewState.Dispose();
                return Task.CompletedTask;
            },
            viewFactory: CreatePreviewView);
    }

    private IAwTabContent CreatePluginTabContent(Project project, ProjectItem item)
    {
        if (_pluginHost is not null && !string.IsNullOrWhiteSpace(item.ViewId))
        {
            var viewDesc = _pluginHost.Views.Find(item.ViewId);
            var panelDesc = viewDesc is null ? _pluginHost.Panels.Find(item.ViewId) : null;
            if (viewDesc is not null || panelDesc is not null)
            {
                var viewId = item.ViewId;
                var displayTitle = viewDesc?.DisplayTitle ?? panelDesc?.DisplayTitle ?? item.DisplayTitle;
                AwPluginPanelHost CreatePanelHost()
                {
                    var host = new AwPluginPanelHost
                    {
                        PanelId = viewId,
                        Title = displayTitle,
                        IsLoading = true,
                    };
                    if (_pluginSurfaces.TryGetValue(item.Id, out var loadedSurface))
                    {
                        loadedSurface.ApplyToPanelHost(host);
                        host.IsLoading = false;
                        host.OnRefresh = () => _ = loadedSurface.RefreshAsync();
                    }

                    return host;
                }

                var panelHost = CreatePanelHost();

                var tabReleased = 0;
                EventHandler? surfaceUpdatedHandler = null;
                _ = LoadPluginPanelSurfaceAsync(
                    item.Id,
                    viewId,
                    isView: viewDesc is not null,
                    panelHost,
                    () => Volatile.Read(ref tabReleased) != 0,
                    handler => surfaceUpdatedHandler = handler);

                return new AwTabContentHandle(
                    item.Id,
                    item.Kind,
                    panelHost,
                    onRelease: async () =>
                    {
                        Interlocked.Exchange(ref tabReleased, 1);
                        if (_pluginSurfaces.TryRemove(item.Id, out var surface))
                        {
                            if (surfaceUpdatedHandler is not null)
                            {
                                surface.Updated -= surfaceUpdatedHandler;
                            }

                            await surface.DisposeAsync().ConfigureAwait(false);
                        }
                    },
                    viewFactory: CreatePanelHost);
            }
        }

        Node CreateFallbackView()
        {
            var node = new Div
            {
                Style = "display:flex;flex-direction:column;width:100%;height:100%;padding:16px;gap:8px;background-color:var(--arc-background);",
                Children =
                [
                    new Text(item.DisplayTitle) { Style = "font-size:15px;font-weight:600;color:var(--arc-foreground);" },
                    new Text($"{project.Name} · {item.ViewId ?? item.Kind.ToString()}")
                    {
                        Style = "font-size:12px;color:var(--arc-text-muted);",
                    },
                ],
            };
            node.Attributes["data-tab-item"] = item.Id;
            node.Attributes["data-tab-kind"] = item.Kind.ToString();
            return node;
        }

        return new AwTabContentHandle(item.Id, item.Kind, CreateFallbackView(), viewFactory: CreateFallbackView);
    }

    private IEngineCatalog GetOrCreateEngineCatalog()
    {
        if (_engineCatalog is not null)
        {
            return _engineCatalog;
        }

        if (AwAppHost.IsInitialized && AwAppHost.TryGet<IEngineCatalog>() is { } registered)
        {
            _engineCatalog = registered;
            return _engineCatalog;
        }

        var providerService = (AwAppHost.IsInitialized ? AwAppHost.TryGet<IModelProviderService>() : null)
            ?? new ModelProviderService(new InMemoryProviderStore(), _secretStore ?? new NoSecretStore());
        var compiler = (AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentCommandCompiler>() : null)
            ?? new AgentCommandCompiler(
                (AwAppHost.IsInitialized ? AwAppHost.TryGet<IShellCommandBuilder>() : null)
                ?? FallbackShellCommandBuilder.Instance);
        var discovery = AwAppHost.IsInitialized ? AwAppHost.TryGet<IModelDiscovery>() : null;
        var accountService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentAccountService>() : null;
        var teamConfig = AwAppHost.IsInitialized ? AwAppHost.TryGet<ITeamConfigService>() : null;
        var scanner = _agentScanner
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentScanner>() : null)
            ?? EmptyAgentScanner.Instance;

        Func<AgentDefinition, IReadOnlyList<AgentAccountRecord>>? accountsLookup = null;
        if (accountService is not null)
        {
            accountsLookup = accountService.GetAccounts;
        }
        else if (_accountStore is not null)
        {
            accountsLookup = def =>
                _accountStore.Current.Accounts
                    .Where(a => string.Equals(a.AgentId, def.Id, StringComparison.OrdinalIgnoreCase))
                    .ToList();
        }

        _engineCatalog = new EngineCatalog(
            _agentCatalog,
            scanner,
            () => _settings.Current.Agents,
            providerService,
            compiler,
            discovery: discovery,
            accounts: accountsLookup,
            canRunInSession: static (definition, installation, settings) =>
                installation is not null
                || !string.IsNullOrWhiteSpace(settings.ProfileOf(definition.Id).Command)
                || AcpLaunchResolver.IsRemoteTransport(definition.Acp?.Transport),
            isTeamProviderEnforced: teamConfig is null
                ? null
                : project => project is not null && teamConfig.ResolveEnforcedPolicy(project)?.EnforceTeamProvider == true);

        return _engineCatalog;
    }

    private EngineContext BuildEngineContext(Project? project, string? currentAgentId, ProjectItem? item = null)
    {
        var effectiveProject = project ?? _projects.Current;
        var isRemoteHost = effectiveProject is not null
            && (!string.IsNullOrWhiteSpace(effectiveProject.RemoteHost) || !string.IsNullOrWhiteSpace(effectiveProject.SshHost));

        HashSet<string>? sessionAgentIds = null;
        if (item?.AgentSegments is { Count: > 0 })
        {
            sessionAgentIds = new HashSet<string>(
                item.AgentSegments.Select(static s => s.AgentId).Where(static id => !string.IsNullOrWhiteSpace(id)),
                StringComparer.OrdinalIgnoreCase);
        }

        return new EngineContext(
            Mode: EngineMode.Session,
            Project: effectiveProject,
            IsRemoteHost: isRemoteHost,
            CurrentAgentId: currentAgentId,
            SessionAgentIds: sessionAgentIds,
            Language: AppLangResources.CurrentLanguage);
    }

    private string? ResolveDefaultBackendRef(
        AgentDefinition def,
        IReadOnlyList<EngineBackend> backends,
        ProjectItem? item,
        Project? project,
        string? explicitOverride = null)
    {
        if (explicitOverride is not null)
        {
            if (backends.Count == 0)
            {
                return explicitOverride;
            }

            if (TryMatchBackendRef(backends, explicitOverride, out var matchedOverride))
            {
                return matchedOverride;
            }
        }

        if (item is not null
            && _previewedBackendsByTab.TryGetValue(item.Id, out var perEngine)
            && perEngine.TryGetValue(def.Id, out var remembered)
            && TryMatchBackendRef(backends, remembered, out var matchedRemembered))
        {
            return matchedRemembered;
        }

        if (item?.Launch?.BackendRef is { } launchBackend
            && string.Equals(item.AgentId, def.Id, StringComparison.OrdinalIgnoreCase)
            && TryMatchBackendRef(backends, launchBackend, out var matchedLaunch))
        {
            return matchedLaunch;
        }

        var backendResolver = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentBackendResolver>() : null;
        if (backendResolver is not null)
        {
            var preferred = backendResolver.ResolvePreferredBackendRef(def, _settings.Current.Agents.ProfileOf(def.Id), project);
            if (!string.IsNullOrWhiteSpace(preferred) && TryMatchBackendRef(backends, preferred, out var matchedPreferred))
            {
                return matchedPreferred;
            }
        }

        var defaultChoice = backends.FirstOrDefault(static b => b.IsDefaultChoice);
        if (defaultChoice is not null)
        {
            return defaultChoice.BackendRef;
        }

        return backends.Count > 0 ? backends[0].BackendRef : string.Empty;
    }

    private static bool TryMatchBackendRef(IReadOnlyList<EngineBackend> backends, string candidate, out string matched)
    {
        foreach (var backend in backends)
        {
            if (string.Equals(backend.BackendRef, candidate, StringComparison.Ordinal))
            {
                matched = backend.BackendRef;
                return true;
            }
        }

        if (string.IsNullOrWhiteSpace(candidate)
            || string.Equals(candidate, AgentBackendRefs.Account(AgentAccountRecord.DefaultId), StringComparison.Ordinal))
        {
            foreach (var backend in backends)
            {
                if (backend.IsDefaultChoice)
                {
                    matched = backend.BackendRef;
                    return true;
                }
            }
        }

        matched = string.Empty;
        return false;
    }

    private static List<AwEngineBackendOption> BuildBackendOptions(IReadOnlyList<EngineBackend> backends, bool isRemoteHost)
    {
        var result = new List<AwEngineBackendOption>(backends.Count);
        foreach (var backend in backends)
        {
            var label = backend.IsDefaultChoice || string.IsNullOrWhiteSpace(backend.Label)
                ? AppLangResources.Get(isRemoteHost
                    ? AppLangResourceKind.EnginePickerFollowGlobal
                    : AppLangResourceKind.EnginePickerProviderDefault)
                : backend.Label;
            result.Add(new AwEngineBackendOption(
                BackendRef: backend.BackendRef,
                Label: label,
                Meta: backend.Meta,
                IsAccount: backend.Kind == EngineBackendKind.Account,
                IsTunnel: backend.Kind == EngineBackendKind.Tunnel));
        }

        return result;
    }

    private static List<(string Id, string Label, string? Description, string? Meta)> BuildModelsForEngine(
        IEngineCatalog engineCatalog,
        AgentDefinition def,
        string? backendRef,
        EngineContext context)
    {
        var catalogModels = engineCatalog.ListModels(def, backendRef, context);
        if (catalogModels.Count > 0)
        {
            return NormalizeEngineModels(def, catalogModels);
        }

        var fallback = BuildFallbackModelsForDefinition(def);
        var list = new List<(string Id, string Label, string? Description, string? Meta)>(fallback.Count);
        foreach (var item in fallback)
        {
            list.Add((item.Id, item.Label, item.Description, null));
        }

        return list;
    }

    private static List<(string Id, string Label, string? Description, string? Meta)> NormalizeEngineModels(
        AgentDefinition def,
        IReadOnlyList<EngineModel> models)
    {
        var stripEffortSuffixes = def.Capabilities.Effort?.Options is { Count: > 0 };
        var result = new List<(string Id, string Label, string? Description, string? Meta)>(models.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenStrippedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var model in models)
        {
            if (string.IsNullOrWhiteSpace(model.Id) || !seenIds.Add(model.Id))
            {
                continue;
            }

            var rawLabel = string.IsNullOrWhiteSpace(model.Label) ? model.Id : model.Label.Trim();
            var isManagedProvider = !string.IsNullOrWhiteSpace(model.ProviderName);
            var displayLabel = (!isManagedProvider && stripEffortSuffixes)
                ? StripEffortVariantSuffix(rawLabel)
                : rawLabel;

            if (!isManagedProvider
                && stripEffortSuffixes
                && !string.Equals(displayLabel, rawLabel, StringComparison.Ordinal)
                && !seenStrippedLabels.Add(displayLabel))
            {
                continue;
            }

            result.Add((model.Id, displayLabel, model.Note, model.ProviderName));
        }

        return result;
    }

    private string? DescribeConfiguredBackend(AgentDefinition? definition, ProjectItem? item, Project? project)
    {
        if (definition is null)
        {
            return null;
        }

        var backendResolver = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentBackendResolver>() : null;
        if (backendResolver is null)
        {
            return null;
        }

        var backendRef = !string.IsNullOrWhiteSpace(item?.Launch?.BackendRef)
            ? item.Launch.BackendRef
            : backendResolver.ResolvePreferredBackendRef(definition, _settings.Current.Agents.ProfileOf(definition.Id), project);
        return backendResolver.DescribeBackend(definition, backendRef);
    }

    /// <summary>
    /// Previews another engine tab or backend choice inside an open AgentGui tab's EnginePicker without
    /// immediately restarting the active session, populating its backends, models (plus async model discovery),
    /// effort stops, and preview model header.
    /// </summary>
    public void PreviewEngineInPicker(
        string itemId,
        string engineId,
        string? backendRef = null,
        bool forceRefresh = false)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(itemId)
            || string.IsNullOrWhiteSpace(engineId)
            || !_agentSessions.TryGetValue(itemId, out var controller))
        {
            return;
        }

        var def = _agentCatalog.Find(engineId.Trim());
        if (def is null)
        {
            return;
        }

        var state = controller.State;
        var project = _projects.Current;
        var projectItem = _projects.FindItem(itemId);
        var engineCatalog = GetOrCreateEngineCatalog();
        var context = BuildEngineContext(project, state.AgentId, projectItem);
        var backends = engineCatalog.ListBackends(def, context);

        if (backendRef is not null)
        {
            var perEngine = _previewedBackendsByTab.GetOrAdd(
                itemId,
                static _ => new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            perEngine[def.Id] = backendRef;
        }

        var effectiveBackend = ResolveDefaultBackendRef(def, backends, projectItem, project, explicitOverride: backendRef);
        var backendOptions = BuildBackendOptions(backends, context.IsRemoteHost);
        var isActiveEngine = string.Equals(def.Id, state.AgentId, StringComparison.OrdinalIgnoreCase);
        var shouldReplaceModels = !isActiveEngine
            || backendRef is not null
            || forceRefresh
            || !state.Composer.EnginePicker.Models.Any(m => string.Equals(m.EngineId, def.Id, StringComparison.OrdinalIgnoreCase));
        var catalogModels = shouldReplaceModels
            ? BuildModelsForEngine(engineCatalog, def, effectiveBackend, context)
            : null;

        var shouldDiscover = !context.IsRemoteHost
            && def.Capabilities.Model?.Discover is not null
            && !AgentBackendRefs.TryParseProvider(effectiveBackend, out _)
            && !AgentBackendRefs.TryParseTunnel(effectiveBackend, out _)
            && (forceRefresh || (catalogModels is { Count: 0 }) || !isActiveEngine);

        var discoveryVersion = _modelDiscoveryVersions.AddOrUpdate(itemId, 1, static (_, current) => current + 1);

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            var picker = state.Composer.EnginePicker;
            picker.SelectedEngineId = def.Id;
            picker.Backends.Clear();
            foreach (var option in backendOptions)
            {
                picker.Backends.Add(option);
            }

            picker.SelectedBackendRef = effectiveBackend ?? string.Empty;

            if (catalogModels is not null)
            {
                ReplaceEngineModelsInPicker(
                    picker,
                    def.Id,
                    catalogModels,
                    activeModelId: isActiveEngine ? state.Composer.SelectedModelId : null);
            }

            ApplyPreviewCapabilitiesToPicker(
                state,
                def,
                effectiveBackend,
                isActiveEngine,
                useLiveActiveEffort: isActiveEngine && backendRef is null && state.Composer.EffortLabels.Count > 0,
                engineCatalog,
                context);

            picker.IsLoadingModels = shouldDiscover;
        });

        if (shouldDiscover)
        {
            _ = DiscoverPreviewModelsAsync(
                controller,
                itemId,
                def,
                effectiveBackend,
                context,
                forceRefresh,
                discoveryVersion);
        }
    }

    private async Task RefreshAgentModelsOrPreviewAsync(string itemId)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(itemId)
            || !_agentSessions.TryGetValue(itemId, out var controller))
        {
            return;
        }

        var selectedEngine = controller.State.Composer.EnginePicker.SelectedEngineId;
        var selectedBackend = controller.State.Composer.EnginePicker.SelectedBackendRef;
        if (!string.IsNullOrWhiteSpace(selectedEngine)
            && !string.Equals(selectedEngine, controller.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            PreviewEngineInPicker(itemId, selectedEngine, selectedBackend, forceRefresh: true);
            return;
        }

        var refreshed = await RefreshAgentModelsAsync(itemId).ConfigureAwait(false);
        if (!refreshed && !_disposed)
        {
            PreviewEngineInPicker(
                itemId,
                controller.AgentId,
                string.IsNullOrEmpty(selectedBackend) ? null : selectedBackend,
                forceRefresh: true);
        }
    }

    private async Task DiscoverPreviewModelsAsync(
        AwAcpSessionController controller,
        string itemId,
        AgentDefinition def,
        string? backendRef,
        EngineContext context,
        bool forceRefresh,
        long version)
    {
        IReadOnlyList<EngineModel> discovered = [];
        try
        {
            var engineCatalog = GetOrCreateEngineCatalog();
            discovered = await engineCatalog.DiscoverModelsAsync(
                def,
                backendRef,
                context,
                forceRefresh,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (_disposed
                || !_modelDiscoveryVersions.TryGetValue(itemId, out var latestVersion)
                || latestVersion != version)
            {
                return;
            }

            var state = controller.State;
            var picker = state.Composer.EnginePicker;
            var stillPreviewingSame = string.Equals(picker.SelectedEngineId, def.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(picker.SelectedBackendRef, backendRef ?? string.Empty, StringComparison.Ordinal);

            if (discovered.Count > 0)
            {
                var normalized = NormalizeEngineModels(def, discovered);
                var isActiveEngine = string.Equals(def.Id, state.AgentId, StringComparison.OrdinalIgnoreCase);
                ReplaceEngineModelsInPicker(
                    picker,
                    def.Id,
                    normalized,
                    activeModelId: isActiveEngine ? state.Composer.SelectedModelId : null);

                if (stillPreviewingSame)
                {
                    ApplyPreviewCapabilitiesToPicker(
                        state,
                        def,
                        backendRef,
                        isActiveEngine,
                        useLiveActiveEffort: isActiveEngine && state.Composer.EffortLabels.Count > 0,
                        GetOrCreateEngineCatalog(),
                        context);
                }
            }

            if (stillPreviewingSame)
            {
                picker.IsLoadingModels = false;
            }
        });
    }

    private static void ReplaceEngineModelsInPicker(
        AwEnginePickerState picker,
        string engineId,
        IReadOnlyList<(string Id, string Label, string? Description, string? Meta)> models,
        string? activeModelId)
    {
        var pinnedIds = new HashSet<string>(StringComparer.Ordinal);
        var firstRemovedIndex = -1;
        for (var i = picker.Models.Count - 1; i >= 0; i--)
        {
            var existing = picker.Models[i];
            if (string.Equals(existing.EngineId, engineId, StringComparison.OrdinalIgnoreCase))
            {
                if (existing.IsPinned)
                {
                    pinnedIds.Add(existing.Id);
                }

                firstRemovedIndex = i;
                picker.Models.RemoveAt(i);
            }
        }

        var insertAt = firstRemovedIndex >= 0 && firstRemovedIndex <= picker.Models.Count
            ? firstRemovedIndex
            : picker.Models.Count;

        foreach (var model in models)
        {
            var isSelected = !string.IsNullOrWhiteSpace(activeModelId)
                && string.Equals(model.Id, activeModelId, StringComparison.Ordinal);
            picker.Models.Insert(insertAt++, new AwEngineModelItem(
                Id: model.Id,
                EngineId: engineId,
                Label: model.Label,
                Description: model.Description,
                Meta: model.Meta,
                ModelIconKey: ModelIcons.KeyFor(model.Id) ?? ModelIcons.KeyFor(model.Label) ?? engineId,
                IsPinned: pinnedIds.Contains(model.Id),
                IsSelected: isSelected));
        }
    }

    private void ApplyPreviewCapabilitiesToPicker(
        AwAgentGuiTabState state,
        AgentDefinition def,
        string? backendRef,
        bool isActiveEngine,
        bool useLiveActiveEffort,
        IEngineCatalog engineCatalog,
        EngineContext context)
    {
        var picker = state.Composer.EnginePicker;
        var agentSettings = _settings.Current.Agents;
        var engineModels = picker.Models
            .Where(m => string.Equals(m.EngineId, def.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        string? previewModelId = null;
        string? previewModelLabel = null;
        string? previewModelIconKey = null;

        if (isActiveEngine && !string.IsNullOrWhiteSpace(state.Composer.SelectedModelId))
        {
            var matched = engineModels.FirstOrDefault(m => string.Equals(m.Id, state.Composer.SelectedModelId, StringComparison.Ordinal));
            previewModelId = matched?.Id ?? state.Composer.SelectedModelId;
            previewModelLabel = matched?.Label ?? (!string.IsNullOrWhiteSpace(state.Composer.SelectedModelLabel)
                ? state.Composer.SelectedModelLabel
                : previewModelId);
            previewModelIconKey = matched?.ModelIconKey
                ?? (!string.IsNullOrWhiteSpace(state.Composer.SelectedModelIconKey)
                    ? state.Composer.SelectedModelIconKey
                    : ModelIcons.KeyFor(previewModelId) ?? def.Id);
        }
        else
        {
            var preferredModel = agentSettings.ProfileOf(def.Id).Model;
            var matched = !string.IsNullOrWhiteSpace(preferredModel)
                ? engineModels.FirstOrDefault(m => string.Equals(m.Id, preferredModel, StringComparison.OrdinalIgnoreCase))
                : null;
            matched ??= engineModels.FirstOrDefault();
            if (matched is not null)
            {
                previewModelId = matched.Id;
                previewModelLabel = matched.Label;
                previewModelIconKey = matched.ModelIconKey ?? ModelIcons.KeyFor(matched.Id) ?? def.Id;
            }
            else
            {
                previewModelId = preferredModel;
                previewModelLabel = !string.IsNullOrWhiteSpace(preferredModel) ? preferredModel : def.Name;
                previewModelIconKey = ModelIcons.KeyFor(preferredModel) ?? def.Id;
            }
        }

        picker.PreviewEffortModelLabel = previewModelLabel ?? def.Name;
        picker.PreviewEffortModelIconKey = previewModelIconKey ?? def.Id;

        if (useLiveActiveEffort)
        {
            picker.EffortLabels.Clear();
            foreach (var label in state.Composer.EffortLabels)
            {
                picker.EffortLabels.Add(label);
            }

            picker.EffortIndex = Math.Clamp(state.Composer.SelectedEffortIndex, 0, Math.Max(0, picker.EffortLabels.Count - 1));
            picker.SupportsFastMode = state.Composer.ShowFastToggle;
            picker.SupportsThinkingToggle = state.Composer.ShowThinkingToggle;
            return;
        }

        var efforts = engineCatalog.ListEfforts(def, backendRef, previewModelId, context);
        picker.EffortLabels.Clear();
        if (efforts.Count > 0)
        {
            var preferredEffort = agentSettings.ProfileOf(def.Id).Effort;
            var effortIdx = Math.Min(1, efforts.Count - 1);
            for (var i = 0; i < efforts.Count; i++)
            {
                picker.EffortLabels.Add(efforts[i].Label);
                if (!string.IsNullOrWhiteSpace(preferredEffort)
                    && string.Equals(efforts[i].Id, preferredEffort, StringComparison.OrdinalIgnoreCase))
                {
                    effortIdx = i;
                }
            }

            picker.EffortIndex = effortIdx;
        }
        else
        {
            picker.EffortIndex = 0;
        }

        picker.SupportsFastMode = def.Capabilities.Fast is not null;
        picker.SupportsThinkingToggle = false;
    }

    private void PopulateAgentCatalogEngines(
        AwAgentGuiTabState state,
        AgentDefinition? activeDefinition,
        ProjectItem? item = null,
        string? preferredModelOverride = null,
        string? preferredBackendOverride = null)
    {
        var picker = state.Composer.EnginePicker;
        picker.Engines.Clear();
        picker.Models.Clear();
        picker.Backends.Clear();
        picker.SelectedBackendRef = string.Empty;
        picker.IsLoadingModels = false;
        state.Composer.ModeChoices.Clear();
        state.Composer.ShowModeSelector = false;

        var agentSettings = _settings.Current.Agents;
        var project = _projects.Current;
        var engineCatalog = GetOrCreateEngineCatalog();
        var context = BuildEngineContext(project, activeDefinition?.Id ?? state.AgentId, item);
        var candidates = SelectAvailableAcpEngines(activeDefinition, agentSettings);

        string? activeDefaultModel = null;
        string? activeDefaultLabel = null;
        string? activeBackendRef = null;
        foreach (var def in candidates)
        {
            var isInstalled = _agentScanner?.Find(def.Id) is not null;
            var isCurrent = activeDefinition is not null && string.Equals(def.Id, activeDefinition.Id, StringComparison.OrdinalIgnoreCase);
            picker.Engines.Add(new AwEngineTabItem(
                Id: def.Id,
                Name: def.Name,
                AgentId: def.Id,
                IsRunning: isInstalled || isCurrent));

            var backends = engineCatalog.ListBackends(def, context);
            var effectiveBackend = ResolveDefaultBackendRef(
                def,
                backends,
                item,
                project,
                explicitOverride: isCurrent ? preferredBackendOverride : null);
            var cleanModels = BuildModelsForEngine(engineCatalog, def, effectiveBackend, context);

            if (isCurrent)
            {
                activeBackendRef = effectiveBackend;
                foreach (var option in BuildBackendOptions(backends, context.IsRemoteHost))
                {
                    picker.Backends.Add(option);
                }

                picker.SelectedBackendRef = effectiveBackend ?? string.Empty;

                var preferred = !string.IsNullOrWhiteSpace(preferredModelOverride)
                    ? preferredModelOverride
                    : (item?.Launch?.Model
                        ?? agentSettings.ProfileOf(def.Id).Model
                        ?? agentSettings.DefaultModel);
                if (cleanModels.Count > 0)
                {
                    var matchedIdx = !string.IsNullOrWhiteSpace(preferred)
                        ? cleanModels.FindIndex(m => string.Equals(m.Id, preferred, StringComparison.OrdinalIgnoreCase))
                        : -1;
                    if (matchedIdx >= 0)
                    {
                        activeDefaultModel = cleanModels[matchedIdx].Id;
                        activeDefaultLabel = cleanModels[matchedIdx].Label;
                    }
                    else if (!string.IsNullOrWhiteSpace(preferredModelOverride))
                    {
                        activeDefaultModel = preferredModelOverride;
                        activeDefaultLabel = preferredModelOverride;
                    }
                    else
                    {
                        activeDefaultModel = cleanModels[0].Id;
                        activeDefaultLabel = cleanModels[0].Label;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(preferredModelOverride))
                {
                    activeDefaultModel = preferredModelOverride;
                    activeDefaultLabel = preferredModelOverride;
                }
            }

            foreach (var model in cleanModels)
            {
                picker.Models.Add(new AwEngineModelItem(
                    Id: model.Id,
                    EngineId: def.Id,
                    Label: model.Label,
                    Description: model.Description,
                    Meta: model.Meta,
                    ModelIconKey: ModelIcons.KeyFor(model.Id) ?? ModelIcons.KeyFor(model.Label) ?? def.Id,
                    IsSelected: isCurrent
                        && string.Equals(model.Id, activeDefaultModel, StringComparison.Ordinal)));
            }
        }

        picker.SelectedEngineId = state.AgentId;
        if (!string.IsNullOrWhiteSpace(activeDefaultModel))
        {
            state.Composer.SelectedModelId = activeDefaultModel;
            state.Composer.SelectedModelLabel = activeDefaultLabel ?? activeDefaultModel;
            state.Composer.SelectedModelIconKey = ModelIcons.KeyFor(activeDefaultModel)
                ?? ModelIcons.KeyFor(activeDefaultLabel)
                ?? state.AgentId;
            picker.SelectModel(activeDefaultModel);
            state.Composer.ShowModelSelector = true;
        }
        else
        {
            state.Composer.SelectedModelId = string.Empty;
            state.Composer.SelectedModelLabel = state.AgentName;
            state.Composer.SelectedModelIconKey = state.AgentId;
            state.Composer.ShowModelSelector = false;
        }

        picker.PreviewEffortModelLabel = state.Composer.SelectedModelLabel;
        picker.PreviewEffortModelIconKey = state.Composer.SelectedModelIconKey;

        // Populate effort slider from EngineCatalog (narrowed per model/provider) until live ACP reports options.
        state.Composer.EffortLabels.Clear();
        picker.EffortLabels.Clear();
        var catalogEfforts = activeDefinition is not null
            ? engineCatalog.ListEfforts(activeDefinition, activeBackendRef, activeDefaultModel, context)
            : [];
        if (catalogEfforts.Count > 0)
        {
            var preferredEffort = item?.Launch?.Effort ?? agentSettings.ProfileOf(state.AgentId).Effort;
            var effortIdx = 0;
            for (var i = 0; i < catalogEfforts.Count; i++)
            {
                var label = catalogEfforts[i].Label;
                state.Composer.EffortLabels.Add(label);
                picker.EffortLabels.Add(label);
                if (!string.IsNullOrWhiteSpace(preferredEffort)
                    && string.Equals(catalogEfforts[i].Id, preferredEffort, StringComparison.OrdinalIgnoreCase))
                {
                    effortIdx = i;
                }
            }

            state.Composer.SelectedEffortIndex = effortIdx;
            picker.EffortIndex = effortIdx;
            state.Composer.ShowEffortSelector = catalogEfforts.Count > 1;
        }
        else
        {
            state.Composer.ShowEffortSelector = false;
        }

        var supportsFast = activeDefinition?.Capabilities.Fast is not null;
        state.Composer.ShowFastToggle = supportsFast;
        picker.SupportsFastMode = supportsFast;
        state.Composer.ShowThinkingToggle = false;
        picker.SupportsThinkingToggle = false;

        var configuredPermission = item?.Launch?.Permission
            ?? agentSettings.ProfileOf(state.AgentId).Permission
            ?? agentSettings.DefaultPermission;
        if (!string.IsNullOrWhiteSpace(configuredPermission))
        {
            var uiPerm = string.Equals(configuredPermission, PermissionModes.Full, StringComparison.OrdinalIgnoreCase)
                ? "bypassPermissions"
                : configuredPermission;
            state.Composer.SelectPermission(uiPerm);
        }
    }

    private List<AgentDefinition> SelectAvailableAcpEngines(AgentDefinition? activeDefinition, AgentSettings agentSettings)
    {
        var selected = new List<AgentDefinition>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (activeDefinition is not null && seen.Add(activeDefinition.Id))
        {
            selected.Add(activeDefinition);
        }

        foreach (var def in _agentCatalog.Definitions)
        {
            if (!def.SupportsAcp || !seen.Add(def.Id))
            {
                continue;
            }

            var profile = agentSettings.ProfileOf(def.Id);
            if (!profile.Enabled)
            {
                continue;
            }

            var isInstalled = _agentScanner?.Find(def.Id) is not null;
            var hasOverride = !string.IsNullOrWhiteSpace(profile.Command);
            var isRemote = AcpLaunchResolver.IsRemoteTransport(def.Acp?.Transport);
            if (!isInstalled && !hasOverride && !isRemote)
            {
                continue;
            }

            selected.Add(def);
        }

        var activeId = activeDefinition?.Id;
        var defaultId = agentSettings.DefaultAgentId;
        selected.Sort((a, b) =>
        {
            var aCurrent = string.Equals(a.Id, activeId, StringComparison.OrdinalIgnoreCase);
            var bCurrent = string.Equals(b.Id, activeId, StringComparison.OrdinalIgnoreCase);
            if (aCurrent != bCurrent)
            {
                return aCurrent ? -1 : 1;
            }

            var aDefault = !string.IsNullOrWhiteSpace(defaultId) && string.Equals(a.Id, defaultId, StringComparison.OrdinalIgnoreCase);
            var bDefault = !string.IsNullOrWhiteSpace(defaultId) && string.Equals(b.Id, defaultId, StringComparison.OrdinalIgnoreCase);
            if (aDefault != bDefault)
            {
                return aDefault ? -1 : 1;
            }

            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        return selected;
    }

    private static List<(string Id, string Label, string? Description)> BuildFallbackModelsForDefinition(AgentDefinition def)
    {
        var options = def.Capabilities.Model?.Options;
        if (options is not { Count: > 0 })
        {
            return [];
        }

        var stripEffortSuffixes = def.Capabilities.Effort?.Options is { Count: > 0 };
        var result = new List<(string Id, string Label, string? Description)>(options.Count);
        var seenLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var opt in options)
        {
            if (string.IsNullOrWhiteSpace(opt.Id))
            {
                continue;
            }

            var rawLabel = string.IsNullOrWhiteSpace(opt.Label) ? opt.Id : opt.Label.Trim();
            var displayLabel = stripEffortSuffixes ? StripEffortVariantSuffix(rawLabel) : rawLabel;
            if (stripEffortSuffixes && !seenLabels.Add(displayLabel))
            {
                continue;
            }

            result.Add((opt.Id, displayLabel, opt.Note));
        }

        return result;
    }

    private static string StripEffortVariantSuffix(string label)
    {
        ReadOnlySpan<string> suffixes =
        [
            " (XHigh)",
            " (Extra High)",
            " (Extra high)",
            " (High)",
            " (Medium)",
            " (Low)",
            " (Max)",
            " (Minimal)",
        ];

        foreach (var suffix in suffixes)
        {
            if (label.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && label.Length > suffix.Length)
            {
                return label[..^suffix.Length].TrimEnd();
            }
        }

        return label;
    }

    private (string? BadgeLabel, IReadOnlyDictionary<string, string>? AccountEnv, IReadOnlyList<string>? UnsetEnv) ResolveAgentAccountLaunch(
        string agentId,
        AgentDefinition? definition,
        ProjectItem? item)
    {
        if (_accountStore is null || string.IsNullOrWhiteSpace(agentId))
        {
            return (null, null, null);
        }

        var doc = _accountStore.Current;
        if (doc.Accounts.Count == 0)
        {
            return (null, null, null);
        }

        var targetAccountId = item?.Launch?.AccountId;
        if (string.IsNullOrWhiteSpace(targetAccountId)
            && doc.ActiveGlobalAccounts.TryGetValue(agentId, out var activeGlobalId))
        {
            targetAccountId = activeGlobalId;
        }

        AgentAccountRecord? account = null;
        if (!string.IsNullOrWhiteSpace(targetAccountId))
        {
            account = doc.Accounts.FirstOrDefault(a =>
                string.Equals(a.AgentId, agentId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Id, targetAccountId, StringComparison.Ordinal));
        }

        account ??= doc.Accounts.FirstOrDefault(a =>
            string.Equals(a.AgentId, agentId, StringComparison.OrdinalIgnoreCase) && !a.IsDefaultOrigin);

        if (account is null)
        {
            return (null, null, null);
        }

        var badge = !string.IsNullOrWhiteSpace(account.Label)
            ? account.Label.Trim()
            : (!string.IsNullOrWhiteSpace(account.Identity) ? account.Identity.Trim() : null);

        Dictionary<string, string>? env = null;
        IReadOnlyList<string>? unset = null;
        if (!account.IsDefaultOrigin
            && !string.IsNullOrWhiteSpace(account.Directory)
            && !string.IsNullOrWhiteSpace(definition?.Accounts?.Env))
        {
            env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [definition.Accounts.Env] = account.Directory,
            };
            if (definition.Accounts.UnsetEnv is { Count: > 0 } toUnset)
            {
                unset = toUnset;
            }
        }

        return (badge, env, unset);
    }

    private async Task HydrateLocalTranscriptInBackgroundAsync(
        AwAcpSessionController controller,
        string resumeSessionId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(resumeSessionId) || controller.State.Messages.Count > 0)
        {
            return;
        }

        try
        {
            var sessionService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentSessionService>() : null;
            await controller.TryHydrateLocalTranscriptFallbackAsync(
                resumeSessionId,
                sessionService: sessionService).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async Task<(string? BadgeLabel, IReadOnlyDictionary<string, string>? AccountEnv, IReadOnlyList<string>? UnsetEnv, string? ResolvedBackendRef)>
        ResolveAgentBackendLaunchAsync(
            string agentId,
            AgentDefinition? definition,
            Project? project,
            ProjectItem? item,
            string? explicitBackendRef,
            string? modelId,
            CancellationToken cancellationToken)
    {
        if (definition is not null && AwAppHost.IsInitialized && AwAppHost.TryGet<IAgentBackendResolver>() is { } backendResolver)
        {
            var profile = _settings.Current.Agents.ProfileOf(definition.Id);
            var launch = explicitBackendRef is not null || !string.IsNullOrWhiteSpace(modelId)
                ? new AgentLaunchOptions
                {
                    Model = !string.IsNullOrWhiteSpace(modelId) ? modelId : item?.Launch?.Model,
                    Effort = item?.Launch?.Effort,
                    Permission = item?.Launch?.Permission,
                    AccountId = item?.Launch?.AccountId,
                    BackendRef = explicitBackendRef ?? item?.Launch?.BackendRef,
                    Surface = item?.Launch?.Surface ?? AgentSurface.Gui,
                }
                : item?.Launch;

            try
            {
                var resolved = await backendResolver.ResolveAsync(
                    definition,
                    profile,
                    project,
                    launch,
                    cancellationToken,
                    defaultModel: _settings.Current.Agents.DefaultModel).ConfigureAwait(false);
                var badge = resolved.IsProvider || (resolved.Account is { IsDefaultOrigin: false })
                    ? resolved.DisplayName
                    : null;
                return (badge, resolved.Environment, resolved.UnsetEnvironment, resolved.BackendRef);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }

        var (fallbackBadge, fallbackEnv, fallbackUnset) = ResolveAgentAccountLaunch(agentId, definition, item);
        return (fallbackBadge, fallbackEnv, fallbackUnset, explicitBackendRef ?? item?.Launch?.BackendRef);
    }

    private async Task AutoConnectAgentSessionAsync(
        AwAcpSessionController controller,
        ProjectItem item,
        string? resumeSessionId)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var def = _agentCatalog.Find(controller.AgentId);
            var (badge, env, unset, _) = await ResolveAgentBackendLaunchAsync(
                controller.AgentId,
                def,
                _projects.Current,
                item,
                explicitBackendRef: item.Launch?.BackendRef,
                modelId: item.Launch?.Model,
                CancellationToken.None).ConfigureAwait(false);
            if (env is not null || unset is not null)
            {
                controller.AccountEnvironment = env;
                controller.UnsetEnvironment = unset;
            }

            if (!string.IsNullOrWhiteSpace(badge))
            {
                RunOnUi(() =>
                {
                    if (!_disposed)
                    {
                        controller.State.Composer.AccountBadgeLabel = badge;
                        controller.State.Composer.RunningBackendLabel = badge;
                    }
                });
            }
        }
        catch (Exception)
        {
        }

        try
        {
            await controller.EnsureStartedAsync(resumeSessionId).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Background startup failures are non-fatal (e.g., CLI binary not installed or tab closed mid-connect).
        }

        // Whether EnsureStartedAsync succeeded with 0 replayed turns (e.g., adapter does not replay via
        // session/load or fell back to session/new) or failed offline, always ensure local transcript history
        // is hydrated so restored tabs never stay empty when saved history exists on disk.
        if (!_disposed && !string.IsNullOrWhiteSpace(resumeSessionId) && controller.State.Messages.Count == 0)
        {
            try
            {
                var sessionService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentSessionService>() : null;
                await controller.TryHydrateLocalTranscriptFallbackAsync(
                    resumeSessionId,
                    sessionService: sessionService).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    private async Task SwitchAgentCoreAsync(
        AwAcpSessionController controller,
        string itemId,
        string agentId,
        string? modelId,
        bool throwOnConnectError,
        CancellationToken cancellationToken)
    {
        var requestedId = agentId.Trim();
        var targetDef = _agentCatalog.Find(requestedId);
        var resolvedId = targetDef?.Id ?? requestedId;
        var resolvedName = targetDef?.Name ?? resolvedId;
        var projectItem = _projects.FindItem(itemId);
        var project = _projects.Current;

        string? chosenBackendRef = null;
        if (_previewedBackendsByTab.TryGetValue(itemId, out var perEngine)
            && perEngine.TryGetValue(resolvedId, out var previewedBackend))
        {
            chosenBackendRef = previewedBackend;
        }

        var sameAgent = string.Equals(controller.AgentId, resolvedId, StringComparison.OrdinalIgnoreCase);
        var currentLaunchBackend = projectItem?.Launch?.BackendRef;
        var backendChanged = chosenBackendRef is not null
            && !string.Equals(chosenBackendRef, currentLaunchBackend ?? string.Empty, StringComparison.Ordinal);

        if (sameAgent && !backendChanged)
        {
            if (!string.IsNullOrWhiteSpace(modelId)
                && !string.Equals(controller.ActiveModelId, modelId, StringComparison.Ordinal))
            {
                try
                {
                    await controller.SelectModelAsync(modelId, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception) when (!throwOnConnectError)
                {
                }
            }

            return;
        }

        var (accountBadge, accountEnv, unsetEnv, effectiveBackendRef) = await ResolveAgentBackendLaunchAsync(
            resolvedId,
            targetDef,
            project,
            item: sameAgent ? projectItem : null,
            explicitBackendRef: chosenBackendRef,
            modelId: modelId,
            cancellationToken).ConfigureAwait(false);
        var persistedBackendRef = chosenBackendRef ?? effectiveBackendRef;

        controller.AccountEnvironment = accountEnv;
        controller.UnsetEnvironment = unsetEnv;

        if (sameAgent)
        {
            if (projectItem is not null)
            {
                _projects.SetItemBackendRef(itemId, persistedBackendRef);
            }

            RunOnUi(() =>
            {
                var state = controller.State;
                state.Composer.AccountBadgeLabel = accountBadge ?? string.Empty;
                state.Composer.RunningBackendLabel = accountBadge ?? string.Empty;
                PopulateAgentCatalogEngines(
                    state,
                    targetDef,
                    projectItem,
                    preferredModelOverride: modelId,
                    preferredBackendOverride: persistedBackendRef);
            });

            try
            {
                var started = await controller.SwitchAgentAsync(resolvedId, modelId, cancellationToken).ConfigureAwait(false);
                if (!_disposed && !string.IsNullOrWhiteSpace(started.SessionId))
                {
                    _projects.SetItemSessionId(itemId, started.SessionId, isAcp: true);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (!throwOnConnectError)
            {
            }

            return;
        }

        var now = DateTimeOffset.UtcNow;
        var previousSegment = new AgentSessionSegment
        {
            AgentId = controller.AgentId,
            AgentName = controller.DisplayTitle,
            AcpSessionId = controller.SessionId ?? controller.ConfiguredResumeSessionId,
            Model = controller.ActiveModelId,
            EndedAt = now,
        };
        var activeSegment = new AgentSessionSegment
        {
            AgentId = resolvedId,
            AgentName = resolvedName,
            Model = modelId,
            StartedAt = now,
        };

        var nextLaunch = projectItem?.Launch is { } existingLaunch
            ? new AgentLaunchOptions
            {
                Model = !string.IsNullOrWhiteSpace(modelId) ? modelId : null,
                Effort = existingLaunch.Effort,
                Permission = existingLaunch.Permission,
                BackendRef = persistedBackendRef,
                Surface = existingLaunch.Surface,
            }
            : (!string.IsNullOrWhiteSpace(modelId) || persistedBackendRef is not null
                ? new AgentLaunchOptions
                {
                    Model = !string.IsNullOrWhiteSpace(modelId) ? modelId : null,
                    BackendRef = persistedBackendRef,
                    Surface = AgentSurface.Gui,
                }
                : null);

        var previousAgentName = controller.DisplayTitle;
        RunOnUi(() =>
        {
            var state = controller.State;
            var hadMessages = state.Messages.Count > 0;
            state.AgentId = resolvedId;
            state.AgentName = resolvedName;
            state.AcpProtocolBadgeText = targetDef?.SupportsAcp == true ? "ACP" : "CLI";
            state.SourceLabel = targetDef?.OriginName ?? (targetDef?.IsCustom == true ? "Custom" : "Built-in");
            state.Composer.AccountBadgeLabel = accountBadge ?? string.Empty;
            state.Composer.RunningBackendLabel = accountBadge ?? string.Empty;
            PopulateAgentCatalogEngines(
                state,
                targetDef,
                projectItem,
                preferredModelOverride: modelId,
                preferredBackendOverride: persistedBackendRef);

            if (hadMessages)
            {
                controller.HasMultiAgentHistory = true;
                controller.PersistMultiAgentTimeline = true;
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = "msg-switch-" + Guid.NewGuid().ToString("N")[..8],
                    Kind = AwTimelineItemKind.System,
                    AgentId = resolvedId,
                    AuthorName = resolvedName,
                    Text = $"{previousAgentName} → {resolvedName}",
                    TimestampText = DateTimeOffset.Now.ToString("HH:mm", CultureInfo.InvariantCulture),
                });
            }
        });

        if (projectItem is not null)
        {
            _projects.SwitchItemAgent(
                itemId,
                resolvedId,
                resolvedName,
                nextLaunch,
                acpSessionId: null,
                previousSegment: previousSegment,
                activeSegment: activeSegment);
            if (persistedBackendRef is not null)
            {
                _projects.SetItemBackendRef(itemId, persistedBackendRef);
            }

            projectItem.AgentId = resolvedId;
            projectItem.AcpSessionId = null;
            SyncFromProjectService();
            NotifyStateChanged();
        }

        try
        {
            var started = await controller.SwitchAgentAsync(resolvedId, modelId, cancellationToken).ConfigureAwait(false);
            if (!_disposed && !string.IsNullOrWhiteSpace(started.SessionId))
            {
                _projects.SetItemSessionId(itemId, started.SessionId, isAcp: true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (!throwOnConnectError)
        {
        }
    }

    private async Task OpenAgentSessionHistoryAsync(AwAcpSessionController controller, ProjectItem item)
    {
        if (_disposed)
        {
            return;
        }

        var sessions = await ListAgentHistorySessionsAsync(item.Id).ConfigureAwait(false);
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var category = isZh ? "历史会话" : "History";

        var items = new List<QuickJumpItem>(sessions.Count);
        foreach (var info in sessions)
        {
            var capturedSessionId = info.SessionId;
            var title = !string.IsNullOrWhiteSpace(info.Title)
                ? info.Title.Trim()
                : (!string.IsNullOrWhiteSpace(info.Summary) ? info.Summary.Trim() : capturedSessionId);
            var subtitleParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(info.Model))
            {
                subtitleParts.Add(info.Model);
            }

            if (info.MessageCount is > 0)
            {
                subtitleParts.Add(isZh ? $"{info.MessageCount} 条消息" : $"{info.MessageCount} msgs");
            }

            if (info.UpdatedAt is { } updatedAt)
            {
                subtitleParts.Add(updatedAt.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture));
            }

            var isCurrent = string.Equals(capturedSessionId, controller.SessionId ?? item.AcpSessionId, StringComparison.Ordinal);
            items.Add(new QuickJumpItem(
                Id: "history:" + capturedSessionId,
                Title: title,
                Subtitle: subtitleParts.Count > 0 ? string.Join(" · ", subtitleParts) : capturedSessionId,
                Category: category,
                Kind: QuickJumpItemKind.Session,
                Badge: isCurrent ? (isZh ? "当前" : "Current") : null,
                Keywords: $"{title} {info.Summary} {info.Model} {capturedSessionId}",
                Execute: () =>
                {
                    RefreshQuickJumpSources();
                    _ = LoadAgentHistorySessionAsync(item.Id, capturedSessionId);
                }));
        }

        if (items.Count == 0)
        {
            items.Add(new QuickJumpItem(
                Id: "history:empty",
                Title: isZh ? "暂无历史会话" : "No past sessions found",
                Subtitle: controller.WorkingDirectory,
                Category: category,
                Kind: QuickJumpItemKind.Session,
                Execute: RefreshQuickJumpSources));
        }

        RunOnUi(() =>
        {
            QuickJumpState.SetItems(items);
            QuickJumpState.Open(commandMode: false);
            NotifyStateChanged();
        });
    }

    private async Task RefreshAgentSessionHistoryIntoStateAsync(
        AwAcpSessionController controller,
        ProjectItem item,
        AwAgentGuiTabState state)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            state.IsSessionHistoryLoading = true;
            state.SessionHistoryError = null;
        });

        try
        {
            var sessions = await ListAgentHistorySessionsAsync(item.Id).ConfigureAwait(false);
            var currentId = controller.SessionId ?? item.AcpSessionId;
            var entries = new List<AwSessionHistoryEntry>(sessions.Count);
            foreach (var info in sessions)
            {
                var title = !string.IsNullOrWhiteSpace(info.Title)
                    ? info.Title.Trim()
                    : (!string.IsNullOrWhiteSpace(info.Summary) ? info.Summary.Trim() : info.SessionId);
                var updatedText = info.UpdatedAt?.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
                entries.Add(new AwSessionHistoryEntry(
                    SessionId: info.SessionId,
                    Title: title,
                    Model: info.Model,
                    MessageCount: info.MessageCount,
                    UpdatedAtText: updatedText,
                    Cwd: info.Cwd,
                    IsCurrent: string.Equals(info.SessionId, currentId, StringComparison.Ordinal)));
            }

            RunOnUi(() =>
            {
                state.SessionHistoryEntries.Clear();
                foreach (var entry in entries)
                {
                    state.SessionHistoryEntries.Add(entry);
                }

                state.IsSessionHistoryLoading = false;
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RunOnUi(() =>
            {
                state.IsSessionHistoryLoading = false;
                state.SessionHistoryError = ex.Message;
            });
        }
    }

    private readonly ConcurrentDictionary<string, (IReadOnlyList<AwChoiceItem> Choices, long TickMs)> _customAgentsCache =
        new(StringComparer.Ordinal);

    private void PopulateCustomAgentsCached(AwAgentGuiTabState state, string workingDirectory)
    {
        var enabledLocations = _settings.Current.Agents.Customizations.AgentFileLocations
            .Where(static l => l.Enabled)
            .Select(static l => l.Path)
            .ToList();

        if (enabledLocations.Count == 0)
        {
            enabledLocations = [.. AgentCustomizationSettings.DefaultAgentFileLocations];
        }

        var cacheKey = $"{workingDirectory}|{string.Join(';', enabledLocations)}";
        var now = Environment.TickCount64;
        IReadOnlyList<AwChoiceItem> choices;
        if (_customAgentsCache.TryGetValue(cacheKey, out var cached) && (now - cached.TickMs) < 10_000)
        {
            choices = cached.Choices;
        }
        else
        {
            var discovered = _customizations.Discover(CustomizationKind.AgentFile, enabledLocations, workingDirectory);
            var list = new List<AwChoiceItem>(discovered.Count);
            foreach (var item in discovered)
            {
                list.Add(new AwChoiceItem(
                    Id: item.Name,
                    Label: item.DisplayName,
                    Description: item.Description,
                    Meta: item.Scope.ToString(),
                    IsCustomAgent: true));
            }

            choices = list;
            if (_customAgentsCache.Count > 64)
            {
                _customAgentsCache.Clear();
            }

            _customAgentsCache[cacheKey] = (choices, now);
        }

        state.Composer.CustomAgentChoices.Clear();
        foreach (var choice in choices)
        {
            state.Composer.CustomAgentChoices.Add(choice);
        }
    }

    private static readonly HashSet<string> MentionIgnoredDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git",
        "node_modules",
        "bin",
        "obj",
        ".vs",
        ".idea",
        "dist",
        "out",
        ".next",
        ".nuxt",
        "target",
        "__pycache__",
        ".venv",
        "venv",
        "vendor",
    };

    private const int MaxMentionFiles = 300;
    private const int MaxMentionFileDepth = 6;

    private void PopulateMentionSources(AwAgentGuiTabState state, Project project, string itemId)
    {
        var picker = state.Composer.MentionPicker;
        picker.AllItems.Clear();

        if (_collabBridge is not null)
        {
            _collabBridge.PopulateMentionPicker(picker, itemId);
        }
        else
        {
            foreach (var def in _agentCatalog.Definitions.Take(20))
            {
                picker.AllItems.Add(new AwMentionRow(
                    Id: "agent:" + def.Id,
                    Title: def.Name,
                    InsertText: "@" + def.Id,
                    Category: AwMentionCategory.Agents,
                    Subtitle: def.SupportsAcp ? "ACP" : "CLI",
                    AgentId: def.Id));
            }

            foreach (var item in project.Items)
            {
                picker.AllItems.Add(new AwMentionRow(
                    Id: "session:" + item.Id,
                    Title: item.DisplayTitle,
                    InsertText: "@" + item.Id,
                    Category: AwMentionCategory.Sessions,
                    Subtitle: item.Kind.ToString(),
                    AgentId: item.AgentId));
            }
        }

        var workingDir = !string.IsNullOrWhiteSpace(state.WorkingDirectory) ? state.WorkingDirectory : project.Path;
        PopulateMentionFiles(picker, project, workingDir);
        PopulateMentionSkills(picker, workingDir);
    }

    private void PopulateMentionFiles(AwMentionPickerState picker, Project project, string? workingDir)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = 0;

        string? normalizedRoot = null;
        if (!string.IsNullOrWhiteSpace(workingDir))
        {
            try
            {
                normalizedRoot = Path.GetFullPath(workingDir);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                normalizedRoot = null;
            }
        }

        // 1. Seed from already-loaded ExplorerState.RootFiles when browsing the same project.
        if (string.Equals(_projects.Current?.Id, project.Id, StringComparison.Ordinal)
            && ExplorerState.RootFiles.Count > 0)
        {
            CollectMentionFilesFromTree(ExplorerState.RootFiles, picker, seen, ref added);
        }

        // 2. Recursively scan the workspace directory up to MaxMentionFiles (skipping build/vendor folders).
        if (added < MaxMentionFiles
            && !string.IsNullOrWhiteSpace(normalizedRoot)
            && Directory.Exists(normalizedRoot)
            && string.IsNullOrWhiteSpace(project.SshHost)
            && string.IsNullOrWhiteSpace(project.RemoteHost))
        {
            ScanMentionFilesFromDisk(normalizedRoot, normalizedRoot, depth: 0, picker, seen, ref added);
        }
    }

    private static void CollectMentionFilesFromTree(
        IReadOnlyList<AwFileTreeNode> nodes,
        AwMentionPickerState picker,
        HashSet<string> seen,
        ref int added)
    {
        foreach (var node in nodes)
        {
            if (added >= MaxMentionFiles)
            {
                return;
            }

            if (node.IsDirectory)
            {
                if (MentionIgnoredDirectories.Contains(node.Name))
                {
                    continue;
                }

                if (node.Children.Count > 0)
                {
                    CollectMentionFilesFromTree(node.Children, picker, seen, ref added);
                }

                continue;
            }

            var rel = (string.IsNullOrWhiteSpace(node.RelativePath) ? node.Name : node.RelativePath)
                .Replace('\\', '/')
                .TrimStart('/');
            if (string.IsNullOrWhiteSpace(rel) || !seen.Add(rel))
            {
                continue;
            }

            picker.AllItems.Add(new AwMentionRow(
                Id: "file:" + rel,
                Title: node.Name,
                InsertText: "@" + rel,
                Category: AwMentionCategory.Files,
                Subtitle: rel,
                BadgeText: "File",
                FileIconKey: Path.GetExtension(node.Name)));
            added++;
        }
    }

    private static void ScanMentionFilesFromDisk(
        string rootPath,
        string currentDirectory,
        int depth,
        AwMentionPickerState picker,
        HashSet<string> seen,
        ref int added)
    {
        if (added >= MaxMentionFiles || depth > MaxMentionFileDepth)
        {
            return;
        }

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(
                currentDirectory,
                "*",
                new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
                });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }

        var subdirs = new List<string>();
        foreach (var entry in entries)
        {
            if (added >= MaxMentionFiles)
            {
                return;
            }

            var name = Path.GetFileName(entry);
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (Directory.Exists(entry))
            {
                if (!MentionIgnoredDirectories.Contains(name))
                {
                    subdirs.Add(entry);
                }

                continue;
            }

            var rel = Path.GetRelativePath(rootPath, entry).Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(rel) || !seen.Add(rel))
            {
                continue;
            }

            picker.AllItems.Add(new AwMentionRow(
                Id: "file:" + rel,
                Title: name,
                InsertText: "@" + rel,
                Category: AwMentionCategory.Files,
                Subtitle: rel,
                BadgeText: "File",
                FileIconKey: Path.GetExtension(name)));
            added++;
        }

        foreach (var subdir in subdirs)
        {
            if (added >= MaxMentionFiles)
            {
                return;
            }

            ScanMentionFilesFromDisk(rootPath, subdir, depth + 1, picker, seen, ref added);
        }
    }

    private void PopulateMentionSkills(AwMentionPickerState picker, string? workingDir)
    {
        try
        {
            var configured = _settings.Current.Agents.Customizations.SkillLocations;
            var locations = new List<string>();
            var seenLocations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddLocation(string path)
            {
                if (!string.IsNullOrWhiteSpace(path) && seenLocations.Add(path.Trim()))
                {
                    locations.Add(path.Trim());
                }
            }

            if (configured is { Count: > 0 })
            {
                foreach (var loc in configured)
                {
                    if (loc.Enabled)
                    {
                        AddLocation(loc.Path);
                    }
                }
            }
            else
            {
                foreach (var fallback in AgentCustomizationSettings.DefaultSkillLocations)
                {
                    AddLocation(fallback);
                }
            }

            // Ensure canonical project & user skill folders are always discovered even if customized.
            AddLocation(".claude/skills");
            AddLocation(".agents/skills");
            AddLocation("~/.claude/skills");
            AddLocation("~/.agents/skills");

            var discovered = _customizations.Discover(CustomizationKind.Skill, locations, workingDir);
            foreach (var skill in discovered)
            {
                var title = string.IsNullOrWhiteSpace(skill.DisplayName) ? skill.Name : skill.DisplayName;
                var subtitle = !string.IsNullOrWhiteSpace(skill.Description)
                    ? skill.Description
                    : (skill.Scope == Octopus.Plugins.Skills.SkillInstallScope.ProjectLocal ? "Project Skill" : "User Skill");
                picker.AllItems.Add(new AwMentionRow(
                    Id: "skill:" + skill.Name,
                    Title: title,
                    InsertText: "@" + skill.Name,
                    Category: AwMentionCategory.Plugins,
                    Subtitle: subtitle,
                    BadgeText: "Skill"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
    }

    private void LoadLocalFileIntoState(string filePath, AwFileTabState fileState)
    {
        if (!File.Exists(filePath))
        {
            fileState.Notice = $"File not found: {filePath}";
            return;
        }

        try
        {
            if (fileState.Kind == AwFileKind.Image)
            {
                fileState.ImageBytes = _fileAccess.ReadBytes(filePath);
                return;
            }

            if (fileState.Kind is AwFileKind.Video or AwFileKind.Audio)
            {
                return;
            }

            if (_fileAccess.IsBinary(filePath))
            {
                fileState.IsReadOnly = true;
                fileState.Notice = "Binary file cannot be displayed as text.";
                return;
            }

            var text = _fileAccess.ReadText(filePath);
            fileState.LoadCleanText(text.Text);
        }
        catch (Exception e) when (e is FileAccessException or IOException or UnauthorizedAccessException)
        {
            fileState.IsReadOnly = true;
            fileState.Notice = e.Message;
        }
    }

    private async Task PopulateFileGitGutterAsync(string projectPath, string filePath, AwFileTabState fileState)
    {
        try
        {
            var repoRoot = await _git.FindRepositoryRootAsync(projectPath).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(repoRoot))
            {
                return;
            }

            var rel = Path.GetRelativePath(repoRoot, filePath).Replace('\\', '/');
            if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel))
            {
                return;
            }

            var baseObj = await _git.ReadObjectTextAsync(repoRoot, "HEAD", rel).ConfigureAwait(false);
            var baseText = baseObj.Status == GitObjectReadStatus.Found ? baseObj.Text : null;
            var hunks = GitLineDiff.ComputeHunks(baseText, fileState.Text);
            var changes = new List<CodeEditorGitLineChange>(hunks.Count);
            foreach (var hunk in hunks)
            {
                var kind = hunk.Kind switch
                {
                    GitLineHunkKind.Added => CodeEditorGitChangeKind.Added,
                    GitLineHunkKind.Deleted => CodeEditorGitChangeKind.Deleted,
                    _ => CodeEditorGitChangeKind.Modified,
                };
                changes.Add(new CodeEditorGitLineChange(Math.Max(1, hunk.StartLine), Math.Max(1, hunk.EndLine), kind));
            }

            fileState.GitLineChanges = changes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // Git gutter markers are best-effort; file editing must keep working if git fails.
        }
    }

    private async Task<List<string>> DiscoverGitRepositoryRootsAsync(string rootPath, CancellationToken cancellationToken)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        if (await _git.FindRepositoryRootAsync(rootPath, cancellationToken).ConfigureAwait(false) is { } primary)
        {
            var normalized = Path.GetFullPath(primary);
            if (seen.Add(normalized))
            {
                results.Add(normalized);
            }
        }

        // Also scan immediate child folders for nested repositories (multi-repo workspace #362).
        foreach (var entry in _fileTree.List(rootPath))
        {
            if (!entry.IsDirectory)
            {
                continue;
            }

            var gitMarker = Path.Combine(entry.FullPath, ".git");
            if (!Directory.Exists(gitMarker) && !File.Exists(gitMarker))
            {
                continue;
            }

            if (await _git.FindRepositoryRootAsync(entry.FullPath, cancellationToken).ConfigureAwait(false) is { } nested)
            {
                var normalized = Path.GetFullPath(nested);
                if (seen.Add(normalized))
                {
                    results.Add(normalized);
                }
            }
        }

        return results;
    }

    private List<AwFileTreeNode> BuildFileTreeNodes(
        string rootPath,
        string directory,
        int depth,
        Dictionary<string, string> statusByFullPath,
        HashSet<string>? expandedPaths = null)
    {
        var entries = _fileTree.List(directory);
        var list = new List<AwFileTreeNode>(Math.Min(entries.Count, MaxFileTreeEntriesPerDirectory));
        var count = 0;

        foreach (var entry in entries)
        {
            if (++count > MaxFileTreeEntriesPerDirectory)
            {
                break;
            }

            var full = Path.GetFullPath(entry.FullPath);
            var rel = Path.GetRelativePath(rootPath, full).Replace('\\', '/');
            statusByFullPath.TryGetValue(full, out var statusLetter);
            var node = new AwFileTreeNode(full, entry.Name, rel, entry.IsDirectory, depth, statusLetter);

            if (entry.IsDirectory)
            {
                var wasExpanded = expandedPaths is not null && expandedPaths.Contains(full);
                if (wasExpanded)
                {
                    node.IsExpanded = true;
                }

                if (depth + 1 < InitialFileTreeDepth || wasExpanded)
                {
                    var children = BuildFileTreeNodes(rootPath, full, depth + 1, statusByFullPath, expandedPaths);
                    foreach (var child in children)
                    {
                        node.Children.Add(child);
                    }
                }
                else
                {
                    node.HasUnloadedChildren = HasAnyDirectoryEntries(full);
                }
            }

            list.Add(node);
        }

        return list;
    }

    private void ClearExplorer()
    {
        DisposeProjectFileWatcher();
        ExplorerState.ProjectPath = string.Empty;
        ExplorerState.WorkspaceBranchBanner = null;
        ExplorerState.IsRemoteWorkspace = false;
        ExplorerState.RemoteHostLabel = null;
        ExplorerState.ShowTunnelsTab = false;
        ExplorerState.RootFiles.Clear();
        ExplorerState.NameSearchResults.Clear();
        ExplorerState.GitRepositories.Clear();
        ExplorerState.SearchResults.Clear();
        ExplorerState.SearchError = null;
        ExplorerState.IsSearchTruncated = false;
        ExplorerState.Tunnels.Clear();
        ExplorerState.RunConfigs.Configurations.Clear();
        ExplorerState.RunConfigs.Workspaces.Clear();
        ExplorerState.RunConfigs.TargetWorkspacePath = string.Empty;
        ExplorerState.RunConfigs.SelectedWorkspaceId = null;
        ExplorerState.Sessions.Agents.Clear();
        ExplorerState.Sessions.QuietAgents.Clear();
        ExplorerState.Sessions.SelectedAgentId = null;
        ExplorerState.Sessions.IsLoading = false;
        ExplorerState.IsLoadingFiles = false;
        ExplorerState.IsLoadingGit = false;
        ExplorerState.IsSearching = false;
    }

    private void SyncFromProjectService()
    {
        if (_disposed)
        {
            return;
        }

        _syncingSidebar = true;
        try
        {
            var localProjectCount = _projects.Projects.Count(static p =>
                string.IsNullOrWhiteSpace(p.RemoteHost) && string.IsNullOrWhiteSpace(p.SshHost));

            List<AwDeviceEntry> rawDevices;
            if (_remoteHost is not null)
            {
                rawDevices = [.. _remoteHost.BuildDeviceEntries(localProjectCount)];
            }
            else
            {
                rawDevices =
                [
                    new AwDeviceEntry(
                        Id: "local",
                        Name: Environment.MachineName,
                        Subtitle: AppLangResources.Get(AppLangResourceKind.DeviceStatusLocal),
                        Kind: AwDeviceKind.Local,
                        Status: AwDeviceConnectionStatus.Online,
                        BackgroundHex: "#6366F1",
                        ProjectCount: localProjectCount),
                ];
            }

            if (_sshHostCatalog is not null)
            {
                var seenDeviceIds = new HashSet<string>(rawDevices.Select(static d => d.Id), StringComparer.Ordinal);
                foreach (var host in _sshHostCatalog.Current.Hosts)
                {
                    var sshDeviceId = DeviceKeys.Ssh(host.Alias);
                    if (!seenDeviceIds.Add(sshDeviceId))
                    {
                        continue;
                    }

                    var sshProjectCount = _projects.Projects.Count(p =>
                        string.Equals(p.SshHost, host.Alias, StringComparison.OrdinalIgnoreCase));
                    var subtitle = !string.IsNullOrWhiteSpace(host.HostName)
                        ? (string.IsNullOrWhiteSpace(host.User) ? host.HostName : $"{host.User}@{host.HostName}")
                        : host.Alias;
                    rawDevices.Add(new AwDeviceEntry(
                        Id: sshDeviceId,
                        Name: host.Alias,
                        Subtitle: subtitle,
                        Kind: AwDeviceKind.Ssh,
                        Status: AwDeviceConnectionStatus.SshReady,
                        BackgroundHex: "#14B8A6",
                        ProjectCount: sshProjectCount));
                }
            }

            var devices = new List<AwDeviceEntry>(rawDevices.Count);
            foreach (var raw in rawDevices)
            {
                var deviceKey = ResolveDeviceKey(raw);
                var appearance = _projects.GetDeviceAppearance(deviceKey);
                var projectCount = raw.Kind switch
                {
                    AwDeviceKind.Local => localProjectCount,
                    AwDeviceKind.Ssh => raw.ProjectCount,
                    _ => _projects.Projects.Count(p => string.Equals(p.RemoteHost, raw.Id, StringComparison.Ordinal)),
                };
                var pixelIconId = IsPixelIcon(appearance?.Icon) ? appearance!.Icon : null;
                var lucideIconName = IsLucideIcon(appearance?.Icon) ? appearance!.Icon : null;
                devices.Add(raw with
                {
                    Subtitle = AwDeviceSwitcherView.LocalizeSubtitle(raw),
                    BackgroundHex = !string.IsNullOrWhiteSpace(appearance?.Color) ? appearance.Color : raw.BackgroundHex,
                    IconImagePath = ResolveProjectIconPath(appearance?.Image),
                    PixelIconId = pixelIconId,
                    LucideIconName = lucideIconName,
                    ProjectCount = projectCount,
                    HasCustomAppearance = appearance is not null,
                });
            }

            SidebarState.SetDevices(devices, activeDeviceId: SidebarState.ActiveDeviceId);

            var activityService = ActivityService;
            var chips = new List<AwProjectChipItem>(_projects.Projects.Count);
            foreach (var project in _projects.Projects)
            {
                var deviceId = !string.IsNullOrWhiteSpace(project.RemoteHost)
                    ? project.RemoteHost
                    : !string.IsNullOrWhiteSpace(project.SshHost)
                        ? DeviceKeys.Ssh(project.SshHost)
                        : "local";
                var pixelIconId = IsPixelIcon(project.Icon) ? project.Icon : null;
                var lucideIconName = IsLucideIcon(project.Icon) ? project.Icon : null;

                var sessions = new List<AwSessionRowItem>(project.Items.Count);
                var projectActivity = AwSessionActivity.Idle;
                foreach (var item in project.Items)
                {
                    var ws = _projects.FindWorkspace(project, item.WorkspaceId);
                    var itemActivity = MapSessionActivity(activityService?.Of(item.Id) ?? ItemActivity.Idle);
                    projectActivity = MergeProjectActivity(projectActivity, itemActivity);
                    sessions.Add(new AwSessionRowItem(
                        Id: item.Id,
                        ProjectId: project.Id,
                        Title: item.DisplayTitle,
                        Kind: item.Kind,
                        AgentId: item.AgentId,
                        WorkspaceId: item.WorkspaceId,
                        Activity: itemActivity,
                        IsPinned: project.PinnedItemIds.Contains(item.Id),
                        BranchLabel: ws?.ShortBranchName));
                }

                var sandboxBadge = project.Sandbox is { Enabled: true }
                    ? (!string.IsNullOrWhiteSpace(project.Sandbox.ImageOverride) ? project.Sandbox.ImageOverride : "Sandbox")
                    : null;

                chips.Add(new AwProjectChipItem(
                    Id: project.Id,
                    Name: project.Name,
                    Path: project.Path,
                    DeviceId: deviceId,
                    BackgroundHex: string.IsNullOrWhiteSpace(project.Color) ? "#4F46E5" : project.Color,
                    PixelIconId: pixelIconId,
                    GroupId: project.GroupId,
                    IsHidden: project.IsHidden,
                    Activity: projectActivity,
                    IconImagePath: ResolveProjectIconPath(project.Image),
                    RunConfigCount: project.RunConfigurations.Count,
                    SandboxBadge: sandboxBadge,
                    LucideIconName: lucideIconName));

                var workspaces = new List<AwWorkspaceGroupItem>();
                if (project.Workspaces.Count > 0)
                {
                    workspaces.Add(new AwWorkspaceGroupItem("default:" + project.Id, "Default", IsDefault: true));
                    foreach (var ws in project.Workspaces)
                    {
                        workspaces.Add(new AwWorkspaceGroupItem(
                            Id: ws.Id,
                            DisplayName: ws.DisplayName,
                            IsDefault: false,
                            IsPinned: ws.IsPinned,
                            TaskKey: ws.Task?.Key,
                            DeviceName: ws.Device?.HostName,
                            IsDeviceCloud: ws.Device?.IsCloud ?? false,
                            IsExpanded: !ws.IsCollapsed));
                    }
                }

                SidebarState.SetProjectWorkspaces(project.Id, workspaces);
                SidebarState.SetProjectSessions(project.Id, sessions);
            }

            var groups = _projects.Groups
                .Select(g => new AwProjectGroupItem(
                    g.Id,
                    g.Name,
                    string.IsNullOrWhiteSpace(g.Color) ? "#6366F1" : g.Color,
                    IsExpanded: string.Equals(_projects.ExpandedGroupId, g.Id, StringComparison.Ordinal),
                    IsMergedWorkspaces: g.MergeWorkspaces))
                .ToList();

            SidebarState.SetProjects(chips, groups);
            SidebarState.IsPluginMarketplacePinned = _settings.Current.Sidebar.IsPluginMarketplacePinned;
            SyncBotAvatars();

            var previousDock = ActiveProjectDock;
            AwProjectDockController? nextDock;
            if (_projects.Current is { } current)
            {
                SidebarState.ActiveProjectId = current.Id;
                SidebarState.ActiveSessionId = current.ActiveItemId;
                ExplorerState.ProjectName = current.Name;
                nextDock = GetOrCreateProjectDock(current);
            }
            else
            {
                ExplorerState.ProjectName = string.Empty;
                nextDock = null;
            }

            ActiveProjectDock = nextDock;
            if (!ReferenceEquals(previousDock, nextDock))
            {
                previousDock?.SetProjectVisible(false);
                nextDock?.SetProjectVisible(true);
            }
        }
        finally
        {
            _syncingSidebar = false;
        }

        SyncRunConfigsForCurrentProject();
        SyncTunnelsForCurrentProject();
        SyncExplorerPluginPanels();
    }

    private void SubscribeEvents()
    {
        _projects.Changed += OnProjectsChanged;
        _settings.Changed += OnSettingsChanged;
        _platformServices.PlatformAttached += OnPlatformAttached;
        AppLangResources.LanguageChanged += OnGlobalLanguageChanged;
        SidebarState.Changed += OnSidebarChanged;
        SidebarState.ProjectSelected += OnSidebarProjectSelected;
        SidebarState.DeviceSelected += OnSidebarDeviceSelected;
        SidebarState.SessionActivated += OnSidebarSessionActivated;
        SidebarState.SessionClosed += OnSidebarSessionClosed;
        SidebarState.SessionPopoutRequested += OnSidebarSessionPopoutRequested;
        SidebarState.NewProjectRequested += OnSidebarNewProjectRequested;
        SidebarState.ImportExternalRequested += OnSidebarImportExternalRequested;
        SidebarState.NewWorkspaceRequested += OnSidebarNewWorkspaceRequested;
        SidebarState.FanOutDispatchRequested += OnSidebarFanOutDispatchRequested;
        SidebarState.WorktreeConvergenceRequested += OnSidebarWorktreeConvergenceRequested;
        SidebarState.NewSessionRequested += OnSidebarNewSessionRequested;
        SidebarState.SettingsRequested += OnSidebarSettingsRequested;
        SidebarState.PluginMarketplaceRequested += OnSidebarPluginMarketplaceRequested;
        SidebarState.PluginMarketplacePinnedChanged += OnSidebarPluginMarketplacePinnedChanged;
        SidebarState.AccountRequested += OnSidebarAccountRequested;
        SidebarState.DeviceCustomizeRequested += OnSidebarDeviceCustomizeRequested;
        SidebarState.RunConfigsRequested += OnSidebarRunConfigsRequested;
        SidebarState.ProjectRenamed += OnSidebarProjectRenamed;
        SidebarState.ProjectReordered += OnSidebarProjectReordered;
        SidebarState.ProjectGrouped += OnSidebarProjectGrouped;
        SidebarState.ProjectMovedToGroup += OnSidebarProjectMovedToGroup;
        SidebarState.ProjectUngrouped += OnSidebarProjectUngrouped;
        SidebarState.SessionReordered += OnSidebarSessionReordered;
        SidebarState.ProjectRenameRequested += OnSidebarProjectRenameRequested;
        SidebarState.ProjectAppearanceRequested += OnSidebarProjectAppearanceRequested;
        SidebarState.ProjectRelocateRequested += OnSidebarProjectRelocateRequested;
        SidebarState.ProjectMoveRequested += OnSidebarProjectMoveRequested;
        SidebarState.ProjectSandboxRequested += OnSidebarProjectSandboxRequested;
        SidebarState.ProjectRevealRequested += OnSidebarProjectRevealRequested;
        SidebarState.ProjectHiddenToggled += OnSidebarProjectHiddenToggled;
        SidebarState.ProjectRemoveRequested += OnSidebarProjectRemoveRequested;
        SidebarState.GroupRenameRequested += OnSidebarGroupRenameRequested;
        SidebarState.GroupAppearanceRequested += OnSidebarGroupAppearanceRequested;
        SidebarState.GroupMoveRequested += OnSidebarGroupMoveRequested;
        SidebarState.GroupMergeWorkspacesToggled += OnSidebarGroupMergeWorkspacesToggled;
        SidebarState.GroupRemoveRequested += OnSidebarGroupRemoveRequested;
        SidebarState.WorkspaceRevealRequested += OnSidebarWorkspaceRevealRequested;
        SidebarState.WorkspaceRunConfigsRequested += OnSidebarWorkspaceRunConfigsRequested;
        SidebarState.WorkspaceConvergenceRequested += OnSidebarWorkspaceConvergenceRequested;
        SidebarState.WorkspacePinToggled += OnSidebarWorkspacePinToggled;
        SidebarState.WorkspaceRemoveRequested += OnSidebarWorkspaceRemoveRequested;
        SidebarState.SessionRenameRequested += OnSidebarSessionRenameRequested;
        SidebarState.SessionRestartRequested += OnSidebarSessionRestartRequested;
        SidebarState.SessionRevealDirectoryRequested += OnSidebarSessionRevealDirectoryRequested;
        SidebarState.SessionCopyDirectoryRequested += OnSidebarSessionCopyDirectoryRequested;
        SidebarState.SessionPinToggled += OnSidebarSessionPinToggled;
        SidebarState.SessionMoveEdgeRequested += OnSidebarSessionMoveEdgeRequested;

        _subscribedActivityService = ActivityService;
        _subscribedActivityService?.Changed += OnItemActivityChanged;

        ExplorerState.PropertyChanged += OnExplorerStatePropertyChanged;
        ExplorerState.RunConfigs.OnStartConfiguration = OnRunConfigStartRequested;
        ExplorerState.RunConfigs.OnStopConfiguration = OnRunConfigStopRequested;
        ExplorerState.RunConfigs.OnConfigurationSaved = OnRunConfigSaved;
        ExplorerState.RunConfigs.OnConfigurationDeleted = OnRunConfigDeleted;

        _updateService?.Changed += OnUpdateServiceChanged;
        _agentScanner?.Changed += OnAgentScannerChanged;
        _botBridge?.Changed += OnBotBridgeChanged;
        _remoteHost?.Changed += OnRemoteHostChanged;
        _devicePairing?.Changed += OnDevicePairingChanged;
        _lspHost?.DiagnosticsChanged += OnLspDiagnosticsChanged;
        _accountStore?.Changed += OnAccountStoreChanged;
        _relayAccess?.Changed += OnRelayAccessChanged;
        _tunnelService?.Changed += OnTunnelServiceChanged;
        _sshHostCatalog?.Changed += OnSshHostCatalogChanged;

        if (_pluginHost is not null)
        {
            _pluginHost.Panels.Changed += OnPluginHostSurfaceChanged;
            _pluginHost.Panels.OpenRequested += OnPluginPanelOpenRequested;
            _pluginHost.Views.Changed += OnPluginHostSurfaceChanged;
            _pluginHost.Sidebar.Changed += OnPluginHostSurfaceChanged;
            _pluginHost.StatusBar.Changed += OnPluginHostSurfaceChanged;
            _pluginHost.StatusBar.IndicatorsChanged += OnPluginHostSurfaceChanged;
            _pluginHost.Themes.Changed += OnPluginHostSurfaceChanged;
            _pluginHost.Overlays.Changed += OnPluginHostSurfaceChanged;
            _pluginHost.WorkbenchModule.FileDecorationsChanged += OnPluginFileDecorationsChanged;
        }
    }

    private void UnsubscribeEvents()
    {
        _projects.Changed -= OnProjectsChanged;
        _settings.Changed -= OnSettingsChanged;
        _platformServices.PlatformAttached -= OnPlatformAttached;
        AppLangResources.LanguageChanged -= OnGlobalLanguageChanged;
        SidebarState.Changed -= OnSidebarChanged;
        SidebarState.ProjectSelected -= OnSidebarProjectSelected;
        SidebarState.DeviceSelected -= OnSidebarDeviceSelected;
        SidebarState.SessionActivated -= OnSidebarSessionActivated;
        SidebarState.SessionClosed -= OnSidebarSessionClosed;
        SidebarState.SessionPopoutRequested -= OnSidebarSessionPopoutRequested;
        SidebarState.NewProjectRequested -= OnSidebarNewProjectRequested;
        SidebarState.ImportExternalRequested -= OnSidebarImportExternalRequested;
        SidebarState.NewWorkspaceRequested -= OnSidebarNewWorkspaceRequested;
        SidebarState.FanOutDispatchRequested -= OnSidebarFanOutDispatchRequested;
        SidebarState.WorktreeConvergenceRequested -= OnSidebarWorktreeConvergenceRequested;
        SidebarState.NewSessionRequested -= OnSidebarNewSessionRequested;
        SidebarState.SettingsRequested -= OnSidebarSettingsRequested;
        SidebarState.PluginMarketplaceRequested -= OnSidebarPluginMarketplaceRequested;
        SidebarState.PluginMarketplacePinnedChanged -= OnSidebarPluginMarketplacePinnedChanged;
        SidebarState.AccountRequested -= OnSidebarAccountRequested;
        SidebarState.DeviceCustomizeRequested -= OnSidebarDeviceCustomizeRequested;
        SidebarState.RunConfigsRequested -= OnSidebarRunConfigsRequested;
        SidebarState.ProjectRenamed -= OnSidebarProjectRenamed;
        SidebarState.ProjectReordered -= OnSidebarProjectReordered;
        SidebarState.ProjectGrouped -= OnSidebarProjectGrouped;
        SidebarState.ProjectMovedToGroup -= OnSidebarProjectMovedToGroup;
        SidebarState.ProjectUngrouped -= OnSidebarProjectUngrouped;
        SidebarState.SessionReordered -= OnSidebarSessionReordered;
        SidebarState.ProjectRenameRequested -= OnSidebarProjectRenameRequested;
        SidebarState.ProjectAppearanceRequested -= OnSidebarProjectAppearanceRequested;
        SidebarState.ProjectRelocateRequested -= OnSidebarProjectRelocateRequested;
        SidebarState.ProjectMoveRequested -= OnSidebarProjectMoveRequested;
        SidebarState.ProjectSandboxRequested -= OnSidebarProjectSandboxRequested;
        SidebarState.ProjectRevealRequested -= OnSidebarProjectRevealRequested;
        SidebarState.ProjectHiddenToggled -= OnSidebarProjectHiddenToggled;
        SidebarState.ProjectRemoveRequested -= OnSidebarProjectRemoveRequested;
        SidebarState.GroupRenameRequested -= OnSidebarGroupRenameRequested;
        SidebarState.GroupAppearanceRequested -= OnSidebarGroupAppearanceRequested;
        SidebarState.GroupMoveRequested -= OnSidebarGroupMoveRequested;
        SidebarState.GroupMergeWorkspacesToggled -= OnSidebarGroupMergeWorkspacesToggled;
        SidebarState.GroupRemoveRequested -= OnSidebarGroupRemoveRequested;
        SidebarState.WorkspaceRevealRequested -= OnSidebarWorkspaceRevealRequested;
        SidebarState.WorkspaceRunConfigsRequested -= OnSidebarWorkspaceRunConfigsRequested;
        SidebarState.WorkspaceConvergenceRequested -= OnSidebarWorkspaceConvergenceRequested;
        SidebarState.WorkspacePinToggled -= OnSidebarWorkspacePinToggled;
        SidebarState.WorkspaceRemoveRequested -= OnSidebarWorkspaceRemoveRequested;
        SidebarState.SessionRenameRequested -= OnSidebarSessionRenameRequested;
        SidebarState.SessionRestartRequested -= OnSidebarSessionRestartRequested;
        SidebarState.SessionRevealDirectoryRequested -= OnSidebarSessionRevealDirectoryRequested;
        SidebarState.SessionCopyDirectoryRequested -= OnSidebarSessionCopyDirectoryRequested;
        SidebarState.SessionPinToggled -= OnSidebarSessionPinToggled;
        SidebarState.SessionMoveEdgeRequested -= OnSidebarSessionMoveEdgeRequested;

        _subscribedActivityService?.Changed -= OnItemActivityChanged;
        _subscribedActivityService = null;

        ExplorerState.PropertyChanged -= OnExplorerStatePropertyChanged;
        ExplorerState.RunConfigs.OnStartConfiguration = null;
        ExplorerState.RunConfigs.OnStopConfiguration = null;
        ExplorerState.RunConfigs.OnConfigurationSaved = null;
        ExplorerState.RunConfigs.OnConfigurationDeleted = null;

        _updateService?.Changed -= OnUpdateServiceChanged;
        _agentScanner?.Changed -= OnAgentScannerChanged;
        _botBridge?.Changed -= OnBotBridgeChanged;
        _remoteHost?.Changed -= OnRemoteHostChanged;
        _devicePairing?.Changed -= OnDevicePairingChanged;
        _lspHost?.DiagnosticsChanged -= OnLspDiagnosticsChanged;
        _accountStore?.Changed -= OnAccountStoreChanged;
        _relayAccess?.Changed -= OnRelayAccessChanged;
        _tunnelService?.Changed -= OnTunnelServiceChanged;
        _sshHostCatalog?.Changed -= OnSshHostCatalogChanged;

        if (_pluginHost is not null)
        {
            _pluginHost.Panels.Changed -= OnPluginHostSurfaceChanged;
            _pluginHost.Panels.OpenRequested -= OnPluginPanelOpenRequested;
            _pluginHost.Views.Changed -= OnPluginHostSurfaceChanged;
            _pluginHost.Sidebar.Changed -= OnPluginHostSurfaceChanged;
            _pluginHost.StatusBar.Changed -= OnPluginHostSurfaceChanged;
            _pluginHost.StatusBar.IndicatorsChanged -= OnPluginHostSurfaceChanged;
            _pluginHost.Themes.Changed -= OnPluginHostSurfaceChanged;
            _pluginHost.Overlays.Changed -= OnPluginHostSurfaceChanged;
            _pluginHost.WorkbenchModule.FileDecorationsChanged -= OnPluginFileDecorationsChanged;
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed || _syncingSidebar || e.Kind == ProjectChangeKind.Layout)
        {
            return;
        }

        if (e.Kind == ProjectChangeKind.Active)
        {
            var nextActiveId = e.Item?.Id ?? _projects.Current?.ActiveItemId ?? string.Empty;
            if (!string.Equals(SidebarState.ActiveSessionId, nextActiveId, StringComparison.Ordinal))
            {
                SidebarState.ActiveSessionId = nextActiveId;
            }

            NotifyStateChanged();
            return;
        }

        SyncFromProjectService();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        var savedLang = _settings.Current.Appearance.Language;
        if (!string.IsNullOrWhiteSpace(savedLang)
            && !string.Equals(savedLang, AppLangResources.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
        {
            AppLangResources.TrySetLanguage(savedLang);
        }

        SidebarState.IsPluginMarketplacePinned = _settings.Current.Sidebar.IsPluginMarketplacePinned;
        SyncTerminalTheme();
        SyncOpenFileTabsInlineAiSettings();
        SyncAccountState();
        NotifyStateChanged();
    }

    private void SyncOpenFileTabsInlineAiSettings()
    {
        if (_fileTabStates.IsEmpty)
        {
            return;
        }

        var inlineAi = _settings.Current.InlineAi;
        var enabled = inlineAi.AutoCompleteEnabled;
        var allowRemote = inlineAi.AutoCompleteAllowRemote;
        var debounceMs = InlineAiSettings.NormalizeDebounceMs(inlineAi.AutoCompleteDebounceMs);

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            foreach (var state in _fileTabStates.Values)
            {
                state.AutoCompleteEnabled = enabled;
                state.AutoCompleteAllowRemote = allowRemote;
                state.AutoCompleteDebounceMs = debounceMs;
            }
        });
    }

    private void OnGlobalLanguageChanged(object? sender, string language)
    {
        if (_disposed)
        {
            return;
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnSidebarChanged(object? sender, EventArgs e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        if (SidebarState.IsBotMode != _lastSidebarBotMode)
        {
            _lastSidebarBotMode = SidebarState.IsBotMode;
            if (SidebarState.IsBotMode && IsPluginMarketplaceMode)
            {
                IsPluginMarketplaceMode = false;
                SidebarState.IsPluginMarketplaceActive = false;
            }

            if (_botBridge is not null && _botBridge.IsBotMode != SidebarState.IsBotMode)
            {
                _botBridge.SetBotMode(SidebarState.IsBotMode);
            }

            if (SidebarState.IsBotMode && Bots.Count > 0)
            {
                _botBridge?.EnsureBotScheduleMcpStarted();
            }

            NotifyStateChanged();
        }
    }

    private void OnSidebarProjectSelected(object? sender, AwProjectChipItem chip)
    {
        if (_syncingSidebar || _disposed)
        {
            return;
        }

        if (IsPluginMarketplaceMode)
        {
            IsPluginMarketplaceMode = false;
            SidebarState.IsPluginMarketplaceActive = false;
        }

        _ = SelectProjectAsync(chip.Id);
    }

    private void OnSidebarDeviceSelected(object? sender, AwDeviceEntry device)
    {
        if (_syncingSidebar || _disposed)
        {
            return;
        }

        var deviceKey = device.Kind switch
        {
            AwDeviceKind.Local => DeviceKeys.Local,
            AwDeviceKind.Ssh => device.Id.StartsWith(DeviceKeys.SshPrefix, StringComparison.Ordinal)
                ? device.Id
                : DeviceKeys.Ssh(device.Name),
            _ => device.Id.StartsWith(DeviceKeys.RemotePrefix, StringComparison.Ordinal)
                ? device.Id
                : DeviceKeys.Remote(device.Id),
        };
        _projects.SetActiveDevice(deviceKey);
        SyncFromProjectService();
        if (device.Kind is AwDeviceKind.Remote or AwDeviceKind.Cloud)
        {
            _ = ConnectAndSyncRemoteDeviceAsync(device.Id, isCloud: device.Kind == AwDeviceKind.Cloud);
        }
        else if (_projects.Current is { } current && string.IsNullOrWhiteSpace(current.SshHost) && string.IsNullOrWhiteSpace(current.RemoteHost))
        {
            _ = RefreshExplorerAsync(current.Path);
        }

        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnSidebarSessionActivated(object? sender, AwSessionRowItem session)
    {
        if (_disposed)
        {
            return;
        }

        if (_projects.FindProjectOf(session.Id) is { } project
            && _projects.FindItem(session.Id) is { } item)
        {
            OpenProjectItem(project, item);
        }
    }

    private void OnSidebarSessionClosed(object? sender, AwSessionRowItem session)
    {
        if (_disposed)
        {
            return;
        }

        if (ActiveProjectDock is not null)
        {
            _ = ActiveProjectDock.CloseTabAsync(session.Id, force: true);
        }

        _projects.RemoveItem(session.Id);
        SyncFromProjectService();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnSidebarSessionPopoutRequested(object? sender, AwSessionRowItem session)
    {
        if (_disposed || string.IsNullOrWhiteSpace(session.Id))
        {
            return;
        }

        SessionDetachRequested?.Invoke(this, session.Id);
    }

    private void OnSidebarNewProjectRequested(object? sender, EventArgs e) => _ = PromptAndAddProjectAsync();

    private void OnSidebarImportExternalRequested(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (ExternalImportRequested is { } handler)
        {
            handler.Invoke(this, EventArgs.Empty);
            return;
        }

        OpenSettings("general");
    }

    private void OnSidebarNewWorkspaceRequested(object? sender, EventArgs e) => _ = PromptAndCreateWorktreeAsync();

    private void OnSidebarFanOutDispatchRequested(object? sender, EventArgs e) => _ = PromptFanOutDispatchAsync();

    private void OnSidebarWorktreeConvergenceRequested(object? sender, EventArgs e) => _ = PromptWorktreeConvergenceAsync();

    /// <summary>Opens the multi-agent Fan-Out parallel dispatch dialog and launches one session per chosen agent.</summary>
    public async Task<AwFanOutDispatchResult?> PromptFanOutDispatchAsync(CancellationToken cancellationToken = default)
    {
        var project = _projects.Current;
        if (project is null || _disposed)
        {
            return null;
        }

        var agentSettings = _settings.Current.Agents;
        var candidates = SelectAvailableAcpEngines(activeDefinition: null, agentSettings);
        if (candidates.Count == 0)
        {
            candidates = _agentCatalog.Definitions.Where(static d => d.SupportsAcp).Take(6).ToList();
        }

        var defaultId = agentSettings.DefaultAgentId;
        var options = candidates.Select((def, idx) =>
        {
            var profile = agentSettings.ProfileOf(def.Id);
            var preselected = !string.IsNullOrWhiteSpace(defaultId)
                ? string.Equals(def.Id, defaultId, StringComparison.OrdinalIgnoreCase)
                : idx == 0;
            return new AwFanOutAgentOption(
                AgentId: def.Id,
                DisplayName: def.Name,
                ModelPreview: profile.Model,
                Preselected: preselected);
        }).ToList();

        var result = await Dialogs.ShowFanOutDispatchAsync(
            new AwFanOutDispatchRequest(
                Agents: options,
                DefaultCreateWorktrees: candidates.Count > 1,
                ProjectName: project.Name),
            cancellationToken).ConfigureAwait(false);
        if (result is null || result.AgentIds.Count == 0)
        {
            return null;
        }

        var firstSlug = result.Prompt.Length > 24 ? result.Prompt[..24] : result.Prompt;
        foreach (var agentId in result.AgentIds)
        {
            var targetWorkdir = project.Path;
            string? workspaceId = null;
            if (result.CreateWorktrees && !string.IsNullOrWhiteSpace(project.Path))
            {
                try
                {
                    var branchSlug = $"fanout/{agentId}-{Guid.NewGuid().ToString("N")[..6]}";
                    var ws = await CreateWorktreeAsync(
                        project.Id,
                        branchSlug,
                        baseBranch: null,
                        useExistingBranch: false,
                        worktreesRoot: null,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (ws is not null)
                    {
                        workspaceId = ws.Id;
                        targetWorkdir = ws.Path;
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                }
            }

            var pane = OpenAgentTab(agentId, targetWorkdir, workspaceId, title: $"{firstSlug.Trim()} ({agentId})");
            if (pane is not null && !string.IsNullOrWhiteSpace(result.Prompt))
            {
                var payload = new AwComposerSendPayload(
                    Text: result.Prompt,
                    Attachments: [],
                    ModeId: string.Empty,
                    CustomAgentId: null,
                    ModelId: agentSettings.ProfileOf(agentId).Model ?? string.Empty,
                    PermissionId: agentSettings.ProfileOf(agentId).Permission ?? agentSettings.DefaultPermission ?? "default",
                    EffortIndex: 1,
                    FastMode: false,
                    ThinkingEnabled: false);
                _ = SendAgentPromptAsync(pane.Id, payload, cancellationToken);
            }
        }

        return result;
    }

    /// <summary>Opens the Worktree Convergence dialog for the active project's branch workspaces.</summary>
    public Task<AwWorktreeConvergenceResult?> PromptWorktreeConvergenceAsync(CancellationToken cancellationToken = default) =>
        PromptWorktreeConvergenceAsync(preferredWorkspaceId: null, cancellationToken);

    /// <summary>
    /// Opens the Worktree Convergence dialog, executes the selected Git merge/squash/rebase into
    /// <see cref="AwWorktreeConvergenceResult.TargetBranch"/>, and only removes the worktree when the merge succeeds
    /// and <see cref="AwWorktreeConvergenceResult.DeleteAfterMerge"/> is enabled.
    /// </summary>
    public async Task<AwWorktreeConvergenceResult?> PromptWorktreeConvergenceAsync(
        string? preferredWorkspaceId,
        CancellationToken cancellationToken = default)
    {
        var project = _projects.Current;
        if (project is null || _disposed)
        {
            return null;
        }

        var orderedWorkspaces = project.Workspaces
            .OrderByDescending(w => !string.IsNullOrWhiteSpace(preferredWorkspaceId)
                && string.Equals(w.Id, preferredWorkspaceId, StringComparison.Ordinal))
            .ToList();

        var worktrees = new List<AwWorktreeBranchItem>(orderedWorkspaces.Count);
        foreach (var ws in orderedWorkspaces)
        {
            var dirty = 0;
            if (Directory.Exists(ws.Path))
            {
                try
                {
                    var status = await _git.GetStatusAsync(ws.Path, cancellationToken).ConfigureAwait(false);
                    dirty = status?.Changes.Count ?? 0;
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
                {
                }
            }

            worktrees.Add(new AwWorktreeBranchItem(
                WorkspaceId: ws.Id,
                BranchName: ws.Branch ?? ws.Name,
                DirtyFileCount: dirty,
                Summary: ws.Path));
        }

        var branches = await ListGitBranchesSafelyAsync(project.Path, cancellationToken).ConfigureAwait(false);
        var defaultTarget = branches.FirstOrDefault(b =>
            string.Equals(b, "main", StringComparison.OrdinalIgnoreCase)
            || string.Equals(b, "master", StringComparison.OrdinalIgnoreCase))
            ?? branches.FirstOrDefault()
            ?? "main";

        var result = await Dialogs.ShowWorktreeConvergenceAsync(
            new AwWorktreeConvergenceRequest(
                Worktrees: worktrees,
                TargetBranches: branches,
                DefaultTargetBranch: defaultTarget,
                ProjectName: project.Name),
            cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            return null;
        }

        var chosen = project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, result.WorkspaceId, StringComparison.Ordinal));
        if (chosen is null)
        {
            return null;
        }

        var sourceBranch = (chosen.Branch ?? chosen.Name).Trim();
        var targetBranch = result.TargetBranch.Trim();
        if (string.IsNullOrWhiteSpace(sourceBranch) || string.IsNullOrWhiteSpace(targetBranch))
        {
            ReportConvergenceStatus(project.Path, "Cannot converge: source or target branch is empty.");
            return null;
        }

        if (string.Equals(sourceBranch, targetBranch, StringComparison.Ordinal))
        {
            ReportConvergenceStatus(project.Path, $"Source branch '{sourceBranch}' is already the target branch.");
            return null;
        }

        string repoRoot;
        try
        {
            repoRoot = await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false) ?? project.Path;

            // Preflight checks: abort before touching branches or worktrees if repo or worktree is busy/dirty.
            var rootOp = await _git.GetOperationStateAsync(repoRoot, cancellationToken).ConfigureAwait(false);
            if (rootOp.IsActive)
            {
                ReportConvergenceStatus(
                    project.Path,
                    $"Repository has an active {rootOp.Kind} operation in progress. Finish or abort it before converging.");
                return null;
            }

            var rootStatus = await _git.GetStatusAsync(repoRoot, cancellationToken).ConfigureAwait(false);
            if (rootStatus is { Changes.Count: > 0 })
            {
                ReportConvergenceStatus(
                    project.Path,
                    $"Target repository has {rootStatus.Changes.Count} uncommitted change(s). Commit or stash them before converging.");
                return null;
            }

            if (!string.IsNullOrWhiteSpace(chosen.Path) && Directory.Exists(chosen.Path))
            {
                var wsOp = await _git.GetOperationStateAsync(chosen.Path, cancellationToken).ConfigureAwait(false);
                if (wsOp.IsActive)
                {
                    ReportConvergenceStatus(
                        project.Path,
                        $"Worktree '{sourceBranch}' has an active {wsOp.Kind} operation in progress. Finish or abort it first.");
                    return null;
                }
            }

            var originalBranch = rootStatus?.Branch;
            var switched = false;
            if (!string.Equals(originalBranch, targetBranch, StringComparison.Ordinal))
            {
                var sw = await _git.SwitchBranchAsync(repoRoot, targetBranch, isRemote: false, cancellationToken).ConfigureAwait(false);
                if (!sw.Succeeded)
                {
                    ReportConvergenceStatus(
                        project.Path,
                        sw.Error ?? $"Failed to switch to target branch '{targetBranch}'. Worktree '{sourceBranch}' was kept intact.");
                    return null;
                }

                switched = true;
            }

            var isRebase = string.Equals(result.Strategy, "Rebase", StringComparison.OrdinalIgnoreCase);
            var isSquash = string.Equals(result.Strategy, "Squash", StringComparison.OrdinalIgnoreCase);

            if (isRebase && !string.IsNullOrWhiteSpace(chosen.Path) && Directory.Exists(chosen.Path))
            {
                var rebase = await _git.RebaseAsync(chosen.Path, targetBranch, cancellationToken).ConfigureAwait(false);
                if (!rebase.Succeeded)
                {
                    var wsOp = await _git.GetOperationStateAsync(chosen.Path, cancellationToken).ConfigureAwait(false);
                    if (switched && !string.IsNullOrWhiteSpace(originalBranch))
                    {
                        _ = await _git.SwitchBranchAsync(repoRoot, originalBranch, isRemote: false, CancellationToken.None).ConfigureAwait(false);
                    }

                    var msg = wsOp.ConflictedPaths.Count > 0 || wsOp.Kind == GitOperationKind.Rebase
                        ? $"Rebase conflict on '{sourceBranch}' onto '{targetBranch}' ({wsOp.ConflictedPaths.Count} conflicted file(s)). Worktree kept intact."
                        : (rebase.Error ?? $"Failed to rebase '{sourceBranch}' onto '{targetBranch}'. Worktree kept intact.");
                    ReportConvergenceStatus(project.Path, msg);
                    await RefreshExplorerAsync(project.Path, cancellationToken).ConfigureAwait(false);
                    return null;
                }
            }

            var mergeResult = isSquash
                ? await _git.SquashMergeAsync(repoRoot, sourceBranch, cancellationToken).ConfigureAwait(false)
                : await _git.MergeAsync(repoRoot, sourceBranch, cancellationToken).ConfigureAwait(false);

            if (!mergeResult.Succeeded)
            {
                var opAfter = await _git.GetOperationStateAsync(repoRoot, cancellationToken).ConfigureAwait(false);
                if (opAfter.ConflictedPaths.Count > 0 || opAfter.Kind is GitOperationKind.Merge or GitOperationKind.SquashMerge)
                {
                    ReportConvergenceStatus(
                        project.Path,
                        $"Merge conflict merging '{sourceBranch}' into '{targetBranch}' ({opAfter.ConflictedPaths.Count} conflicted file(s)). Resolve conflicts in the Git panel; worktree kept intact.");
                }
                else
                {
                    if (switched && !string.IsNullOrWhiteSpace(originalBranch))
                    {
                        _ = await _git.SwitchBranchAsync(repoRoot, originalBranch, isRemote: false, CancellationToken.None).ConfigureAwait(false);
                    }

                    ReportConvergenceStatus(
                        project.Path,
                        mergeResult.Error ?? $"Failed to merge '{sourceBranch}' into '{targetBranch}'. Worktree kept intact.");
                }

                await RefreshExplorerAsync(project.Path, cancellationToken).ConfigureAwait(false);
                return null;
            }

            // Merge succeeded: only now honor DeleteAfterMerge.
            var cleanupNote = string.Empty;
            if (result.DeleteAfterMerge)
            {
                var removedWorktree = !Directory.Exists(chosen.Path);
                if (!removedWorktree)
                {
                    var rm = await _git.RemoveWorktreeAsync(repoRoot, chosen.Path, force: false, cancellationToken).ConfigureAwait(false);
                    removedWorktree = rm.Succeeded;
                    if (!rm.Succeeded)
                    {
                        cleanupNote = $" Worktree was kept ({rm.Error ?? "uncommitted changes"}).";
                    }
                }

                if (removedWorktree)
                {
                    await CloseWorkspaceItemsAsync(project, chosen.Id).ConfigureAwait(false);
                    _projects.RemoveWorkspace(project, chosen.Id);
                    if (!isSquash)
                    {
                        // Safe delete (-d) only removes branches fully merged into target; never force-delete silently.
                        _ = await _git.DeleteBranchAsync(repoRoot, sourceBranch, force: false, cancellationToken).ConfigureAwait(false);
                    }

                    await _projects.FlushAsync().ConfigureAwait(false);
                    cleanupNote = " Worktree removed.";
                }
            }

            var verb = isSquash ? "Squash-merged" : isRebase ? "Rebased and merged" : "Merged";
            ReportConvergenceStatus(project.Path, $"{verb} '{sourceBranch}' into '{targetBranch}'.{cleanupNote}");
            RunOnUi(() =>
            {
                SyncFromProjectService();
                RefreshQuickJumpSources();
                NotifyStateChanged();
            });
            await RefreshExplorerAsync(project.Path, cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            ReportConvergenceStatus(project.Path, $"Worktree convergence failed: {ex.Message}");
            return null;
        }
    }

    private void ReportConvergenceStatus(string projectPath, string message)
    {
        LastConvergenceStatus = message;
        RunOnUi(() =>
        {
            foreach (var repo in ExplorerState.GitRepositories)
            {
                if (string.IsNullOrWhiteSpace(projectPath)
                    || string.Equals(repo.RootPath, projectPath, StringComparison.OrdinalIgnoreCase)
                    || projectPath.StartsWith(repo.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    repo.StatusMessage = message;
                }
            }

            NotifyStateChanged();
        });
    }

    private async Task CloseWorkspaceItemsAsync(Project project, string workspaceId)
    {
        var items = project.Items
            .Where(i => string.Equals(i.WorkspaceId, workspaceId, StringComparison.Ordinal))
            .ToList();
        foreach (var item in items)
        {
            if (_projectDocks.TryGetValue(project.Id, out var dock))
            {
                await dock.CloseTabAsync(item.Id, force: true).ConfigureAwait(false);
            }

            await TabRegistry.ReleaseAsync(item.Id).ConfigureAwait(false);
            _projects.RemoveItem(item.Id);
        }
    }

    /// <summary>Opens the Create Pull Request dialog for the active project's current Git branch and invokes <c>gh pr create</c>.</summary>
    public async Task<AwCreatePullRequestResult?> PromptCreatePullRequestAsync(CancellationToken cancellationToken = default)
    {
        var project = _projects.Current;
        if (project is null || _disposed)
        {
            return null;
        }

        var primaryRepo = ExplorerState.GitRepositories.FirstOrDefault();
        var repoRoot = primaryRepo?.RootPath ?? project.Path;
        var headBranch = primaryRepo?.Branch ?? "main";
        var branches = await ListGitBranchesSafelyAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        var baseBranch = branches.FirstOrDefault(b =>
            string.Equals(b, "main", StringComparison.OrdinalIgnoreCase)
            || string.Equals(b, "master", StringComparison.OrdinalIgnoreCase))
            ?? "main";

        var result = await Dialogs.ShowCreatePullRequestAsync(
            new AwCreatePullRequestRequest(
                HeadBranch: headBranch,
                BaseBranch: baseBranch,
                BaseBranches: branches),
            cancellationToken).ConfigureAwait(false);
        if (result is null || _disposed)
        {
            return null;
        }

        LastCreatedPullRequestUrl = null;
        LastPullRequestError = null;

        var runner = AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<IProcessRunner>() : null;
        if (runner is not null && !string.IsNullOrWhiteSpace(repoRoot) && Directory.Exists(repoRoot))
        {
            var args = new List<string>
            {
                "pr",
                "create",
                "--title",
                result.Title,
                "--body",
                result.Body ?? string.Empty,
                "--base",
                result.BaseBranch,
                "--head",
                result.HeadBranch,
            };
            if (result.IsDraft)
            {
                args.Add("--draft");
            }

            var proc = await runner.RunAsync(
                "gh",
                args,
                workingDirectory: repoRoot,
                timeout: TimeSpan.FromSeconds(45),
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (proc.Succeeded)
            {
                var prUrl = ExtractFirstHttpUrl(proc.StandardOutput) ?? ExtractFirstHttpUrl(proc.StandardError);
                LastCreatedPullRequestUrl = prUrl;
                var summary = !string.IsNullOrWhiteSpace(prUrl)
                    ? $"PR created: {prUrl}"
                    : "Pull request created.";
                RunOnUi(() =>
                {
                    if (primaryRepo is not null)
                    {
                        primaryRepo.StatusIsError = false;
                        primaryRepo.StatusMessage = summary;
                        if (!string.IsNullOrWhiteSpace(prUrl))
                        {
                            primaryRepo.ActivePullRequest = new AwGitPullRequestSummary(
                                Number: ParsePullRequestNumber(prUrl),
                                Title: result.Title,
                                Url: prUrl,
                                State: result.IsDraft ? "DRAFT" : "OPEN");
                        }
                    }

                    NotifyStateChanged();
                });

                if (!string.IsNullOrWhiteSpace(prUrl))
                {
                    var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
                    var openInBrowser = await Dialogs.ShowLongTextAsync(
                        isZh ? "Pull Request 已创建" : "Pull Request Created",
                        $"{result.Title}\n\n{prUrl}",
                        actionLabel: isZh ? "在浏览器中打开" : "Open in Browser",
                        ct: cancellationToken).ConfigureAwait(false);
                    if (openInBrowser && AwAppHost.IsInitialized && AwAppHost.TryGet<IFileOpener>() is { } opener)
                    {
                        opener.OpenUrl(prUrl);
                    }
                }
            }
            else
            {
                var err = !string.IsNullOrWhiteSpace(proc.StandardError)
                    ? proc.StandardError.Trim()
                    : (!string.IsNullOrWhiteSpace(proc.StandardOutput) ? proc.StandardOutput.Trim() : "Failed to run 'gh pr create'. Ensure GitHub CLI (gh) is installed and authenticated.");
                LastPullRequestError = err;
                RunOnUi(() =>
                {
                    if (primaryRepo is not null)
                    {
                        primaryRepo.StatusIsError = true;
                        primaryRepo.StatusMessage = err;
                    }

                    NotifyStateChanged();
                });
            }
        }

        return result;
    }

    /// <summary>Opens the Inspect Workspaces dialog listing all project branch worktrees with live Git status, open-folder, and remove actions.</summary>
    public async Task PromptInspectWorkspacesAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        var items = await BuildInspectWorkspaceItemsAsync(cancellationToken).ConfigureAwait(false);
        await Dialogs.ShowInspectWorkspacesAsync(
            new AwInspectWorkspacesRequest(
                Workspaces: items,
                OnOpenFolder: item => RevealPathInFileManager(item.FolderPath),
                OnRemoveWorkspaceAsync: item => RemoveInspectedWorkspaceAsync(item, CancellationToken.None),
                OnRefreshAsync: ct => BuildInspectWorkspaceItemsAsync(ct)),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens the Relocate Project Folder dialog for the active or specified project.</summary>
    public async Task<AwRelocateProjectResult?> PromptRelocateProjectAsync(string? projectId = null, CancellationToken cancellationToken = default)
    {
        var project = !string.IsNullOrWhiteSpace(projectId)
            ? _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal))
            : _projects.Current;
        if (project is null || _disposed)
        {
            return null;
        }

        var existingFolders = _projects.Projects
            .Where(p => !string.Equals(p.Id, project.Id, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(p.Path))
            .ToDictionary(p => p.Path, p => p.Name, StringComparer.OrdinalIgnoreCase);

        var result = await Dialogs.ShowRelocateProjectAsync(
            new AwRelocateProjectRequest(
                ProjectId: project.Id,
                ProjectName: project.Name,
                CurrentFolderPath: project.Path,
                ExistingProjectFolders: existingFolders),
            cancellationToken).ConfigureAwait(false);
        if (result is null || string.IsNullOrWhiteSpace(result.NewFolderPath))
        {
            return null;
        }

        _projects.RelocateProject(project.Id, result.NewFolderPath);
        SyncFromProjectService();
        if (string.Equals(_projects.Current?.Id, project.Id, StringComparison.Ordinal))
        {
            await RefreshExplorerAsync(result.NewFolderPath, cancellationToken).ConfigureAwait(false);
        }

        NotifyStateChanged();
        return result;
    }

    /// <summary>Opens the Project Sandbox configuration dialog for the active or specified project.</summary>
    public async Task<AwProjectSandboxResult?> PromptProjectSandboxAsync(string? projectId = null, CancellationToken cancellationToken = default)
    {
        var project = !string.IsNullOrWhiteSpace(projectId)
            ? _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, projectId, StringComparison.Ordinal))
            : _projects.Current;
        if (project is null || _disposed)
        {
            return null;
        }

        var existing = project.Sandbox;
        var result = await Dialogs.ShowProjectSandboxAsync(
            new AwProjectSandboxRequest(
                ProjectId: project.Id,
                ProjectName: project.Name,
                Enabled: existing?.Enabled == true,
                Image: existing?.ImageOverride ?? string.Empty,
                NetworkPolicy: existing?.NetworkPolicyOverride?.ToString() ?? "Allow"),
            cancellationToken).ConfigureAwait(false);
        if (result is null || _disposed)
        {
            return null;
        }

        if (!result.Enabled)
        {
            _projects.SetProjectSandbox(project.Id, null);
        }
        else
        {
            var updated = new ProjectSandboxConfig
            {
                Enabled = true,
                ProfileId = existing?.ProfileId,
                WorktreeMode = existing?.WorktreeMode ?? SandboxWorktreeMode.PerWorktree,
                ImageOverride = string.IsNullOrWhiteSpace(result.Image) ? null : result.Image.Trim(),
                NetworkPolicyOverride = ParseSandboxNetworkPolicy(result.NetworkPolicy),
                GitMountModeOverride = existing?.GitMountModeOverride,
                ExtraExposedPorts = existing is not null ? [.. existing.ExtraExposedPorts] : [],
                SharedInstanceId = existing?.SharedInstanceId,
                SharedState = existing?.SharedState ?? SandboxInstanceState.NotCreated,
                SharedPortMappings = existing is not null ? [.. existing.SharedPortMappings] : [],
            };
            _projects.SetProjectSandbox(project.Id, updated);
        }

        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            NotifyStateChanged();
        });
        return result;
    }

    private static SandboxNetworkPolicy? ParseSandboxNetworkPolicy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return Enum.TryParse<SandboxNetworkPolicy>(raw.Trim(), ignoreCase: true, out var parsed)
            ? parsed
            : null;
    }

    private async Task<IReadOnlyList<string>> ListGitBranchesSafelyAsync(string repoPath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            return ["main"];
        }

        try
        {
            var repoRoot = await _git.FindRepositoryRootAsync(repoPath, cancellationToken).ConfigureAwait(false) ?? repoPath;
            var branches = await _git.GetBranchesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
            return branches.Count > 0
                ? branches.Where(static b => !b.IsRemote).Select(static b => b.Name).ToList()
                : ["main"];
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return ["main"];
        }
    }

    private void OnSidebarNewSessionRequested(object? sender, string? workspaceId) =>
        OpenAgentTab(workspaceId: workspaceId);

    private void OnSidebarSettingsRequested(object? sender, EventArgs e) => OpenSettings();

    private void OnSidebarPluginMarketplaceRequested(object? sender, EventArgs e)
    {
        if (SidebarState.IsPluginMarketplaceActive)
        {
            OpenPluginMarketplace();
        }
        else
        {
            ClosePluginMarketplace();
        }
    }

    private void OnSidebarPluginMarketplacePinnedChanged(object? sender, EventArgs e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        var pinned = SidebarState.IsPluginMarketplacePinned;
        if (_settings.Current.Sidebar.IsPluginMarketplacePinned != pinned)
        {
            _settings.Update(s => s.Sidebar.IsPluginMarketplacePinned = pinned);
        }

        NotifyStateChanged();
    }

    private void OnSidebarDeviceCustomizeRequested(object? sender, AwDeviceEntry device)
    {
        if (_disposed)
        {
            return;
        }

        _ = PromptCustomizeDeviceAppearanceAsync(device);
    }

    private void OnSidebarProjectReordered(object? sender, (string SourceProjectId, string TargetProjectId, bool InsertAfter) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        _projects.MoveProject(e.SourceProjectId, e.TargetProjectId, e.InsertAfter);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarProjectGrouped(object? sender, (string SourceProjectId, string TargetProjectId) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        var target = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, e.TargetProjectId, StringComparison.Ordinal));
        var name = !string.IsNullOrWhiteSpace(target?.Name)
            ? target.Name
            : AppLangResources.Get(AppLangResourceKind.NewGroupDefaultName);
        _projects.AddGroup(name, [e.TargetProjectId, e.SourceProjectId]);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarProjectMovedToGroup(object? sender, (string ProjectId, string GroupId, int? InsertIndex) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        _projects.MoveProjectToGroup(e.ProjectId, e.GroupId);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarProjectUngrouped(object? sender, (string ProjectId, string? BeforeProjectId) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        _projects.MoveProjectToGroup(e.ProjectId, null);
        if (!string.IsNullOrWhiteSpace(e.BeforeProjectId))
        {
            _projects.MoveProject(e.ProjectId, e.BeforeProjectId, after: false);
        }

        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarSessionReordered(object? sender, (string ProjectId, string SourceSessionId, string TargetSessionId, bool InsertAfter) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        _projects.MoveItem(e.SourceSessionId, e.TargetSessionId, e.InsertAfter);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnItemActivityChanged(object? sender, string itemId)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (TryApplyTargetedActivityUpdate(itemId))
            {
                return;
            }

            SyncFromProjectService();
            NotifyStateChanged();
        });
    }

    private bool TryApplyTargetedActivityUpdate(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId))
        {
            return false;
        }

        var activityService = ActivityService;
        for (var p = 0; p < _projects.Projects.Count; p++)
        {
            var project = _projects.Projects[p];
            var foundItem = false;
            var itemActivity = AwSessionActivity.Idle;
            var projectActivity = AwSessionActivity.Idle;

            for (var i = 0; i < project.Items.Count; i++)
            {
                var item = project.Items[i];
                var mapped = MapSessionActivity(activityService?.Of(item.Id) ?? ItemActivity.Idle);
                projectActivity = MergeProjectActivity(projectActivity, mapped);
                if (string.Equals(item.Id, itemId, StringComparison.Ordinal))
                {
                    foundItem = true;
                    itemActivity = mapped;
                }
            }

            if (foundItem)
            {
                return SidebarState.TryUpdateSessionActivity(project.Id, itemId, itemActivity, projectActivity);
            }
        }

        return false;
    }

    private void OnSidebarProjectRenameRequested(object? sender, AwProjectChipItem chip) =>
        _ = PromptRenameProjectAsync(chip);

    private async Task PromptRenameProjectAsync(AwProjectChipItem chip)
    {
        if (_disposed)
        {
            return;
        }

        var nextName = await Dialogs.PromptNameAsync(new AwNameInputDialogRequest(
            Title: AppLangResources.Get(AppLangResourceKind.RenameProject),
            Placeholder: AppLangResources.Get(AppLangResourceKind.ProjectName),
            InitialValue: chip.Name,
            ConfirmLabel: AppLangResources.Get(AppLangResourceKind.Save))).ConfigureAwait(false);
        var trimmed = nextName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || _disposed)
        {
            return;
        }

        _projects.RenameProject(chip.Id, trimmed);
        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        });
    }

    private void OnSidebarProjectAppearanceRequested(object? sender, AwProjectChipItem chip) =>
        _ = PromptCustomizeProjectAppearanceAsync(chip);

    private async Task PromptCustomizeProjectAppearanceAsync(AwProjectChipItem chip)
    {
        if (_disposed)
        {
            return;
        }

        var project = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, chip.Id, StringComparison.Ordinal));
        if (project is null)
        {
            return;
        }

        var result = await Dialogs.ShowAppearanceAsync(new AwAppearanceDialogRequest(
            EntityName: project.Name,
            Subtitle: project.Path,
            InitialColor: project.Color ?? chip.BackgroundHex,
            InitialIcon: project.Icon,
            InitialImagePath: ResolveProjectIconPath(project.Image),
            IsDevice: false)).ConfigureAwait(false);
        if (result is null || _disposed)
        {
            return;
        }

        var storedImage = StoreIconImageIfNeeded(result.ImagePath, project.Image, "project-" + project.Id);
        _projects.SetProjectAppearance(project.Id, result.Color, result.Icon, storedImage);
        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            NotifyStateChanged();
        });
    }

    private void OnSidebarProjectRelocateRequested(object? sender, AwProjectChipItem chip) =>
        _ = PromptRelocateProjectAsync(chip.Id);

    private void OnSidebarProjectMoveRequested(object? sender, (string ProjectId, bool MoveUp) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        var target = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, e.ProjectId, StringComparison.Ordinal));
        if (target is null)
        {
            return;
        }

        var deviceKey = ResolveProjectDeviceKey(target);
        var siblings = _projects.Projects
            .Where(p => p.IsHidden == target.IsHidden
                && string.Equals(ResolveProjectDeviceKey(p), deviceKey, StringComparison.Ordinal)
                && string.Equals(p.GroupId ?? string.Empty, target.GroupId ?? string.Empty, StringComparison.Ordinal))
            .ToList();
        var idx = siblings.FindIndex(p => string.Equals(p.Id, target.Id, StringComparison.Ordinal));
        if (idx < 0)
        {
            return;
        }

        if (e.MoveUp && idx > 0)
        {
            _projects.MoveProject(target.Id, siblings[idx - 1].Id, after: false);
        }
        else if (!e.MoveUp && idx < siblings.Count - 1)
        {
            _projects.MoveProject(target.Id, siblings[idx + 1].Id, after: true);
        }
        else
        {
            return;
        }

        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarProjectSandboxRequested(object? sender, AwProjectChipItem chip) =>
        _ = PromptProjectSandboxAsync(chip.Id);

    private void OnSidebarProjectRevealRequested(object? sender, AwProjectChipItem chip)
    {
        if (_disposed)
        {
            return;
        }

        RevealPathInFileManager(chip.Path);
    }

    private void OnSidebarProjectHiddenToggled(object? sender, (string ProjectId, bool Hidden) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        _projects.SetProjectHidden(e.ProjectId, e.Hidden);
        SyncFromProjectService();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnSidebarProjectRemoveRequested(object? sender, AwProjectChipItem chip) =>
        _ = ConfirmAndRemoveProjectAsync(chip);

    private async Task ConfirmAndRemoveProjectAsync(AwProjectChipItem chip)
    {
        if (_disposed)
        {
            return;
        }

        var confirmed = await Dialogs.ConfirmAsync(
            title: AppLangResources.Format(AppLangResourceKind.RemoveProjectTitle, chip.Name),
            message: AppLangResources.Get(AppLangResourceKind.RemoveProjectBody),
            confirmLabel: AppLangResources.Get(AppLangResourceKind.RemoveProject),
            isDanger: true).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        await RemoveProjectAsync(chip.Id).ConfigureAwait(false);
    }

    private void OnSidebarGroupRenameRequested(object? sender, AwProjectGroupItem group) =>
        _ = PromptRenameGroupAsync(group);

    private async Task PromptRenameGroupAsync(AwProjectGroupItem group)
    {
        if (_disposed)
        {
            return;
        }

        var nextName = await Dialogs.PromptNameAsync(new AwNameInputDialogRequest(
            Title: AppLangResources.Get(AppLangResourceKind.RenameGroupTitle),
            Placeholder: AppLangResources.Get(AppLangResourceKind.RenameGroup),
            InitialValue: group.Name,
            ConfirmLabel: AppLangResources.Get(AppLangResourceKind.Save))).ConfigureAwait(false);
        var trimmed = nextName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || _disposed)
        {
            return;
        }

        _projects.RenameGroup(group.Id, trimmed);
        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            NotifyStateChanged();
        });
    }

    private void OnSidebarGroupAppearanceRequested(object? sender, AwProjectGroupItem group) =>
        _ = PromptCustomizeGroupAppearanceAsync(group);

    private async Task PromptCustomizeGroupAppearanceAsync(AwProjectGroupItem group)
    {
        if (_disposed)
        {
            return;
        }

        var result = await Dialogs.ShowAppearanceAsync(new AwAppearanceDialogRequest(
            EntityName: group.Name,
            Subtitle: AppLangResources.Get(AppLangResourceKind.GroupColor),
            InitialColor: group.TintHex,
            InitialIcon: null,
            InitialImagePath: null,
            IsDevice: false)).ConfigureAwait(false);
        if (result is null || _disposed)
        {
            return;
        }

        _projects.SetGroupColor(group.Id, result.Color);
        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            NotifyStateChanged();
        });
    }

    private void OnSidebarGroupMoveRequested(object? sender, (string GroupId, bool MoveUp) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        var groups = _projects.Groups;
        var idx = -1;
        for (var i = 0; i < groups.Count; i++)
        {
            if (string.Equals(groups[i].Id, e.GroupId, StringComparison.Ordinal))
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
        {
            return;
        }

        if (e.MoveUp && idx > 0)
        {
            _projects.MoveGroup(e.GroupId, groups[idx - 1].Id, after: false);
        }
        else if (!e.MoveUp && idx < groups.Count - 1)
        {
            _projects.MoveGroup(e.GroupId, groups[idx + 1].Id, after: true);
        }
        else
        {
            return;
        }

        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarGroupMergeWorkspacesToggled(object? sender, (string GroupId, bool MergeWorkspaces) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        _projects.SetGroupMergeWorkspaces(e.GroupId, e.MergeWorkspaces);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarGroupRemoveRequested(object? sender, AwProjectGroupItem group) =>
        _ = ConfirmAndRemoveGroupAsync(group);

    private async Task ConfirmAndRemoveGroupAsync(AwProjectGroupItem group)
    {
        if (_disposed)
        {
            return;
        }

        var confirmed = await Dialogs.ConfirmAsync(
            title: AppLangResources.Get(AppLangResourceKind.RemoveGroup),
            message: group.Name,
            confirmLabel: AppLangResources.Get(AppLangResourceKind.RemoveGroup),
            isDanger: true).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        _projects.RemoveGroup(group.Id);
        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            NotifyStateChanged();
        });
    }

    private void OnSidebarWorkspaceRevealRequested(object? sender, AwWorkspaceGroupItem workspace)
    {
        if (_disposed || _projects.Current is not { } project)
        {
            return;
        }

        var targetPath = workspace.IsDefault
            ? project.Path
            : (_projects.FindWorkspace(project, workspace.Id)?.Path ?? project.Path);
        RevealPathInFileManager(targetPath);
    }

    private void OnSidebarWorkspaceRunConfigsRequested(object? sender, AwWorkspaceGroupItem workspace)
    {
        if (_disposed)
        {
            return;
        }

        if (!workspace.IsDefault)
        {
            ExplorerState.RunConfigs.SelectedWorkspaceId = workspace.Id;
        }

        if (!IsRunConfigsOpen)
        {
            ToggleRunConfigs();
        }
    }

    private void OnSidebarWorkspaceConvergenceRequested(object? sender, AwWorkspaceGroupItem workspace)
    {
        if (_disposed)
        {
            return;
        }

        _ = PromptWorktreeConvergenceAsync(preferredWorkspaceId: workspace.IsDefault ? null : workspace.Id);
    }

    private void OnSidebarWorkspacePinToggled(object? sender, (string WorkspaceId, bool Pinned) e)
    {
        if (_disposed || _syncingSidebar || _projects.Current is not { } project)
        {
            return;
        }

        _projects.SetWorkspacePinned(project, e.WorkspaceId, e.Pinned);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarWorkspaceRemoveRequested(object? sender, AwWorkspaceGroupItem workspace) =>
        _ = ConfirmAndRemoveWorkspaceAsync(workspace);

    private async Task ConfirmAndRemoveWorkspaceAsync(AwWorkspaceGroupItem workspace)
    {
        if (_disposed || workspace.IsDefault || _projects.Current is not { } project)
        {
            return;
        }

        var ws = _projects.FindWorkspace(project, workspace.Id);
        if (ws is null)
        {
            return;
        }

        var dirtyCount = 0;
        if (!string.IsNullOrWhiteSpace(ws.Path) && Directory.Exists(ws.Path))
        {
            try
            {
                var status = await _git.GetStatusAsync(ws.Path).ConfigureAwait(false);
                dirtyCount = status?.Changes.Count ?? 0;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
            }
        }

        var branchLabel = string.IsNullOrWhiteSpace(ws.Branch) ? ws.DisplayName : ws.Branch;
        var body = AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveBody, ws.Path);
        if (dirtyCount > 0)
        {
            body += "\n\n" + AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveDirtyWarning, dirtyCount);
        }

        var confirmLabel = AppLangResources.Get(
            dirtyCount > 0 ? AppLangResourceKind.WorkspaceRemoveForceConfirm : AppLangResourceKind.WorkspaceRemoveConfirm);
        var confirmed = await Dialogs.ConfirmAsync(
            title: AppLangResources.Format(AppLangResourceKind.WorkspaceRemoveTitle, branchLabel),
            message: body,
            confirmLabel: confirmLabel,
            isDanger: true).ConfigureAwait(false);
        if (!confirmed || _disposed)
        {
            return;
        }

        var removedOnDisk = string.IsNullOrWhiteSpace(ws.Path) || !Directory.Exists(ws.Path);
        if (!removedOnDisk)
        {
            var repoRoot = await _git.FindRepositoryRootAsync(project.Path).ConfigureAwait(false) ?? project.Path;
            var rm = await _git.RemoveWorktreeAsync(repoRoot, ws.Path, force: dirtyCount > 0).ConfigureAwait(false);
            removedOnDisk = rm.Succeeded || !Directory.Exists(ws.Path);
            if (!removedOnDisk)
            {
                ReportConvergenceStatus(project.Path, rm.Error ?? $"Failed to remove worktree '{branchLabel}'.");
                return;
            }
        }

        await CloseWorkspaceItemsAsync(project, ws.Id).ConfigureAwait(false);
        _projects.RemoveWorkspace(project, ws.Id);
        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        });
    }

    private void OnSidebarSessionRenameRequested(object? sender, AwSessionRowItem session) =>
        _ = PromptRenameSessionAsync(session);

    private async Task PromptRenameSessionAsync(AwSessionRowItem session)
    {
        if (_disposed)
        {
            return;
        }

        var nextTitle = await Dialogs.PromptNameAsync(new AwNameInputDialogRequest(
            Title: AppLangResources.Get(AppLangResourceKind.Rename),
            Placeholder: AppLangResources.Get(AppLangResourceKind.Rename),
            InitialValue: session.Title,
            ConfirmLabel: AppLangResources.Get(AppLangResourceKind.Save))).ConfigureAwait(false);
        var trimmed = nextTitle?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || _disposed)
        {
            return;
        }

        _projects.RenameItem(session.Id, trimmed);
        _projects.SetItemTitle(session.Id, trimmed);
        await _projects.FlushAsync().ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (_projectDocks.TryGetValue(session.ProjectId, out var dock)
                && dock.Panes.TryGetValue(session.Id, out var pane))
            {
                pane.Title = trimmed;
            }

            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        });
    }

    private void OnSidebarSessionRestartRequested(object? sender, AwSessionRowItem session) =>
        _ = RestartSessionAsync(session);

    private async Task RestartSessionAsync(AwSessionRowItem session)
    {
        if (_disposed)
        {
            return;
        }

        var project = _projects.FindProjectOf(session.Id);
        var item = _projects.FindItem(session.Id);
        if (project is null || item is null || item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal))
        {
            return;
        }

        if (_projectDocks.TryGetValue(project.Id, out var dock))
        {
            await dock.CloseTabAsync(item.Id, force: true).ConfigureAwait(false);
        }

        await TabRegistry.ReleaseAsync(item.Id).ConfigureAwait(false);
        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            OpenProjectItem(project, item);
            SyncFromProjectService();
            NotifyStateChanged();
        });
    }

    private void OnSidebarSessionRevealDirectoryRequested(object? sender, AwSessionRowItem session)
    {
        if (_disposed)
        {
            return;
        }

        if (ResolveSessionWorkingDirectory(session.Id) is { } dir)
        {
            RevealPathInFileManager(dir);
        }
    }

    private void OnSidebarSessionCopyDirectoryRequested(object? sender, AwSessionRowItem session)
    {
        if (_disposed)
        {
            return;
        }

        if (ResolveSessionWorkingDirectory(session.Id) is { } dir)
        {
            _ = _platformServices.Clipboard.SetTextAsync(dir);
        }
    }

    private void OnSidebarSessionPinToggled(object? sender, (string SessionId, bool Pinned) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        _projects.SetItemPinned(e.SessionId, e.Pinned);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnSidebarSessionMoveEdgeRequested(object? sender, (string SessionId, bool ToTop) e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        _projects.MoveItemToEdge(e.SessionId, e.ToTop);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private string? ResolveSessionWorkingDirectory(string sessionId)
    {
        var project = _projects.FindProjectOf(sessionId);
        var item = _projects.FindItem(sessionId);
        if (project is null || item is null)
        {
            return null;
        }

        return ResolveWorkingDirectory(project, item.WorkspaceId, item.WorkingDirectory);
    }

    private static string ResolveProjectDeviceKey(Project project) =>
        !string.IsNullOrWhiteSpace(project.RemoteHost)
            ? project.RemoteHost
            : !string.IsNullOrWhiteSpace(project.SshHost)
                ? DeviceKeys.Ssh(project.SshHost)
                : DeviceKeys.Local;

    private static AwSessionActivity MapSessionActivity(ItemActivity activity) => activity switch
    {
        ItemActivity.Working => AwSessionActivity.Working,
        ItemActivity.Waiting => AwSessionActivity.Waiting,
        ItemActivity.Done => AwSessionActivity.Done,
        ItemActivity.Error => AwSessionActivity.Error,
        _ => AwSessionActivity.Idle,
    };

    private static AwSessionActivity MergeProjectActivity(AwSessionActivity current, AwSessionActivity next)
    {
        if (current == AwSessionActivity.Waiting || next == AwSessionActivity.Waiting)
        {
            return AwSessionActivity.Waiting;
        }

        if (current == AwSessionActivity.Error || next == AwSessionActivity.Error)
        {
            return AwSessionActivity.Error;
        }

        if (current == AwSessionActivity.Working || next == AwSessionActivity.Working)
        {
            return AwSessionActivity.Working;
        }

        return current == AwSessionActivity.Done || next == AwSessionActivity.Done
            ? AwSessionActivity.Done
            : AwSessionActivity.Idle;
    }

    private void SyncBotAvatars()
    {
        SidebarState.BotCount = Bots.Count;
        SidebarState.SetBotAvatars(Bots
            .Take(4)
            .Select(b => new AwBotRailAvatar(
                b.Id,
                b.Name,
                string.IsNullOrWhiteSpace(b.Color) ? "#5B5BD6" : b.Color,
                IconImagePath: ResolveProjectIconPath(b.Image),
                LucideIconName: b.Icon)));
    }

    private string? ResolveProjectIconPath(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        return Path.IsPathRooted(fileName)
            ? fileName
            : Path.Combine(_paths.DataDirectory, "project-icons", fileName);
    }

    private string? StoreIconImageIfNeeded(string? pickedPath, string? existingFileName, string prefix)
    {
        if (string.IsNullOrWhiteSpace(pickedPath))
        {
            return null;
        }

        var iconsDir = Path.Combine(_paths.DataDirectory, "project-icons");
        var existingFull = ResolveProjectIconPath(existingFileName);
        if (!string.IsNullOrWhiteSpace(existingFull) && string.Equals(pickedPath, existingFull, StringComparison.Ordinal))
        {
            return existingFileName;
        }

        try
        {
            if (File.Exists(pickedPath))
            {
                Directory.CreateDirectory(iconsDir);
                var ext = Path.GetExtension(pickedPath);
                if (string.IsNullOrWhiteSpace(ext))
                {
                    ext = ".png";
                }

                var safePrefix = new string(prefix.Where(static c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
                var fileName = $"{safePrefix}-{Guid.NewGuid().ToString("N")[..8]}{ext}";
                var dest = Path.Combine(iconsDir, fileName);
                File.Copy(pickedPath, dest, overwrite: true);
                return fileName;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fall through to returning the raw path or filename.
        }

        return Path.GetFileName(pickedPath);
    }

    private static bool IsPixelIcon(string? icon) =>
        !string.IsNullOrWhiteSpace(icon)
        && icon.StartsWith(PixelIcons.Prefix, StringComparison.Ordinal)
        && PixelIcons.Parse(icon) is not null;

    private static bool IsLucideIcon(string? icon) =>
        !string.IsNullOrWhiteSpace(icon)
        && !icon.StartsWith(PixelIcons.Prefix, StringComparison.Ordinal);

    private static string ResolveDeviceKey(AwDeviceEntry device) => device.Kind switch
    {
        AwDeviceKind.Local => DeviceKeys.Local,
        AwDeviceKind.Ssh => device.Id.StartsWith(DeviceKeys.SshPrefix, StringComparison.Ordinal)
            ? device.Id
            : DeviceKeys.Ssh(device.Name),
        _ => device.Id.StartsWith(DeviceKeys.RemotePrefix, StringComparison.Ordinal)
            ? device.Id
            : DeviceKeys.Remote(device.Id),
    };

    private void OnSidebarAccountRequested(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SyncAccountState();
        NotifyStateChanged();
    }

    private void OnSidebarRunConfigsRequested(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        ToggleRunConfigs();
    }

    private void OnSidebarProjectRenamed(object? sender, (string ProjectId, string NewName) rename)
    {
        if (_disposed || string.IsNullOrWhiteSpace(rename.ProjectId) || string.IsNullOrWhiteSpace(rename.NewName))
        {
            return;
        }

        _projects.RenameProject(rename.ProjectId, rename.NewName);
        SyncFromProjectService();
        NotifyStateChanged();
    }

    private void OnUpdateServiceChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SyncUpdateSnapshot();
        NotifyStateChanged();
    }

    private void SyncUpdateSnapshot()
    {
        if (_updateService is null)
        {
            return;
        }

        var snapshot = _updateService.Current;
        if (snapshot.Offer is { } offer)
        {
            UpdateVersion = offer.Version.ToString();
            UpdateReleaseNotes = offer.Notes ?? string.Empty;
        }

        UpdateCardState = snapshot.Status switch
        {
            UpdateStatus.Downloading => "downloading",
            UpdateStatus.Ready => "ready",
            UpdateStatus.Failed => "failed",
            _ => "available",
        };

        if (snapshot.Status is UpdateStatus.Available or UpdateStatus.Downloading or UpdateStatus.Ready)
        {
            IsUpdateCardOpen = true;
        }
    }

    private void SyncTerminalTheme()
    {
        var dark = _themeService.IsDark;
        foreach (var state in _terminalStates)
        {
            state.IsDarkTheme = dark;
            state.ApplySettings(_settings);
        }
    }

    private void CloseTransientPopovers()
    {
        IsLauncherOpen = false;
        IsAgentLaunchPanelOpen = false;
        IsAccountMenuOpen = false;
    }

    private string ResolveWorkingDirectory(Project project, string? workspaceId, string? explicitWorkingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitWorkingDirectory))
        {
            return explicitWorkingDirectory;
        }

        if (_projects.FindWorkspace(project, workspaceId) is { } workspace && !string.IsNullOrWhiteSpace(workspace.Path))
        {
            return workspace.Path;
        }

        return project.Path;
    }

    private string SafeReadText(string filePath)
    {
        try
        {
            return _fileAccess.ReadText(filePath).Text;
        }
        catch (Exception e) when (e is FileAccessException or IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private void CollectQuickJumpFiles(
        IReadOnlyList<AwFileTreeNode> nodes,
        List<QuickJumpItem> output,
        HashSet<string> seenFilePaths,
        ref int collectedFiles,
        int limit,
        string category)
    {
        foreach (var node in nodes)
        {
            if (collectedFiles >= limit)
            {
                return;
            }

            if (!node.IsDirectory)
            {
                var capturedPath = node.FullPath;
                if (seenFilePaths.Add(capturedPath))
                {
                    output.Add(new QuickJumpItem(
                        "file:" + capturedPath,
                        node.Name,
                        node.RelativePath,
                        category,
                        QuickJumpItemKind.File,
                        Keywords: $"file {node.Name} {node.RelativePath}",
                        Execute: () => OpenFileTab(capturedPath)));
                    collectedFiles++;
                }
            }
            else if (node.Children.Count > 0)
            {
                CollectQuickJumpFiles(node.Children, output, seenFilePaths, ref collectedFiles, limit, category);
            }
        }
    }

    private string? ResolveQuickJumpLocalProjectRoot()
    {
        var current = _projects.Current;
        if (current is not null
            && (!string.IsNullOrWhiteSpace(current.RemoteHost) || !string.IsNullOrWhiteSpace(current.SshHost)))
        {
            return null;
        }

        var candidate = !string.IsNullOrWhiteSpace(ExplorerState.ProjectPath)
            ? ExplorerState.ProjectPath
            : current?.Path;
        if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate))
        {
            return null;
        }

        return Path.GetFullPath(candidate);
    }

    private void TriggerBackgroundQuickJumpFileIndex(string projectRoot)
    {
        if (_disposed || !_quickJumpFileIndexInFlight.TryAdd(projectRoot, 0))
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var indexed = IndexWorkspaceFiles(projectRoot, MaxQuickJumpIndexedFiles);
                if (!_disposed)
                {
                    _quickJumpFileIndexCache[projectRoot] = indexed;
                    RunOnUi(() =>
                    {
                        if (!_disposed)
                        {
                            RefreshQuickJumpSources();
                        }
                    });
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                _quickJumpFileIndexInFlight.TryRemove(projectRoot, out _);
            }
        }, CancellationToken.None);
    }

    private static IReadOnlyList<IndexedQuickJumpFile> IndexWorkspaceFiles(string rootPath, int maxFiles)
    {
        var results = new List<IndexedQuickJumpFile>(Math.Min(maxFiles, 256));
        var pendingDirs = new Queue<string>();
        pendingDirs.Enqueue(rootPath);

        while (pendingDirs.Count > 0 && results.Count < maxFiles)
        {
            var dir = pendingDirs.Dequeue();
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                if (results.Count >= maxFiles)
                {
                    break;
                }

                var name = Path.GetFileName(file);
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var full = Path.GetFullPath(file);
                var relative = Path.GetRelativePath(rootPath, full).Replace('\\', '/');
                results.Add(new IndexedQuickJumpFile(full, relative, name));
            }

            if (results.Count >= maxFiles)
            {
                break;
            }

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var subDir in subDirs)
            {
                var dirName = Path.GetFileName(subDir);
                if (string.IsNullOrWhiteSpace(dirName) || QuickJumpSkippedDirectories.Contains(dirName))
                {
                    continue;
                }

                pendingDirs.Enqueue(subDir);
            }
        }

        return results;
    }

    private void AppendQuickJumpHistoricalSessions(string projectRoot, List<QuickJumpItem> items, bool isZh)
    {
        if (_quickJumpHistoryCache.TryGetValue(projectRoot, out var cachedHistory))
        {
            var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var controller in _agentSessions.Values)
            {
                var sid = controller.SessionId ?? controller.ConfiguredResumeSessionId;
                if (!string.IsNullOrWhiteSpace(sid))
                {
                    liveKeys.Add($"{controller.AgentId}:{sid}");
                }
            }

            var historyBadge = isZh ? "历史" : "History";
            var historyCategory = isZh ? "历史会话" : "History";
            foreach (var row in cachedHistory)
            {
                if (liveKeys.Contains($"{row.AgentId}:{row.SessionId}"))
                {
                    continue;
                }

                var capturedRow = row;
                var subtitle = string.IsNullOrWhiteSpace(capturedRow.MetaText)
                    ? $"{capturedRow.AgentId} · {capturedRow.WhenText}"
                    : $"{capturedRow.AgentId} · {capturedRow.WhenText} · {capturedRow.MetaText}";
                items.Add(new QuickJumpItem(
                    "history:" + capturedRow.AgentId + ":" + capturedRow.SessionId,
                    capturedRow.Title,
                    subtitle,
                    historyCategory,
                    QuickJumpItemKind.Session,
                    Badge: historyBadge,
                    Keywords: $"history session {capturedRow.AgentId} {capturedRow.Title} {capturedRow.SessionId}",
                    Execute: () => ContinueExplorerSession(capturedRow)));
            }

            return;
        }

        var sessionService = AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentSessionService>() : null;
        if (sessionService is not null)
        {
            TriggerBackgroundQuickJumpHistory(projectRoot, sessionService);
        }
    }

    private void TriggerBackgroundQuickJumpHistory(string projectRoot, IAgentSessionService sessionService)
    {
        if (_disposed || !_quickJumpHistoryInFlight.TryAdd(projectRoot, 0))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var discovered = new List<(DateTimeOffset UpdatedAt, AwSessionItemRow Row)>();
                foreach (var def in _agentCatalog.Definitions)
                {
                    if (_disposed || !sessionService.CanRead(def.Id))
                    {
                        continue;
                    }

                    try
                    {
                        var group = await sessionService.ListAsync(def, projectRoot, CancellationToken.None).ConfigureAwait(false);
                        foreach (var account in group.Accounts)
                        {
                            foreach (var info in account.Sessions)
                            {
                                var title = string.IsNullOrWhiteSpace(info.Title) ? info.SessionId : info.Title;
                                discovered.Add((
                                    info.UpdatedAt,
                                    new AwSessionItemRow(
                                        SessionId: info.SessionId,
                                        AgentId: def.Id,
                                        Title: title,
                                        WhenText: FormatSessionWhen(info.UpdatedAt),
                                        MetaText: info.Model ?? account.Label,
                                        AccountLabel: account.Label)));
                            }
                        }
                    }
                    catch (Exception)
                    {
                    }
                }

                var topRows = discovered
                    .OrderByDescending(static entry => entry.UpdatedAt)
                    .Take(MaxQuickJumpHistoricalSessions)
                    .Select(static entry => entry.Row)
                    .ToList();

                if (!_disposed)
                {
                    _quickJumpHistoryCache[projectRoot] = topRows;
                    if (topRows.Count > 0)
                    {
                        RunOnUi(() =>
                        {
                            if (!_disposed)
                            {
                                RefreshQuickJumpSources();
                            }
                        });
                    }
                }
            }
            catch (Exception)
            {
            }
            finally
            {
                _quickJumpHistoryInFlight.TryRemove(projectRoot, out _);
            }
        }, CancellationToken.None);
    }

    private IAwTabContent CreatePluginCustomEditorTabContent(
        Project project,
        ProjectItem item,
        string filePath,
        AwPluginCustomEditorDescriptor descriptor)
    {
        var location = AwFileLocation.Of(filePath, project.Path);
        AwPluginCustomEditorSession? activeSession = null;
        AwPluginCustomEditorView? currentView = null;
        EventHandler? surfaceChangedHandler = null;
        var released = 0;

        void ApplySessionToView(AwPluginCustomEditorView view, AwPluginCustomEditorSession session)
        {
            view.HasUnsavedChanges = session.Surface.IsDirty;
            view.DeclarativeTree = session.Webview is null ? session.Surface.Tree : null;
            view.EventSink = session.Surface.EventSink;
            view.WebviewHtml = session.Webview?.Html;
            view.WebviewController = session.Webview?.Controller;
            view.WebviewBackend = session.Webview?.Backend;
            view.OnWebviewMessage = session.Webview is null ? null : session.Webview.ForwardMessageToPlugin;
            view.OnSave = session.Surface.CanSave ? () => { _ = session.Surface.SaveAsync(); } : null;
            view.RefreshView();
        }

        AwPluginCustomEditorView CreateCustomEditorView()
        {
            var view = new AwPluginCustomEditorView
            {
                PluginId = descriptor.PluginId,
                EditorType = descriptor.Id,
                Location = location,
                IsReadOnly = descriptor.Contribution.Access != FileAccessKind.ReadWrite,
                OnCopyPath = () => { _ = _platformServices.Clipboard.SetTextAsync(filePath); },
                OnReveal = () => RevealPathInFileManager(filePath),
            };
            if (activeSession is not null)
            {
                ApplySessionToView(view, activeSession);
            }

            currentView = view;
            return view;
        }

        var initialView = CreateCustomEditorView();

        _ = Task.Run(async () =>
        {
            if (_disposed || _pluginHost is null || Volatile.Read(ref released) != 0)
            {
                return;
            }

            try
            {
                var session = await _pluginHost.CustomEditors.OpenCustomEditorAsync(
                    descriptor.Id,
                    filePath,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false);
                if (_disposed || Volatile.Read(ref released) != 0)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                    return;
                }

                activeSession = session;
                surfaceChangedHandler = (sender, args) =>
                {
                    RunOnUi(() =>
                    {
                        if (!_disposed && Volatile.Read(ref released) == 0 && currentView is { } view)
                        {
                            ApplySessionToView(view, session);
                        }
                    });
                };
                session.Surface.Updated += surfaceChangedHandler;

                RunOnUi(() =>
                {
                    if (!_disposed && Volatile.Read(ref released) == 0 && currentView is { } view)
                    {
                        ApplySessionToView(view, session);
                    }
                });
            }
            catch (Exception)
            {
            }
        }, CancellationToken.None);

        return new AwTabContentHandle(
            item.Id,
            ProjectItemKind.File,
            initialView,
            hasUnsavedChanges: () => Task.FromResult(activeSession?.Surface.IsDirty == true),
            onRelease: async () =>
            {
                Interlocked.Exchange(ref released, 1);
                var session = Interlocked.Exchange(ref activeSession, null);
                if (session is not null)
                {
                    if (surfaceChangedHandler is not null)
                    {
                        session.Surface.Updated -= surfaceChangedHandler;
                    }

                    await session.DisposeAsync().ConfigureAwait(false);
                }
            },
            viewFactory: CreateCustomEditorView);
    }

    private void OnPluginFileDecorationsChanged()
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(NotifyStateChanged);
    }

    /// <summary>Connects to a paired remote or cloud host and syncs its projects and active Explorer tree.</summary>
    public async Task<bool> ConnectAndSyncRemoteDeviceAsync(
        string hostId,
        bool isCloud = false,
        CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(hostId))
        {
            return false;
        }

        if (EnsureRemoteProjectsBridge() is not { } bridge)
        {
            return false;
        }

        var connected = await bridge.ConnectAndSyncDeviceAsync(hostId, isCloud, cancellationToken).ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        });
        return connected;
    }

    /// <summary>Activates a shared team cloud machine selected in <see cref="AwTeamSpaceBarView"/>.</summary>
    public async Task<bool> ActivateTeamMachineAsync(
        AwTeamCloudMachine machine,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(machine);
        if (_disposed || EnsureTeamSyncBridge() is not { } teamBridge)
        {
            return false;
        }

        var activated = await teamBridge.ActivateMachineAsync(machine, cancellationToken).ConfigureAwait(false);
        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        });
        return activated;
    }

    private AwRemoteProjectsBridge? EnsureRemoteProjectsBridge()
    {
        if (_disposed)
        {
            return null;
        }

        if (_remoteProjectsBridge is { } existing)
        {
            return existing;
        }

        var clientRuntime = _remoteHost?.ClientRuntime
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null);
        if (clientRuntime is null)
        {
            return null;
        }

        lock (_remoteBridgesGate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_remoteProjectsBridge is null)
            {
                var bridge = new AwRemoteProjectsBridge(
                    clientRuntime,
                    _projects,
                    ExplorerState,
                    _fileWatchBridge,
                    _platformServices.Dispatcher,
                    _agentCatalog,
                    ActivityService);
                bridge.Changed += (sender, args) => RunOnUi(() =>
                {
                    if (!_disposed)
                    {
                        SyncFromProjectService();
                        NotifyStateChanged();
                    }
                });
                _remoteProjectsBridge = bridge;
            }

            return _remoteProjectsBridge;
        }
    }

    private AwCloudAutoStartService? EnsureCloudAutoStartService()
    {
        if (_disposed)
        {
            return null;
        }

        if (_cloudAutoStartService is { } existing)
        {
            return existing;
        }

        var relay = _relayAccess
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RelayAccess>() : null);
        if (relay is null)
        {
            return null;
        }

        var clientRuntime = _remoteHost?.ClientRuntime
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null);
        var remoteProjects = EnsureRemoteProjectsBridge();

        lock (_remoteBridgesGate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_cloudAutoStartService is null)
            {
                var svc = new AwCloudAutoStartService(
                    _settings,
                    relay,
                    clientRuntime,
                    remoteProjects,
                    _projects,
                    _platformServices.Dispatcher);
                svc.Changed += (sender, args) => RunOnUi(() =>
                {
                    if (!_disposed)
                    {
                        SyncFromProjectService();
                        NotifyStateChanged();
                    }
                });
                _cloudAutoStartService = svc;
            }

            return _cloudAutoStartService;
        }
    }

    private AwTeamSyncBridge? EnsureTeamSyncBridge()
    {
        if (_disposed)
        {
            return null;
        }

        if (_teamSyncBridge is { } existing)
        {
            return existing;
        }

        var relay = _relayAccess
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RelayAccess>() : null);
        if (relay is null)
        {
            return null;
        }

        var clientRuntime = _remoteHost?.ClientRuntime
            ?? (AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<RemoteClientRuntime>() : null);
        var remoteProjects = EnsureRemoteProjectsBridge();

        lock (_remoteBridgesGate)
        {
            if (_disposed)
            {
                return null;
            }

            if (_teamSyncBridge is null)
            {
                var bridge = new AwTeamSyncBridge(
                    relay,
                    _settings,
                    SidebarState,
                    clientRuntime,
                    remoteProjects,
                    _platformServices.Dispatcher);
                bridge.Changed += (sender, args) => RunOnUi(NotifyStateChanged);
                _teamSyncBridge = bridge;
            }

            return _teamSyncBridge;
        }
    }

    /// <summary>
    /// Checks restored local agent sessions marked <see cref="ProjectItem.PendingTurn"/> on live desktop startup
    /// when <see cref="TerminalSettings.AutoResumeInterruptedTurns"/> is enabled, and resumes safe interrupted turns.
    /// </summary>
    public void CheckAutoResumeInterruptedTurnsIfLive()
    {
        if (_disposed
            || !IsLiveDesktopPlatform
            || !_settings.Current.Terminal.AutoResumeInterruptedTurns
            || !_settings.Current.Terminal.RestoreItemsOnStartup
            || !_settings.Current.Terminal.ResumeAgentsOnRestart)
        {
            return;
        }

        var candidates = new List<(Project Project, ProjectItem Item)>();
        foreach (var project in _projects.Projects)
        {
            if (!string.IsNullOrWhiteSpace(project.RemoteHost) || !string.IsNullOrWhiteSpace(project.SshHost))
            {
                continue;
            }

            foreach (var item in project.Items)
            {
                if (item.Kind == ProjectItemKind.Agent
                    && item.Surface != AgentSurface.Terminal
                    && item.PendingTurn
                    && string.IsNullOrWhiteSpace(item.ParentItemId)
                    && _projects.WasRestored(item.Id)
                    && (!string.IsNullOrWhiteSpace(item.AcpSessionId) || !string.IsNullOrWhiteSpace(item.Launch?.SessionId)))
                {
                    candidates.Add((project, item));
                }
            }
        }

        foreach (var (project, item) in candidates)
        {
            _ = Task.Run(() => AutoResumeInterruptedTurnAsync(project, item), CancellationToken.None);
        }
    }

    private async Task AutoResumeInterruptedTurnAsync(Project project, ProjectItem item)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var controller = FindAgentSession(item.Id);
            if (controller is null)
            {
                await _platformServices.Dispatcher.InvokeAsync(() =>
                {
                    if (!_disposed)
                    {
                        OpenProjectItem(project, item);
                    }
                }, CancellationToken.None).ConfigureAwait(false);
                controller = FindAgentSession(item.Id);
            }

            if (controller is null || _disposed)
            {
                return;
            }

            await controller.EnsureStartedAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            var hasDraftOrQueue = !string.IsNullOrWhiteSpace(controller.State.Composer.InputText)
                || controller.State.QueuedPrompts.HasQueuedPrompts;
            var lastAssistant = controller.State.Messages.LastOrDefault(static m => m.Kind == AwTimelineItemKind.Assistant);
            var hasInFlightStream = lastAssistant is { IsStreaming: true } || controller.State.IsBusy;
            if (hasDraftOrQueue || hasInFlightStream)
            {
                return;
            }

            RunOnUi(() =>
            {
                if (!_disposed)
                {
                    _projects.SetItemPendingTurn(item.Id, false);
                }
            });

            var resumePrompt = AppLangResources.Get(AppLangResourceKind.AgentGuiInterruptedTurnResumePrompt);
            if (!string.IsNullOrWhiteSpace(resumePrompt))
            {
                await controller.SendPromptAsync(resumePrompt, cancellationToken: CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
    }

    private sealed record IndexedQuickJumpFile(string FullPath, string RelativePath, string Name);

    private static string GitChangeLetter(GitChangeKind kind) => kind switch
    {
        GitChangeKind.Added => "A",
        GitChangeKind.Untracked => "U",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed => "R",
        GitChangeKind.Conflicted => "!",
        _ => "M",
    };

    private void OnBotBridgeChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        SyncBotAvatars();
        PruneDeletedBotDocks();
        _lastSidebarBotMode = SidebarState.IsBotMode;
        RefreshExplorerSchedules();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnExplorerStatePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed || !string.Equals(e.PropertyName, nameof(AwExplorerPanelState.ActiveTab), StringComparison.Ordinal))
        {
            return;
        }

        switch (ExplorerState.ActiveTab)
        {
            case AwExplorerTabKind.Sessions:
                _ = RefreshExplorerSessionsSafelyAsync();
                break;
            case AwExplorerTabKind.Collab:
                RefreshExplorerCollab();
                break;
            case AwExplorerTabKind.Schedules:
                RefreshExplorerSchedules();
                break;
        }
    }

    private async Task RefreshExplorerSessionsSafelyAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await RefreshExplorerSessionsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task RunGitRepositoryActionAsync(
        AwGitRepositoryGroup repo,
        string busyAction,
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken,
        Func<Task>? onException = null)
    {
        var acquired = false;
        await _platformServices.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed || repo.IsBusy)
            {
                return;
            }

            repo.IsBusy = true;
            repo.BusyAction = busyAction;
            repo.StatusMessage = null;
            repo.StatusIsError = false;
            acquired = true;
            NotifyStateChanged();
        }, cancellationToken).ConfigureAwait(false);

        if (!acquired)
        {
            return;
        }

        try
        {
            await action(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (onException is not null)
            {
                await onException().ConfigureAwait(false);
            }

            await _platformServices.Dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    return;
                }

                repo.StatusIsError = true;
                repo.StatusMessage = string.IsNullOrWhiteSpace(ex.Message)
                    ? string.Format(
                        CultureInfo.CurrentUICulture,
                        AppLangResources.Get(AppLangResourceKind.ExplorerGitFailed),
                        busyAction)
                    : ex.Message;
                NotifyStateChanged();
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (!_disposed)
            {
                await _platformServices.Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed)
                    {
                        return;
                    }

                    repo.IsBusy = false;
                    repo.BusyAction = null;
                    NotifyStateChanged();
                }, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static string FormatGitFailure(string? error, AppLangResourceKind actionKind)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            return error.Trim();
        }

        return string.Format(
            CultureInfo.CurrentUICulture,
            AppLangResources.Get(AppLangResourceKind.ExplorerGitFailed),
            AppLangResources.Get(actionKind));
    }

    private async Task RefreshGitRepositoryCoreAsync(
        AwGitRepositoryGroup repo,
        string? statusMessage,
        bool statusIsError,
        CancellationToken cancellationToken)
    {
        var status = await _git.GetStatusAsync(repo.RootPath, cancellationToken).ConfigureAwait(false);
        var commitCount = Math.Max(10, repo.RecentCommits.Count);
        var commits = await _git.GetLogAsync(repo.RootPath, count: commitCount, cancellationToken).ConfigureAwait(false);
        var stashCount = await _git.GetStashCountAsync(repo.RootPath, cancellationToken).ConfigureAwait(false);
        var conflictedPaths = status?.Changes
            .Where(static c => c.Kind == GitChangeKind.Conflicted)
            .Select(static c => c.Path)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var opState = await _git.GetOperationStateAsync(repo.RootPath, conflictedPaths, cancellationToken).ConfigureAwait(false);

        var statusByFullPath = new Dictionary<string, string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        var staged = new List<GitChange>();
        var unstaged = new List<GitChange>();
        if (status is not null)
        {
            foreach (var change in status.Changes)
            {
                if (change.IsStaged)
                {
                    staged.Add(change);
                }
                else
                {
                    unstaged.Add(change);
                }

                statusByFullPath[Path.GetFullPath(change.FullPath)] = GitChangeLetter(change.Kind);
            }
        }

        await _platformServices.Dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            repo.Branch = status?.Branch ?? "HEAD";
            repo.Ahead = status?.Ahead ?? 0;
            repo.Behind = status?.Behind ?? 0;
            repo.StashCount = stashCount;
            repo.OperationState = opState.Kind == GitOperationKind.None ? null : opState.Kind.ToString();
            repo.OperationDetail = opState.TargetRef;
            repo.CanLoadMoreCommits = commits.Count >= commitCount;
            repo.StatusIsError = statusIsError;
            repo.StatusMessage = statusMessage;

            repo.StagedChanges.Clear();
            foreach (var item in staged)
            {
                repo.StagedChanges.Add(item);
            }

            repo.UnstagedChanges.Clear();
            foreach (var item in unstaged)
            {
                repo.UnstagedChanges.Add(item);
            }

            repo.RecentCommits.Clear();
            foreach (var commit in commits)
            {
                repo.RecentCommits.Add(commit);
            }

            if (ExplorerState.GitRepositories.Count > 0
                && ReferenceEquals(ExplorerState.GitRepositories[0], repo))
            {
                ExplorerState.WorkspaceBranchBanner = repo.Branch;
            }

            UpdateFileTreeGitStatus(ExplorerState.RootFiles, Path.GetFullPath(repo.RootPath), statusByFullPath);
            NotifyStateChanged();
        }, cancellationToken).ConfigureAwait(false);
    }

    private static void UpdateFileTreeGitStatus(
        IEnumerable<AwFileTreeNode> nodes,
        string repoRootFullPath,
        Dictionary<string, string> statusByFullPath)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var rootPrefix = repoRootFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var node in nodes)
        {
            var nodeFull = Path.GetFullPath(node.FullPath);
            if (nodeFull.StartsWith(rootPrefix, comparison) || string.Equals(nodeFull, repoRootFullPath, comparison))
            {
                node.GitStatusLetter = statusByFullPath.TryGetValue(nodeFull, out var letter) ? letter : null;
            }

            if (node.Children.Count > 0)
            {
                UpdateFileTreeGitStatus(node.Children, repoRootFullPath, statusByFullPath);
            }
        }
    }

    private static bool ExpandTreeToFile(IEnumerable<AwFileTreeNode> nodes, string fullPath)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var node in nodes)
        {
            if (string.Equals(Path.GetFullPath(node.FullPath), fullPath, comparison))
            {
                return true;
            }

            if (node.IsDirectory && node.Children.Count > 0 && ExpandTreeToFile(node.Children, fullPath))
            {
                node.IsExpanded = true;
                return true;
            }
        }

        return false;
    }

    private static string FormatSessionWhen(DateTimeOffset updatedAt)
    {
        var delta = DateTimeOffset.UtcNow - updatedAt;
        if (delta < TimeSpan.FromMinutes(1))
        {
            return "now";
        }

        if (delta < TimeSpan.FromHours(1))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)delta.TotalMinutes}m");
        }

        if (delta < TimeSpan.FromDays(1))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)delta.TotalHours}h");
        }

        if (delta < TimeSpan.FromDays(7))
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)delta.TotalDays}d");
        }

        return updatedAt.ToLocalTime().ToString("MM-dd", CultureInfo.InvariantCulture);
    }

    private static string? FirstNonEmptyLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var line in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                return trimmed.Length > 80 ? trimmed[..80] + "…" : trimmed;
            }
        }

        return null;
    }

    private static readonly ConcurrentDictionary<string, (bool Exists, long TickMs)> AgentPathExistsCache =
        new(StringComparer.Ordinal);

    private static bool CheckAgentPathExists(string? rawPath, string workingDir)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        try
        {
            var trimmed = rawPath.Trim();
            var full = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : (!string.IsNullOrWhiteSpace(workingDir)
                    ? Path.GetFullPath(Path.Combine(workingDir, trimmed))
                    : Path.GetFullPath(trimmed));

            var now = Environment.TickCount64;
            if (AgentPathExistsCache.TryGetValue(full, out var cached) && (now - cached.TickMs) < 5_000)
            {
                return cached.Exists;
            }

            var exists = File.Exists(full) || Directory.Exists(full);
            if (AgentPathExistsCache.Count > 512)
            {
                AgentPathExistsCache.Clear();
            }

            AgentPathExistsCache[full] = (exists, now);
            return exists;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void HandleAgentLinkClicked(string? target, string workingDir)
    {
        if (_disposed || string.IsNullOrWhiteSpace(target))
        {
            return;
        }

        var trimmed = target.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                _ = _platformServices.Launcher.LaunchUriAsync(uri);
                return;
            }

            if (uri.IsFile && File.Exists(uri.LocalPath))
            {
                OpenFileTab(uri.LocalPath);
                return;
            }
        }

        try
        {
            var resolved = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : (!string.IsNullOrWhiteSpace(workingDir)
                    ? Path.GetFullPath(Path.Combine(workingDir, trimmed))
                    : Path.GetFullPath(trimmed));
            if (File.Exists(resolved))
            {
                OpenFileTab(resolved);
            }
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
    }

    private async Task PickAgentAttachmentsAsync(AwAgentGuiTabState state)
    {
        if (_disposed || !_platformServices.StoragePicker.IsSupported)
        {
            return;
        }

        try
        {
            var files = await _platformServices.StoragePicker.OpenFilesAsync(
                new AwAUI.Platform.FilePickerOptions
                {
                    Title = AppLangResources.Get(AppLangResourceKind.OpenFileMenu),
                    AllowMultiple = true,
                }).ConfigureAwait(false);

            if (_disposed || files.Count == 0)
            {
                return;
            }

            RunOnUi(() =>
            {
                foreach (var file in files)
                {
                    var fullPath = file.Path;
                    if (string.IsNullOrWhiteSpace(fullPath))
                    {
                        continue;
                    }

                    var label = Path.GetFileName(fullPath);
                    if (string.IsNullOrWhiteSpace(label))
                    {
                        label = fullPath;
                    }

                    state.Composer.AddAttachment(new AwAttachmentChip(
                        Id: "att-" + Guid.NewGuid().ToString("N")[..8],
                        Label: label,
                        FullPath: fullPath,
                        IsImage: IsImageAttachmentPath(fullPath)));
                }
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
        }
    }

    private static bool IsImageAttachmentPath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveAgentFilePath(string rawPath, string workingDir)
    {
        var trimmed = rawPath.Trim();
        if (Path.IsPathRooted(trimmed) || string.IsNullOrWhiteSpace(workingDir))
        {
            return trimmed;
        }

        try
        {
            return Path.GetFullPath(Path.Combine(workingDir, trimmed));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return trimmed;
        }
    }

    private void OpenImpactedFileDiff(AwImpactedFileItem impacted, string workingDir)
    {
        if (_disposed || string.IsNullOrWhiteSpace(impacted.Path))
        {
            return;
        }

        var fullPath = ResolveAgentFilePath(impacted.Path, workingDir);
        if (impacted.HasDiffContent)
        {
            OpenDiffTab(fullPath, impacted.DiffOriginal ?? string.Empty, impacted.DiffModified ?? string.Empty);
        }
        else
        {
            OpenFileTab(fullPath);
        }
    }

    /// <summary>
    /// Launches a real Terminal tab resuming the active Agent CLI session (honoring <see cref="AgentCapabilities.Resume"/>,
    /// selected model, and provider environment) instead of opening a blank shell.
    /// </summary>
    public DockPane? ContinueAgentInTerminal(
        Project project,
        ProjectItem sourceItem,
        AwAcpSessionController controller,
        AwAgentGuiTabState state,
        string workingDir)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var def = _agentCatalog.Find(state.AgentId);
        if (def is null)
        {
            return OpenTerminalTab(workingDir, sourceItem.WorkspaceId);
        }

        var profile = _settings.Current.Agents.ProfileOf(def.Id);
        var installedPath = _agentScanner?.Find(def.Id)?.Path;
        var sessionId = !string.IsNullOrWhiteSpace(controller.SessionId)
            ? controller.SessionId
            : sourceItem.AcpSessionId;
        var hasById = def.Capabilities.Resume?.ById is { Count: > 0 } && !string.IsNullOrWhiteSpace(sessionId);
        var hasContinueLatest = def.Capabilities.Resume?.ContinueLatest is { Count: > 0 };
        var launch = new AgentLaunchOptions
        {
            Surface = AgentSurface.Terminal,
            Model = string.IsNullOrWhiteSpace(state.Composer.SelectedModelId) ? null : state.Composer.SelectedModelId,
            Resume = !hasById && hasContinueLatest,
            SessionId = hasById ? sessionId : null,
        };

        var compiler = (AwAppHost.IsInitialized ? AwAppHost.TryGet<IAgentCommandCompiler>() : null)
            ?? new AgentCommandCompiler(
                (AwAppHost.IsInitialized ? AwAppHost.TryGet<IShellCommandBuilder>() : null)
                ?? FallbackShellCommandBuilder.Instance);
        var request = new AgentCompileRequest(
            Definition: def,
            Profile: profile,
            Launch: launch,
            GlobalPermission: _settings.Current.Agents.DefaultPermission,
            InstalledPath: installedPath);
        var compiled = compiler.Compile(request);
        var commandLine = compiler.Preview(request);
        if (string.IsNullOrWhiteSpace(compiled.Executable) || string.IsNullOrWhiteSpace(commandLine))
        {
            return OpenTerminalTab(workingDir, sourceItem.WorkspaceId);
        }

        var runEnv = compiled.Environment.Count > 0
            ? new Dictionary<string, string>(compiled.Environment, StringComparer.Ordinal)
            : null;
        var termItem = new ProjectItem
        {
            Id = "term-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Terminal,
            Title = $"{def.Name} CLI",
            AgentId = def.Id,
            WorkingDirectory = workingDir,
            WorkspaceId = sourceItem.WorkspaceId,
            RunCommand = commandLine,
            RunEnvironment = runEnv,
        };

        return OpenProjectItem(project, termItem);
    }

    /// <summary>
    /// Creates a new Agent tab forked from <paramref name="sourceState"/> (all messages or up to <paramref name="upToMessage"/>).
    /// </summary>
    public DockPane? ForkAgentSession(
        Project project,
        ProjectItem sourceItem,
        AwAgentGuiTabState sourceState,
        AwTimelineMessageItem? upToMessage = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var workingDir = !string.IsNullOrWhiteSpace(sourceState.WorkingDirectory)
            ? sourceState.WorkingDirectory
            : ResolveWorkingDirectory(project, sourceItem.WorkspaceId, sourceItem.WorkingDirectory);
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var baseTitle = !string.IsNullOrWhiteSpace(sourceItem.CustomTitle)
            ? sourceItem.CustomTitle
            : (!string.IsNullOrWhiteSpace(sourceItem.Title) ? sourceItem.Title : sourceState.AgentName);
        var forkedTitle = isZh ? $"{baseTitle} (分叉)" : $"{baseTitle} (Fork)";

        var forkedItem = new ProjectItem
        {
            Id = "agent-" + Guid.NewGuid().ToString("N")[..8],
            Kind = ProjectItemKind.Agent,
            AgentId = sourceState.AgentId,
            Title = forkedTitle,
            WorkingDirectory = workingDir,
            WorkspaceId = sourceItem.WorkspaceId,
            ParentItemId = sourceItem.Id,
            Launch = new AgentLaunchOptions
            {
                Surface = AgentSurface.Gui,
                Model = string.IsNullOrWhiteSpace(sourceState.Composer.SelectedModelId) ? null : sourceState.Composer.SelectedModelId,
                BackendRef = string.IsNullOrWhiteSpace(sourceState.Composer.EnginePicker.SelectedBackendRef) ? null : sourceState.Composer.EnginePicker.SelectedBackendRef,
            },
        };

        var pane = OpenProjectItem(project, forkedItem);
        if (_agentSessions.TryGetValue(forkedItem.Id, out var newController))
        {
            var cloned = CloneTimelineMessages(sourceState.Messages, upToMessage);
            var handoff = _agentSessions.TryGetValue(sourceItem.Id, out var sourceController)
                ? sourceController.BuildHandoffContext(cloned.Count)
                : null;
            if (!string.IsNullOrWhiteSpace(handoff))
            {
                newController.PendingHandoffContext = handoff;
            }

            RunOnUi(() =>
            {
                newController.State.BeginMessageBatch();
                try
                {
                    newController.State.Messages.Clear();
                    foreach (var m in cloned)
                    {
                        newController.State.Messages.Add(m);
                    }

                    newController.State.ForkBannerText = AppLangResources.Get(AppLangResourceKind.AgentGuiForkPendingBanner);
                }
                finally
                {
                    newController.State.EndMessageBatch();
                }
            });
        }

        return pane;
    }

    private void RetryAgentTurn(
        AwAcpSessionController controller,
        AwAgentGuiTabState state,
        AwTimelineMessageItem targetMessage)
    {
        if (_disposed || controller.IsBusy || targetMessage is null)
        {
            return;
        }

        string? promptText = null;
        var idx = state.Messages.IndexOf(targetMessage);
        if (targetMessage.Kind == AwTimelineItemKind.User)
        {
            promptText = targetMessage.VisibleUserText;
        }
        else if (idx > 0)
        {
            for (var i = idx - 1; i >= 0; i--)
            {
                if (state.Messages[i].Kind == AwTimelineItemKind.User
                    && !string.IsNullOrWhiteSpace(state.Messages[i].VisibleUserText))
                {
                    promptText = state.Messages[i].VisibleUserText;
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(promptText))
        {
            return;
        }

        _ = SendAgentPromptCoreAsync(controller, BuildComposerPayloadForText(state, promptText), CancellationToken.None);
    }

    private static List<AwTimelineMessageItem> CloneTimelineMessages(
        IList<AwTimelineMessageItem> source,
        AwTimelineMessageItem? upToMessage)
    {
        var result = new List<AwTimelineMessageItem>(source.Count);
        for (var i = 0; i < source.Count; i++)
        {
            var msg = source[i];
            var copy = new AwTimelineMessageItem
            {
                Id = "fork-" + Guid.NewGuid().ToString("N")[..8],
                Kind = msg.Kind,
                AgentId = msg.AgentId,
                AuthorName = msg.AuthorName,
                Text = msg.Text,
                MarkdownText = msg.MarkdownText,
                ThinkingText = msg.ThinkingText,
                TimestampText = msg.TimestampText,
                IsStreaming = false,
            };
            foreach (var att in msg.Attachments)
            {
                copy.Attachments.Add(att with { CanRemove = false });
            }

            foreach (var tool in msg.ToolCalls)
            {
                copy.ToolCalls.Add(new AwToolCallStep
                {
                    Id = tool.Id,
                    Title = tool.Title,
                    Target = tool.Target,
                    Status = tool.Status,
                    CommandPreview = tool.CommandPreview,
                    TerminalOutput = tool.TerminalOutput,
                    StderrOutput = tool.StderrOutput,
                    DiffFilePath = tool.DiffFilePath,
                    DiffOriginal = tool.DiffOriginal,
                    DiffModified = tool.DiffModified,
                });
            }

            result.Add(copy);
            if (upToMessage is not null && ReferenceEquals(msg, upToMessage))
            {
                break;
            }
        }

        return result;
    }

    private static string BuildConversationMarkdown(AwAgentGuiTabState state)
    {
        var sb = new StringBuilder();
        var title = string.IsNullOrWhiteSpace(state.AgentName) ? "Conversation" : state.AgentName;
        sb.Append("# ").AppendLine(title);
        if (!string.IsNullOrWhiteSpace(state.WorkingDirectory))
        {
            sb.Append("> `").Append(state.WorkingDirectory).AppendLine("`");
        }

        sb.AppendLine();

        foreach (var msg in state.Messages)
        {
            var speaker = msg.Kind switch
            {
                AwTimelineItemKind.User => string.IsNullOrWhiteSpace(msg.AuthorName) ? "You" : msg.AuthorName,
                AwTimelineItemKind.Assistant => string.IsNullOrWhiteSpace(msg.AuthorName) ? title : msg.AuthorName,
                AwTimelineItemKind.Error => "Error",
                AwTimelineItemKind.System => "System",
                AwTimelineItemKind.Interrupted => "Interrupted",
                AwTimelineItemKind.Approval => "Approval",
                _ => msg.AuthorName,
            };

            sb.Append("## ").Append(speaker);
            if (!string.IsNullOrWhiteSpace(msg.TimestampText))
            {
                sb.Append(" (").Append(msg.TimestampText).Append(')');
            }

            sb.AppendLine();
            sb.AppendLine();

            if (!string.IsNullOrWhiteSpace(msg.ThinkingText))
            {
                sb.AppendLine("<details><summary>Thinking</summary>");
                sb.AppendLine();
                sb.AppendLine(msg.ThinkingText.TrimEnd());
                sb.AppendLine();
                sb.AppendLine("</details>");
                sb.AppendLine();
            }

            var body = !string.IsNullOrWhiteSpace(msg.Text)
                ? msg.VisibleUserText
                : msg.MarkdownText;
            if (!string.IsNullOrWhiteSpace(body))
            {
                sb.AppendLine(body.TrimEnd());
                sb.AppendLine();
            }

            if (msg.ToolCalls.Count > 0)
            {
                foreach (var tool in msg.ToolCalls)
                {
                    sb.Append("- **").Append(tool.Title).Append("**");
                    if (!string.IsNullOrWhiteSpace(tool.Target))
                    {
                        sb.Append(" `").Append(tool.Target).Append('`');
                    }

                    if (!string.IsNullOrWhiteSpace(tool.Status))
                    {
                        sb.Append(" (").Append(tool.Status).Append(')');
                    }

                    sb.AppendLine();
                }

                sb.AppendLine();
            }
        }

        return sb.ToString().TrimEnd() + "\n";
    }

    private void CopyAgentConversation(AwAgentGuiTabState state)
    {
        if (_disposed)
        {
            return;
        }

        var markdown = BuildConversationMarkdown(state);
        _ = _platformServices.Clipboard.SetTextAsync(markdown);
        var notice = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? "已复制完整对话 (Markdown)"
            : "Copied full conversation (Markdown)";
        state.StatusText = notice;
        _ = ClearTemporaryStatusTextAsync(state, notice);
    }

    private async Task ExportAgentConversationAsync(AwAgentGuiTabState state)
    {
        if (_disposed)
        {
            return;
        }

        var markdown = BuildConversationMarkdown(state);
        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var slug = string.IsNullOrWhiteSpace(state.AgentId) ? "conversation" : state.AgentId.Trim();
        _ = slug;
        string? savedPath = null;
        if (_platformServices.StoragePicker.IsSupported)
        {
            try
            {
                var saveFile = await _platformServices.StoragePicker.SaveFileAsync(
                    new AwAUI.Platform.FilePickerOptions
                    {
                        Title = isZh ? "导出对话为 Markdown" : "Export conversation as Markdown",
                        FileTypes = { new AwAUI.Platform.FilePickerFileType("Markdown") { Patterns = { "*.md" } } },
                    }).ConfigureAwait(false);
                savedPath = saveFile?.Path;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
                savedPath = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            try
            {
                await File.WriteAllTextAsync(savedPath, markdown, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(false);
                var savedNotice = isZh
                    ? $"已导出到 {Path.GetFileName(savedPath)}"
                    : $"Exported to {Path.GetFileName(savedPath)}";
                RunOnUi(() =>
                {
                    state.StatusText = savedNotice;
                    _ = ClearTemporaryStatusTextAsync(state, savedNotice);
                });
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        _ = _platformServices.Clipboard.SetTextAsync(markdown);
        var notice = isZh
            ? "已导出为 Markdown 并复制到剪贴板"
            : "Exported conversation as Markdown to clipboard";
        RunOnUi(() =>
        {
            state.StatusText = notice;
            _ = ClearTemporaryStatusTextAsync(state, notice);
        });
    }

    private async Task ClearTemporaryStatusTextAsync(AwAgentGuiTabState state, string expectedStatus)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5)).ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            RunOnUi(() =>
            {
                if (!_disposed && string.Equals(state.StatusText, expectedStatus, StringComparison.Ordinal))
                {
                    state.StatusText = string.Empty;
                }
            });
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static AwComposerSendPayload BuildComposerPayloadForText(AwAgentGuiTabState state, string text) => new(
        Text: text,
        Attachments: [],
        ModeId: state.Composer.SelectedModeId,
        CustomAgentId: state.Composer.SelectedCustomAgentId,
        ModelId: state.Composer.SelectedModelId,
        PermissionId: state.Composer.SelectedPermissionId,
        EffortIndex: state.Composer.SelectedEffortIndex,
        FastMode: state.Composer.FastMode,
        ThinkingEnabled: state.Composer.ThinkingEnabled);

    private void FocusTabOrItem(string? ownerId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(ownerId))
        {
            return;
        }

        if (ActiveProjectDock?.ActivateTab(ownerId) == true)
        {
            NotifyStateChanged();
            return;
        }

        var project = _projects.Current;
        if (project is null)
        {
            return;
        }

        var match = project.Items.FirstOrDefault(i =>
            string.Equals(i.Id, ownerId, StringComparison.Ordinal)
            || string.Equals(i.DisplayTitle, ownerId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(i.AgentId, ownerId, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            OpenProjectItem(project, match);
        }
    }

    private void OpenOrConfigureCustomAgent(string? agentName, string workingDirectory)
    {
        if (_disposed)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(agentName))
        {
            var enabledLocations = _settings.Current.Agents.Customizations.AgentFileLocations
                .Where(static l => l.Enabled)
                .Select(static l => l.Path)
                .ToList();
            if (enabledLocations.Count == 0)
            {
                enabledLocations = [.. AgentCustomizationSettings.DefaultAgentFileLocations];
            }

            var discovered = _customizations.Discover(CustomizationKind.AgentFile, enabledLocations, workingDirectory);
            var matched = discovered.FirstOrDefault(d =>
                string.Equals(d.Name, agentName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(d.DisplayName, agentName, StringComparison.OrdinalIgnoreCase));
            if (matched is not null && !string.IsNullOrWhiteSpace(matched.SourcePath) && File.Exists(matched.SourcePath))
            {
                OpenFileTab(matched.SourcePath);
                return;
            }
        }

        OpenSettings("skills-locations");
    }

    private void OnRemoteHostChanged(object? sender, EventArgs e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        SyncFromProjectService();
        SyncAccountState();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void OnDevicePairingChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        NotifyStateChanged();
    }

    private void OnPluginHostSurfaceChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncExplorerPluginPanels();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        });
    }

    private void OnPluginPanelOpenRequested(object? sender, string panelId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(panelId))
        {
            return;
        }

        RunOnUi(() =>
        {
            if (!LayoutState.ShowSecondarySidebar)
            {
                LayoutState.ToggleSecondarySidebar();
            }

            ExplorerState.SelectPluginPanel(panelId);
            NotifyStateChanged();
        });
    }

    private void OnAccountStoreChanged(object? sender, EventArgs e)
    {
        if (_disposed || _signingOut)
        {
            return;
        }

        _signedOutOverride = false;
        SyncAccountState();
        NotifyStateChanged();
    }

    private void OnRelayAccessChanged()
    {
        if (_disposed)
        {
            return;
        }

        if (_relayAccess?.Account is not null)
        {
            _signedOutOverride = false;
        }

        RunOnUi(() =>
        {
            SyncAccountState();
            NotifyStateChanged();
        });
    }

    private void OnTunnelServiceChanged(object? sender, string tunnelId)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            SyncTunnelsForCurrentProject();
            NotifyStateChanged();
        });
    }

    private void OnSshHostCatalogChanged(object? sender, EventArgs e)
    {
        if (_disposed || _syncingSidebar)
        {
            return;
        }

        SyncFromProjectService();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private void SyncRunConfigsForCurrentProject()
    {
        if (_disposed || _syncingRunConfigs)
        {
            return;
        }

        _syncingRunConfigs = true;
        try
        {
            var project = _projects.Current;
            var runConfigs = ExplorerState.RunConfigs;

            if (project is null)
            {
                runConfigs.CanManage = false;
                runConfigs.Configurations.Clear();
                runConfigs.Workspaces.Clear();
                runConfigs.TargetWorkspacePath = string.Empty;
                runConfigs.SelectedWorkspaceId = null;
                return;
            }

            runConfigs.CanManage = ProjectLocation.IsOnThisComputer(project);

            var previousWorkspaceId = runConfigs.SelectedWorkspaceId;
            runConfigs.Workspaces.Clear();
            runConfigs.Workspaces.Add(new AwRunConfigWorkspaceScope(string.Empty, "Default", project.Path, IsWorktree: false));
            foreach (var ws in project.Workspaces)
            {
                if (!ws.IsOnOtherDevice() && !string.IsNullOrWhiteSpace(ws.Path))
                {
                    runConfigs.Workspaces.Add(new AwRunConfigWorkspaceScope(ws.Id, ws.DisplayName, ws.Path, IsWorktree: true));
                }
            }

            var matchedWorkspace = previousWorkspaceId is not null
                ? runConfigs.Workspaces.FirstOrDefault(w => string.Equals(w.Id, previousWorkspaceId, StringComparison.Ordinal))
                : null;
            if (matchedWorkspace is not null)
            {
                runConfigs.SelectedWorkspaceId = matchedWorkspace.Id;
                runConfigs.TargetWorkspacePath = matchedWorkspace.Path;
            }
            else
            {
                runConfigs.SelectedWorkspaceId = string.Empty;
                runConfigs.TargetWorkspacePath = project.Path;
            }

            var teamConfig = AwAppHost.IsInitialized ? AwAppHost.TryGetExisting<ITeamConfigService>() : null;
            var effectiveConfigs = teamConfig is not null
                ? teamConfig.ResolveEffectiveRunConfigurations(project, runConfigs.TargetWorkspacePath)
                : project.RunConfigurations;

            runConfigs.Configurations.Clear();
            foreach (var config in effectiveConfigs)
            {
                runConfigs.Configurations.Add(config.Clone());
            }
        }
        finally
        {
            _syncingRunConfigs = false;
        }
    }

    private string? ResolveRunConfigWorkspaceId()
    {
        var selected = ExplorerState.RunConfigs.SelectedWorkspaceId;
        return string.IsNullOrWhiteSpace(selected) ? null : selected;
    }

    private void OnRunConfigStartRequested(ProjectRunConfiguration config, string effectiveCwd)
    {
        if (_disposed)
        {
            return;
        }

        if (config.SecretEnvKeys is { Count: > 0 } && EffectiveSecretStore is { IsAvailable: true })
        {
            _ = OpenRunConfigurationTabAsync(config, effectiveCwd, ResolveRunConfigWorkspaceId());
            return;
        }

        OpenRunConfigurationTab(config, effectiveCwd, ResolveRunConfigWorkspaceId());
    }

    private void OnRunConfigStopRequested(ProjectRunConfiguration config)
    {
        if (_disposed)
        {
            return;
        }

        if (_runConfigTabs.TryRemove(config.Id, out var tracked))
        {
            if (_projectDocks.TryGetValue(tracked.ProjectId, out var dock))
            {
                _ = dock.CloseTabAsync(tracked.ItemId, force: true);
            }

            _projects.RemoveItem(tracked.ItemId);
            SyncFromProjectService();
            RefreshQuickJumpSources();
        }

        NotifyStateChanged();
    }

    private void OnRunConfigSaved(ProjectRunConfiguration config)
    {
        if (_disposed || _syncingRunConfigs)
        {
            return;
        }

        var project = _projects.Current;
        if (project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return;
        }

        _syncingRunConfigs = true;
        try
        {
            var copy = config.Clone();
            var existing = project.RunConfigurations.FirstOrDefault(c => string.Equals(c.Id, copy.Id, StringComparison.Ordinal));
            var previousSecretKeys = existing?.SecretEnvKeys is { Count: > 0 }
                ? new HashSet<string>(
                    existing.SecretEnvKeys.Where(static k => !string.IsNullOrWhiteSpace(k)).Select(static k => k.Trim()),
                    StringComparer.Ordinal)
                : null;

            if (existing is not null)
            {
                _projects.UpdateRunConfiguration(project, copy);
            }
            else
            {
                _projects.AddRunConfiguration(project, copy);
            }

            var secretStore = EffectiveSecretStore;
            if (secretStore is { IsAvailable: true })
            {
                var currentSecretKeys = new HashSet<string>(
                    (copy.SecretEnvKeys ?? []).Where(static k => !string.IsNullOrWhiteSpace(k)).Select(static k => k.Trim()),
                    StringComparer.Ordinal);

                if (previousSecretKeys is not null)
                {
                    foreach (var removedKey in previousSecretKeys)
                    {
                        if (!currentSecretKeys.Contains(removedKey))
                        {
                            var secretName = RunConfigSecrets.SecretName(project.Id, copy.Id, removedKey);
                            _ = DeleteSecretSafelyAsync(RunConfigSecrets.SecretServiceName, secretName);
                        }
                    }
                }

                foreach (var row in ExplorerState.RunConfigs.EditEnvRows)
                {
                    if (row.IsSecret && !string.IsNullOrWhiteSpace(row.Key) && !string.IsNullOrEmpty(row.Value))
                    {
                        var secretName = RunConfigSecrets.SecretName(project.Id, copy.Id, row.Key.Trim());
                        _ = SaveSecretSafelyAsync(RunConfigSecrets.SecretServiceName, secretName, row.Value);
                    }
                }
            }
        }
        finally
        {
            _syncingRunConfigs = false;
        }

        _ = _projects.FlushAsync();
        NotifyStateChanged();
    }

    private void OnRunConfigDeleted(ProjectRunConfiguration config)
    {
        if (_disposed || _syncingRunConfigs)
        {
            return;
        }

        OnRunConfigStopRequested(config);

        var project = _projects.Current;
        if (project is null || !ProjectLocation.IsOnThisComputer(project) || config.IsTeamSourced)
        {
            return;
        }

        _syncingRunConfigs = true;
        try
        {
            var existing = project.RunConfigurations.FirstOrDefault(c => string.Equals(c.Id, config.Id, StringComparison.Ordinal));
            _projects.RemoveRunConfiguration(project, config.Id);

            var secretStore = EffectiveSecretStore;
            if (secretStore is { IsAvailable: true })
            {
                var secretKeys = new HashSet<string>(StringComparer.Ordinal);
                if (config.SecretEnvKeys is { Count: > 0 })
                {
                    foreach (var key in config.SecretEnvKeys)
                    {
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            secretKeys.Add(key.Trim());
                        }
                    }
                }

                if (existing?.SecretEnvKeys is { Count: > 0 })
                {
                    foreach (var key in existing.SecretEnvKeys)
                    {
                        if (!string.IsNullOrWhiteSpace(key))
                        {
                            secretKeys.Add(key.Trim());
                        }
                    }
                }

                foreach (var secretKey in secretKeys)
                {
                    var secretName = RunConfigSecrets.SecretName(project.Id, config.Id, secretKey);
                    _ = DeleteSecretSafelyAsync(RunConfigSecrets.SecretServiceName, secretName);
                }
            }
        }
        finally
        {
            _syncingRunConfigs = false;
        }

        _ = _projects.FlushAsync();
        NotifyStateChanged();
    }

    private void SyncTunnelsForCurrentProject()
    {
        if (_disposed)
        {
            return;
        }

        var project = _projects.Current;
        if (project is null)
        {
            ExplorerState.Tunnels.Clear();
            ExplorerState.ShowTunnelsTab = false;
            ExplorerState.IsRemoteWorkspace = false;
            ExplorerState.RemoteHostLabel = null;
            return;
        }

        ExplorerState.IsRemoteWorkspace = !string.IsNullOrWhiteSpace(project.SshHost)
            || !string.IsNullOrWhiteSpace(project.RemoteHost);
        ExplorerState.RemoteHostLabel = !string.IsNullOrWhiteSpace(project.SshHost)
            ? $"SSH · {project.SshHost}"
            : !string.IsNullOrWhiteSpace(project.RemoteHost)
                ? $"Remote · {project.RemoteHost}"
                : null;
        ExplorerState.ShowTunnelsTab = !string.IsNullOrWhiteSpace(project.SshHost) || project.Tunnels.Count > 0;

        var existingById = ExplorerState.Tunnels.ToDictionary(static r => r.Spec.Id, StringComparer.Ordinal);
        ExplorerState.Tunnels.Clear();
        foreach (var spec in project.Tunnels)
        {
            bool isRunning;
            string statusText;
            if (_tunnelService is not null && !string.IsNullOrWhiteSpace(project.SshHost))
            {
                var status = _tunnelService.RunOf(spec.Id).Status;
                isRunning = status.IsActive;
                statusText = FormatTunnelStatus(status);
            }
            else if (existingById.TryGetValue(spec.Id, out var prev))
            {
                isRunning = prev.IsRunning;
                statusText = prev.StatusText;
            }
            else
            {
                isRunning = false;
                statusText = "Stopped";
            }

            ExplorerState.Tunnels.Add(new AwTunnelRow(spec, isRunning, statusText));
        }
    }

    private static string FormatTunnelStatus(TunnelStatus status) => status.State switch
    {
        TunnelState.Running => "Connected",
        TunnelState.Connecting => "Connecting",
        TunnelState.Reconnecting => "Reconnecting",
        TunnelState.Waiting => "Waiting",
        TunnelState.Failed => status.Failure == TunnelFailure.None ? "Failed" : status.Failure.ToString(),
        _ => "Stopped",
    };

    private void SyncExplorerPluginPanels()
    {
        if (_disposed || _pluginHost is null)
        {
            return;
        }

        var visiblePanels = _pluginHost.Panels.GetVisiblePanels(CurrentProject is not null);
        var activePanelIds = new HashSet<string>(visiblePanels.Select(static p => p.Id), StringComparer.Ordinal);

        // Retire any cached Explorer plugin hosts/surfaces whose contributing plugin was disabled or unloaded.
        foreach (var cachedId in _explorerPluginPanels.Keys.ToList())
        {
            if (!activePanelIds.Contains(cachedId))
            {
                _explorerPluginPanels.TryRemove(cachedId, out _);
                if (_pluginSurfaces.TryRemove("explorer-panel:" + cachedId, out var staleSurface))
                {
                    _ = staleSurface.DisposeAsync().AsTask();
                }
            }
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            var same = ExplorerState.PluginPanels.Count == visiblePanels.Count;
            if (same)
            {
                for (var i = 0; i < visiblePanels.Count; i++)
                {
                    var current = ExplorerState.PluginPanels[i];
                    var next = visiblePanels[i];
                    if (!string.Equals(current.Id, next.Id, StringComparison.Ordinal)
                        || !string.Equals(current.Title, next.DisplayTitle, StringComparison.Ordinal)
                        || !string.Equals(current.IconName, next.NormalizedIcon, StringComparison.Ordinal))
                    {
                        same = false;
                        break;
                    }
                }
            }

            if (same)
            {
                return;
            }

            ExplorerState.PluginPanels.Clear();
            foreach (var panel in visiblePanels)
            {
                ExplorerState.PluginPanels.Add(new AwPluginPanelTabDescriptor(
                    Id: panel.Id,
                    Title: panel.DisplayTitle,
                    IconName: panel.NormalizedIcon,
                    PluginId: panel.PluginId));
            }

            if (ExplorerState.ActiveTab == AwExplorerTabKind.Plugin
                && (string.IsNullOrWhiteSpace(ExplorerState.ActivePluginPanelId)
                    || !activePanelIds.Contains(ExplorerState.ActivePluginPanelId)))
            {
                ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Files);
            }
        });
    }

    public void SyncAccountState()
    {
        if (_disposed)
        {
            return;
        }

        if (_relayAccess?.Account is { } relayAccount)
        {
            IsAccountSignedIn = true;
            AccountDisplayName = !string.IsNullOrWhiteSpace(relayAccount.Name)
                ? relayAccount.Name
                : (!string.IsNullOrWhiteSpace(relayAccount.Email) ? relayAccount.Email : "Octopus");
            AccountEmail = relayAccount.Email ?? string.Empty;
            AccountAvatarUrl = relayAccount.AvatarUrl;
        }
        else if (!_signedOutOverride && ResolvePrimaryStoredAccount() is { } stored)
        {
            IsAccountSignedIn = true;
            AccountDisplayName = !string.IsNullOrWhiteSpace(stored.Label)
                ? stored.Label
                : (!string.IsNullOrWhiteSpace(stored.Identity) ? stored.Identity : "Octopus");
            AccountEmail = stored.Identity ?? string.Empty;
            AccountAvatarUrl = null;
        }
        else
        {
            IsAccountSignedIn = false;
            AccountDisplayName = "Octopus";
            AccountEmail = string.Empty;
            AccountAvatarUrl = null;
        }

        var relayState = _remoteHost?.HostRuntime?.RelayState;
        AccountRelayState = relayState switch
        {
            RelayLinkState.Online => "online",
            RelayLinkState.Connecting => "connecting",
            RelayLinkState.Failed => "offline",
            _ => _remoteHost is { IsHostingLan: true }
                ? "online"
                : (IsAccountSignedIn && _settings.Current.Remote.RelayHostEnabled ? "connecting" : "offline"),
        };

        SyncAccountToSidebarState();
    }

    private void SyncAccountToSidebarState()
    {
        SidebarState.IsAccountSignedIn = IsAccountSignedIn;
        SidebarState.AccountName = IsAccountSignedIn ? AccountDisplayName : string.Empty;
        SidebarState.AccountEmail = IsAccountSignedIn ? AccountEmail : string.Empty;
        SidebarState.AccountInitial = IsAccountSignedIn && !string.IsNullOrWhiteSpace(AccountDisplayName)
            ? char.ConvertFromUtf32(char.ConvertToUtf32(AccountDisplayName.Trim(), 0)).ToUpperInvariant()
            : null;
        SidebarState.AccountAvatarPath = IsAccountSignedIn && !string.IsNullOrWhiteSpace(AccountAvatarUrl) && File.Exists(AccountAvatarUrl)
            ? AccountAvatarUrl
            : null;
        SidebarState.IsRelayOnline = string.Equals(AccountRelayState, "online", StringComparison.Ordinal);
        SidebarState.IsRelayConnecting = string.Equals(AccountRelayState, "connecting", StringComparison.Ordinal);
    }

    private AgentAccountRecord? ResolvePrimaryStoredAccount()
    {
        if (_accountStore is null)
        {
            return null;
        }

        var doc = _accountStore.Current;
        if (doc.Accounts.Count == 0)
        {
            return null;
        }

        if (doc.ActiveGlobalAccounts.TryGetValue("octopus", out var activeOctopusId)
            && doc.Accounts.FirstOrDefault(a =>
                string.Equals(a.AgentId, "octopus", StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Id, activeOctopusId, StringComparison.Ordinal)) is { } activeOctopus)
        {
            return activeOctopus;
        }

        if (doc.Accounts.FirstOrDefault(static a =>
                string.Equals(a.AgentId, "octopus", StringComparison.OrdinalIgnoreCase)) is { } octopusAccount)
        {
            return octopusAccount;
        }

        foreach (var (agentId, accountId) in doc.ActiveGlobalAccounts)
        {
            var matched = doc.Accounts.FirstOrDefault(a =>
                string.Equals(a.AgentId, agentId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (matched is not null)
            {
                return matched;
            }
        }

        return doc.Accounts.FirstOrDefault(static a => !string.IsNullOrWhiteSpace(a.Identity))
            ?? doc.Accounts.FirstOrDefault();
    }

    private void ApplyLocalSignOut()
    {
        _signedOutOverride = true;
        IsAccountMenuOpen = false;
        IsAccountSignedIn = false;
        AccountDisplayName = "Octopus";
        AccountEmail = string.Empty;
        AccountAvatarUrl = null;
        AccountRelayState = "offline";
        SyncAccountToSidebarState();

        if (_accountStore is not null)
        {
            _signingOut = true;
            try
            {
                _accountStore.Update(static doc =>
                {
                    doc.Accounts.RemoveAll(static a =>
                        string.Equals(a.AgentId, "octopus", StringComparison.OrdinalIgnoreCase));
                    doc.ActiveGlobalAccounts.Clear();
                });
                if (_accountStore is JsonAccountStore jsonAccountStore)
                {
                    jsonAccountStore.Flush();
                }
            }
            finally
            {
                _signingOut = false;
            }
        }

        NotifyStateChanged();
    }

    private async Task LoadAgentScannerCacheSafelyAsync(CancellationToken cancellationToken)
    {
        if (_agentScanner is null || _disposed)
        {
            return;
        }

        try
        {
            await _agentScanner.LoadCacheAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
        }

        // In live desktop runs (real PlatformBackend), trigger a background scan if cache is empty so installed ACP agents appear immediately.
        TriggerInitialAgentScanIfLive();
    }

    private bool IsLiveDesktopPlatform =>
        _platformServices.Platform is { } platform
        && !platform.GetType().Name.Contains("Headless", StringComparison.OrdinalIgnoreCase)
        && !platform.Name.Contains("Headless", StringComparison.OrdinalIgnoreCase);

    private void OnPlatformAttached()
    {
        if (_disposed)
        {
            return;
        }

        TriggerInitialAgentScanIfLive();
        StartBackgroundCoreServicesIfLive();
    }

    private void StartBackgroundCoreServicesIfLive()
    {
        if (_disposed || _backgroundCoreServicesStarted || !IsLiveDesktopPlatform)
        {
            return;
        }

        _backgroundCoreServicesStarted = true;

        if (AwAppHost.IsInitialized)
        {
            if (AwAppHost.TryGetExisting<ISignalHub>() is { } signalHub)
            {
                try
                {
                    signalHub.Start();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            if (AwAppHost.TryGetExisting<CollabMcpServer>() is { } collabServer)
            {
                try
                {
                    if (AwAppHost.TryGetExisting<HeadlessCollabHandler>() is { } collabHandler)
                    {
                        collabServer.AttachHandler(collabHandler);
                    }

                    collabServer.Start();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            if (AwAppHost.TryGetExisting<IProjectScheduleStore>() is { } scheduleStore)
            {
                try
                {
                    scheduleStore.Load();
                    if (scheduleStore.Current.Schedules.Count > 0
                        && AwAppHost.TryGetExisting<HeadlessProjectScheduler>() is { } projectScheduler)
                    {
                        projectScheduler.Start();
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            var bots = Bots;
            var hasBotSchedules = bots.Any(static b =>
                b.LookAroundEnabled
                || b.TidyUpMemoryEnabled
                || b.Schedules.Any(static s => s.Enabled && !s.IsCompleted));
            if (hasBotSchedules && AwAppHost.TryGetExisting<BotScheduler>() is { } botScheduler)
            {
                try
                {
                    botScheduler.Start();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
                {
                }
            }

            var hasEnabledChannels = bots.Any(static b =>
                !b.IsPaused && b.Channels.Any(static c => c.Enabled));
            if (hasEnabledChannels && AwAppHost.TryGetExisting<BotChannelRuntime>() is { } channelRuntime)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await channelRuntime.StartAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }
                }, CancellationToken.None);
            }
        }

        if (_relayAccess is not null && _relayKeepFreshCts is null)
        {
            var cts = new CancellationTokenSource();
            if (Interlocked.CompareExchange(ref _relayKeepFreshCts, cts, null) is null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _relayAccess.KeepFreshAsync(TimeSpan.FromHours(1), cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception)
                    {
                    }
                }, CancellationToken.None);
            }
            else
            {
                cts.Dispose();
            }
        }

        if ((_settings.Current.Remote.LanEnabled || _settings.Current.Remote.RelayHostEnabled)
            && _remoteHost?.HostRuntime is { } hostRuntime)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await hostRuntime.ApplyAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }, CancellationToken.None);
        }

        if (_settings.Current.Remote.AutoStartCloud && EnsureCloudAutoStartService() is { } cloudAutoStart)
        {
            cloudAutoStart.Start();
        }

        if (EnsureTeamSyncBridge() is { } teamSync)
        {
            teamSync.Start();
        }

        CheckAutoResumeInterruptedTurnsIfLive();
    }

    private void TriggerInitialAgentScanIfLive()
    {
        if (_agentScanner is null
            || _platformServices.Platform is null
            || _agentScanner.Current.Installations.Count > 0
            || _agentScanner.IsScanning)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _agentScanner.ScanAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }, CancellationToken.None);
    }

    private void OnAgentScannerChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        RunOnUi(() =>
        {
            var agentSettings = _settings.Current.Agents;
            var project = _projects.Current;
            var engineCatalog = GetOrCreateEngineCatalog();
            foreach (var controller in _agentSessions.Values)
            {
                var state = controller.State;
                var projectItem = _projects.FindItem(controller.ItemId);
                var activeDef = _agentCatalog.Find(state.AgentId);
                var context = BuildEngineContext(project, state.AgentId, projectItem);
                var candidates = SelectAvailableAcpEngines(activeDef, agentSettings);
                state.Composer.EnginePicker.Engines.Clear();

                var existingEngineModels = new HashSet<string>(
                    state.Composer.EnginePicker.Models.Select(static m => m.EngineId),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var def in candidates)
                {
                    var isInstalled = _agentScanner?.Find(def.Id) is not null;
                    var isCurrent = string.Equals(def.Id, state.AgentId, StringComparison.OrdinalIgnoreCase);
                    state.Composer.EnginePicker.Engines.Add(new AwEngineTabItem(
                        Id: def.Id,
                        Name: def.Name,
                        AgentId: def.Id,
                        IsRunning: isInstalled || isCurrent));

                    if (!existingEngineModels.Contains(def.Id))
                    {
                        var backends = engineCatalog.ListBackends(def, context);
                        var effectiveBackend = ResolveDefaultBackendRef(def, backends, projectItem, project);
                        foreach (var model in BuildModelsForEngine(engineCatalog, def, effectiveBackend, context))
                        {
                            state.Composer.EnginePicker.Models.Add(new AwEngineModelItem(
                                Id: model.Id,
                                EngineId: def.Id,
                                Label: model.Label,
                                Description: model.Description,
                                Meta: model.Meta,
                                ModelIconKey: ModelIcons.KeyFor(model.Id) ?? ModelIcons.KeyFor(model.Label) ?? def.Id,
                                IsSelected: false));
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(state.Composer.EnginePicker.SelectedEngineId))
                {
                    state.Composer.EnginePicker.SelectedEngineId = state.AgentId;
                }
            }

            NotifyStateChanged();
        });
    }

    private async Task LoadRelayAccountSafelyAsync(CancellationToken cancellationToken)
    {
        if (_relayAccess is null || _disposed)
        {
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _relayAccess.LoadAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private async Task SignOutRelaySafelyAsync()
    {
        if (_relayAccess is null || _disposed)
        {
            return;
        }

        try
        {
            await _relayAccess.SignOutAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException or RelayException)
        {
        }
    }

    private void PersistSshHost(AwSshHostDialogResult host, string? existingAlias)
    {
        if (_sshHostCatalog is null || string.IsNullOrWhiteSpace(host.Alias))
        {
            return;
        }

        var draft = new SshHostDraft(
            Alias: host.Alias.Trim(),
            HostName: string.IsNullOrWhiteSpace(host.HostName) ? null : host.HostName.Trim(),
            User: string.IsNullOrWhiteSpace(host.User) ? null : host.User.Trim(),
            Port: host.Port > 0 && host.Port != 22 ? host.Port.ToString(CultureInfo.InvariantCulture) : null,
            IdentityFile: string.IsNullOrWhiteSpace(host.IdentityFile) ? null : host.IdentityFile.Trim(),
            ProxyJump: string.IsNullOrWhiteSpace(host.ProxyJump) ? null : host.ProxyJump.Trim(),
            TestCommand: string.IsNullOrWhiteSpace(host.TestCommand) ? null : host.TestCommand.Trim());

        if (!string.IsNullOrWhiteSpace(existingAlias)
            && _sshHostCatalog.Current.Hosts.Any(h =>
                string.Equals(h.Alias, existingAlias, StringComparison.OrdinalIgnoreCase) && h.Editable))
        {
            _sshHostCatalog.Update(existingAlias, draft);
        }
        else if (_sshHostCatalog.Current.Hosts.Any(h =>
            string.Equals(h.Alias, draft.Alias, StringComparison.OrdinalIgnoreCase) && h.Editable))
        {
            _sshHostCatalog.Update(draft.Alias, draft);
        }
        else
        {
            _sshHostCatalog.Add(draft);
        }

        SyncFromProjectService();
        RefreshQuickJumpSources();
        NotifyStateChanged();
    }

    private async Task SaveSecretSafelyAsync(string service, string name, string value)
    {
        var secretStore = EffectiveSecretStore;
        if (secretStore is null || _disposed)
        {
            return;
        }

        try
        {
            await secretStore.SetAsync(service, name, value).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or NotSupportedException
            or ObjectDisposedException)
        {
        }
    }

    private async Task DeleteSecretSafelyAsync(string service, string name)
    {
        var secretStore = EffectiveSecretStore;
        if (secretStore is null || _disposed)
        {
            return;
        }

        try
        {
            await secretStore.DeleteAsync(service, name).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException
            or UnauthorizedAccessException
            or InvalidOperationException
            or NotSupportedException
            or ObjectDisposedException)
        {
        }
    }

    private void OnLspDiagnosticsChanged(object? sender, AwLspDiagnosticsSnapshot e)
    {
        if (_disposed)
        {
            return;
        }

        NotifyStateChanged();
    }

    private async Task StartPluginHostSafelyAsync(CancellationToken cancellationToken)
    {
        if (_pluginHost is null || _pluginHostStarted || _disposed)
        {
            return;
        }

        WirePluginWorkbenchApiHandlers(_pluginHost.WorkbenchModule);

        try
        {
            await _pluginHost.StartAsync(cancellationToken).ConfigureAwait(false);
            _pluginHostStarted = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or PluginLoadException or PluginApiException)
        {
            // Missing BuiltinPlugins/ directory or non-fatal plugin load errors must not abort desktop startup.
        }
    }

    private void WirePluginWorkbenchApiHandlers(AwPluginWorkbenchApiModule api)
    {
        api.OpenUrlHandler ??= async url =>
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                await _platformServices.Launcher.LaunchUriAsync(uri).ConfigureAwait(false);
            }
        };

        if (api.OpenFileHandler is null)
        {
            api.OpenFileHandler = async (path, line, col) =>
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    return false;
                }

                await _platformServices.Dispatcher.InvokeAsync(() =>
                {
                    _ = OpenFileTab(path, line: line);
                }).ConfigureAwait(false);
                return true;
            };
        }

        if (api.CloseTabHandler is null)
        {
            api.CloseTabHandler = async itemId =>
            {
                if (string.IsNullOrWhiteSpace(itemId))
                {
                    return false;
                }

                var closed = false;
                await _platformServices.Dispatcher.InvokeAsync(async () =>
                {
                    if (ActiveProjectDock is { } dock && dock.Panes.ContainsKey(itemId))
                    {
                        closed = await dock.CloseTabAsync(itemId).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
                return closed;
            };
        }

        api.ActiveSessionProvider ??= () =>
        {
            var pane = ActiveProjectDock?.ActivePane;
            if (pane is null)
            {
                return null;
            }

            var obj = new System.Text.Json.Nodes.JsonObject();
            obj["id"] = pane.Id;
            obj["title"] = pane.Title;
            if (_agentSessions.TryGetValue(pane.Id, out var ctrl))
            {
                obj["kind"] = "agent";
                obj["agentId"] = ctrl.State.AgentId;
                obj["isBusy"] = ctrl.IsBusy;
            }

            return obj;
        };

        if (api.ListSessionsProvider is null)
        {
            api.ListSessionsProvider = () =>
            {
                var arr = new System.Text.Json.Nodes.JsonArray();
                foreach (var (id, ctrl) in _agentSessions)
                {
                    var obj = new System.Text.Json.Nodes.JsonObject();
                    obj["id"] = id;
                    obj["agentId"] = ctrl.State.AgentId;
                    obj["title"] = _projects.FindItem(id)?.Title ?? ctrl.State.AgentName;
                    obj["isBusy"] = ctrl.IsBusy;
                    arr.Add((System.Text.Json.Nodes.JsonNode)obj);
                }

                return arr;
            };
        }

        if (api.SendPromptHandler is null)
        {
            api.SendPromptHandler = async (sessionId, text) =>
            {
                if (!_agentSessions.TryGetValue(sessionId, out var ctrl) || string.IsNullOrWhiteSpace(text))
                {
                    return false;
                }

                var payload = new AwComposerSendPayload(text, [], "default", ctrl.State.Composer.SelectedModelId, "default", string.Empty, 0, false, false);
                return await SendAgentPromptCoreAsync(ctrl, payload, CancellationToken.None).ConfigureAwait(false);
            };
        }

        if (api.CancelSessionHandler is null)
        {
            api.CancelSessionHandler = async sessionId =>
            {
                if (!_agentSessions.TryGetValue(sessionId, out var ctrl))
                {
                    return false;
                }

                await ctrl.CancelTurnAsync().ConfigureAwait(false);
                return true;
            };
        }

        if (api.ListBotsProvider is null)
        {
            api.ListBotsProvider = () =>
            {
                var arr = new System.Text.Json.Nodes.JsonArray();
                foreach (var bot in Bots)
                {
                    var obj = new System.Text.Json.Nodes.JsonObject();
                    obj["id"] = bot.Id;
                    obj["name"] = bot.Name;
                    obj["agentId"] = bot.AgentId;
                    obj["enabled"] = !bot.IsPaused;
                    arr.Add((System.Text.Json.Nodes.JsonNode)obj);
                }

                return arr;
            };
        }

        if (api.ListMcpServersProvider is null)
        {
            api.ListMcpServersProvider = () =>
            {
                var arr = new System.Text.Json.Nodes.JsonArray();
                foreach (var server in _settings.Current.Agents.McpServers)
                {
                    var obj = new System.Text.Json.Nodes.JsonObject();
                    obj["id"] = server.Id;
                    obj["name"] = server.Name;
                    obj["enabled"] = server.Enabled;
                    obj["transport"] = server.Transport;
                    arr.Add((System.Text.Json.Nodes.JsonNode)obj);
                }

                return arr;
            };
        }
    }

    private async Task NotifyPluginProjectOpenedSafelyAsync(string? projectPath, CancellationToken cancellationToken)
    {
        if (_pluginHost is null || !_pluginHostStarted || _disposed)
        {
            return;
        }

        try
        {
            await _pluginHost.ProjectOpenedAsync(projectPath, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException or PluginApiException)
        {
        }
    }

    private async Task EnsureRemoteIdentitySafelyAsync(CancellationToken cancellationToken)
    {
        if (_remoteHost is null || _disposed)
        {
            return;
        }

        try
        {
            await _remoteHost.EnsureIdentityAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private async Task<bool> SendAgentPromptCoreAsync(
        AwAcpSessionController controller,
        AwComposerSendPayload payload,
        CancellationToken cancellationToken)
    {
        if (_disposed || (string.IsNullOrWhiteSpace(payload.Text) && payload.Attachments.Count == 0))
        {
            return false;
        }

        var state = controller.State;
        RunOnUi(() => state.Composer.InputText = string.Empty);

        var selectedEngine = state.Composer.EnginePicker.SelectedEngineId;
        if (!string.IsNullOrWhiteSpace(selectedEngine)
            && !string.Equals(selectedEngine, state.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await SwitchAgentCoreAsync(
                    controller,
                    controller.ItemId,
                    selectedEngine,
                    state.Composer.SelectedModelId,
                    throwOnConnectError: true,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or Win32Exception or UnauthorizedAccessException)
            {
                EmitAgentUnavailableTurn(state, payload.Text, ex.Message);
                return false;
            }
        }
        else if (!controller.IsConnected)
        {
            try
            {
                await controller.EnsureStartedAsync(controller.ConfiguredResumeSessionId, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                EmitAgentUnavailableTurn(state, payload.Text, ex.Message);
                return false;
            }
        }

        try
        {
            await controller.SendPromptAsync(payload, cancellationToken: cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception)
        {
            // AwAcpSessionController.SendPromptAsync already records a structured error turn via AwAgentTurnBridge.FailUserTurn.
            return false;
        }
    }

    private void EmitAgentUnavailableTurn(AwAgentGuiTabState state, string userText, string reason)
    {
        var definition = _agentCatalog.Find(state.AgentId);
        var agentLabel = definition?.Name ?? state.AgentName;
        var hintBuilder = new StringBuilder();
        hintBuilder.Append(agentLabel).Append(" could not start: ").Append(reason);

        var installCommand = definition?.Detect.InstallHints
            .FirstOrDefault(static h => !string.IsNullOrWhiteSpace(h.Command))?.Command;
        if (!string.IsNullOrWhiteSpace(installCommand))
        {
            hintBuilder.Append("\nInstall hint: `").Append(installCommand).Append('`');
        }
        else if (definition?.Detect.Executables is { Count: > 0 } executables)
        {
            hintBuilder.Append("\nEnsure `").Append(executables[0]).Append("` is installed and available on PATH.");
        }

        var errorText = hintBuilder.ToString();
        RunOnUi(() =>
        {
            if (!string.IsNullOrWhiteSpace(userText))
            {
                state.Messages.Add(new AwTimelineMessageItem
                {
                    Id = "msg-user-" + Guid.NewGuid().ToString("N")[..8],
                    Kind = AwTimelineItemKind.User,
                    AuthorName = "You",
                    Text = userText,
                    TimestampText = DateTimeOffset.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                });
            }

            state.Messages.Add(new AwTimelineMessageItem
            {
                Id = "msg-error-" + Guid.NewGuid().ToString("N")[..8],
                Kind = AwTimelineItemKind.Error,
                AuthorName = agentLabel,
                Text = errorText,
                TimestampText = DateTimeOffset.Now.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            });
            state.IsBusy = false;
            state.StatusText = AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError);
        });
    }

    private async Task LoadPluginPanelSurfaceAsync(
        string itemId,
        string viewId,
        bool isView,
        AwPluginPanelHost panelHost,
        Func<bool> isReleased,
        Action<EventHandler> registerUpdateHandler)
    {
        if (_pluginHost is null || _disposed || isReleased())
        {
            return;
        }

        try
        {
            var surface = isView
                ? await _pluginHost.Views.OpenViewAsync(viewId).ConfigureAwait(false)
                : await _pluginHost.Panels.OpenPanelAsync(viewId).ConfigureAwait(false);

            if (_disposed || isReleased())
            {
                await surface.DisposeAsync().ConfigureAwait(false);
                return;
            }

            _pluginSurfaces[itemId] = surface;
            void OnSurfaceUpdated(object? sender, EventArgs args)
            {
                if (_disposed || isReleased())
                {
                    return;
                }

                RunOnUi(() =>
                {
                    surface.ApplyToPanelHost(panelHost);
                    NotifyStateChanged();
                });
            }

            registerUpdateHandler(OnSurfaceUpdated);
            surface.Updated += OnSurfaceUpdated;

            RunOnUi(() =>
            {
                surface.ApplyToPanelHost(panelHost);
                panelHost.IsLoading = false;
                panelHost.OnRefresh = () => _ = surface.RefreshAsync();
                NotifyStateChanged();
            });
        }
        catch (Exception ex) when (ex is PluginApiException or PluginInvokeException or PluginLoadException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            if (_disposed || isReleased())
            {
                return;
            }

            RunOnUi(() =>
            {
                panelHost.IsLoading = false;
                panelHost.ErrorMessage = ex.Message;
                NotifyStateChanged();
            });
        }
    }

    private async Task AttachLspToFileTabAsync(
        string itemId,
        AwFileTabState fileState,
        CodeEditor? editor,
        string workspaceRoot,
        string hostKey)
    {
        if (_lspHost is null || _disposed)
        {
            return;
        }

        if (_lspAttachments.ContainsKey(itemId))
        {
            if (editor is not null && fileState.LanguageClient is not null)
            {
                RunOnUi(() => fileState.AttachLanguageClientTo(editor));
            }

            return;
        }

        try
        {
            var handle = await _lspHost.AttachFileTabAsync(
                fileState,
                editor: editor,
                workspaceRoot: workspaceRoot,
                hostKey: hostKey).ConfigureAwait(false);

            if (handle is null)
            {
                return;
            }

            if (_disposed || !_lspAttachments.TryAdd(itemId, handle))
            {
                handle.Dispose();
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or OperationCanceledException or ObjectDisposedException or Win32Exception)
        {
            // LSP attachment is best-effort; file editing must keep working if no language server is available.
        }
    }

    private sealed record ReplaceUndoEntry(IReadOnlyList<(string FilePath, string OriginalContent)> Files);

    private static readonly string[] IgnoredWatchSegments = [".git", "node_modules", "bin", "obj"];

    private static HashSet<string> CollectExpandedDirectoryPaths(IEnumerable<AwFileTreeNode> nodes)
    {
        var expanded = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        Collect(nodes, expanded);
        return expanded;

        static void Collect(IEnumerable<AwFileTreeNode> current, HashSet<string> target)
        {
            foreach (var node in current)
            {
                if (node.IsDirectory && node.IsExpanded)
                {
                    target.Add(Path.GetFullPath(node.FullPath));
                    if (node.Children.Count > 0)
                    {
                        Collect(node.Children, target);
                    }
                }
            }
        }
    }

    private bool HasAnyDirectoryEntries(string directory)
    {
        try
        {
            return _fileTree.List(directory).Count > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private Dictionary<string, string> BuildCurrentGitStatusMap()
    {
        var map = new Dictionary<string, string>(
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var repo in ExplorerState.GitRepositories)
        {
            foreach (var change in repo.StagedChanges)
            {
                map[Path.GetFullPath(change.FullPath)] = GitChangeLetter(change.Kind);
            }

            foreach (var change in repo.UnstagedChanges)
            {
                map[Path.GetFullPath(change.FullPath)] = GitChangeLetter(change.Kind);
            }
        }

        return map;
    }

    private string? ResolveExplorerTargetDirectory(string? parentDir)
    {
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            var trimmed = parentDir.Trim();
            if (Directory.Exists(trimmed))
            {
                return Path.GetFullPath(trimmed);
            }

            if (File.Exists(trimmed))
            {
                return Path.GetDirectoryName(Path.GetFullPath(trimmed));
            }
        }

        var root = !string.IsNullOrWhiteSpace(ExplorerState.ProjectPath)
            ? ExplorerState.ProjectPath
            : _projects.Current?.Path;
        return string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root);
    }

    private static string? ValidateNewExplorerEntryName(string targetDir, string? raw, bool allowSubpath)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return "Name cannot be empty.";
        }

        if (trimmed is "." or "..")
        {
            return "Name cannot be '.' or '..'.";
        }

        var segments = allowSubpath
            ? trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            : [trimmed];
        if (segments.Length == 0)
        {
            return "Name cannot be empty.";
        }

        var invalid = Path.GetInvalidFileNameChars();
        foreach (var segment in segments)
        {
            if (segment is "." or ".." || segment.IndexOfAny(invalid) >= 0)
            {
                return $"Invalid name '{segment}'.";
            }

            if (!allowSubpath && segment.IndexOfAny(['/', '\\']) >= 0)
            {
                return "Name cannot contain path separators.";
            }
        }

        try
        {
            var combined = Path.GetFullPath(Path.Combine(targetDir, trimmed.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
            if (File.Exists(combined) || Directory.Exists(combined))
            {
                return $"'{trimmed}' already exists.";
            }
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return e.Message;
        }

        return null;
    }

    private void AddFileAttachmentToComposer(AwAgentGuiTabState state, string fullPath)
    {
        var name = Path.GetFileName(fullPath);
        var ext = Path.GetExtension(fullPath);
        var isImage = ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".svg", StringComparison.OrdinalIgnoreCase);

        var chip = new AwAttachmentChip(
            Id: "att-" + Guid.NewGuid().ToString("N")[..8],
            Label: string.IsNullOrWhiteSpace(name) ? fullPath : name,
            FullPath: fullPath,
            IsImage: isImage);

        RunOnUi(() =>
        {
            if (!_disposed)
            {
                state.Composer.AddAttachment(chip);
                NotifyStateChanged();
            }
        });
    }

    private static string QuoteShellPathForTerminal(string path)
    {
        if (path.IndexOfAny([' ', '\t', '\'', '"', '(', ')', '&', '|', ';', '$', '`', '!', '*', '?', '[', ']', '#', '~', '<', '>']) < 0)
        {
            return path;
        }

        if (OperatingSystem.IsWindows())
        {
            return $"\"{path.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        }

        return $"'{path.Replace("'", "'\\''", StringComparison.Ordinal)}'";
    }

    private void UpdateProjectFileWatcher(string? rootPath)
    {
        if (_disposed
            || string.IsNullOrWhiteSpace(rootPath)
            || !Directory.Exists(rootPath)
            || !string.IsNullOrWhiteSpace(_projects.Current?.SshHost)
            || !string.IsNullOrWhiteSpace(_projects.Current?.RemoteHost))
        {
            DisposeProjectFileWatcher();
            return;
        }

        var fullRoot = Path.GetFullPath(rootPath);
        lock (_projectWatcherGate)
        {
            if (_disposed)
            {
                return;
            }

            if (string.Equals(_watchedProjectRoot, fullRoot, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                && _projectFileWatcher is not null)
            {
                return;
            }
        }

        DisposeProjectFileWatcher();

        try
        {
            var watcher = new FileSystemWatcher(fullRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 32768,
            };
            watcher.Changed += OnProjectFileWatcherEvent;
            watcher.Created += OnProjectFileWatcherEvent;
            watcher.Deleted += OnProjectFileWatcherEvent;
            watcher.Renamed += OnProjectFileWatcherRenamed;
            watcher.Error += OnProjectFileWatcherError;

            lock (_projectWatcherGate)
            {
                if (_disposed)
                {
                    watcher.Dispose();
                    return;
                }

                _watchedProjectRoot = fullRoot;
                _projectFileWatcher = watcher;
                _projectWatchDebounceTimer = new Timer(
                    _ => TriggerDebouncedProjectRefresh(),
                    null,
                    Timeout.Infinite,
                    Timeout.Infinite);
                watcher.EnableRaisingEvents = true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException or ArgumentException)
        {
            DisposeProjectFileWatcher();
        }
    }

    private void DisposeProjectFileWatcher()
    {
        FileSystemWatcher? watcher;
        Timer? timer;
        lock (_projectWatcherGate)
        {
            watcher = _projectFileWatcher;
            _projectFileWatcher = null;
            timer = _projectWatchDebounceTimer;
            _projectWatchDebounceTimer = null;
            _watchedProjectRoot = null;
        }

        timer?.Dispose();
        if (watcher is not null)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
                watcher.Changed -= OnProjectFileWatcherEvent;
                watcher.Created -= OnProjectFileWatcherEvent;
                watcher.Deleted -= OnProjectFileWatcherEvent;
                watcher.Renamed -= OnProjectFileWatcherRenamed;
                watcher.Error -= OnProjectFileWatcherError;
            }
            catch (ObjectDisposedException)
            {
            }

            watcher.Dispose();
        }
    }

    private void OnProjectFileWatcherEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed || ShouldIgnoreWatchPath(e.FullPath))
        {
            return;
        }

        ScheduleDebouncedWatcherRefresh();
    }

    private void OnProjectFileWatcherRenamed(object sender, RenamedEventArgs e)
    {
        if (_disposed || (ShouldIgnoreWatchPath(e.FullPath) && ShouldIgnoreWatchPath(e.OldFullPath)))
        {
            return;
        }

        ScheduleDebouncedWatcherRefresh();
    }

    private void OnProjectFileWatcherError(object sender, ErrorEventArgs e)
    {
        if (!_disposed)
        {
            ScheduleDebouncedWatcherRefresh();
        }
    }

    private void ScheduleDebouncedWatcherRefresh()
    {
        lock (_projectWatcherGate)
        {
            if (_disposed || _projectWatchDebounceTimer is null)
            {
                return;
            }

            try
            {
                _projectWatchDebounceTimer.Change(400, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private bool ShouldIgnoreWatchPath(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return true;
        }

        string? root;
        lock (_projectWatcherGate)
        {
            root = _watchedProjectRoot;
        }

        var relative = !string.IsNullOrWhiteSpace(root)
            ? Path.GetRelativePath(root, fullPath)
            : fullPath;
        return IsIgnoredWorkspaceRelativePath(relative);
    }

    private static bool IsIgnoredWorkspaceRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            foreach (var ignored in IgnoredWatchSegments)
            {
                if (string.Equals(seg, ignored, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void TriggerDebouncedProjectRefresh()
    {
        if (_disposed || Interlocked.CompareExchange(ref _watcherRefreshRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                string? root;
                lock (_projectWatcherGate)
                {
                    root = _watchedProjectRoot;
                }

                if (!_disposed
                    && !string.IsNullOrWhiteSpace(root)
                    && string.Equals(ExplorerState.ProjectPath, root, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                {
                    await RefreshExplorerAsync(root, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
            {
            }
            finally
            {
                Volatile.Write(ref _watcherRefreshRunning, 0);
            }
        });
    }

    private static bool TrySplitBotScheduleId(string id, out string botId, out string scheduleId)
    {
        botId = string.Empty;
        scheduleId = string.Empty;
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith("proj:", StringComparison.Ordinal))
        {
            return false;
        }

        var idx = id.IndexOf(':');
        if (idx <= 0 || idx + 1 >= id.Length)
        {
            return false;
        }

        botId = id[..idx];
        scheduleId = id[(idx + 1)..];
        return true;
    }

    private static ProjectScheduleKind ParseProjectScheduleKind(string? raw) => (raw ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "once" => ProjectScheduleKind.Once,
        "weekly" => ProjectScheduleKind.Weekly,
        "cron" => ProjectScheduleKind.Cron,
        _ => ProjectScheduleKind.Daily,
    };

    private static string ExtractTimeOfDayOrDefault(string raw, string fallback)
    {
        var trimmed = raw.Trim();
        if (ProjectScheduleCalculator.TryParseTimeOfDay(trimmed, out _, out _))
        {
            return trimmed;
        }

        var parts = trimmed.Split([' ', '·'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (ProjectScheduleCalculator.TryParseTimeOfDay(part, out _, out _))
            {
                return part;
            }
        }

        return fallback;
    }

    private async Task<string?> ResolveGitTargetBranchAsync(
        AwGitRepositoryGroup repo,
        string? explicitBranch,
        bool isRebase,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitBranch))
        {
            return explicitBranch.Trim();
        }

        var branches = await _git.GetBranchesAsync(repo.RootPath, cancellationToken).ConfigureAwait(false);
        var choices = new List<AwChoiceOption>();
        foreach (var b in branches)
        {
            if (b.IsCurrent)
            {
                continue;
            }

            choices.Add(new AwChoiceOption(
                Id: b.Name,
                Label: b.Name,
                Description: b.IsRemote ? "remote" : b.ShortHash));
        }

        if (choices.Count == 0)
        {
            return null;
        }

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        var title = isRebase
            ? (isZh ? $"变基当前分支 ({repo.Branch})" : $"Rebase '{repo.Branch}' Onto")
            : (isZh ? $"合并分支到 {repo.Branch}" : $"Merge Branch Into '{repo.Branch}'");
        var message = isRebase
            ? (isZh ? "选择要变基到的目标分支。" : "Select the target branch to rebase onto.")
            : (isZh ? "选择要合并到当前分支的来源分支。" : "Select the branch to merge into the current branch.");

        return await Dialogs.AskChoiceAsync(title, message, choices, cancellationToken).ConfigureAwait(false);
    }

    private static List<PathGlob> ParseSearchGlobs(string? raw)
    {
        var globs = new List<PathGlob>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return globs;
        }

        foreach (var token in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Length > 0)
            {
                globs.Add(new PathGlob(token, PathGlob.PlatformIgnoresCase));
            }
        }

        return globs;
    }

    private static bool MatchesAnyGlob(IReadOnlyList<PathGlob> globs, string relativePath)
    {
        for (var i = 0; i < globs.Count; i++)
        {
            if (globs[i].IsMatch(relativePath))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<int> ExecuteReplaceCoreAsync(
        IReadOnlyList<string> targetFiles,
        string replaceText,
        bool confirm,
        CancellationToken cancellationToken)
    {
        var query = ExplorerState.SearchQuery;
        if (string.IsNullOrEmpty(query) || targetFiles.Count == 0)
        {
            return 0;
        }

        var replacement = replaceText ?? string.Empty;
        var pattern = ExplorerState.SearchUseRegex
            ? query
            : Regex.Escape(query);
        if (ExplorerState.SearchWholeWord)
        {
            pattern = $@"\b{pattern}\b";
        }

        var regexOptions = ExplorerState.SearchCaseSensitive
            ? RegexOptions.CultureInvariant
            : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        Regex regex;
        try
        {
            regex = new Regex(pattern, regexOptions, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            RunOnUi(() =>
            {
                ExplorerState.SearchError = ex.Message;
                NotifyStateChanged();
            });
            return 0;
        }

        var dirtyPaths = CollectDirtyOpenFilePaths();
        var skippedDirtyNames = new List<string>();
        var plannedFiles = new List<(string FilePath, string OriginalContent, string UpdatedContent, int Count)>();
        var dryRunTotalMatches = 0;

        await Task.Run(() =>
        {
            foreach (var rawPath in targetFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var full = Path.GetFullPath(rawPath);
                if (!File.Exists(full))
                {
                    continue;
                }

                if (dirtyPaths.Contains(full))
                {
                    skippedDirtyNames.Add(Path.GetFileName(full));
                    continue;
                }

                try
                {
                    var original = File.ReadAllText(full);
                    var countInFile = 0;
                    var updated = regex.Replace(original, _ =>
                    {
                        countInFile++;
                        return replacement;
                    });
                    if (countInFile > 0 && !string.Equals(original, updated, StringComparison.Ordinal))
                    {
                        plannedFiles.Add((full, original, updated, countInFile));
                        dryRunTotalMatches += countInFile;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or RegexMatchTimeoutException)
                {
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        var isZh = AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        if (plannedFiles.Count == 0 || dryRunTotalMatches == 0)
        {
            if (skippedDirtyNames.Count > 0)
            {
                RunOnUi(() =>
                {
                    ExplorerState.LastReplaceSummary = isZh
                        ? $"已跳过 {skippedDirtyNames.Count} 个有未保存修改的打开文件，未写入任何替换。"
                        : $"Skipped {skippedDirtyNames.Count} dirty open tab(s); no files were modified.";
                    NotifyStateChanged();
                });
            }

            return 0;
        }

        if (confirm)
        {
            var confirmTitle = isZh
                ? $"确认替换 {dryRunTotalMatches} 处匹配？"
                : $"Replace {dryRunTotalMatches} occurrence(s)?";
            var skipNote = skippedDirtyNames.Count > 0
                ? (isZh
                    ? $"（将跳过 {skippedDirtyNames.Count} 个有未保存修改的标签页：{string.Join(", ", skippedDirtyNames.Take(3))}）"
                    : $" ({skippedDirtyNames.Count} dirty open tab(s) will be skipped: {string.Join(", ", skippedDirtyNames.Take(3))})")
                : string.Empty;
            var confirmMessage = isZh
                ? $"将在 {plannedFiles.Count} 个文件中把 \"{query}\" 替换为 \"{replacement}\"。{skipNote}"
                : $"Replace \"{query}\" with \"{replacement}\" across {plannedFiles.Count} file(s).{skipNote}";
            var confirmLabel = isZh ? "全部替换" : "Replace";

            var confirmed = await Dialogs.ConfirmAsync(confirmTitle, confirmMessage, confirmLabel, isDanger: false, ct: cancellationToken).ConfigureAwait(false);
            if (!confirmed || _disposed)
            {
                return 0;
            }
        }

        var undoSnapshot = new List<(string FilePath, string OriginalContent)>(plannedFiles.Count);
        var writtenFiles = new List<(string FilePath, string Content)>(plannedFiles.Count);
        var totalReplacements = 0;

        await Task.Run(() =>
        {
            foreach (var (filePath, original, updated, countInFile) in plannedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    WriteTextAtomically(filePath, updated);
                    undoSnapshot.Add((filePath, original));
                    writtenFiles.Add((filePath, updated));
                    totalReplacements += countInFile;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        if (undoSnapshot.Count > 0)
        {
            if (_replaceUndoStack.Count >= 20)
            {
                var trimmed = _replaceUndoStack.Take(19).Reverse().ToList();
                _replaceUndoStack.Clear();
                foreach (var item in trimmed)
                {
                    _replaceUndoStack.Push(item);
                }
            }

            _replaceUndoStack.Push(new ReplaceUndoEntry(undoSnapshot));
            ReloadCleanOpenFileTabs(writtenFiles);
        }

        RunOnUi(() =>
        {
            ExplorerState.CanUndoLastReplace = _replaceUndoStack.Count > 0;
            ExplorerState.LastReplaceSummary = skippedDirtyNames.Count > 0
                ? (isZh
                    ? $"已替换 {writtenFiles.Count} 个文件中的 {totalReplacements} 处（跳过 {skippedDirtyNames.Count} 个未保存标签页）。"
                    : $"Replaced {totalReplacements} match(es) in {writtenFiles.Count} file(s); skipped {skippedDirtyNames.Count} dirty tab(s).")
                : (isZh
                    ? $"已替换 {writtenFiles.Count} 个文件中的 {totalReplacements} 处。"
                    : $"Replaced {totalReplacements} match(es) in {writtenFiles.Count} file(s).");
            NotifyStateChanged();
        });

        if (totalReplacements > 0)
        {
            await SearchInProjectAsync(query, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ExplorerState.ProjectPath))
            {
                await RefreshExplorerAsync(ExplorerState.ProjectPath, cancellationToken).ConfigureAwait(false);
            }
        }

        return totalReplacements;
    }

    private HashSet<string> CollectDirtyOpenFilePaths()
    {
        var dirty = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var dock in _projectDocks.Values)
        {
            foreach (var pane in dock.Panes.Values)
            {
                if (pane.Content is AwFileTabView { State: { HasUnsavedChanges: true, Location.FilePath.Length: > 0 } } fv)
                {
                    dirty.Add(Path.GetFullPath(fv.State.Location.FilePath));
                }
            }
        }

        return dirty;
    }

    private void ReloadCleanOpenFileTabs(IReadOnlyList<(string FilePath, string Content)> updatedFiles)
    {
        if (updatedFiles.Count == 0)
        {
            return;
        }

        var comparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var byPath = new Dictionary<string, string>(comparer);
        foreach (var (filePath, content) in updatedFiles)
        {
            byPath[Path.GetFullPath(filePath)] = content;
        }

        RunOnUi(() =>
        {
            if (_disposed)
            {
                return;
            }

            foreach (var dock in _projectDocks.Values)
            {
                foreach (var pane in dock.Panes.Values)
                {
                    if (pane.Content is AwFileTabView { State: { HasUnsavedChanges: false, IsRemoteFile: false, Location.FilePath.Length: > 0 } } fv
                        && byPath.TryGetValue(Path.GetFullPath(fv.State.Location.FilePath), out var updated))
                    {
                        fv.State.LoadCleanText(updated);
                    }
                }
            }
        });
    }

    private async Task ReloadCleanOpenFileTabsAsync(CancellationToken cancellationToken)
    {
        var cleanPaths = new List<string>();
        foreach (var dock in _projectDocks.Values)
        {
            foreach (var pane in dock.Panes.Values)
            {
                if (pane.Content is AwFileTabView { State: { HasUnsavedChanges: false, IsRemoteFile: false, Location.FilePath.Length: > 0 } } fv
                    && File.Exists(fv.State.Location.FilePath))
                {
                    cleanPaths.Add(Path.GetFullPath(fv.State.Location.FilePath));
                }
            }
        }

        if (cleanPaths.Count == 0)
        {
            return;
        }

        var loaded = new List<(string FilePath, string Content)>(cleanPaths.Count);
        await Task.Run(() =>
        {
            foreach (var path in cleanPaths.Distinct(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    loaded.Add((path, File.ReadAllText(path)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        ReloadCleanOpenFileTabs(loaded);
    }

    private static void WriteTextAtomically(string path, string content)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = full + ".octo-tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private List<AwNewProjectLocationOption> BuildNewProjectLocations()
    {
        var options = new List<AwNewProjectLocationOption>
        {
            new("local", AppLangResources.Get(AppLangResourceKind.NewProjectLocalMachine), IsRemote: false),
        };

        if (_remoteHost is not null)
        {
            foreach (var device in SidebarState.Devices)
            {
                if (device.Kind == AwDeviceKind.Remote || device.Kind == AwDeviceKind.Cloud)
                {
                    options.Add(new AwNewProjectLocationOption(
                        Value: "octopus:" + device.Id,
                        Label: device.Name,
                        IsRemote: true));
                }
            }
        }

        if (_sshHostCatalog is not null)
        {
            foreach (var host in _sshHostCatalog.Current.Hosts)
            {
                var label = string.IsNullOrWhiteSpace(host.HostName) || string.Equals(host.HostName, host.Alias, StringComparison.OrdinalIgnoreCase)
                    ? host.Alias
                    : $"{host.Alias} ({host.HostName})";
                options.Add(new AwNewProjectLocationOption(
                    Value: DeviceKeys.Ssh(host.Alias),
                    Label: label,
                    IsRemote: true));
            }
        }

        return options;
    }

    private List<AwNewProjectSandboxProfileOption> BuildNewProjectSandboxProfiles()
    {
        var profiles = new List<AwNewProjectSandboxProfileOption>();
        var store = EffectiveSandboxStore;
        if (store is null)
        {
            return profiles;
        }

        foreach (var profile in store.Current.Profiles)
        {
            var caps = SandboxProviderCapabilities.For(profile.ProviderKind);
            profiles.Add(new AwNewProjectSandboxProfileOption(
                Id: profile.Id,
                Name: string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name,
                ProviderLabel: profile.ProviderKind.ToString(),
                SupportsPerWorktree: caps.SupportsPerWorktreeSandbox));
        }

        return profiles;
    }

    private static string? ExtractFirstHttpUrl(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tokens = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                if (Uri.TryCreate(token, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    return uri.AbsoluteUri;
                }
            }
        }

        return null;
    }

    private static int ParsePullRequestNumber(string url)
    {
        var trimmed = url.TrimEnd('/');
        var lastSlash = trimmed.LastIndexOf('/');
        if (lastSlash >= 0
            && lastSlash + 1 < trimmed.Length
            && int.TryParse(trimmed[(lastSlash + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
        {
            return num;
        }

        return 0;
    }

    private async Task<IReadOnlyList<AwInspectWorkspaceItem>> BuildInspectWorkspaceItemsAsync(CancellationToken cancellationToken)
    {
        var items = new List<AwInspectWorkspaceItem>();
        var pathComparer = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var now = DateTimeOffset.UtcNow;

        foreach (var project in _projects.Projects)
        {
            if (project.Workspaces.Count == 0)
            {
                continue;
            }

            string? repoRoot = null;
            HashSet<string>? registeredWorktreePaths = null;
            if (!string.IsNullOrWhiteSpace(project.Path) && Directory.Exists(project.Path))
            {
                repoRoot = await _git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(repoRoot))
                {
                    var worktrees = await _git.GetWorktreesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
                    if (worktrees.Count > 0)
                    {
                        registeredWorktreePaths = new HashSet<string>(
                            worktrees.Select(static w => Path.GetFullPath(w.Path)),
                            pathComparer);
                    }
                }
            }

            foreach (var ws in project.Workspaces)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var exists = !string.IsNullOrWhiteSpace(ws.Path) && Directory.Exists(ws.Path);
                AwWorkspaceInspectStatus status;
                var detailParts = new List<string>();

                if (!exists)
                {
                    status = AwWorkspaceInspectStatus.Missing;
                }
                else
                {
                    var fullWsPath = Path.GetFullPath(ws.Path);
                    var isOrphaned = registeredWorktreePaths is not null && !registeredWorktreePaths.Contains(fullWsPath);
                    GitWorkspaceCleanupProbe? probe = null;
                    GitStatus? gitStatus = null;

                    if (!string.IsNullOrWhiteSpace(repoRoot))
                    {
                        try
                        {
                            probe = await _git.ProbeWorkspaceCleanupAsync(
                                repoRoot,
                                fullWsPath,
                                ws.BaseRef,
                                cancellationToken,
                                allowObjectWrites: false).ConfigureAwait(false);
                        }
                        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
                        {
                        }
                    }

                    if (probe is null || probe.StatusUnavailable)
                    {
                        gitStatus = await _git.GetStatusAsync(fullWsPath, cancellationToken).ConfigureAwait(false);
                    }

                    var uncommittedCount = probe is { StatusUnavailable: false }
                        ? probe.UncommittedChangeCount
                        : (gitStatus?.Changes.Count ?? 0);
                    var isDirty = (probe is { StatusUnavailable: false, HasUncommittedChanges: true }) || uncommittedCount > 0;

                    if (isOrphaned)
                    {
                        status = AwWorkspaceInspectStatus.Orphaned;
                    }
                    else if (isDirty)
                    {
                        status = AwWorkspaceInspectStatus.Dirty;
                    }
                    else
                    {
                        status = AwWorkspaceInspectStatus.Clean;
                    }

                    if (uncommittedCount > 0)
                    {
                        detailParts.Add(string.Create(CultureInfo.InvariantCulture, $"{uncommittedCount} dirty"));
                    }

                    if (probe is not null)
                    {
                        if (probe.IsMergedByCommitOrPatch || probe.IsMergedIntoRemoteDefault)
                        {
                            detailParts.Add("merged");
                        }

                        if (probe.CommitsAheadOfDefault > 0)
                        {
                            detailParts.Add(string.Create(CultureInfo.InvariantCulture, $"+{probe.CommitsAheadOfDefault} ahead"));
                        }

                        if (probe.UnpushedCommitCount > 0)
                        {
                            detailParts.Add(string.Create(CultureInfo.InvariantCulture, $"{probe.UnpushedCommitCount} unpushed"));
                        }
                    }
                    else if (gitStatus is not null)
                    {
                        if (gitStatus.Ahead > 0)
                        {
                            detailParts.Add(string.Create(CultureInfo.InvariantCulture, $"+{gitStatus.Ahead} ahead"));
                        }

                        if (gitStatus.Behind > 0)
                        {
                            detailParts.Add(string.Create(CultureInfo.InvariantCulture, $"-{gitStatus.Behind} behind"));
                        }
                    }
                }

                var lastActivity = ws.LastActivityAt ?? ws.CreatedAt;
                var inactiveDays = Math.Max(0, (int)(now - lastActivity).TotalDays);
                var ageHint = inactiveDays <= 0
                    ? AppLangResources.Get(AppLangResourceKind.WorkspaceInspectLastActivityToday)
                    : AppLangResources.Format(AppLangResourceKind.WorkspaceInspectLastActivityDays, inactiveDays);

                items.Add(new AwInspectWorkspaceItem(
                    WorkspaceId: ws.Id,
                    ProjectName: project.Name,
                    BranchName: ws.Branch ?? ws.Name,
                    FolderPath: ws.Path,
                    Status: status,
                    DiskUsageHint: detailParts.Count > 0 ? string.Join(" · ", detailParts) : null,
                    AgeHint: ageHint,
                    IsPinned: ws.IsPinned,
                    CanOpenFolder: exists,
                    CanRemove: !ws.IsPinned));
            }
        }

        return items;
    }

    private async Task<bool> RemoveInspectedWorkspaceAsync(AwInspectWorkspaceItem item, CancellationToken cancellationToken)
    {
        if (_disposed || item is null || !item.CanRemove)
        {
            return false;
        }

        Project? owningProject = null;
        ProjectWorkspace? targetWorkspace = null;
        foreach (var project in _projects.Projects)
        {
            var found = project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, item.WorkspaceId, StringComparison.Ordinal));
            if (found is not null)
            {
                owningProject = project;
                targetWorkspace = found;
                break;
            }
        }

        if (owningProject is null || targetWorkspace is null)
        {
            return false;
        }

        await CloseWorkspaceItemsAsync(owningProject, targetWorkspace.Id).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(owningProject.Path) && Directory.Exists(owningProject.Path))
        {
            var repoRoot = await _git.FindRepositoryRootAsync(owningProject.Path, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(repoRoot))
            {
                if (!string.IsNullOrWhiteSpace(targetWorkspace.Path) && Directory.Exists(targetWorkspace.Path))
                {
                    var force = item.Status == AwWorkspaceInspectStatus.Dirty;
                    _ = await _git.RemoveWorktreeAsync(repoRoot, targetWorkspace.Path, force: force, cancellationToken).ConfigureAwait(false);
                }

                _ = await _git.PruneWorktreesAsync(repoRoot, cancellationToken).ConfigureAwait(false);
            }
        }

        _projects.RemoveWorkspace(owningProject, targetWorkspace.Id);
        await _projects.FlushAsync().ConfigureAwait(false);

        RunOnUi(() =>
        {
            SyncFromProjectService();
            RefreshQuickJumpSources();
            NotifyStateChanged();
        });
        return true;
    }

    private void DisposeTrackedResources()
    {
        _fileTabStates.Clear();

        foreach (var key in _fileWatchHandles.Keys.ToList())
        {
            if (_fileWatchHandles.TryRemove(key, out var watch))
            {
                watch.Dispose();
            }
        }

        foreach (var key in _lspAttachments.Keys.ToList())
        {
            if (_lspAttachments.TryRemove(key, out var lsp))
            {
                lsp.Dispose();
            }
        }

        foreach (var key in _pluginSurfaces.Keys.ToList())
        {
            if (_pluginSurfaces.TryRemove(key, out var surface))
            {
                try
                {
                    surface.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }
        }

        foreach (var key in _agentSessions.Keys.ToList())
        {
            if (_agentSessions.TryRemove(key, out var session))
            {
                try
                {
                    session.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
                {
                }
            }
        }
    }

    private void RunOnUi(Action action)
    {
        var dispatcher = _platformServices.Dispatcher;
        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.Post(action);
    }

    private void NotifyStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private sealed class EmptyAgentScanner : IAgentScanner
    {
        public static readonly EmptyAgentScanner Instance = new();

        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class FallbackShellCommandBuilder : IShellCommandBuilder
    {
        public static readonly FallbackShellCommandBuilder Instance = new();

        public string Quote(string argument, ShellKind kind) => argument;

        public string Build(string executable, IEnumerable<string> arguments, ShellKind kind) =>
            string.Join(' ', arguments.Prepend(executable));

        public IReadOnlyList<string> Split(string commandLine) =>
            string.IsNullOrWhiteSpace(commandLine)
                ? []
                : commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private sealed class UnavailableAgentTransportFactory : IAwAgentTransportFactory
    {
        public static UnavailableAgentTransportFactory Instance { get; } = new();

        public IAwAgentTransport Create(string agentId) => new UnavailableAgentTransport(agentId);

        private sealed class UnavailableAgentTransport(string agentId) : IAwAgentTransport
        {
            public event Action<AcpRuntimeEvent>? EventReceived
            {
                add { }
                remove { }
            }

            public bool IsConnected => false;

            public string? SessionId => null;

            public int ProtocolVersion => AcpProtocolConstants.DefaultPreferredProtocolVersion;

            public string SourceLabel => string.Empty;

            public AcpSessionModeState? Modes => null;

            public AcpSessionModelState? Models => null;

            public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => [];

            public IReadOnlyList<AcpAvailableCommand> AvailableCommands => [];

            public Task<AcpSessionStartResult> StartAsync(
                AwAgentTransportStartRequest request,
                AcpSessionCallbacks callbacks,
                CancellationToken cancellationToken = default) =>
                Task.FromException<AcpSessionStartResult>(
                    new InvalidOperationException($"Agent CLI transport for '{agentId}' is not configured or installed."));

            public Task<AcpPromptResult> PromptAsync(
                string text,
                IReadOnlyList<AcpPromptAttachment>? attachments = null,
                Action? onPromptWritten = null,
                CancellationToken cancellationToken = default) =>
                Task.FromException<AcpPromptResult>(
                    new InvalidOperationException($"Agent CLI transport for '{agentId}' is not connected."));

            public Task CancelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class AwSandboxTerminalConnectionFactory(
        ISandboxManager sandboxes,
        Project project,
        ProjectWorkspace? workspace) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) =>
            new PendingSandboxTerminalConnection(sandboxes, project, workspace, spec, columns, rows);

        private sealed class PendingSandboxTerminalConnection : ITerminalConnection
        {
            private readonly ISandboxManager _sandboxes;
            private readonly Project _project;
            private readonly ProjectWorkspace? _workspace;
            private readonly LaunchSpec _spec;
            private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateBounded<ReadOnlyMemory<byte>>(
                new BoundedChannelOptions(256)
                {
                    SingleWriter = true,
                    SingleReader = true,
                    FullMode = BoundedChannelFullMode.Wait,
                });
            private readonly TaskCompletionSource<TerminalExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly CancellationTokenSource _cts = new();
            private readonly Lock _gate = new();
            private ITerminalConnection? _inner;
            private int _columns;
            private int _rows;
            private int _disposed;

            public PendingSandboxTerminalConnection(
                ISandboxManager sandboxes,
                Project project,
                ProjectWorkspace? workspace,
                LaunchSpec spec,
                int columns,
                int rows)
            {
                _sandboxes = sandboxes;
                _project = project;
                _workspace = workspace;
                _spec = spec;
                _columns = Math.Max(1, columns);
                _rows = Math.Max(1, rows);
                _ = Task.Run(ConnectAndPumpAsync);
            }

            public int ProcessId => Volatile.Read(ref _inner)?.ProcessId ?? 0;

            public Task<TerminalExit> Exited => _exited.Task;

            public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(
                [EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                while (await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (_output.Reader.TryRead(out var chunk))
                    {
                        yield return chunk;
                    }
                }
            }

            public async ValueTask WriteAsync(ReadOnlyMemory<byte> input, CancellationToken cancellationToken = default)
            {
                var inner = Volatile.Read(ref _inner);
                if (inner is not null)
                {
                    await inner.WriteAsync(input, cancellationToken).ConfigureAwait(false);
                }
            }

            public async ValueTask ResizeAsync(int columns, int rows, int pixelWidth, int pixelHeight)
            {
                lock (_gate)
                {
                    _columns = Math.Max(1, columns);
                    _rows = Math.Max(1, rows);
                }

                var inner = Volatile.Read(ref _inner);
                if (inner is not null)
                {
                    await inner.ResizeAsync(columns, rows, pixelWidth, pixelHeight).ConfigureAwait(false);
                }
            }

            public async ValueTask SignalAsync(TerminalSignal signal)
            {
                var inner = Volatile.Read(ref _inner);
                if (inner is not null)
                {
                    await inner.SignalAsync(signal).ConfigureAwait(false);
                }
                else if (signal is TerminalSignal.Kill or TerminalSignal.Hangup)
                {
                    await DisposeAsync().ConfigureAwait(false);
                }
            }

            public ValueTask<string?> GetForegroundProcessNameAsync()
            {
                var inner = Volatile.Read(ref _inner);
                return inner is not null ? inner.GetForegroundProcessNameAsync() : ValueTask.FromResult<string?>(null);
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                await _cts.CancelAsync().ConfigureAwait(false);
                var inner = Interlocked.Exchange(ref _inner, null);
                if (inner is not null)
                {
                    await inner.DisposeAsync().ConfigureAwait(false);
                }

                _ = _output.Writer.TryComplete();
                _ = _exited.TrySetResult(new TerminalExit(0, null));
                _cts.Dispose();
            }

            private async Task ConnectAndPumpAsync()
            {
                try
                {
                    var profile = _sandboxes.ResolveProfile(_project, _workspace);
                    var scopeLabel = _workspace is not null
                        ? $"worktree '{_workspace.DisplayName}'"
                        : $"project '{_project.Name}'";
                    WriteStatusLine($"[sandbox] Preparing {profile?.ProviderKind.ToString() ?? "sandbox"} for {scopeLabel}...");

                    var command = BuildCommand(_spec);
                    int cols;
                    int rows;
                    lock (_gate)
                    {
                        cols = _columns;
                        rows = _rows;
                    }

                    var exec = new SandboxExecSpec(
                        Command: command,
                        WorkingDirectory: _spec.WorkingDirectory ?? profile?.MountPolicy.ContainerWorkdir ?? "/workspace",
                        Environment: _spec.Environment);

                    var connection = await _sandboxes.AttachTerminalAsync(
                        _project,
                        _workspace,
                        exec,
                        cols,
                        rows,
                        onProgress: msg => WriteStatusLine($"[sandbox] {msg}"),
                        cancellationToken: _cts.Token).ConfigureAwait(false);

                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                        return;
                    }

                    Volatile.Write(ref _inner, connection);
                    WriteStatusLine("\x1b[32m[sandbox] Connected.\x1b[0m\r\n");

                    int latestCols;
                    int latestRows;
                    lock (_gate)
                    {
                        latestCols = _columns;
                        latestRows = _rows;
                    }

                    if (latestCols != cols || latestRows != rows)
                    {
                        await connection.ResizeAsync(latestCols, latestRows, 0, 0).ConfigureAwait(false);
                    }

                    await foreach (var chunk in connection.ReadOutputAsync(_cts.Token).ConfigureAwait(false))
                    {
                        _ = _output.Writer.TryWrite(chunk);
                    }

                    var exit = await connection.Exited.ConfigureAwait(false);
                    _ = _exited.TrySetResult(exit);
                }
                catch (OperationCanceledException)
                {
                    _ = _exited.TrySetResult(new TerminalExit(0, null));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    WriteStatusLine($"\x1b[31m[sandbox] Failed to start sandbox: {ex.Message}\x1b[0m");
                    _ = _exited.TrySetResult(new TerminalExit(1, null));
                }
                finally
                {
                    _ = _output.Writer.TryComplete();
                }
            }

            private void WriteStatusLine(string text)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                _ = _output.Writer.TryWrite(Encoding.UTF8.GetBytes($"\x1b[90m{text}\x1b[0m\r\n"));
            }

            private static IReadOnlyList<string> BuildCommand(LaunchSpec spec)
            {
                if (string.IsNullOrWhiteSpace(spec.FileName))
                {
                    return ["/bin/bash", "-l"];
                }

                var cmd = new List<string>(1 + spec.Arguments.Count) { spec.FileName };
                cmd.AddRange(spec.Arguments);
                return cmd;
            }
        }
    }
}
