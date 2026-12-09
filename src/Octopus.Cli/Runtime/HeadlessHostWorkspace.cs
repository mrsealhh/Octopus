using System.Collections.Concurrent;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Settings;
using Octopus.Core.Terminals;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.Cli.Runtime;

/// <summary>
/// Pure .NET implementation of <see cref="IHostWorkspace"/> for the CLI daemon (design/cli/01 §1.2).
/// Serves local projects, PTY terminal &amp; coding-agent sessions, files, folder browsing, and git operations
/// without any Avalonia, Skia, or UI-thread dependency.
/// </summary>
internal sealed class HeadlessHostWorkspace : IHostWorkspace, IAsyncDisposable
{
    private const long MaxUploadBytes = 20 * 1024 * 1024;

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
    private readonly string _uploadRoot = Path.Combine(Path.GetTempPath(), "octopus-cli-uploads", Guid.NewGuid().ToString("N")[..8]);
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
        IConfigBackupService? configBackup = null)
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
        _conversations.ActivityChanged += OnConversationActivityChanged;
        _conversations.TitleChanged += OnConversationTitleChanged;
    }

    public int SessionCount => _sessions.Count + _conversations.Count;
    public int ActiveSessionCount => _sessions.ActiveCount + _conversations.ActiveCount;

    public HostInfoMessage Info => new()
    {
        Name = ResolveDeviceName(),
        Os = OperatingSystem.IsMacOS() ? "macos" : OperatingSystem.IsWindows() ? "windows" : "linux",
        AppVersion = CliBuildInfo.VersionString,
        Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
    };

    public event Action? Changed;
    public event Action? AgentCatalogChanged;
    public event Action<ItemMessage>? ItemChanged;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var loaded = await _projectsStore.LoadAsync(cancellationToken).ConfigureAwait(false);
        lock (_projectsGate)
        {
            _projects = [.. loaded.Projects];
        }

        try
        {
            _scannedAgents = await _scanner.ScanAsync(cancellationToken).ConfigureAwait(false);
            AgentCatalogChanged?.Invoke();
        }
        catch
        {
            _scannedAgents = new AgentScanResult();
        }
    }

    public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync()
    {
        lock (_projectsGate)
        {
            IReadOnlyList<ProjectMessage> list = [.. _projects.Select(ToProjectMessage)];
            return Task.FromResult(list);
        }
    }

    public async Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request)
    {
        if (string.IsNullOrWhiteSpace(request.Path))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Project path is required.");
        }

        var fullPath = Path.GetFullPath(request.Path.Trim());
        if (!Directory.Exists(fullPath))
        {
            throw new RemoteException(RemoteMethods.NotFound, $"Directory does not exist: {fullPath}");
        }

        Project project;
        var added = false;
        lock (_projectsGate)
        {
            var existing = _projects.FirstOrDefault(p => PathsEqual(p.Path, fullPath));
            if (existing is not null)
            {
                project = existing;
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
            var project = _projects.FirstOrDefault(p => p.Id == projectId)
                ?? throw new RemoteException(RemoteMethods.NotFound, $"Project not found: {projectId}");
            IReadOnlyList<ItemMessage> items = [.. project.Items.Select(ToItemMessage)];
            return Task.FromResult(items);
        }
    }

    public async Task<ItemMessage> CreateItemAsync(CreateItemMessage request)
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
        lock (_projectsGate)
        {
            var project = _projects.FirstOrDefault(p => p.Id == request.ProjectId)
                ?? throw new RemoteException(RemoteMethods.NotFound, $"Project not found: {request.ProjectId}");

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

                item = new ProjectItem
                {
                    Id = Guid.NewGuid().ToString("N")[..12],
                    Kind = ProjectItemKind.Agent,
                    Title = string.IsNullOrWhiteSpace(request.Title) ? (agent?.Name ?? request.AgentId!) : request.Title.Trim(),
                    AgentId = request.AgentId,
                    Surface = requestedSurface,
                    Launch = new AgentLaunchOptions
                    {
                        Model = request.Model,
                        Effort = request.Effort,
                        Permission = request.Permission,
                        Prompt = string.IsNullOrWhiteSpace(request.Prompt) ? null : request.Prompt.Trim(),
                        Surface = requestedSurface,
                    },
                };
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
        var message = ToItemMessage(item);
        Changed?.Invoke();
        ItemChanged?.Invoke(message);
        return message;
    }

    public async Task RemoveItemAsync(string itemId)
    {
        var removed = false;
        lock (_projectsGate)
        {
            foreach (var project in _projects)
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
            var (_, item) = FindItemLocked(itemId);
            item.Title = string.IsNullOrWhiteSpace(title) ? item.Title : title.Trim();
            message = ToItemMessage(item);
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
            var models = capabilities.Model?.Options ?? [];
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
            });
        }

        return result;
    }

    public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) =>
        AttachAsync(itemId, columns, rows, nativeSnapshot, claimSize, sink, resumeFrom: null);

    public Task<ISessionAttachment> AttachAsync(
        string itemId,
        int columns,
        int rows,
        bool nativeSnapshot,
        bool claimSize,
        ISessionSink sink,
        ulong? resumeFrom)
    {
        Project project;
        ProjectItem item;
        lock (_projectsGate)
        {
            (project, item) = FindItemLocked(itemId);
            if (IsGui(item))
            {
                throw new RemoteException(RemoteMethods.NotAllowed, "This item is a GUI conversation.");
            }
        }

        var session = _sessions.GetOrCreate(
            itemId,
            () => PlanItemLaunch(project, item),
            _terminalFactory,
            columns,
            rows);

        var attachment = session.Attach(columns, rows, claimSize, sink, resumeFrom);
        ItemChanged?.Invoke(ToItemMessage(item));
        return Task.FromResult(attachment);
    }

    public async Task RestartAsync(string itemId)
    {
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
        var resolved = EnsureAllowedPath(path);
        return Task.FromResult(File.Exists(resolved) || Directory.Exists(resolved));
    }

    public async Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length)
    {
        var resolved = EnsureAllowedPath(path);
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

    public Task<IDisposable> WatchAsync(string folder, Action changed)
    {
        var resolved = EnsureAllowedPath(folder);
        if (!Directory.Exists(resolved))
        {
            return Task.FromResult<IDisposable>(NoopDisposable.Instance);
        }

        var watcher = new FileSystemWatcher(resolved)
        {
            IncludeSubdirectories = false,
            EnableRaisingEvents = true,
        };
        FileSystemEventHandler handler = (_, _) => changed();
        RenamedEventHandler renamed = (_, _) => changed();
        watcher.Created += handler;
        watcher.Deleted += handler;
        watcher.Changed += handler;
        watcher.Renamed += renamed;
        return Task.FromResult<IDisposable>(watcher);
    }

    public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var sep = Path.DirectorySeparatorChar.ToString();
        var roots = DriveInfo.GetDrives()
            .Where(static d => d.IsReady)
            .Select(static d => new BrowseEntryMessage { Name = d.Name, Path = d.RootDirectory.FullName })
            .ToList();

        if (request.ListRoots && OperatingSystem.IsWindows())
        {
            return Task.FromResult(new BrowseFolderResultMessage
            {
                Path = "",
                Parent = null,
                Separator = sep,
                Home = home,
                Roots = roots,
                Entries = roots,
            });
        }

        var target = string.IsNullOrWhiteSpace(request.Path) ? home : Path.GetFullPath(request.Path.Trim());
        while (!Directory.Exists(target) && request.FallbackToParent)
        {
            var parent = Directory.GetParent(target);
            if (parent is null)
            {
                target = home;
                break;
            }
            target = parent.FullName;
        }

        if (!Directory.Exists(target))
        {
            throw new RemoteException(RemoteMethods.NotFound, $"Directory not found: {target}");
        }

        var entries = new List<BrowseEntryMessage>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(target).OrderBy(static d => d, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                entries.Add(new BrowseEntryMessage
                {
                    Name = name,
                    Path = dir,
                    IsHidden = name.StartsWith('.'),
                });
            }
        }
        catch (UnauthorizedAccessException)
        {
        }

        return Task.FromResult(new BrowseFolderResultMessage
        {
            Path = target,
            Parent = Directory.GetParent(target)?.FullName,
            Separator = sep,
            Home = home,
            Roots = roots,
            Entries = entries,
        });
    }

    public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request)
    {
        if (string.IsNullOrWhiteSpace(request.ParentPath) || string.IsNullOrWhiteSpace(request.Name))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Parent path and folder name are required.");
        }

        var combined = Path.GetFullPath(Path.Combine(request.ParentPath, request.Name.Trim()));
        Directory.CreateDirectory(combined);
        return Task.FromResult(combined);
    }

    public Task<string> GitAsync(string method, string arguments)
    {
        _ = _git;
        _ = method;
        _ = arguments;
        throw new RemoteException(RemoteProtocol.MethodNotFound, "Remote git RPC is not yet enabled on CLI daemon.");
    }

    public Task<IAcpAttachment> AttachConversationAsync(string itemId, Action<AcpUpdateMessage> updated)
    {
        var conversation = GetOrCreateConversation(itemId);
        return Task.FromResult(conversation.Attach(updated));
    }

    public Task<AcpHistoryMessage> ReadConversationHistoryAsync(AcpHistoryRequestMessage request)
    {
        var conversation = GetOrCreateConversation(request.ItemId);
        return Task.FromResult(conversation.ReadHistory(request));
    }

    public Task PromptAsync(AcpPromptMessage prompt) => PromptAsync(prompt, sender: null);

    public Task PromptAsync(AcpPromptMessage prompt, PromptSenderContext? sender)
    {
        _ = sender;
        var conversation = GetOrCreateConversation(prompt.ItemId);
        return conversation.EnqueuePromptAsync(prompt);
    }

    public Task CancelTurnAsync(string itemId) =>
        _conversations.Find(itemId)?.CancelTurnAsync() ?? Task.CompletedTask;

    public Task CancelTurnAsync(AcpCancelMessage request) => CancelTurnAsync(request.ItemId);

    public Task RespondAsync(AcpRespondMessage answer)
    {
        var conversation = GetOrCreateConversation(answer.ItemId);
        return conversation.RespondAsync(answer);
    }

    public Task SetConversationOptionAsync(AcpSetOptionMessage option)
    {
        var conversation = GetOrCreateConversation(option.ItemId);
        return conversation.SetOptionAsync(option);
    }

    public Task ManageQueueAsync(AcpQueueActionMessage action)
    {
        var conversation = GetOrCreateConversation(action.ItemId);
        return conversation.ManageQueueAsync(action);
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
        });
        _settings.Flush();

        if (!string.IsNullOrWhiteSpace(request.ToggleProviderId) && request.ToggleProviderEnabled is { } providerEnabled)
        {
            _providers?.SetEnabled(request.ToggleProviderId, providerEnabled);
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
                DefaultEffort = profile.Effort,
                Surface = profile.Surface?.ToString().ToLowerInvariant(),
                SupportsAcp = def.SupportsAcp,
            });
        }

        if (_providers is not null)
        {
            foreach (var p in _providers.ListProviders())
            {
                snapshot.Providers.Add(new HostProviderSummaryMessage
                {
                    Id = p.Id,
                    Name = p.Name,
                    Protocol = p.Protocol.ToString(),
                    BaseUrl = p.BaseUrl,
                    Enabled = p.Enabled,
                    HasSecret = providerSecrets.GetValueOrDefault(p.Id),
                    ModelCount = p.Models.Count,
                    AllowRemoteTunnel = p.AllowRemoteTunnel,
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
        try { if (Directory.Exists(_uploadRoot)) Directory.Delete(_uploadRoot, recursive: true); } catch { }
    }

    private LaunchSpec PlanItemLaunch(Project project, ProjectItem item)
    {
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
                return _planner.PlanAgent(command, project.Path, _settings.Current.Terminal.Shell);
            }
        }

        return _planner.PlanShell(project.Path, _settings.Current.Terminal.Shell);
    }

    private (Project Project, ProjectItem Item) FindItemLocked(string itemId)
    {
        foreach (var project in _projects)
        {
            var item = project.Items.FirstOrDefault(i => i.Id == itemId);
            if (item is not null) return (project, item);
        }
        throw new RemoteException(RemoteMethods.NotFound, $"Item not found: {itemId}");
    }

    private string EnsureAllowedPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "Empty path.");
        }

        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new RemoteException(RemoteProtocol.InvalidParams, e.Message);
        }

        var realFull = ResolveRealPath(full);
        List<string> projectRoots;
        lock (_projectsGate)
        {
            projectRoots = [.. _projects.Select(static p => p.Path)];
        }
        var allowed = projectRoots.Any(root => IsUnderDirectory(realFull, ResolveRealPath(root)));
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
    };

    private ItemMessage ToItemMessage(ProjectItem item)
    {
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

        return new ItemMessage
        {
            Id = item.Id,
            Kind = item.Kind == ProjectItemKind.Agent ? ItemKinds.Agent : ItemKinds.Terminal,
            Title = item.Title,
            AgentId = item.AgentId,
            Model = item.Launch?.Model,
            Effort = item.Launch?.Effort,
            Surface = isGui ? ItemSurfaces.Gui : ItemSurfaces.Terminal,
            IsRunning = isRunning,
            Activity = activity,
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

    private void OnConversationActivityChanged(string itemId)
    {
        ItemMessage? message = null;
        lock (_projectsGate)
        {
            foreach (var project in _projects)
            {
                var item = project.Items.FirstOrDefault(i => i.Id == itemId);
                if (item is not null)
                {
                    message = ToItemMessage(item);
                    break;
                }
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
        lock (_projectsGate)
        {
            foreach (var project in _projects)
            {
                var item = project.Items.FirstOrDefault(i => i.Id == itemId);
                if (item is not null)
                {
                    item.Title = title;
                    message = ToItemMessage(item);
                    break;
                }
            }
        }
        if (message is not null)
        {
            ItemChanged?.Invoke(message);
            _ = SaveProjectsAsync();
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
