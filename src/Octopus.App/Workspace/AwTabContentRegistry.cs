using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Common.Icons;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.Core.Projects;

namespace Octopus.App.Workspace;

/// <summary>Lifecycle contract for a live tab hosted inside an AwAUI workspace dock pane.</summary>
public interface IAwTabContent
{
    string ItemId { get; }

    ProjectItemKind Kind { get; }

    Node View { get; }

    /// <summary>
    /// Creates a fresh AwAUI <see cref="Node"/> bound to the same live underlying tab state/controller
    /// when a factory was supplied, avoiding cross-window mounted-component reuse crashes on detach/reattach.
    /// </summary>
    Node CreateView() => View;

    bool IsHostVisible { get; }

    void SetHostVisible(bool visible);

    void FocusContent();

    Task<bool> HasUnsavedChangesAsync();

    Task<bool> HasRunningChildAsync();

    Task ReleaseAsync();
}

/// <summary>Default live tab content wrapper used for workspace panes and tests.</summary>
public sealed class AwTabContentHandle : IAwTabContent
{
    private readonly Func<Node>? _viewFactory;
    private readonly Func<Task>? _onRelease;
    private readonly Action<bool>? _onHostVisibleChanged;

    public AwTabContentHandle(
        string itemId,
        ProjectItemKind kind,
        Node view,
        Func<Task<bool>>? hasUnsavedChanges = null,
        Func<Task<bool>>? hasRunningChild = null,
        Func<Task>? onRelease = null,
        Func<Node>? viewFactory = null,
        Action<bool>? onHostVisibleChanged = null)
    {
        ItemId = itemId;
        Kind = kind;
        View = view;
        _viewFactory = viewFactory;
        _onHostVisibleChanged = onHostVisibleChanged;
        HasUnsavedChangesCallback = hasUnsavedChanges;
        HasRunningChildCallback = hasRunningChild;
        _onRelease = onRelease;
    }

    public string ItemId { get; }

    public ProjectItemKind Kind { get; }

    public Node View { get; }

    public Node CreateView() => _viewFactory is not null ? _viewFactory() : View;

    public bool IsHostVisible { get; private set; } = true;

    public int FocusCount { get; private set; }

    public bool IsReleased { get; private set; }

    public Func<Task<bool>>? HasUnsavedChangesCallback { get; set; }

    public Func<Task<bool>>? HasRunningChildCallback { get; set; }

    public void SetHostVisible(bool visible)
    {
        if (IsHostVisible == visible)
        {
            return;
        }

        IsHostVisible = visible;
        _onHostVisibleChanged?.Invoke(visible);
    }

    public void FocusContent() => FocusCount++;

    public Task<bool> HasUnsavedChangesAsync() =>
        HasUnsavedChangesCallback?.Invoke() ?? Task.FromResult(false);

    public Task<bool> HasRunningChildAsync() =>
        HasRunningChildCallback?.Invoke() ?? Task.FromResult(false);

    public async Task ReleaseAsync()
    {
        if (IsReleased)
        {
            return;
        }

        IsReleased = true;
        if (_onRelease is not null)
        {
            await _onRelease().ConfigureAwait(false);
        }
    }
}

/// <summary>Creates, caches, detaches, and releases live tab views for <see cref="AwProjectDockController"/> and <see cref="AwBotDockController"/>.</summary>
public interface IAwTabContentRegistry
{
    IAwTabContent GetOrCreate(Project project, ProjectItem item);

    IAwTabContent? Find(string itemId);

    void Detach(string itemId);

    Func<Task>? CaptureForRelease(string itemId);

    Task ReleaseAsync(string itemId);

    Task<bool> AnyUnsavedChangesAsync();

    Task<bool> AnyRunningChildAsync();
}

