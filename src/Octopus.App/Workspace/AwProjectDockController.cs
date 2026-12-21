using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI.Svg;
using AwAUI.UI;
using Octopus.App.Services;
using Octopus.Core.Projects;

namespace Octopus.App.Workspace;

/// <summary>
/// Manages one project's multi-tab split <see cref="DockWorkspace"/> built on <c>AwA.Arc.Dock</c>:
/// open/activate/split-right/reorder/close tabs, preserve live agent view instances via <see cref="AwWarmAgentDocking"/>,
/// detach/reattach panes for standalone windows, and persist layout JSON.
/// 1:1 AwAUI counterpart of <c>ProjectDockController</c>.
/// </summary>
public sealed class AwProjectDockController : IDisposable
{
    private static readonly TimeSpan ResizeLayoutSaveDelay = TimeSpan.FromMilliseconds(250);

    private readonly Project _project;
    private readonly IProjectService? _projects;
    private readonly IAwTabContentRegistry _registry;
    private readonly AwCloseConfirmation _confirmation;
    private readonly Func<ProjectItem?>? _newTerminalFactory;
    private readonly Action<string?>? _onLayoutSaved;
    private readonly Dictionary<string, DockPane> _panes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Node> _detachedPlaceholders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deferredPaneIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _approvedClose = new(StringComparer.Ordinal);
    private readonly HashSet<string> _awaitingCloseReleases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _pendingCloseReleases = new(StringComparer.Ordinal);
    private bool _isProjectVisible = true;
    private readonly Lock _layoutSaveGate = new();
    private Timer? _resizeSaveTimer;
    private bool _resizeSavePending;
    private string? _lastSavedLayout;
    private bool _disposed;

    public AwProjectDockController(
        Project project,
        IAwTabContentRegistry registry,
        AwCloseConfirmation? confirmation = null,
        Func<ProjectItem?>? newTerminalFactory = null,
        AwWarmAgentDocking? warmDocking = null,
        IProjectService? projects = null,
        Action<string?>? onLayoutSaved = null)
    {
        _project = project ?? throw new ArgumentNullException(nameof(project));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _confirmation = confirmation ?? new AwCloseConfirmation(registry);
        _newTerminalFactory = newTerminalFactory;
        _projects = projects;
        _onLayoutSaved = onLayoutSaved;
        WarmDocking = warmDocking ?? new AwWarmAgentDocking();

        Workspace = new DockWorkspace
        {
            Root = new DockDocumentArea(new DockGroup(DockGroupKind.Document)),
        };

        foreach (var item in _project.Items)
        {
            if (!item.TabClosed)
            {
                CreatePaneForItem(item, deferContent: true);
            }
        }

        if (!string.IsNullOrWhiteSpace(_project.DockLayout))
        {
            var loaded = DockLayoutLoader.TryLoad(
                Workspace,
                _project.DockLayout,
                paneFactory: id =>
                {
                    var item = _project.Items.FirstOrDefault(i =>
                        !i.TabClosed && string.Equals(i.Id, id, StringComparison.Ordinal));
                    return item is not null ? CreatePaneForItem(item, deferContent: true) : null;
                },
                existingPanes: _panes);

            if (!loaded || Workspace.DocumentArea is null || !Workspace.AllGroups().Any())
            {
                Workspace.Root = new DockDocumentArea(new DockGroup(DockGroupKind.Document));
            }
        }

        foreach (var pane in _panes.Values)
        {
            if (pane.Group is not null)
            {
                continue;
            }

            var group = Workspace.DocumentArea?.FindFirstGroup() ?? Workspace.AllGroups().FirstOrDefault();
            if (group is not null)
            {
                group.AddPane(pane, activate: false);
            }
            else
            {
                Workspace.Root = new DockDocumentArea(new DockGroup(DockGroupKind.Document, pane));
            }
        }

        if (!string.IsNullOrWhiteSpace(_project.ActiveItemId)
            && _panes.TryGetValue(_project.ActiveItemId, out var savedActive))
        {
            Workspace.ActivatePane(savedActive);
        }
        else if (Workspace.ActivePane is null && _panes.Values.FirstOrDefault() is { } first)
        {
            Workspace.ActivatePane(first);
        }

        HydrateVisiblePanes();
        foreach (var group in Workspace.AllGroups())
        {
            SyncGroupWarmVisibility(group);
        }

        _lastSavedLayout = _project.DockLayout;

        Workspace.ActivePaneChanged += OnWorkspaceActivePaneChanged;
        Workspace.PaneClosing += OnWorkspacePaneClosing;
        Workspace.PaneClosed += OnWorkspacePaneClosed;
        Workspace.Changed += OnWorkspaceChanged;
    }

