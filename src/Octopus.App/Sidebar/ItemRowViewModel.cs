using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.Sidebar;

/// <summary>One row of the project panel: a terminal, an agent or a file.</summary>
public sealed partial class ItemRowViewModel : ObservableObject
{
    private readonly Action<ItemRowViewModel> _activate;
    private readonly Action<ItemRowViewModel, string> _rename;
    private readonly Func<ItemRowViewModel, Task> _restart;
    private readonly Action<ItemRowViewModel> _moveToNewGroup;
    private readonly Func<ItemRowViewModel, Task> _close;
    private readonly Action<string, bool>? _onChildrenExpandedChanged;
    private readonly Action<ItemRowViewModel, bool>? _setPinned;
    private readonly Action<ItemRowViewModel>? _moveToTop;
    private readonly Action<ItemRowViewModel>? _moveToBottom;
    private readonly Action? _resetAutoOrder;
    private readonly Func<Task>? _fetchBackWorkspace;
    private readonly Func<Task>? _removeWorkspace;
    private readonly Action<ItemRowViewModel>? _openInNewWindow;
    private readonly Action<string>? _revealDirectory;
    private readonly Action<string>? _copyText;

    public ItemRowViewModel(
        ProjectItem item,
        string? modelName,
        bool isActive,
        Action<ItemRowViewModel> activate,
        Action<ItemRowViewModel, string> rename,
        Func<ItemRowViewModel, Task> restart,
        Action<ItemRowViewModel> moveToNewGroup,
        Func<ItemRowViewModel, Task> close,
        Action<string, bool>? onChildrenExpandedChanged = null,
        Action<ItemRowViewModel, bool>? setPinned = null,
        Action<ItemRowViewModel>? moveToTop = null,
        Action<ItemRowViewModel>? moveToBottom = null,
        Action? resetAutoOrder = null,
        Func<Task>? fetchBackWorkspace = null,
        Func<Task>? removeWorkspace = null,
        Action<ItemRowViewModel>? openInNewWindow = null,
        Action<string>? revealDirectory = null,
        Action<string>? copyText = null)
    {
        Item = item;
        ModelName = modelName;
        IsActive = isActive;
        _activate = activate;
        _rename = rename;
        _restart = restart;
        _moveToNewGroup = moveToNewGroup;
        _close = close;
        _onChildrenExpandedChanged = onChildrenExpandedChanged;
        _setPinned = setPinned;
        _moveToTop = moveToTop;
        _moveToBottom = moveToBottom;
        _resetAutoOrder = resetAutoOrder;
        _fetchBackWorkspace = fetchBackWorkspace;
        _removeWorkspace = removeWorkspace;
        _openInNewWindow = openInNewWindow;
        _revealDirectory = revealDirectory;
        _copyText = copyText;
    }

    public ProjectItem Item { get; }
    public string Id => Item.Id;
    public string Title => Item.DisplayTitle;
    public string? AgentId => Item.AgentId;
    public bool IsAgent => Item.Kind == ProjectItemKind.Agent;
    public bool IsTerminal => Item.Kind == ProjectItemKind.Terminal;
    public bool IsFile => Item.Kind == ProjectItemKind.File;
    public bool IsPlugin => Item.Kind == ProjectItemKind.Plugin;
    public bool IsWebPreview => Item.Kind == ProjectItemKind.WebPreview;
    public bool CanRestart => Item.Kind != ProjectItemKind.File;
    public string? ModelName { get; }
    public bool HasModel => !string.IsNullOrEmpty(ModelName);

    /// <summary>
    /// The directory this session runs in (its own, its workspace's or the project's), resolved when the row was built.
    /// Null when nothing is known; may point at another computer when <see cref="IsWorkingDirectoryLocal"/> is false.
    /// </summary>
    public string? WorkingDirectoryPath { get; set; }
    /// <summary>False when the directory is inside a sandbox or on another computer: it cannot be revealed or copied usefully here.</summary>
    public bool IsWorkingDirectoryLocal { get; set; }
    public bool HasWorkingDirectory => IsWorkingDirectoryLocal && !string.IsNullOrWhiteSpace(WorkingDirectoryPath)
        && Item.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent;
    public bool CanRevealWorkingDirectory => HasWorkingDirectory && _revealDirectory is not null;
    public bool CanCopyWorkingDirectory => HasWorkingDirectory && _copyText is not null;

