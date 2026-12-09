using Avalonia.Controls;
using Avalonia.Threading;
using Octopus.App.AgentGui;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.App.Files;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using TKCode.Arc;

namespace Octopus.App.Workspace;

/// <summary>
/// The center dock layout of one <see cref="BotDefinition"/>: hosts live agent chat tabs (ACP GUI or Terminal)
/// and editable home files (<c>SOUL.md</c>, <c>MEMORY.md</c>, etc.) inside the bot's home directory.
/// </summary>
public sealed class BotDockController : IDisposable
{
    private readonly string _botId;
    private readonly Project _backing;
    private readonly IBotService _bots;
    private readonly ITabContentRegistry _registry;
    private readonly CloseConfirmation _confirmation;
    private readonly Action<Action> _postBackground;
    private readonly Dictionary<string, DockPane> _panes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _diffKeys = new(StringComparer.Ordinal);
    private readonly HashSet<string> _approvedClose = new(StringComparer.Ordinal);
    private readonly HashSet<Func<Task>> _pendingReleases = [];
    private readonly HashSet<string> _deferredPaneIds = new(StringComparer.Ordinal);
    private readonly List<string> _warmHiddenAgentIds = [];
    private readonly Dictionary<string, Control> _detachedPlaceholders = new(StringComparer.Ordinal);
    private const int MaxWarmHiddenAgentViews = 2;
    private static readonly TimeSpan InactiveBotDetachDelay = TimeSpan.FromSeconds(60);
    private DispatcherTimer? _inactiveDetachTimer;
    private bool _syncing;
    private bool _resyncNeeded;
    private bool _active = true;
    private bool _windowVisible = true;
    private bool _disposed;
    private int _activateVersion;
    private readonly bool _loading;

    private bool IsEffectivelyActive => _active && _windowVisible;

    /// <summary>Raised when an agent GUI view is detached while the main window is visible.</summary>
    internal event Action? ForegroundAgentViewDetached;

    /// <summary>True while this bot dock currently hosts at least one live detachable agent GUI view.</summary>
    internal bool HasLiveAgentViews
    {
        get
        {
            foreach (var (id, pane) in _panes)
            {
                if (!_detachedPlaceholders.ContainsKey(id) && IsDetachableAgentView(pane.Content))
                {
                    return true;
                }
            }
            return false;
        }
    }

    private static bool IsDetachableAgentView(object? content) =>
        content is AgentGuiTabView or RemoteAgentGuiTabView;

    public BotDockController(
        BotDefinition bot,
        IBotService bots,
        ITabContentRegistry registry,
        CloseConfirmation confirmation,
        Control emptyContent,
        Action<Action>? postBackground = null)
    {
        _botId = bot.Id;
        _bots = bots;
        _registry = registry;
        _confirmation = confirmation;
        _postBackground = postBackground ?? (static action => Dispatcher.UIThread.Post(action, DispatcherPriority.Background));
        _backing = bots.GetBackingProject(bot);

        Layout = new DockLayout
        {
            FloatingMode = DockFloatingMode.Disabled,
            EmptyDocumentContent = emptyContent,
            Workspace = new DockWorkspace { Root = new DockDocumentArea() },
            PaneResolver = id => _backing.Items.FirstOrDefault(i => i.Id == id) is { } item ? PaneOf(item, deferContent: _loading) : null,
        };

        _loading = true;
        foreach (var item in _backing.Items)
        {
            PaneOf(item, deferContent: true);
        }
        if (_backing.DockLayout is { Length: > 0 } json)
        {
            Layout.LoadLayout(json);
        }
        foreach (var pane in _panes.Values.Where(p => p.Group is null && p.State == DockPaneState.Docked).ToList())
        {
            Layout.Open(pane);
        }
        if (_backing.ActiveItemId is { } active && _panes.TryGetValue(active, out var activePane))
        {
            Layout.ActivePane = activePane;
        }
        HydrateVisiblePanes();
        _loading = false;

        Layout.LayoutChanged += OnLayoutChanged;
        Layout.ActivePaneChanged += OnActivePaneChanged;
        Layout.PaneClosing += OnPaneClosing;
        Layout.PaneClosed += OnPaneClosed;
        _bots.Changed += OnBotsChanged;
    }

    public DockLayout Layout { get; }
    public DockGroup? NewTabGroup { get; set; }