    public Project Project => _project;

    public DockWorkspace Workspace { get; }

    public AwWarmAgentDocking WarmDocking { get; }

    public DockPane? ActivePane => Workspace.ActivePane;

    public IReadOnlyDictionary<string, DockPane> Panes => _panes;

    public int PaneCount => _panes.Count;

    public int DeferredPaneCount => _deferredPaneIds.Count;

    public int GroupCount => Workspace.AllGroups().Count();

    public event EventHandler? Changed;

    public event EventHandler<DockPane?>? ActivePaneChanged;

    public bool IsPaneDeferred(string itemId) => _deferredPaneIds.Contains(itemId);

    public string SaveLayout() => DockLayoutSerializer.Serialize(Workspace);

    /// <summary>
    /// Materializes every deferred pane that is currently visible (active in its split group or the workspace's active pane).
    /// Non-visible background tabs stay as lightweight placeholders until activated.
    /// </summary>
    public void HydrateVisiblePanes()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var group in Workspace.AllGroups())
        {
            var visible = group.ActivePane ?? group.Panes.FirstOrDefault();
            if (visible is not null)
            {
                EnsurePaneHydrated(visible);
            }
        }

        if (Workspace.ActivePane is { } active)
        {
            EnsurePaneHydrated(active);
        }
    }

    /// <summary>Materializes a single deferred pane on demand; returns <see langword="true"/> if hydrated on this call.</summary>
    public bool HydratePane(DockPane pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        return !_disposed && EnsurePaneHydrated(pane);
    }

    public DockPane OpenItem(ProjectItem item, bool activate = true, DockGroup? targetGroup = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_project.Items.All(i => !string.Equals(i.Id, item.Id, StringComparison.Ordinal)))
        {
            _project.Items.Add(item);
        }

        item.TabClosed = false;

        if (_panes.TryGetValue(item.Id, out var existing))
        {
            if (activate)
            {
                EnsurePaneHydrated(existing, item);
                RestoreWarmContentIfNeeded(existing, item);
                ActivatePane(existing);
            }

            return existing;
        }

        var pane = CreatePaneForItem(item, deferContent: false);

        var group = targetGroup ?? Workspace.DocumentArea?.FindFirstGroup() ?? Workspace.AllGroups().FirstOrDefault();
        if (group is not null)
        {
            if (!activate && group.Panes.Count > 0)
            {
                group.AddPane(pane, activate: false);
            }
            else
            {
                Workspace.DockPane(pane, group, DockDropZone.Center, null);
            }
        }
        else
        {
            var area = new DockDocumentArea(new DockGroup(DockGroupKind.Document, pane));
            Workspace.Root = area;
        }

        if (activate)
        {
            ActivatePane(pane);
        }
        else if (item.Kind == ProjectItemKind.Agent)
        {
            EvictWarmViews(WarmDocking.MarkHidden(item.Id));
        }

        PersistLayoutNow();
        Changed?.Invoke(this, EventArgs.Empty);
        return pane;
    }

    public bool ActivateTab(string itemId)
    {
        if (!_panes.TryGetValue(itemId, out var pane))
        {
            return false;
        }

        return ActivatePane(pane);
    }

    public bool ActivatePane(DockPane pane)
    {
        ArgumentNullException.ThrowIfNull(pane);
        if (_disposed)
        {
            return false;
        }

        var item = _project.Items.FirstOrDefault(i => string.Equals(i.Id, pane.Id, StringComparison.Ordinal));
        EnsurePaneHydrated(pane, item);
        if (item is not null)
        {
            RestoreWarmContentIfNeeded(pane, item);
        }

        var activated = Workspace.ActivatePane(pane);
        _project.ActiveItemId = pane.Id;
        if (!activated)
        {
            SyncGroupWarmVisibility(pane.Group);
            Changed?.Invoke(this, EventArgs.Empty);
        }

        _registry.Find(pane.Id)?.FocusContent();
        return activated;
    }

    /// <summary>
    /// Propagates host project visibility to all hydrated panes in this dock controller so background projects
    /// pause streaming UI animations and layout listeners while inactive.
    /// </summary>
    public void SetProjectVisible(bool visible)
    {
        if (_disposed)
        {
            return;
        }

        _isProjectVisible = visible;

        foreach (var group in Workspace.AllGroups())
        {
            var front = group.ActivePane;
            foreach (var member in group.Panes)
            {
                if (_detachedPlaceholders.ContainsKey(member.Id))
                {
                    continue;
                }

                var isFront = ReferenceEquals(member, front);
                if (visible && isFront)
                {
                    EnsurePaneHydrated(member);
                }
                else if (_deferredPaneIds.Contains(member.Id))
                {
                    continue;
                }

                var shouldBeVisible = visible && isFront;
                _registry.Find(member.Id)?.SetHostVisible(shouldBeVisible);
            }
        }
    }

    /// <summary>
    /// Moves the target pane into a new split group on the right. When the pane is alone in its group,
    /// creates a new terminal via the configured factory and splits it to the right.
    /// </summary>
    public bool SplitRight(string? paneId = null)
    {
        var pane = !string.IsNullOrEmpty(paneId) && _panes.TryGetValue(paneId, out var byId)
            ? byId
            : Workspace.ActivePane;
        if (pane is null)
        {
            return false;
        }

        var group = Workspace.FindGroupContaining(pane);
        if (group is null)
        {
            return false;
        }

        if (group.Panes.Count > 1)
        {
            var split = Workspace.SplitGroup(group, pane, DockDropZone.Right, 0.5);
            if (split)
            {
                HydrateVisiblePanes();
                ActivatePane(pane);
            }

            return split;
        }

        var created = _newTerminalFactory?.Invoke();
        if (created is null)
        {
            return false;
        }

        var newPane = OpenItem(created, activate: false, targetGroup: group);
        var ok = Workspace.SplitGroup(group, newPane, DockDropZone.Right, 0.5);
        if (ok)
        {
            ActivatePane(newPane);
        }

        return ok;
    }

    /// <summary>
    /// Moves the target pane into a new split group below. When the pane is alone in its group,
    /// creates a new terminal via the configured factory and splits it downward.
    /// </summary>
    public bool SplitDown(string? paneId = null)
    {
        var pane = !string.IsNullOrEmpty(paneId) && _panes.TryGetValue(paneId, out var byId)
            ? byId
            : Workspace.ActivePane;
        if (pane is null)
        {
            return false;
        }

        var group = Workspace.FindGroupContaining(pane);
        if (group is null)
        {
            return false;
        }

        if (group.Panes.Count > 1)
        {
            var split = Workspace.SplitGroup(group, pane, DockDropZone.Bottom, 0.5);
            if (split)
            {
                HydrateVisiblePanes();
                ActivatePane(pane);
            }

            return split;
        }

        var created = _newTerminalFactory?.Invoke();
        if (created is null)
        {
            return false;
        }

        var newPane = OpenItem(created, activate: false, targetGroup: group);
        var ok = Workspace.SplitGroup(group, newPane, DockDropZone.Bottom, 0.5);
        if (ok)
        {
            ActivatePane(newPane);
        }

        return ok;
    }

    public bool SelectTab(int oneBasedNumber)
    {
        var group = Workspace.ActivePane is { } active ? Workspace.FindGroupContaining(active) : Workspace.AllGroups().FirstOrDefault();
        if (group is null || oneBasedNumber < 1 || oneBasedNumber > group.Panes.Count)
        {
            return false;
        }

        return ActivatePane(group.Panes[oneBasedNumber - 1]);
    }

    public bool CycleTab(int delta)
    {
        var active = Workspace.ActivePane;
        if (active is null)
        {
            return false;
        }

        var group = Workspace.FindGroupContaining(active);
        if (group is null || group.Panes.Count < 2)
        {
            return false;
        }

        var idx = group.IndexOf(active);
        if (idx < 0)
        {
            return false;
        }

        var next = (idx + delta + group.Panes.Count) % group.Panes.Count;
        return ActivatePane(group.Panes[next]);
    }

    public async Task<bool> CloseTabAsync(string itemId, bool force = false)
    {
        if (!_panes.TryGetValue(itemId, out var pane))
        {
            return false;
        }

        if (!force && !await _confirmation.ConfirmCloseTabAsync(itemId).ConfigureAwait(false))
        {
            return false;
        }

        _approvedClose.Add(itemId);
        _awaitingCloseReleases.Add(itemId);
        Task? releaseTask = null;
        try
        {
            var closed = Workspace.ClosePane(pane, force: true);
            if (!closed)
            {
                _approvedClose.Remove(itemId);
                return false;
            }

            _pendingCloseReleases.Remove(itemId, out releaseTask);
        }
        finally
        {
            _awaitingCloseReleases.Remove(itemId);
            if (releaseTask is null)
            {
                _pendingCloseReleases.Remove(itemId);
            }
        }

        if (releaseTask is not null)
        {
            await releaseTask.ConfigureAwait(false);
        }

        return true;
    }

    public Task<bool> CloseActiveAsync(bool force = false) =>
        Workspace.ActivePane is { } active
            ? CloseTabAsync(active.Id, force)
            : Task.FromResult(false);

    /// <summary>
    /// Hands a live view node for <paramref name="itemId"/> to a standalone detached window and swaps
    /// <paramref name="placeholder"/> into the dock pane. Prefers <see cref="IAwTabContent.CreateView"/>
    /// when a factory is registered so the detached window mounts a fresh <see cref="Component"/> bound
    /// to the same live state/controller without colliding with the still-mounted main dock node.
    /// </summary>
    public Node? DetachToWindow(string itemId, Node placeholder)
    {
        ArgumentNullException.ThrowIfNull(placeholder);
        if (_disposed || !_panes.TryGetValue(itemId, out var pane))
        {
            return null;
        }

        if (_deferredPaneIds.Contains(itemId))
        {
            EnsurePaneHydrated(pane);
        }

        _deferredPaneIds.Remove(itemId);
        var handle = _registry.Find(itemId);
        Node? live;
        if (handle is not null)
        {
            var created = handle.CreateView();
            live = !ReferenceEquals(created, handle.View)
                ? created
                : (WarmDocking.TryGetWarm(itemId, out var warm) && warm is not null ? warm : pane.Content ?? created);
        }
        else
        {
            live = WarmDocking.TryGetWarm(itemId, out var warm) && warm is not null
                ? warm
                : pane.Content;
        }

        _detachedPlaceholders[itemId] = placeholder;
        pane.Content = placeholder;
        handle?.SetHostVisible(true);
        Changed?.Invoke(this, EventArgs.Empty);
        return live;
    }

    public void ReattachFromWindow(string itemId, Node? content)
    {
        _detachedPlaceholders.Remove(itemId);
        _deferredPaneIds.Remove(itemId);
        if (_disposed || !_panes.TryGetValue(itemId, out var pane))
        {
            return;
        }

        var item = _project.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        var handle = _registry.Find(itemId);
        Node? restored = null;
        if (handle is not null)
        {
            var created = handle.CreateView();
            if (!ReferenceEquals(created, content) && !ReferenceEquals(created, handle.View))
            {
                restored = created;
            }
            else if (content is null)
            {
                restored = created;
            }
            else if (!ReferenceEquals(created, content) && created is not Component { IsMounted: true })
            {
                restored = created;
            }
        }

        restored ??= content ?? (item is not null ? ResolveOrCreateContentNode(item) : pane.Content);
        if (restored is not null)
        {
            if (item?.Kind == ProjectItemKind.Agent || WarmDocking.Contains(itemId))
            {
                WarmDocking.Register(itemId, restored);
            }

            pane.Content = restored;
        }

        SyncGroupWarmVisibility(pane.Group);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private DockPane CreatePaneForItem(ProjectItem item, bool deferContent)
    {
        if (_panes.TryGetValue(item.Id, out var existing))
        {
            if (!deferContent)
            {
                EnsurePaneHydrated(existing, item);
            }

            return existing;
        }

        Node contentNode;
        if (_detachedPlaceholders.TryGetValue(item.Id, out var detachedPlaceholder))
        {
            contentNode = detachedPlaceholder;
        }
        else if (deferContent)
        {
            _deferredPaneIds.Add(item.Id);
            contentNode = CreateDeferredPlaceholder(item.Id);
        }
        else
        {
            contentNode = ResolveOrCreateContentNode(item);
        }

        var title = string.IsNullOrWhiteSpace(item.CustomTitle) ? item.Title : item.CustomTitle;
        var pane = new DockPane(item.Id, title, contentNode)
        {
            Icon = IconFor(item.Kind),
            CanClose = true,
            CanFloat = false,
            CanMaximize = true,
            CanMove = true,
            CanDockAsDocument = true,
        };

        _panes[item.Id] = pane;
        return pane;
    }

    private static Div CreateDeferredPlaceholder(string itemId) => new()
    {
        Attributes =
        {
            ["data-slot"] = "deferred-pane",
            ["data-pane-id"] = itemId,
        },
    };

    private bool EnsurePaneHydrated(DockPane pane, ProjectItem? knownItem = null)
    {
        if (_detachedPlaceholders.TryGetValue(pane.Id, out var placeholder))
        {
            _deferredPaneIds.Remove(pane.Id);
            if (!ReferenceEquals(pane.Content, placeholder))
            {
                pane.Content = placeholder;
            }

            return false;
        }

        if (!_deferredPaneIds.Remove(pane.Id))
        {
            return false;
        }

        var item = knownItem ?? _project.Items.FirstOrDefault(i => string.Equals(i.Id, pane.Id, StringComparison.Ordinal));
        if (item is null)
        {
            return false;
        }

        pane.Content = ResolveOrCreateContentNode(item);
        return true;
    }

    private void EvictWarmViews(IReadOnlyList<string> evicted)
    {
        if (evicted.Count == 0 || _disposed)
        {
            return;
        }

        for (var i = 0; i < evicted.Count; i++)
        {
            var evictedId = evicted[i];
            if (_detachedPlaceholders.ContainsKey(evictedId))
            {
                continue;
            }

            if (_panes.TryGetValue(evictedId, out var evictedPane))
            {
                if (ReferenceEquals(evictedPane, Workspace.ActivePane)
                    || ReferenceEquals(evictedPane.Group?.ActivePane, evictedPane))
                {
                    continue;
                }

                evictedPane.Content = CreateDeferredPlaceholder(evictedId);
                _deferredPaneIds.Add(evictedId);
            }

            _registry.Detach(evictedId);
        }
    }

    private Node ResolveOrCreateContentNode(ProjectItem item)
    {
        if (item.Kind == ProjectItemKind.Agent && WarmDocking.TryGetWarm(item.Id, out var warm) && warm is not null)
        {
            return warm;
        }

        var handle = _registry.GetOrCreate(_project, item);
        if (item.Kind == ProjectItemKind.Agent)
        {
            WarmDocking.Register(item.Id, handle.View);
        }

        return handle.View;
    }

    private void RestoreWarmContentIfNeeded(DockPane pane, ProjectItem item)
    {
        if (_detachedPlaceholders.ContainsKey(pane.Id))
        {
            return;
        }

        if (item.Kind == ProjectItemKind.Agent && WarmDocking.TryGetWarm(item.Id, out var warm) && warm is not null)
        {
            if (!ReferenceEquals(pane.Content, warm))
            {
                pane.Content = warm;
            }

            return;
        }

        if (pane.Content is null)
        {
            pane.Content = ResolveOrCreateContentNode(item);
        }
    }

    private void SyncGroupWarmVisibility(DockGroup? group)
    {
        if (group is null || _disposed)
        {
            return;
        }

        var front = group.ActivePane;
        foreach (var member in group.Panes)
        {
            if (_detachedPlaceholders.ContainsKey(member.Id))
            {
                continue;
            }

            var isFront = ReferenceEquals(member, front);
            if (isFront)
            {
                EnsurePaneHydrated(member);
            }
            else if (_deferredPaneIds.Contains(member.Id))
            {
                continue;
            }

            var handle = _registry.Find(member.Id);
            handle?.SetHostVisible(_isProjectVisible && isFront);

            var item = _project.Items.FirstOrDefault(i => string.Equals(i.Id, member.Id, StringComparison.Ordinal));
            if (item?.Kind == ProjectItemKind.Agent)
            {
                if (isFront)
                {
                    WarmDocking.MarkVisible(member.Id);
                    RestoreWarmContentIfNeeded(member, item);
                }
                else
                {
                    EvictWarmViews(WarmDocking.MarkHidden(member.Id));
                }
            }
        }
    }

    private void OnWorkspaceActivePaneChanged(object? sender, DockPaneEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.Pane is { } pane)
        {
            _project.ActiveItemId = pane.Id;
            var item = _project.Items.FirstOrDefault(i => string.Equals(i.Id, pane.Id, StringComparison.Ordinal));
            EnsurePaneHydrated(pane, item);
            if (item is not null)
            {
                RestoreWarmContentIfNeeded(pane, item);
            }

            SyncGroupWarmVisibility(pane.Group);
            PersistLayoutNow();
        }

        ActivePaneChanged?.Invoke(this, e.Pane);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnWorkspacePaneClosing(object? sender, DockPaneClosingEventArgs e)
    {
        if (_disposed || e.Pane is null)
        {
            return;
        }

        if (_approvedClose.Remove(e.Pane.Id))
        {
            return;
        }

        var handle = _registry.Find(e.Pane.Id);
        if (handle is null)
        {
            return;
        }

        var unsavedTask = handle.HasUnsavedChangesAsync();
        var runningTask = handle.HasRunningChildAsync();
        if ((unsavedTask.IsCompletedSuccessfully && unsavedTask.Result)
            || (runningTask.IsCompletedSuccessfully && runningTask.Result))
        {
            e.Cancel = true;
        }
    }

    private void OnWorkspacePaneClosed(object? sender, DockPaneEventArgs e)
    {
        if (_disposed || e.Pane is null)
        {
            return;
        }

        var id = e.Pane.Id;
        e.Pane.Content = null;
        _panes.Remove(id);
        _deferredPaneIds.Remove(id);
        _detachedPlaceholders.Remove(id);
        WarmDocking.Release(id);
        var releaseTask = _registry.ReleaseAsync(id);
        if (!releaseTask.IsCompleted && _awaitingCloseReleases.Contains(id))
        {
            _pendingCloseReleases[id] = releaseTask;
        }

        _project.Items.RemoveAll(i => string.Equals(i.Id, id, StringComparison.Ordinal));
        _project.ActiveItemId = Workspace.ActivePane?.Id;
        HydrateVisiblePanes();
        PersistLayoutNow();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnWorkspaceChanged(object? sender, DockLayoutChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (e.Kind is DockLayoutChangeKind.Structure
            or DockLayoutChangeKind.Move
            or DockLayoutChangeKind.Dock
            or DockLayoutChangeKind.Close
            or DockLayoutChangeKind.Open
            or DockLayoutChangeKind.Restore
            or DockLayoutChangeKind.Activate)
        {
            HydrateVisiblePanes();
        }

        if (e.Kind == DockLayoutChangeKind.Resize)
        {
            ScheduleResizeLayoutSave();
        }
        else if (e.Kind != DockLayoutChangeKind.Load)
        {
            PersistLayoutNow();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void ScheduleResizeLayoutSave()
    {
        lock (_layoutSaveGate)
        {
            if (_disposed)
            {
                return;
            }

            _resizeSavePending = true;
            _resizeSaveTimer ??= new Timer(
                static state => ((AwProjectDockController)state!).OnResizeLayoutSaveTimer(),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _resizeSaveTimer.Change(ResizeLayoutSaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnResizeLayoutSaveTimer()
    {
        try
        {
            PersistLayoutNow();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void PersistLayoutNow()
    {
        if (_disposed)
        {
            return;
        }

        lock (_layoutSaveGate)
        {
            if (_disposed)
            {
                return;
            }

            _resizeSavePending = false;
            _resizeSaveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        var json = DockLayoutSerializer.Serialize(Workspace);
        if (string.Equals(_lastSavedLayout, json, StringComparison.Ordinal))
        {
            return;
        }

        _lastSavedLayout = json;
        if (_projects is not null)
        {
            _projects.SetDockLayout(_project, json);
        }
        else
        {
            _project.DockLayout = json;
        }

        _onLayoutSaved?.Invoke(json);
    }

    private static SvgDocument IconFor(ProjectItemKind kind) => kind switch
    {
        ProjectItemKind.Agent => ArcIcons.Sparkles,
        ProjectItemKind.Terminal => ArcIcons.Terminal,
        ProjectItemKind.File => ArcIcons.FileText,
        ProjectItemKind.Plugin => ArcIcons.LayoutGrid,
        _ => ArcIcons.Globe,
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        var flushResize = false;
        Timer? timerToDispose;
        lock (_layoutSaveGate)
        {
            flushResize = _resizeSavePending;
            _resizeSavePending = false;
            timerToDispose = _resizeSaveTimer;
            _resizeSaveTimer = null;
        }

        timerToDispose?.Dispose();
        if (flushResize)
        {
            PersistLayoutNow();
        }

        _disposed = true;
        Workspace.ActivePaneChanged -= OnWorkspaceActivePaneChanged;
        Workspace.PaneClosing -= OnWorkspacePaneClosing;
        Workspace.PaneClosed -= OnWorkspacePaneClosed;
        Workspace.Changed -= OnWorkspaceChanged;

        foreach (var id in _panes.Keys.ToList())
        {
            _ = _registry.ReleaseAsync(id);
        }

        _panes.Clear();
        _deferredPaneIds.Clear();
        _detachedPlaceholders.Clear();
        _awaitingCloseReleases.Clear();
        _pendingCloseReleases.Clear();
        WarmDocking.Clear();
    }
}
