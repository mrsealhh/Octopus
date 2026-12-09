using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Core.Common;
using Octopus.Core.Projects;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using TKCode.Arc;

namespace Octopus.Mobile.Projects;

/// <summary>One file or folder row inside the Files tab of <see cref="ProjectHubPage"/>.</summary>
public sealed partial class ProjectHubFileRowViewModel(RemoteFileEntry entry, Action<RemoteFileEntry> open) : ObservableObject
{
    public RemoteFileEntry Entry { get; } = entry;
    public string Name => Entry.Name;
    public bool IsDirectory => Entry.IsDirectory;

    [RelayCommand]
    private void Open() => open(Entry);
}

/// <summary>One uncommitted Git change row inside the Git tab of <see cref="ProjectHubPage"/>.</summary>
public sealed partial class ProjectHubChangeRowViewModel(RemoteChange change, Action<RemoteChange> open) : ObservableObject
{
    public RemoteChange Change { get; } = change;
    public string Name => Change.Name;
    public string KindLabel => MobileLangResources.Get(Change.Kind switch
    {
        RemoteChangeKind.Added => MobileLangResourceKind.ChangeKindAdded,
        RemoteChangeKind.Deleted => MobileLangResourceKind.ChangeKindDeleted,
        RemoteChangeKind.Renamed => MobileLangResourceKind.ChangeKindRenamed,
        RemoteChangeKind.Untracked => MobileLangResourceKind.ChangeKindUntracked,
        RemoteChangeKind.Conflicted => MobileLangResourceKind.ChangeKindConflicted,
        _ => MobileLangResourceKind.ChangeKindModified,
    });
    public string Subtitle => string.IsNullOrWhiteSpace(Change.Folder) ? KindLabel : $"{Change.Folder} · {KindLabel}";
    public string StatText => Change.Added is > 0 || Change.Removed is > 0
        ? $"+{Change.Added ?? 0} -{Change.Removed ?? 0}"
        : KindLabel;

    [RelayCommand]
    private void Open() => open(Change);
}

/// <summary>One branch worktree row inside the Branches tab of <see cref="ProjectHubPage"/>.</summary>
public sealed partial class ProjectHubWorkspaceRowViewModel : ObservableObject
{
    private readonly Action<RemoteBranchWorkspace> _openFiles;
    private readonly Action<RemoteBranchWorkspace> _openChanges;
    private readonly Func<ProjectHubWorkspaceRowViewModel, Task>? _fetchBack;
    private readonly Action<RemoteBranchWorkspace>? _remove;

    public ProjectHubWorkspaceRowViewModel(
        RemoteBranchWorkspace workspace,
        Action<RemoteBranchWorkspace> openFiles,
        Action<RemoteBranchWorkspace> openChanges,
        Func<ProjectHubWorkspaceRowViewModel, Task>? fetchBack = null,
        Action<RemoteBranchWorkspace>? remove = null)
    {
        Workspace = workspace;
        _openFiles = openFiles;
        _openChanges = openChanges;
        _fetchBack = fetchBack;
        _remove = remove;
    }

    public RemoteBranchWorkspace Workspace { get; }
    public string Title => Workspace.DisplayName;
    public string Subtitle => Workspace.HasTask
        ? $"{Workspace.TaskKey} · {Workspace.TaskTitle ?? Workspace.Path}"
        : Workspace.Path;
    public string? DeviceName => Workspace.DeviceHostName;
    public bool HasDevice => !string.IsNullOrWhiteSpace(DeviceName);
    public bool DeviceIsCloud => Workspace.DeviceIsCloud;
    public Avalonia.Media.Geometry DeviceIcon => DeviceIsCloud ? ArcIcons.Cloud : ArcIcons.Monitor;
    public string? SyncBadgeText => Workspace.ParsedSyncState switch
    {
        WorkspaceSyncState.Fetched => MobileLangResources.Get(MobileLangResourceKind.WorkspaceFetchedBadge),
        WorkspaceSyncState.Merged => MobileLangResources.Get(MobileLangResourceKind.WorkspaceMergedBadge),
        WorkspaceSyncState.Unfetched or WorkspaceSyncState.Active when HasDevice => MobileLangResources.Get(MobileLangResourceKind.WorkspacePendingFetchBadge),
        _ => null,
    };
    public bool HasSyncBadge => !string.IsNullOrWhiteSpace(SyncBadgeText);
    public bool IsSyncSuccess => Workspace.ParsedSyncState is WorkspaceSyncState.Fetched or WorkspaceSyncState.Merged;
    public bool CanFetchBack => _fetchBack is not null;
    public bool CanRemove => _remove is not null;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FetchBackLabel))]
    public partial bool IsFetchingBack { get; set; }
    public string FetchBackLabel => MobileLangResources.Get(
        IsFetchingBack ? MobileLangResourceKind.WorkspaceFetchingBack : MobileLangResourceKind.WorkspaceFetchBackAction);

    [RelayCommand]
    private void OpenFiles() => _openFiles(Workspace);

    [RelayCommand]
    private void OpenChanges() => _openChanges(Workspace);

    [RelayCommand]
    private Task FetchBackAsync() => _fetchBack is not null ? _fetchBack(this) : Task.CompletedTask;

    [RelayCommand]
    private void Remove() => _remove?.Invoke(Workspace);
}