    /// <summary>The full row title for the hover tip; agent and terminal rows add their model and working directory.</summary>
    public string TitleTip
    {
        get
        {
            var tip = Title;
            if (Item.Kind is ProjectItemKind.Agent or ProjectItemKind.Terminal)
            {
                if (HasModel) tip += "\n" + ModelName;
                if (!string.IsNullOrWhiteSpace(WorkingDirectoryPath)) tip += "\n" + WorkingDirectoryPath;
            }
            return tip;
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFocusedWorking), nameof(IsBackgroundWorking))]
    public partial bool IsActive { get; set; }
    [ObservableProperty] public partial bool IsRenaming { get; set; }
    /// <summary>The agent is working on a turn.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFocusedWorking), nameof(IsBackgroundWorking))]
    public partial bool IsWorking { get; set; }
    /// <summary>The agent stopped to ask the user (a question, a permission request): a yellow dot.</summary>
    [ObservableProperty] public partial bool IsWaiting { get; set; }
    /// <summary>The agent's turn failed: a red dot.</summary>
    [ObservableProperty] public partial bool HasError { get; set; }
    /// <summary>A turn finished while the user was elsewhere: a green dot until the tab is viewed.</summary>
    [ObservableProperty] public partial bool IsDone { get; set; }
    public bool NeedsAttention => IsWaiting || HasError;
    /// <summary>Tier 1: the currently focused session is actively working.</summary>
    public bool IsFocusedWorking => IsWorking && IsActive;
    /// <summary>Tier 2: a non-focused session is quietly working in the background (rendered with a calm bar, no spinner).</summary>
    public bool IsBackgroundWorking => IsWorking && !IsActive;
    public string BackgroundWorkingTip => AppLangResources.Get(AppLangResourceKind.SidebarBackgroundWorkingTip);
    /// <summary>The subagents the session started (Claude Code's Agent tool); null for an item that never had one.</summary>
    [ObservableProperty] public partial SubagentListViewModel? Subagents { get; set; }

    /// <summary>Agent sessions directly spawned by this item via Octopus multi-agent collaboration (Scheme C compact sub-rows).</summary>
    public ObservableCollection<ItemRowViewModel> SpawnedChildren { get; } = [];
    public bool HasSpawnedChildren => SpawnedChildren.Count > 0;
    public int SpawnedChildrenCount => SpawnedChildren.Count;
    public bool IsSpawnedChild => !string.IsNullOrEmpty(Item.ParentItemId);

    /// <summary>True when this row sits at the top level of the project sidebar (not nested under a parent row in this project).</summary>
    [ObservableProperty] public partial bool IsTopLevel { get; set; }

    /// <summary>True when this row can be manually reordered or pinned in the sidebar.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResetAutoOrder))]
    [NotifyCanExecuteChangedFor(nameof(TogglePinCommand), nameof(ResetAutoOrderCommand))]
    public partial bool CanReorder { get; set; }

    /// <summary>True when this top-level session is pinned to the top of its project's sidebar.</summary>
    [ObservableProperty] public partial bool IsPinned { get; set; }

    /// <summary>True while this session is currently open in a standalone detached window.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OpenInNewWindowTooltip))]
    public partial bool IsDetachedWindow { get; set; }

    public bool CanOpenInNewWindow => _openInNewWindow is not null;

    public string OpenInNewWindowTooltip => AppLangResources.Get(
        IsDetachedWindow ? AppLangResourceKind.FocusDetachedWindow : AppLangResourceKind.OpenInNewWindow);

    /// <summary>True when the owning project is currently using manual session ordering.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanResetAutoOrder))]
    [NotifyCanExecuteChangedFor(nameof(ResetAutoOrderCommand))]
    public partial bool IsManualOrder { get; set; }

    /// <summary>True when this row can move up to the top of its workspace and pin tier.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveToTopCommand))]
    public partial bool CanMoveToTop { get; set; }

    /// <summary>True when this row can move down to the bottom of its workspace and pin tier.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MoveToBottomCommand))]
    public partial bool CanMoveToBottom { get; set; }

    public bool CanResetAutoOrder => CanReorder && IsManualOrder;
    /// <summary>True when this row is rendered inside a branch worktree group (suppresses redundant <c>wt</c> / branch badges).</summary>
    public bool IsInsideWorktreeGroup { get; set; }
    public string? IsolationBadge => Item.CollabIsolation switch
    {
        "worktree" when !IsInsideWorktreeGroup && !HasShortBranch => "wt",
        "read_only" => "ro",
        _ => null,
    };
    public bool HasIsolationBadge => !string.IsNullOrEmpty(IsolationBadge) && !HasHostBadge;

    /// <summary>The other computer this session runs on, shown in the secondary meta line (design/29).</summary>
    public string? HostBadge { get; set; }
    public bool HasHostBadge => !string.IsNullOrEmpty(HostBadge);
    public bool IsCloudHost { get; set; }
    public LucideIconKind HostIconKind => IsCloudHost ? LucideIconKind.Cloud : LucideIconKind.Monitor;
    public string? HostBadgeTip { get; set; }

    /// <summary>Compact branch label (<c>agy-8097</c> for <c>collab/agy-8097</c>) shown on the secondary meta line when nested outside a worktree group.</summary>
    public string? ShortBranchLabel { get; set; }
    public string? FullBranchTip { get; set; }
    public bool HasShortBranch => !string.IsNullOrEmpty(ShortBranchLabel);

    /// <summary>Sync/fetch lifecycle text for cross-device worktree sessions (e.g. 已取回, 已合入, 远端已删).</summary>
    public string? SyncStatusText { get; set; }
    public bool HasSyncStatus => !string.IsNullOrEmpty(SyncStatusText);
    public bool IsSyncSuccess { get; set; }
    public bool IsSyncWarning { get; set; }
    public bool IsSyncDanger { get; set; }

    /// <summary>Where the work came from when another session (on another computer) delegated it (<c>来自 MacBook</c>). Never shown for self-origin.</summary>
    public string? OriginText { get; set; }
    public string? OriginTip { get; set; }
    public bool HasOrigin => !string.IsNullOrEmpty(OriginText);

    /// <summary>True when the progressive 2nd compact meta line should render (cross-device host, branch, origin or sync state).</summary>
    public bool HasMetaLine => HasHostBadge || HasShortBranch || HasOrigin || HasSyncStatus;

    /// <summary>Model badge stays off the primary title line when a progressive 2nd meta line is shown so titles never squeeze down to 3 chars.</summary>
    public bool ShowInlineModel => HasModel && !HasMetaLine && !HasSpawnedChildren;
    public bool IsTunnelModel => Item.Launch?.BackendRef is { Length: > 0 } r && AgentBackendRefs.TryParseTunnel(r, out _);

    public bool CanFetchBackWorkspace => _fetchBackWorkspace is not null;
    public bool CanRemoveWorkspace => _removeWorkspace is not null;
    public string FetchBackWorkspaceLabel => AppLangResources.Get(AppLangResourceKind.SidebarFetchBackWorkspace);
    public string RemoveWorkspaceLabel => AppLangResources.Get(AppLangResourceKind.SidebarRemoveDelegatedWorkspace);
    public bool HasWaitingChild => SpawnedChildren.Any(c => c.IsWaiting || c.HasWaitingChild);
    public bool ShowSpawnedChildren => HasSpawnedChildren && IsChildrenExpanded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSpawnedChildren))]
    public partial bool IsChildrenExpanded { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPeerThreads))]
    public partial int ActivePeerThreadCount { get; set; }
    public bool HasPeerThreads => ActivePeerThreadCount > 0;

    public bool IsActiveOrHasActiveChild => IsActive || SpawnedChildren.Any(c => c.IsActiveOrHasActiveChild);

    public void AddSpawnedChild(ItemRowViewModel child)
    {
        SpawnedChildren.Add(child);
        NotifyChildrenChanged();
    }

    /// <summary>This row or any row nested under it is working right now.</summary>
    public bool IsWorkingOrHasWorkingChild => IsWorking || SpawnedChildren.Any(c => c.IsWorkingOrHasWorkingChild);

    /// <summary>
    /// Puts the children that are running (or have a running child of their own) first, at every depth; the rest keep
    /// their order. Meant for a freshly built row that is not shown yet, so the list is rewritten without moves.
    /// </summary>
    public void SortChildrenRunningFirst()
    {
        if (SpawnedChildren.Count == 0) return;
        foreach (var child in SpawnedChildren)
        {
            child.SortChildrenRunningFirst();
        }
        if (SpawnedChildren.Count < 2) return;
        var sorted = SpawnedChildren.OrderByDescending(c => c.IsWorkingOrHasWorkingChild).ToList();
        if (sorted.SequenceEqual(SpawnedChildren)) return;
        SpawnedChildren.Clear();
        foreach (var child in sorted)
        {
            SpawnedChildren.Add(child);
        }
    }

    public void NotifyChildrenChanged()
    {
        OnPropertyChanged(nameof(HasSpawnedChildren));
        OnPropertyChanged(nameof(SpawnedChildrenCount));
        _shownWaitingChild = HasWaitingChild;
        OnPropertyChanged(nameof(HasWaitingChild));
        OnPropertyChanged(nameof(ShowSpawnedChildren));
    }

    private bool? _shownWaitingChild;

    /// <summary>
    /// Says <see cref="HasWaitingChild"/> changed only when it did since it was last said: a collab refresh walks every
    /// row of the sidebar, and telling each one that all of its child properties changed re-ran every binding on them.
    /// </summary>
    public void RefreshWaitingChild()
    {
        var now = HasWaitingChild;
        if (_shownWaitingChild == now) return;
        _shownWaitingChild = now;
        OnPropertyChanged(nameof(HasWaitingChild));
    }

    public void RefreshActiveRecursive(string? activeItemId)
    {
        IsActive = Id == activeItemId;
        foreach (var child in SpawnedChildren)
        {
            child.RefreshActiveRecursive(activeItemId);
        }
    }

    public ItemRowViewModel? FindRecursive(string itemId)
    {
        if (Id == itemId) return this;
        foreach (var child in SpawnedChildren)
        {
            if (child.FindRecursive(itemId) is { } found) return found;
        }
        return null;
    }

    public void RefreshTitle()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(TitleTip));
    }

    public void Show(Activity.ItemActivity activity)
    {
        IsWorking = activity == Activity.ItemActivity.Working;
        IsWaiting = activity == Activity.ItemActivity.Waiting;
        HasError = activity == Activity.ItemActivity.Error;
        IsDone = activity == Activity.ItemActivity.Done;
        OnPropertyChanged(nameof(NeedsAttention));
    }

    [RelayCommand] private void Activate() => _activate(this);
    [RelayCommand] private void BeginRename() => IsRenaming = true;
    [RelayCommand] private Task RestartAsync() => _restart(this);
    [RelayCommand] private void MoveToNewGroup() => _moveToNewGroup(this);
    [RelayCommand] private void OpenInNewWindow() => _openInNewWindow?.Invoke(this);
    [RelayCommand(CanExecute = nameof(CanReorder))] private void TogglePin() => _setPinned?.Invoke(this, !IsPinned);
    [RelayCommand(CanExecute = nameof(CanMoveToTop))] private void MoveToTop() => _moveToTop?.Invoke(this);
    [RelayCommand(CanExecute = nameof(CanMoveToBottom))] private void MoveToBottom() => _moveToBottom?.Invoke(this);
    [RelayCommand(CanExecute = nameof(CanResetAutoOrder))] private void ResetAutoOrder() => _resetAutoOrder?.Invoke();
    [RelayCommand] private Task CloseAsync() => _close(this);
    [RelayCommand(CanExecute = nameof(CanRevealWorkingDirectory))]
    private void RevealWorkingDirectory()
    {
        if (WorkingDirectoryPath is { Length: > 0 } path) _revealDirectory?.Invoke(path);
    }

    [RelayCommand(CanExecute = nameof(CanCopyWorkingDirectory))]
    private void CopyWorkingDirectoryPath()
    {
        if (WorkingDirectoryPath is { Length: > 0 } path) _copyText?.Invoke(path);
    }
    [RelayCommand] private Task FetchBackWorkspaceAsync() => _fetchBackWorkspace is null ? Task.CompletedTask : _fetchBackWorkspace();
    [RelayCommand] private Task RemoveWorkspaceAsync() => _removeWorkspace is null ? Task.CompletedTask : _removeWorkspace();
    [RelayCommand]
    private void ToggleChildrenExpanded()
    {
        IsChildrenExpanded = !IsChildrenExpanded;
        _onChildrenExpandedChanged?.Invoke(Id, IsChildrenExpanded);
    }

    public void CommitRename(string title)
    {
        IsRenaming = false;
        _rename(this, title);
    }
}