    /// <summary>
    /// Hands <paramref name="itemId"/>'s live control to a standalone detached window and installs
    /// <paramref name="placeholder"/> inside its main-dock pane.
    /// </summary>
    internal Control? DetachToWindow(string itemId, Control placeholder)
    {
        if (_disposed) return null;
        var item = _backing.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (item is null) return null;

        _detachedPlaceholders[itemId] = placeholder;
        _deferredPaneIds.Remove(itemId);
        _warmHiddenAgentIds.Remove(itemId);

        Control? existing = null;
        if (_panes.TryGetValue(itemId, out var pane))
        {
            if (pane.Content is Control ctrl && !ReferenceEquals(ctrl, placeholder) && ctrl is not Windows.DetachedSessionPlaceholderView)
            {
                existing = ctrl;
            }
            pane.Content = placeholder;
        }

        var control = existing ?? _registry.GetOrCreate(_backing, item);
        if (control is ITabContent tabContent)
        {
            tabContent.SetHostVisible(true);
        }
        return control;
    }

    /// <summary>Re-attaches a live control back into its main-dock pane when its standalone window closes.</summary>
    internal void ReattachFromWindow(string itemId, Control? content)
    {
        _detachedPlaceholders.Remove(itemId);
        if (_disposed) return;

        var item = _backing.Items.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (item is null || !_panes.TryGetValue(itemId, out var pane))
        {
            if (content is ITabContent hiddenContent)
            {
                hiddenContent.SetHostVisible(false);
            }
            return;
        }

        var restored = content ?? _registry.GetOrCreate(_backing, item);
        pane.Content = restored;
        var visible = IsEffectivelyActive && (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane));
        if (restored is ITabContent tabContent)
        {
            tabContent.SetHostVisible(visible);
        }
    }

    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (!active)
        {
            ++_activateVersion;
        }
        if (active)
        {
            StopInactiveDetachTimer();
            if (_windowVisible)
            {
                HydrateVisiblePanes();
            }
            SyncPaneHostVisibility();
        }
        else
        {
            var hasAgentViews = false;
            foreach (var pane in _panes.Values)
            {
                if (_detachedPlaceholders.ContainsKey(pane.Id)) continue;
                if (!_deferredPaneIds.Contains(pane.Id))
                {
                    _registry.Find(pane.Id)?.SetHostVisible(false);
                    if (IsDetachableAgentView(pane.Content))
                    {
                        hasAgentViews = true;
                    }
                }
            }
            if (hasAgentViews)
            {
                ScheduleInactiveDetach();
            }
        }
    }

    public void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible || _disposed) return;
        _windowVisible = visible;
        if (visible)
        {
            if (_active)
            {
                HydrateVisiblePanes();
            }
            SyncPaneHostVisibility();
        }
        else
        {
            foreach (var id in _panes.Keys)
            {
                if (_detachedPlaceholders.ContainsKey(id)) continue;
                if (!_deferredPaneIds.Contains(id))
                {
                    _registry.Find(id)?.SetHostVisible(false);
                }
            }
        }
    }

    public int TrimForBackground(bool includeCleanFiles, bool includeActiveAgentViews = true)
    {
        if (_disposed || _windowVisible) return 0;
        StopInactiveDetachTimer();
        _warmHiddenAgentIds.Clear();
        var trimmed = 0;
        foreach (var id in _panes.Keys.ToList())
        {
            if (_detachedPlaceholders.ContainsKey(id)) continue;
            if (!_panes.TryGetValue(id, out var pane) || pane.Content is null) continue;
            if (IsDetachableAgentView(pane.Content))
            {
                if (!includeActiveAgentViews && _active && (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane)))
                {
                    continue;
                }
                DetachAgentView(id, allowActive: true);
                trimmed++;
            }
            else if (includeCleanFiles
                && !_diffKeys.Contains(id)
                && pane.Content is FileTabView { Model: { HasUnsavedChanges: false } })
            {
                pane.Content = null;
                _deferredPaneIds.Add(id);
                if (_registry.CaptureForRelease(id) is { } release)
                {
                    ScheduleRelease(release);
                }
                trimmed++;
            }
        }
        return trimmed;
    }

    /// <summary>Detaches every hidden/inactive agent view while preserving the visible front pane of the active bot dock.</summary>
    public int TrimInactiveForIdle()
    {
        if (_disposed) return 0;
        StopInactiveDetachTimer();
        _warmHiddenAgentIds.Clear();
        var trimmed = 0;
        foreach (var id in _panes.Keys.ToList())
        {
            if (_detachedPlaceholders.ContainsKey(id)) continue;
            if (!_panes.TryGetValue(id, out var pane) || !IsDetachableAgentView(pane.Content)) continue;
            if (_active && (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane)))
            {
                continue;
            }
            DetachAgentView(id, allowActive: true);
            trimmed++;
        }
        return trimmed;
    }

    private static bool IsPaneVisibleInGroup(DockPane pane) =>
        pane.Group is null || ReferenceEquals(pane.Group.ActivePane, pane);

    private void HydrateVisiblePanes()
    {
        foreach (var pane in _panes.Values)
        {
            if (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane))
            {
                EnsurePaneContent(pane);
            }
        }
    }

    private void EnsurePaneContent(DockPane pane)
    {
        if (_detachedPlaceholders.TryGetValue(pane.Id, out var placeholder))
        {
            _deferredPaneIds.Remove(pane.Id);
            if (!ReferenceEquals(pane.Content, placeholder))
            {
                pane.Content = placeholder;
            }
            return;
        }
        _warmHiddenAgentIds.Remove(pane.Id);
        if (!_deferredPaneIds.Remove(pane.Id))
        {
            return;
        }
        var item = _backing.Items.FirstOrDefault(i => i.Id == pane.Id);
        if (item is null)
        {
            return;
        }
        var content = _registry.GetOrCreate(_backing, item);
        if (content is ITabContent tabContent)
        {
            tabContent.SetHostVisible(IsEffectivelyActive && IsPaneVisibleInGroup(pane));
        }
        pane.Content = content;
    }

    private void SyncPaneHostVisibility()
    {
        foreach (var pane in _panes.Values)
        {
            if (_detachedPlaceholders.ContainsKey(pane.Id)) continue;
            var isVisibleSlot = IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane);
            if (isVisibleSlot)
            {
                if (_windowVisible)
                {
                    EnsurePaneContent(pane);
                }
                if (!_deferredPaneIds.Contains(pane.Id))
                {
                    _registry.Find(pane.Id)?.SetHostVisible(IsEffectivelyActive);
                }
            }
            else if (!_deferredPaneIds.Contains(pane.Id))
            {
                _registry.Find(pane.Id)?.SetHostVisible(false);
                if (IsDetachableAgentView(pane.Content))
                {
                    TrackHiddenAgentView(pane.Id);
                }
            }
        }
        EvictOverflowHiddenAgentViews();
    }

    private void TrackHiddenAgentView(string id)
    {
        _warmHiddenAgentIds.Remove(id);
        _warmHiddenAgentIds.Add(id);
    }

    private void EvictOverflowHiddenAgentViews()
    {
        while (_warmHiddenAgentIds.Count > MaxWarmHiddenAgentViews)
        {
            var oldestId = _warmHiddenAgentIds[0];
            _warmHiddenAgentIds.RemoveAt(0);
            DetachAgentView(oldestId);
        }
    }

    private void DetachAgentView(string id, bool allowActive = false)
    {
        if (_detachedPlaceholders.ContainsKey(id))
        {
            return;
        }
        if (!_panes.TryGetValue(id, out var pane) || !IsDetachableAgentView(pane.Content))
        {
            return;
        }
        if (!allowActive && IsEffectivelyActive && (IsPaneVisibleInGroup(pane) || ReferenceEquals(pane, Layout.ActivePane)))
        {
            return;
        }
        pane.Content = null;
        _deferredPaneIds.Add(id);
        _registry.Detach(id);
        if (_windowVisible)
        {
            ForegroundAgentViewDetached?.Invoke();
        }
    }

    /// <summary>Immediately detaches all detachable agent GUI views in this inactive bot dock (e.g. cross-project LRU eviction).</summary>
    internal int DetachInactiveAgentViewsNow()
    {
        if (_disposed || _active) return 0;
        StopInactiveDetachTimer();
        _warmHiddenAgentIds.Clear();
        var detached = 0;
        foreach (var id in _panes.Keys.ToList())
        {
            if (_detachedPlaceholders.ContainsKey(id)) continue;
            if (!_panes.TryGetValue(id, out var pane) || !IsDetachableAgentView(pane.Content)) continue;
            DetachAgentView(id, allowActive: true);
            detached++;
        }
        return detached;
    }

    private void ScheduleInactiveDetach()
    {
        if (_disposed) return;
        if (_inactiveDetachTimer is null)
        {
            _inactiveDetachTimer = new DispatcherTimer { Interval = InactiveBotDetachDelay };
            _inactiveDetachTimer.Tick += OnInactiveDetachTick;
        }
        _inactiveDetachTimer.Stop();
        _inactiveDetachTimer.Start();
    }

    private void StopInactiveDetachTimer()
    {
        if (_inactiveDetachTimer is null) return;
        _inactiveDetachTimer.Stop();
        _inactiveDetachTimer.Tick -= OnInactiveDetachTick;
        _inactiveDetachTimer = null;
    }

    private void OnInactiveDetachTick(object? sender, EventArgs e)
    {
        StopInactiveDetachTimer();
        if (_active || _disposed) return;
        _warmHiddenAgentIds.Clear();
        foreach (var id in _panes.Keys.ToList())
        {
            DetachAgentView(id);
        }
    }

    public void ActivateCurrent()
    {
        var version = ++_activateVersion;
        if (!_active || _disposed || _backing.ActiveItemId is not { } id || !_panes.TryGetValue(id, out var pane))
        {
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_active || _disposed || version != _activateVersion
                || !_bots.IsBotMode
                || _bots.CurrentBot?.Id != _botId
                || _backing.ActiveItemId != id
                || !_panes.TryGetValue(id, out var current)
                || !ReferenceEquals(current, pane))
            {
                return;
            }
            Focus(pane);
        }, DispatcherPriority.Background);
    }

    public void SplitRight()
    {
        if (Layout.ActivePane is not { Group: { } group } active) return;
        if (group.Panes.Count > 1)
        {
            Layout.Move(active, DockTarget.Split(group, DockPosition.Right));
            return;
        }
        var chat = _bots.CreateChat(_botId);
        if (chat is not null && _panes.TryGetValue(chat.Id, out var created) && created.Group is not null)
        {
            Layout.Move(created, DockTarget.Split(group, DockPosition.Right));
        }
    }

    public void OpenDiff(DiffTabRequest request)
    {
        var key = request.Key;
        if (_panes.TryGetValue(key, out var existing))
        {
            if (existing.Content is Control { DataContext: DiffTabViewModel diffVm })
            {
                diffVm.UpdateRequest(request);
                diffVm.Refresh();
            }
            Focus(existing);
            return;
        }
        var control = _registry.GetOrCreateDiff(request);
        var pane = new DockPane
        {
            Id = key,
            Title = (control.DataContext as DiffTabViewModel)?.Title ?? Path.GetFileName(request.Path),
            CanFloat = false,
            Content = control,
        };
        _panes[key] = pane;
        _diffKeys.Add(key);
        OpenPane(pane);
        Focus(pane);
    }

    public void CloseActive()
    {
        if (Layout.ActivePane is { } pane)
        {
            Layout.Close(pane);
        }
    }

    public void SelectTab(int number)
    {
        var panes = Layout.ActivePane?.Group?.Panes;
        if (panes is not null && number >= 1 && number <= panes.Count)
        {
            Focus(panes[number - 1]);
        }
    }

    public void CycleTab(int delta)
    {
        var group = Layout.ActivePane?.Group;
        if (group is null || group.Panes.Count < 2) return;
        var index = group.Panes.IndexOf(Layout.ActivePane!);
        Focus(group.Panes[(index + delta + group.Panes.Count) % group.Panes.Count]);
    }

    public void Dispose()
    {
        _disposed = true;
        _active = false;
        ++_activateVersion;
        StopInactiveDetachTimer();
        Layout.LayoutChanged -= OnLayoutChanged;
        Layout.ActivePaneChanged -= OnActivePaneChanged;
        Layout.PaneClosing -= OnPaneClosing;
        Layout.PaneClosed -= OnPaneClosed;
        _bots.Changed -= OnBotsChanged;
        foreach (var id in _panes.Keys.ToList())
        {
            if (_registry.CaptureForRelease(id) is { } release)
            {
                _ = release();
            }
        }
        foreach (var release in _pendingReleases.ToList())
        {
            _ = release();
        }
        _panes.Clear();
        _diffKeys.Clear();
        _deferredPaneIds.Clear();
        _warmHiddenAgentIds.Clear();
        _detachedPlaceholders.Clear();
        _pendingReleases.Clear();
    }

    private void ScheduleRelease(Func<Task>? release)
    {
        if (release is null || !_pendingReleases.Add(release))
        {
            return;
        }
        _postBackground(() =>
        {
            if (_pendingReleases.Remove(release))
            {
                _ = release();
            }
        });
    }

    private void OnLayoutChanged(object? sender, EventArgs e)
    {
        if (!_loading)
        {
            _bots.SetDockLayout(_botId, Layout.SaveLayout());
        }
    }

    private void OnActivePaneChanged(object? sender, EventArgs e)
    {
        if (!_disposed && Layout.ActivePane is { } changedPane)
        {
            if (_windowVisible)
            {
                EnsurePaneContent(changedPane);
            }
            SyncPaneHostVisibility();
        }
        if (_syncing || _loading || _disposed || !_active || Layout.ActivePane is not { } pane) return;
        if (!_diffKeys.Contains(pane.Id))
        {
            _syncing = true;
            try { _bots.ActivateBackingItem(_botId, pane.Id); }
            finally { _syncing = false; }
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (IsEffectivelyActive && !_disposed && ReferenceEquals(Layout.ActivePane, pane) && !_detachedPlaceholders.ContainsKey(pane.Id))
            {
                _registry.Find(pane.Id)?.FocusContent();
            }
        }, DispatcherPriority.Input);
    }

    private bool NeedsCloseConfirmation(ITabContent content)
    {
        if (content is FileTabView fileView)
        {
            return fileView.Model?.HasUnsavedChanges == true;
        }
        if (content is DiffTabView { DataContext: DiffTabViewModel diffVm })
        {
            return diffVm.HasUnsavedChanges;
        }
        if (content is AgentGuiTabView)
        {
            var running = content.HasRunningChildAsync();
            return !running.IsCompletedSuccessfully || running.Result;
        }
        return true;
    }

    private void OnPaneClosing(object? sender, DockPaneClosingEventArgs e)
    {
        if (_syncing || e.Pane is null) return;
        if (_approvedClose.Remove(e.Pane.Id)) return;
        if (_registry.Find(e.Pane.Id) is not { } content) return;
        if (!NeedsCloseConfirmation(content)) return;

        e.Cancel = true;
        _ = ConfirmCloseAsync(e.Pane);
    }

    private async Task ConfirmCloseAsync(DockPane pane)
    {
        var originalContent = pane.Content;
        var concreteRegistry = _registry as TabContentRegistry;
        using var confirmation = concreteRegistry?.BeginConfirmation(pane.Id);
        if (!await _confirmation.ConfirmCloseTabAsync(pane.Id)) return;
        if (_disposed
            || !_panes.TryGetValue(pane.Id, out var currentPane)
            || !ReferenceEquals(currentPane, pane)
            || !ReferenceEquals(pane.Content, originalContent)
            || (confirmation is not null && !confirmation.IsStillCurrent()))
        {
            return;
        }
        _approvedClose.Add(pane.Id);
        if (!Layout.Close(pane))
        {
            _approvedClose.Remove(pane.Id);
        }
    }

    private void OnPaneClosed(object? sender, DockPaneEventArgs e)
    {
        if (e.Pane is null || _syncing) return;
        var id = e.Pane.Id;
        var isDiff = _diffKeys.Remove(id);
        _panes.Remove(id);
        _deferredPaneIds.Remove(id);
        _warmHiddenAgentIds.Remove(id);
        e.Pane.Content = null;
        e.Pane.Icon = null;
        Func<Task>? release = null;
        var failed = false;
        _syncing = true;
        _resyncNeeded = false;
        try
        {
            release = _registry.CaptureForRelease(id);
            if (!isDiff)
            {
                _bots.CloseBackingItem(_botId, id);
            }
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            _syncing = false;
            if (release is not null)
            {
                ScheduleRelease(release);
            }
            else if (failed)
            {
                ScheduleRelease(() => _registry.WaitForReleaseAsync(id));
            }
        }
        if (_resyncNeeded && !_disposed)
        {
            SyncWithBacking();
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.Bot is not null && e.Bot.Id != _botId) return;
        if (_syncing)
        {
            _resyncNeeded = true;
            return;
        }
        UiContext.Run(() =>
        {
            if (!_disposed) SyncWithBacking();
        });
    }

    private void SyncWithBacking()
    {
        _resyncNeeded = false;

        // Sync titles, reconcile replaced controls, and open new items
        foreach (var item in _backing.Items)
        {
            var shouldDefer = item.Id != _backing.ActiveItemId && !_panes.ContainsKey(item.Id);
            if (_panes.TryGetValue(item.Id, out var existing))
            {
                if (existing.Title != item.DisplayTitle) existing.Title = item.DisplayTitle;
                if (_detachedPlaceholders.TryGetValue(item.Id, out var detachedPlaceholder))
                {
                    if (!ReferenceEquals(existing.Content, detachedPlaceholder)) existing.Content = detachedPlaceholder;
                    if (detachedPlaceholder is Windows.DetachedSessionPlaceholderView placeholderView)
                    {
                        placeholderView.UpdateTitle(item.DisplayTitle);
                    }
                }
                else if (!_deferredPaneIds.Contains(item.Id))
                {
                    var currentContent = _registry.GetOrCreate(_backing, item);
                    if (!ReferenceEquals(existing.Content, currentContent)) existing.Content = currentContent;
                }
                if (existing.Group is null) OpenPane(existing);
            }
            else
            {
                OpenPane(PaneOf(item, deferContent: shouldDefer));
            }
        }

        // Close panes whose items were removed (ephemeral diff panes live outside _backing.Items)
        var liveIds = _backing.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var staleId in _panes.Keys.Where(id => !liveIds.Contains(id) && !_diffKeys.Contains(id)).ToList())
        {
            if (_panes.TryGetValue(staleId, out var stale))
            {
                _syncing = true;
                try { Layout.Close(stale); }
                finally { _syncing = false; }
                stale.Content = null;
                stale.Icon = null;
            }
            _panes.Remove(staleId);
            _deferredPaneIds.Remove(staleId);
            _warmHiddenAgentIds.Remove(staleId);
            ScheduleRelease(_registry.CaptureForRelease(staleId));
        }

        // Activate active item
        if (_backing.ActiveItemId is { } activeId && _panes.TryGetValue(activeId, out var activePane)
            && !ReferenceEquals(Layout.ActivePane, activePane))
        {
            Focus(activePane);
        }
        if (_windowVisible)
        {
            HydrateVisiblePanes();
        }
        SyncPaneHostVisibility();
    }

    private void OpenPane(DockPane pane)
    {
        _syncing = true;
        try
        {
            Layout.Open(pane, NewTabGroup is { Panes.Count: > 0 } group ? DockTarget.Into(group) : null);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void Focus(DockPane pane)
    {
        if (_detachedPlaceholders.ContainsKey(pane.Id))
        {
            _syncing = true;
            try
            {
                if (pane.Group is { } detachedGroup)
                {
                    detachedGroup.ActivePane = pane;
                }
                Layout.ActivePane = pane;
            }
            finally { _syncing = false; }
            return;
        }
        if (_windowVisible)
        {
            EnsurePaneContent(pane);
        }
        var targetContent = IsEffectivelyActive && !_disposed ? _registry.Find(pane.Id) : null;
        _syncing = true;
        try
        {
            if (targetContent is not null)
            {
                if (pane.Group is { } group)
                {
                    group.ActivePane = pane;
                }
                Layout.ActivePane = pane;
            }
            else
            {
                Layout.Activate(pane);
            }
        }
        finally { _syncing = false; }
        SyncPaneHostVisibility();
        if (targetContent is not null && !_disposed)
        {
            targetContent.FocusContent();
        }
    }

    private DockPane PaneOf(ProjectItem item, Control? content = null, bool deferContent = false)
    {
        if (_panes.TryGetValue(item.Id, out var existing))
        {
            if (!deferContent)
            {
                EnsurePaneContent(existing);
            }
            return existing;
        }
        var resolved = content;
        if (resolved is null)
        {
            if (_detachedPlaceholders.TryGetValue(item.Id, out var detachedPlaceholder))
            {
                resolved = detachedPlaceholder;
            }
            else if (deferContent)
            {
                _deferredPaneIds.Add(item.Id);
            }
            else
            {
                resolved = _registry.GetOrCreate(_backing, item);
                if (resolved is ITabContent tabContent)
                {
                    tabContent.SetHostVisible(IsEffectivelyActive);
                }
            }
        }
        var pane = new DockPane
        {
            Id = item.Id,
            Title = item.DisplayTitle,
            Icon = item.Kind == ProjectItemKind.WebPreview
                ? TKCode.Arc.Icons.Lucide.Lucide.Geometry(TKCode.Arc.Icons.Lucide.LucideIconKind.Globe)
                : null,
            CanFloat = false,
            Content = resolved,
        };
        _panes[item.Id] = pane;
        return pane;
    }
}