/// <summary>
/// Unified mobile Project Hub (Mobile 2.0): brings a project's Sessions, Files, Git Changes, Branch Workspaces,
/// and SSH Tunnels into one cohesive tabbed workspace with lazy tab loading.
/// </summary>
public sealed partial class ProjectHubViewModel : ObservableObject, IDisposable
{
    public const int TabSessions = 0;
    public const int TabFiles = 1;
    public const int TabChanges = 2;
    public const int TabWorkspaces = 3;

    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly List<RemoteSession> _watchedSessions = [];
    private bool _filesLoaded;
    private bool _changesLoaded;
    private bool _disposed;

    public ProjectHubViewModel(RemoteProject project, IRemoteWorkspace workspace, INavigator navigator, int initialTab = TabSessions)
    {
        Project = project;
        _workspace = workspace;
        _navigator = navigator;
        TabLabels =
        [
            MobileLangResources.Get(MobileLangResourceKind.ProjectHubTabSessions),
            MobileLangResources.Get(MobileLangResourceKind.ProjectHubTabFiles),
            MobileLangResources.Get(MobileLangResourceKind.ProjectHubTabChanges),
            MobileLangResources.Get(MobileLangResourceKind.ProjectHubTabWorkspaces),
        ];
        project.Sessions.CollectionChanged += OnSessionsChanged;
        project.Workspaces.CollectionChanged += OnWorkspacesChanged;
        MobilePreferences.Current.Changed += OnPreferencesChanged;
        RebuildSessions();
        RebuildWorkspaces();
        SelectedTab = Math.Clamp(initialTab, TabSessions, TabWorkspaces);
        LoadForActiveTab();
    }

    public RemoteProject Project { get; }
    public string Title => Project.Name;
    public string Subtitle => $"{Project.Host.Name} · {Project.Path}";
    public string? DefaultBranch => Project.DefaultBranch;
    public bool HasDefaultBranch => !string.IsNullOrWhiteSpace(Project.DefaultBranch);
    public bool CanBrowseFiles => _workspace.SupportsFiles(Project.Host);
    public bool CanViewChanges => Project.IsGitRepository && _workspace.SupportsGit(Project.Host);
    public bool CanManageTunnels => _workspace.SupportsSshTunnels(Project.Host);

    public IReadOnlyList<string> TabLabels { get; }
    [ObservableProperty] public partial int SelectedTab { get; set; }
    public bool IsSessionsTab => SelectedTab == TabSessions;
    public bool IsFilesTab => SelectedTab == TabFiles;
    public bool IsChangesTab => SelectedTab == TabChanges;
    public bool IsWorkspacesTab => SelectedTab == TabWorkspaces;
    public bool ShowRefreshButton => IsFilesTab || IsChangesTab;
    public bool IsRefreshingTab => (IsFilesTab && IsLoadingFiles) || (IsChangesTab && IsLoadingChanges);

    private readonly BatchObservableCollection<SessionRowViewModel> _sessions = [];
    private readonly BatchObservableCollection<ProjectHubFileRowViewModel> _files = [];
    private readonly BatchObservableCollection<ProjectHubChangeRowViewModel> _changes = [];
    private readonly BatchObservableCollection<ProjectHubWorkspaceRowViewModel> _workspaces = [];