/// <summary>
/// Thread-safe AwAUI tab content registry (1:1 counterpart of <c>TabContentRegistry</c>) supporting pluggable
/// per-kind factories and warm detachment so background agent sessions stay alive when their pane is hidden.
/// </summary>
public sealed class AwTabContentRegistry : IAwTabContentRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, IAwTabContent> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IAwTabContent> _detached = new(StringComparer.Ordinal);
    private readonly Func<Project, ProjectItem, IAwTabContent>? _customFactory;

    public AwTabContentRegistry(Func<Project, ProjectItem, IAwTabContent>? customFactory = null)
    {
        _customFactory = customFactory;
    }

    public event EventHandler<string>? ViewReleased;

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _active.Count;
            }
        }
    }

    public int DetachedCount
    {
        get
        {
            lock (_gate)
            {
                return _detached.Count;
            }
        }
    }

    public IAwTabContent GetOrCreate(Project project, ProjectItem item)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(item);

        lock (_gate)
        {
            if (_active.TryGetValue(item.Id, out var existing))
            {
                return existing;
            }

            if (_detached.Remove(item.Id, out var warm))
            {
                _active[item.Id] = warm;
                return warm;
            }
        }

        var created = _customFactory?.Invoke(project, item) ?? CreateDefaultTabContent(project, item);
        lock (_gate)
        {
            if (_active.TryGetValue(item.Id, out var raced))
            {
                return raced;
            }

            _active[item.Id] = created;
            return created;
        }
    }

    public IAwTabContent? Find(string itemId)
    {
        lock (_gate)
        {
            if (_active.TryGetValue(itemId, out var active))
            {
                return active;
            }

            return _detached.TryGetValue(itemId, out var detached) ? detached : null;
        }
    }

    public void Detach(string itemId)
    {
        IAwTabContent? entry;
        lock (_gate)
        {
            if (!_active.Remove(itemId, out entry))
            {
                return;
            }

            if (entry.Kind == ProjectItemKind.Agent)
            {
                _detached[itemId] = entry;
            }
        }

        entry.SetHostVisible(false);
        ViewReleased?.Invoke(this, itemId);
    }

    public Func<Task>? CaptureForRelease(string itemId)
    {
        IAwTabContent? target = null;
        lock (_gate)
        {
            if (_active.Remove(itemId, out var active))
            {
                target = active;
            }
            else if (_detached.Remove(itemId, out var detached))
            {
                target = detached;
            }
        }

        return target is null
            ? null
            : async () =>
            {
                await target.ReleaseAsync().ConfigureAwait(false);
                ViewReleased?.Invoke(this, itemId);
            };
    }

    public Task ReleaseAsync(string itemId) =>
        CaptureForRelease(itemId)?.Invoke() ?? Task.CompletedTask;

    public async Task<bool> AnyUnsavedChangesAsync()
    {
        IAwTabContent[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _active.Values, .. _detached.Values];
        }

        foreach (var item in snapshot)
        {
            if (await item.HasUnsavedChangesAsync().ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<bool> AnyRunningChildAsync()
    {
        IAwTabContent[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _active.Values, .. _detached.Values];
        }

        foreach (var item in snapshot)
        {
            if (await item.HasRunningChildAsync().ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    private static IAwTabContent CreateDefaultTabContent(Project project, ProjectItem item)
    {
        var title = string.IsNullOrWhiteSpace(item.CustomTitle) ? item.Title : item.CustomTitle;
        var iconNode = item.Kind switch
        {
            ProjectItemKind.Agent => (Node)new AgentIcon { AgentId = item.AgentId, AgentName = title, Size = 20 },
            ProjectItemKind.Terminal => new Svg(ArcIcons.Terminal) { Style = "width:18px;height:18px;" },
            ProjectItemKind.File => new Svg(ArcIcons.FileText) { Style = "width:18px;height:18px;" },
            ProjectItemKind.Plugin => new Svg(ArcIcons.LayoutGrid) { Style = "width:18px;height:18px;" },
            _ => new Svg(ArcIcons.Globe) { Style = "width:18px;height:18px;" },
        };

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;width:100%;height:100%;padding:16px;gap:10px;background-color:var(--octopus-theme-workspace-background,var(--arc-background));",
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:8px;",
                    Children =
                    [
                        iconNode,
                        new Text(title) { Style = "font-size:15px;font-weight:600;color:var(--arc-foreground);" },
                        new Badge { Variant = BadgeVariant.Secondary, Children = [new Text(item.Kind.ToString())] },
                    ],
                },
                new Text($"{project.Name} · {item.WorkingDirectory ?? project.Path}")
                {
                    Style = "font-size:11.5px;font-family:var(--arc-font-mono);color:var(--arc-text-muted);",
                },
            ],
        };
        root.Attributes["data-tab-item"] = item.Id;
        root.Attributes["data-tab-kind"] = item.Kind.ToString();
        return new AwTabContentHandle(item.Id, item.Kind, root);
    }
}

/// <summary>Confirms closing tabs with unsaved edits or running child processes (1:1 counterpart of <c>CloseConfirmation</c>).</summary>
public sealed class AwCloseConfirmation(IAwTabContentRegistry registry, IAwDialogService? dialogs = null)
{
    public async Task<bool> ConfirmCloseTabAsync(string itemId)
    {
        var content = registry.Find(itemId);
        if (content is null)
        {
            return true;
        }

        if (await content.HasUnsavedChangesAsync().ConfigureAwait(false))
        {
            if (dialogs is null)
            {
                return false;
            }

            return await dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.CloseUnsavedTitle),
                AppLangResources.Get(AppLangResourceKind.CloseUnsavedBody),
                AppLangResources.Get(AppLangResourceKind.CloseDiscard),
                isDanger: true).ConfigureAwait(false);
        }

        if (!await content.HasRunningChildAsync().ConfigureAwait(false))
        {
            return true;
        }

        if (dialogs is null)
        {
            return false;
        }

        return await dialogs.ConfirmAsync(
            AppLangResources.Get(AppLangResourceKind.CloseRunningTitle),
            AppLangResources.Get(AppLangResourceKind.CloseRunningBody),
            AppLangResources.Get(AppLangResourceKind.CloseItem),
            isDanger: true).ConfigureAwait(false);
    }

    public async Task<bool> ConfirmQuitAsync(bool hasUnsavedSharedFile = false)
    {
        if (hasUnsavedSharedFile || await registry.AnyUnsavedChangesAsync().ConfigureAwait(false))
        {
            if (dialogs is null)
            {
                return false;
            }

            return await dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.QuitUnsavedTitle),
                AppLangResources.Get(AppLangResourceKind.QuitUnsavedBody),
                AppLangResources.Get(AppLangResourceKind.CloseDiscard),
                isDanger: true).ConfigureAwait(false);
        }

        if (!await registry.AnyRunningChildAsync().ConfigureAwait(false))
        {
            return true;
        }

        if (dialogs is null)
        {
            return false;
        }

        return await dialogs.ConfirmAsync(
            AppLangResources.Get(AppLangResourceKind.QuitRunningTitle),
            AppLangResources.Get(AppLangResourceKind.QuitRunningBody),
            AppLangResources.Get(AppLangResourceKind.QuitApp),
            isDanger: true).ConfigureAwait(false);
    }
}