    public ObservableCollection<SessionRowViewModel> Sessions => _sessions;
    public ObservableCollection<ProjectHubFileRowViewModel> Files => _files;
    public ObservableCollection<ProjectHubChangeRowViewModel> Changes => _changes;
    public ObservableCollection<ProjectHubWorkspaceRowViewModel> Workspaces => _workspaces;

    [ObservableProperty] public partial bool IsLoadingFiles { get; private set; }
    [ObservableProperty] public partial bool IsLoadingChanges { get; private set; }
    [ObservableProperty] public partial bool IsCreatingSession { get; private set; }
    [ObservableProperty] public partial string? FilesError { get; private set; }
    [ObservableProperty] public partial string? ChangesError { get; private set; }
    [ObservableProperty] public partial string? SessionError { get; private set; }
    [ObservableProperty] public partial string? GitBranch { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorkspaceNotice))]
    public partial string? WorkspaceNotice { get; private set; }
    [ObservableProperty] public partial bool IsRemoveWorkspaceConfirmOpen { get; set; }
    [ObservableProperty] public partial bool IsRemovingWorkspace { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RemoveWorkspaceConfirmBody))]
    public partial bool IsForceRemoveWorkspaceRequired { get; private set; }
    private RemoteBranchWorkspace? _pendingRemoveWorkspace;
    private RemoteWorkspaceStatus? _pendingRemoveStatus;
    private string? _pendingRemoveWarning;
    private Task<RemoteWorkspaceStatus?>? _pendingRemovePreflightTask;

    public bool HasWorkspaceNotice => !string.IsNullOrWhiteSpace(WorkspaceNotice);
    public string RemoveWorkspaceConfirmBody
    {
        get
        {
            if (_pendingRemoveWorkspace is not { } ws) return "";
            if (!string.IsNullOrWhiteSpace(_pendingRemoveWarning)) return _pendingRemoveWarning!;
            if (HasPreflightRisk(ws, _pendingRemoveStatus)) return Remote.RemoteWorkspace.DescribeBlockedRemoval(ws, _pendingRemoveStatus);
            return MobileLangResources.Format(MobileLangResourceKind.WorkspaceRemoveConfirmBody, ws.DisplayName);
        }
    }

    public bool HasSessions => Sessions.Count > 0;
    public bool IsSessionsEmpty => Sessions.Count == 0;
    public MobileSessionSortOrder SessionSortOrder => MobilePreferences.Current.SessionSortOrder;
    public bool IsNewestFirst => SessionSortOrder == MobileSessionSortOrder.NewestFirst;
    public Avalonia.Media.Geometry SessionSortIcon => IsNewestFirst ? ArcIcons.ArrowDown : ArcIcons.ArrowUp;
    public string SessionSortLabel => MobileLangResources.Get(
        IsNewestFirst ? MobileLangResourceKind.SessionSortNewest : MobileLangResourceKind.SessionSortOldest);

    [RelayCommand]
    private void ToggleSessionSortOrder() =>
        MobilePreferences.Current.SessionSortOrder = IsNewestFirst
            ? MobileSessionSortOrder.OldestFirst
            : MobileSessionSortOrder.NewestFirst;
    public bool HasFiles => Files.Count > 0;
    public bool IsFilesEmpty => CanBrowseFiles && _filesLoaded && !IsLoadingFiles && !HasFilesError && Files.Count == 0;
    public bool HasFilesError => !string.IsNullOrWhiteSpace(FilesError);
    public bool HasChanges => Changes.Count > 0;
    public bool IsChangesClean => CanViewChanges && _changesLoaded && !IsLoadingChanges && !HasChangesError && Changes.Count == 0;
    public bool IsChangesNotRepo => !Project.IsGitRepository;
    public bool HasChangesError => !string.IsNullOrWhiteSpace(ChangesError);
    public bool HasSessionError => !string.IsNullOrWhiteSpace(SessionError);
    public bool HasWorkspaces => Workspaces.Count > 0;
    public bool IsWorkspacesEmpty => Workspaces.Count == 0;

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsSessionsTab));
        OnPropertyChanged(nameof(IsFilesTab));
        OnPropertyChanged(nameof(IsChangesTab));
        OnPropertyChanged(nameof(IsWorkspacesTab));
        OnPropertyChanged(nameof(ShowRefreshButton));
        OnPropertyChanged(nameof(IsRefreshingTab));
        LoadForActiveTab();
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    [RelayCommand]
    private void OpenFullFiles() => _navigator.ShowFiles(Project, Project.Path);

    [RelayCommand]
    private void OpenFullChanges() => _navigator.ShowChanges(Project, null);

    [RelayCommand]
    private void OpenHost() => _navigator.ShowHost(Project.Host);

    [RelayCommand]
    private void OpenTunnels() => _navigator.ShowTunnels(Project.Host);

    [RelayCommand]
    private async Task QuickNewTerminalAsync()
    {
        if (_disposed || IsCreatingSession) return;
        IsCreatingSession = true;
        SessionError = null;
        OnPropertyChanged(nameof(HasSessionError));
        try
        {
            var created = await _workspace.CreateSessionAsync(Project, new NewSessionRequest(null, null, null, null));
            if (!_disposed) _navigator.ShowSession(created);
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                SessionError = e.Message;
                OnPropertyChanged(nameof(HasSessionError));
            }
        }
        finally
        {
            IsCreatingSession = false;
        }
    }

    [RelayCommand]
    private Task RefreshActiveTabAsync()
    {
        if (IsFilesTab)
        {
            _filesLoaded = false;
            return LoadFilesAsync();
        }
        if (IsChangesTab)
        {
            _changesLoaded = false;
            return LoadChangesAsync();
        }
        return Task.CompletedTask;
    }

    private void LoadForActiveTab()
    {
        if (IsFilesTab && !_filesLoaded) _ = LoadFilesAsync();
        else if (IsChangesTab && !_changesLoaded) _ = LoadChangesAsync();
    }

    public async Task LoadFilesAsync()
    {
        if (_disposed || IsLoadingFiles) return;
        if (!CanBrowseFiles)
        {
            FilesError = MobileLangResources.Get(MobileLangResourceKind.FilesUnsupportedHost);
            OnPropertyChanged(nameof(HasFilesError));
            OnPropertyChanged(nameof(IsFilesEmpty));
            return;
        }
        IsLoadingFiles = true;
        FilesError = null;
        OnPropertyChanged(nameof(HasFilesError));
        OnPropertyChanged(nameof(IsFilesEmpty));
        OnPropertyChanged(nameof(IsRefreshingTab));
        try
        {
            var entries = await _workspace.ListFilesAsync(Project, Project.Path);
            if (_disposed) return;
            var count = Math.Min(entries.Count, 60);
            var nextFiles = new List<ProjectHubFileRowViewModel>(count);
            for (var i = 0; i < count; i++)
            {
                nextFiles.Add(new ProjectHubFileRowViewModel(entries[i], OpenFileEntry));
            }
            _files.ReplaceAll(nextFiles);
            _filesLoaded = true;
            OnPropertyChanged(nameof(HasFiles));
            OnPropertyChanged(nameof(IsFilesEmpty));
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                FilesError = e.Message;
                OnPropertyChanged(nameof(HasFilesError));
                OnPropertyChanged(nameof(IsFilesEmpty));
            }
        }
        finally
        {
            IsLoadingFiles = false;
            OnPropertyChanged(nameof(IsFilesEmpty));
            OnPropertyChanged(nameof(IsRefreshingTab));
        }
    }

    public async Task LoadChangesAsync()
    {
        if (_disposed || IsLoadingChanges) return;
        if (!Project.IsGitRepository) return;
        if (!CanViewChanges)
        {
            ChangesError = MobileLangResources.Get(MobileLangResourceKind.ChangesUnsupportedHost);
            OnPropertyChanged(nameof(HasChangesError));
            OnPropertyChanged(nameof(IsChangesClean));
            return;
        }
        IsLoadingChanges = true;
        ChangesError = null;
        OnPropertyChanged(nameof(HasChangesError));
        OnPropertyChanged(nameof(IsChangesClean));
        OnPropertyChanged(nameof(IsRefreshingTab));
        try
        {
            var status = await _workspace.GetChangesAsync(Project, null);
            if (_disposed) return;
            GitBranch = status.Branch ?? Project.DefaultBranch;
            List<ProjectHubChangeRowViewModel> nextChanges = [with(capacity: status.Changes.Count)];
            foreach (var change in status.Changes)
            {
                nextChanges.Add(new ProjectHubChangeRowViewModel(change, OpenChange));
            }
            _changes.ReplaceAll(nextChanges);
            _changesLoaded = true;
            OnPropertyChanged(nameof(HasChanges));
            OnPropertyChanged(nameof(IsChangesClean));
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                ChangesError = e.Message;
                OnPropertyChanged(nameof(HasChangesError));
                OnPropertyChanged(nameof(IsChangesClean));
            }
        }
        finally
        {
            IsLoadingChanges = false;
            OnPropertyChanged(nameof(IsChangesClean));
            OnPropertyChanged(nameof(IsRefreshingTab));
        }
    }

    private void OpenFileEntry(RemoteFileEntry entry)
    {
        if (entry.IsDirectory) _navigator.ShowFiles(Project, entry.Path);
        else _navigator.ShowFile(Project, entry.Path, Project.Name);
    }

    private void OpenChange(RemoteChange change)
    {
        if (change.IsDirectory) _navigator.ShowFiles(Project, change.FullPath);
        else _navigator.ShowDiff(Project, null, change);
    }

    private void OnSessionsChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildSessions();
    private void OnWorkspacesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildWorkspaces();

    private void OnPreferencesChanged()
    {
        if (_disposed) return;
        void Apply()
        {
            if (_disposed) return;
            OnPropertyChanged(nameof(SessionSortOrder));
            OnPropertyChanged(nameof(IsNewestFirst));
            OnPropertyChanged(nameof(SessionSortIcon));
            OnPropertyChanged(nameof(SessionSortLabel));
            RebuildSessions();
        }
        if (Avalonia.Application.Current is null || Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) Apply();
        else Avalonia.Threading.Dispatcher.UIThread.Post(Apply);
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RemoteSession.LastActivityAt)
            or nameof(RemoteSession.LastCompletedAt)
            or nameof(RemoteSession.CreatedAt)
            or nameof(RemoteSession.IsPinned)
            or nameof(RemoteSession.ParentItemId))
        {
            RebuildSessions();
        }
    }

    private void UnwatchSessions()
    {
        foreach (var s in _watchedSessions) s.PropertyChanged -= OnSessionPropertyChanged;
        _watchedSessions.Clear();
    }

    private void RebuildSessions()
    {
        UnwatchSessions();
        foreach (var row in _sessions) row.Dispose();
        foreach (var session in Project.Sessions)
        {
            session.PropertyChanged += OnSessionPropertyChanged;
            _watchedSessions.Add(session);
        }
        var orderedGroups = MobileSessionOrder.BuildOrderedGroups(Project.Sessions, MobilePreferences.Current.SessionSortOrder);
        List<SessionRowViewModel> next = [with(capacity: Project.Sessions.Count)];
        foreach (var group in orderedGroups)
        {
            next.Add(new SessionRowViewModel(group.Root, _navigator.ShowSession));
            foreach (var child in group.Children)
            {
                next.Add(new SessionRowViewModel(child, _navigator.ShowSession, isChildRow: true));
            }
        }
        _sessions.ReplaceAll(next);
        OnPropertyChanged(nameof(HasSessions));
        OnPropertyChanged(nameof(IsSessionsEmpty));
    }

    private void RebuildWorkspaces()
    {
        List<ProjectHubWorkspaceRowViewModel> next = [with(capacity: Project.Workspaces.Count)];
        foreach (var ws in Project.Workspaces)
        {
            next.Add(new ProjectHubWorkspaceRowViewModel(
                ws,
                OpenWorkspaceFiles,
                OpenWorkspaceChanges,
                fetchBack: ws.IsOnOtherDevice ? FetchBackWorkspaceAsync : null,
                remove: RequestRemoveWorkspace));
        }
        _workspaces.ReplaceAll(next);
        OnPropertyChanged(nameof(HasWorkspaces));
        OnPropertyChanged(nameof(IsWorkspacesEmpty));
    }

    private void OpenWorkspaceFiles(RemoteBranchWorkspace ws)
    {
        if (!TryResolveWorkspaceTarget(ws, out var targetProject, out var targetPath, out var error))
        {
            WorkspaceNotice = error;
            return;
        }
        WorkspaceNotice = null;
        _navigator.ShowFiles(targetProject, targetPath);
    }

    private void OpenWorkspaceChanges(RemoteBranchWorkspace ws)
    {
        if (!TryResolveWorkspaceTarget(ws, out var targetProject, out var targetPath, out var error))
        {
            WorkspaceNotice = error;
            return;
        }
        WorkspaceNotice = null;
        _navigator.ShowChanges(targetProject, targetPath);
    }

    private bool TryResolveWorkspaceTarget(
        RemoteBranchWorkspace ws,
        out RemoteProject targetProject,
        out string targetPath,
        out string? errorMessage)
    {
        targetPath = ws.Path;
        if (!ws.IsOnOtherDevice)
        {
            targetProject = Project;
            errorMessage = null;
            return true;
        }

        var targetHost = _workspace.Hosts.FirstOrDefault(h => string.Equals(h.Id, ws.DeviceHostId, StringComparison.Ordinal));
        var hostLabel = !string.IsNullOrWhiteSpace(ws.DeviceHostName) ? ws.DeviceHostName! : (targetHost?.Name ?? ws.DeviceHostId!);
        if (targetHost is null || !targetHost.IsOnline || !targetHost.IsPaired)
        {
            targetProject = Project;
            errorMessage = targetHost switch
            {
                { IsCloudHibernated: true } => $"{hostLabel} · {MobileLangResources.Get(MobileLangResourceKind.CloudHibernatedHint)}",
                { IsCloudTransitioning: true } => $"{hostLabel} · {MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting)}",
                { IsOnline: true, IsPaired: false } => $"{hostLabel} · {MobileLangResources.Get(MobileLangResourceKind.Pair)}",
                _ => $"{hostLabel} · {MobileLangResources.Get(MobileLangResourceKind.LinkOffline)}",
            };
            return false;
        }

        targetProject = targetHost.Projects.FirstOrDefault(p => p.Workspaces.Any(w =>
                string.Equals(w.Path, ws.Path, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(ws.Branch) && string.Equals(w.Branch, ws.Branch, StringComparison.Ordinal))))
            ?? targetHost.Projects.FirstOrDefault(p => string.Equals(p.Name, Project.Name, StringComparison.OrdinalIgnoreCase))
            ?? new RemoteProject(targetHost, Project.Id, Project.Name, ws.Path)
            {
                IsGitRepository = Project.IsGitRepository,
                DefaultBranch = ws.Branch ?? Project.DefaultBranch,
            };
        errorMessage = null;
        return true;
    }

    partial void OnIsRemoveWorkspaceConfirmOpenChanged(bool value)
    {
        if (!value) ClearPendingRemoveState();
    }

    private void ClearPendingRemoveState()
    {
        _pendingRemoveWorkspace = null;
        _pendingRemoveStatus = null;
        _pendingRemoveWarning = null;
        _pendingRemovePreflightTask = null;
        IsForceRemoveWorkspaceRequired = false;
    }

    private static bool HasUnfetchedRisk(RemoteBranchWorkspace ws, RemoteWorkspaceStatus? status) =>
        status is { HasAheadCommits: true }
        || (ws.IsOnOtherDevice && ws.ParsedSyncState is WorkspaceSyncState.Unfetched or WorkspaceSyncState.Active);

    private static bool HasPreflightRisk(RemoteBranchWorkspace ws, RemoteWorkspaceStatus? status) =>
        status is { HasSafetyRisks: true }
        || (ws.IsOnOtherDevice && ws.ParsedSyncState is WorkspaceSyncState.Unfetched or WorkspaceSyncState.Active);

    private void RequestRemoveWorkspace(RemoteBranchWorkspace ws)
    {
        _pendingRemoveWorkspace = ws;
        _pendingRemoveStatus = null;
        _pendingRemoveWarning = null;
        IsForceRemoveWorkspaceRequired = false;
        OnPropertyChanged(nameof(RemoveWorkspaceConfirmBody));
        IsRemoveWorkspaceConfirmOpen = true;
        _pendingRemovePreflightTask = PreflightRemoveWorkspaceAsync(ws);
    }

    private async Task<RemoteWorkspaceStatus?> PreflightRemoveWorkspaceAsync(RemoteBranchWorkspace ws)
    {
        try
        {
            var status = await _workspace.GetWorkspaceStatusAsync(Project, ws);
            if (!_disposed && ReferenceEquals(_pendingRemoveWorkspace, ws))
            {
                _pendingRemoveStatus = status;
                OnPropertyChanged(nameof(RemoveWorkspaceConfirmBody));
            }
            return status;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return null;
        }
    }

    [RelayCommand]
    private void CancelRemoveWorkspace()
    {
        IsRemoveWorkspaceConfirmOpen = false;
        ClearPendingRemoveState();
    }

    [RelayCommand]
    private async Task ConfirmRemoveWorkspaceAsync()
    {
        if (_disposed || IsRemovingWorkspace || _pendingRemoveWorkspace is not { } ws) return;
        IsRemovingWorkspace = true;
        WorkspaceNotice = null;
        try
        {
            if (!IsForceRemoveWorkspaceRequired)
            {
                if (_pendingRemovePreflightTask is { } preflight)
                {
                    await preflight;
                    _pendingRemovePreflightTask = null;
                }
                if (_disposed || !ReferenceEquals(_pendingRemoveWorkspace, ws)) return;

                if (HasUnfetchedRisk(ws, _pendingRemoveStatus))
                {
                    var warning = Remote.RemoteWorkspace.DescribeBlockedRemoval(ws, _pendingRemoveStatus);
                    _pendingRemoveWarning = warning;
                    IsForceRemoveWorkspaceRequired = true;
                    WorkspaceNotice = warning;
                    OnPropertyChanged(nameof(RemoveWorkspaceConfirmBody));
                    return;
                }

                await _workspace.RemoveWorkspaceAsync(Project, ws, force: false, deleteBranch: ws.IsDelegated);
            }
            else
            {
                await _workspace.RemoveWorkspaceAsync(Project, ws, force: true, deleteBranch: ws.IsDelegated);
            }
            IsRemoveWorkspaceConfirmOpen = false;
            ClearPendingRemoveState();
        }
        catch (WorkspaceRemovalBlockedException e)
        {
            _pendingRemoveStatus = e.Status ?? _pendingRemoveStatus;
            var warning = string.IsNullOrWhiteSpace(e.Message)
                ? Remote.RemoteWorkspace.DescribeBlockedRemoval(ws, _pendingRemoveStatus)
                : e.Message;
            _pendingRemoveWarning = warning;
            IsForceRemoveWorkspaceRequired = true;
            WorkspaceNotice = warning;
            IsRemoveWorkspaceConfirmOpen = true;
            OnPropertyChanged(nameof(RemoveWorkspaceConfirmBody));
        }
        catch (IOException e)
        {
            WorkspaceNotice = e.Message;
            IsRemoveWorkspaceConfirmOpen = false;
            ClearPendingRemoveState();
        }
        finally
        {
            IsRemovingWorkspace = false;
        }
    }

    private async Task FetchBackWorkspaceAsync(ProjectHubWorkspaceRowViewModel row)
    {
        if (row.IsFetchingBack) return;
        row.IsFetchingBack = true;
        WorkspaceNotice = null;
        try
        {
            var result = await _workspace.FetchBackWorkspaceAsync(Project, row.Workspace, commitDirty: true);
            WorkspaceNotice = result.Succeeded
                ? $"{MobileLangResources.Get(MobileLangResourceKind.WorkspaceFetchedBadge)}: {result.LocalBranch ?? row.Workspace.DisplayName}"
                : !string.IsNullOrWhiteSpace(result.Error)
                    ? result.Error
                    : $"{MobileLangResources.Get(MobileLangResourceKind.WorkspaceFetchBackAction)}: {MobileLangResources.Get(MobileLangResourceKind.StatusError)}";
        }
        finally
        {
            row.IsFetchingBack = false;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Project.Sessions.CollectionChanged -= OnSessionsChanged;
        Project.Workspaces.CollectionChanged -= OnWorkspacesChanged;
        MobilePreferences.Current.Changed -= OnPreferencesChanged;
        UnwatchSessions();
        foreach (var row in Sessions) row.Dispose();
        Sessions.Clear();
    }
}
