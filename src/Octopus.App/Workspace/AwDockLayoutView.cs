using System.Globalization;
using AwA.Arc;
using AwA.Arc.Dock;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Localization;
using Octopus.App.Shell;

namespace Octopus.App.Workspace;

/// <summary>
/// 1:1 Avalonia-parity multi-group dock layout view backed by <see cref="DockWorkspace"/> / <see cref="DockSplit"/> /
/// <see cref="DockGroup"/> / <see cref="DockPane"/>.
/// The top tab strip reaches the window's top edge directly (<c>var(--octopus-top-row-height, 34px)</c>) with flat
/// inactive tabs, subtly raised rounded active tabs with inline close (<c>×</c>), an inline <c>+</c> launcher button
/// right after the last tab, draggable caption space, per-group <c>...</c> split/close menu, live tab drag-and-drop
/// reorder/cross-group dock/edge split overlays, and optional <see cref="TopLeading"/> / <see cref="TopTrailing"/>
/// chrome slots for collapsed-sidebar lead capsule and toolbar controls.
/// </summary>
public sealed class AwDockLayoutView : Component
{
    /// <summary>Pointer travel distance in pixels before a tab press enters active drag mode.</summary>
    public const double DragThreshold = 6.0;

    /// <summary>Maximum number of recently active panes kept mounted (hidden via <c>display: none</c>) per dock group for instant tab switching.</summary>
    public const int MaxWarmMountedPanesPerGroup = 3;

    private readonly Ref<Element> _layoutRootRef = new();
    private readonly Dictionary<string, Ref<Element>> _groupStripRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _groupBodyRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _tabRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _warmPaneOrderByGroup = new(StringComparer.Ordinal);
    private readonly HashSet<string> _liveGroupsScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _livePanesScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _groupPaneIdsScratch = new(StringComparer.Ordinal);
    private readonly HashSet<string> _warmSetScratch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _panesByGroupScratch = new(StringComparer.Ordinal);

    private string? _openMenuGroupId;
    private DockSplit? _draggingSplit;
    private int _draggingIndex;
    private double _dragLastCoord;
    private long _lastCaptionDownMs;
    private int _renderVersion;

    // Tab drag-and-drop state
    private DockPane? _pendingDragPane;
    private DockGroup? _pendingDragGroup;
    private long _dragPointerId;
    private double _dragStartX;
    private double _dragStartY;
    private double _dragPointerX;
    private double _dragPointerY;
    private bool _isDraggingTab;
    private bool _suppressNextTabClick;
    private string? _dropStripGroupId;
    private int _dropStripInsertIndex;
    private double _dropStripLineX;
    private string? _dropBodyGroupId;
    private DockDropZone? _dropBodyZone;

    public DockWorkspace? Workspace { get; set; }

    public Node? TopLeading { get; set; }

    public Node? TopTrailing { get; set; }

    /// <summary>Optional chrome-state fingerprint supplied by hosts (e.g. Shell) so unrelated parent renders skip rebuilding the dock.</summary>
    public int? TopBarChromeKey { get; set; }

    /// <summary>Optional dock-mutation version supplied by <see cref="AwWorkspaceView"/> so pane-content swaps (e.g. detach/reattach) rebuild cleanly.</summary>
    public int DockVersion { get; set; }

    public Node? EmptyContent { get; set; }

    public Action<DockPane>? OnActivatePane { get; set; }

    public Action<DockPane>? OnHydratePane { get; set; }

    public Action<DockPane>? OnClosePane { get; set; }

    public Action<DockPane>? OnDetachTabRequested { get; set; }

    public Action<DockGroup, double>? OnAddTabRequested { get; set; }

    public Action<DockGroup>? OnSplitRight { get; set; }

    public Action<DockGroup>? OnSplitDown { get; set; }

    public Action<DockPane>? OnSplitPaneRight { get; set; }

    public Action<DockPane>? OnSplitPaneDown { get; set; }

    public Action<DockPane>? OnCloseOtherTabs { get; set; }

    public Action<DockGroup>? OnCloseOtherPanes { get; set; }

    public Action<DockGroup>? OnCloseAllPanes { get; set; }

    public Func<DockPane, bool>? IsPaneActiveIndicator { get; set; }

    public Action? OnDragStart { get; set; }

    public Action? OnTitleDoubleClick { get; set; }

    public bool IsDraggingTab => _isDraggingTab;

    public DockPane? DraggingPane => _isDraggingTab ? _pendingDragPane : null;

    public DockDropZone? ActiveDropZone => _dropBodyZone;

    /// <summary>
    /// Computes the drop zone for a pointer position local to a <see cref="DockGroup"/> body rectangle.
    /// Returns <see langword="null"/> when dragging a group's sole pane onto itself or outside bounds.
    /// </summary>
    public static DockDropZone? ComputeBodyDropZone(
        double localX,
        double localY,
        double width,
        double height,
        bool isSelfSinglePane)
    {
        if (isSelfSinglePane || width <= 0.0 || height <= 0.0)
        {
            return null;
        }

        var rx = localX / width;
        var ry = localY / height;
        if (rx < 0.0 || rx > 1.0 || ry < 0.0 || ry > 1.0)
        {
            return null;
        }

        if (rx < 0.25)
        {
            return DockDropZone.Left;
        }

        if (rx > 0.75)
        {
            return DockDropZone.Right;
        }

        if (ry < 0.25)
        {
            return DockDropZone.Top;
        }

        if (ry > 0.75)
        {
            return DockDropZone.Bottom;
        }

        return DockDropZone.Center;
    }

    /// <summary>
    /// Reorders <paramref name="pane"/> inside <paramref name="targetGroup"/> or docks it into another group,
    /// adjusting forward same-group insertion indices so dropping after a tab lands directly after it.
    /// </summary>
    public bool TryReorderOrDockTab(DockPane pane, DockGroup targetGroup, int? insertIndex = null)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(targetGroup);

        var workspace = Workspace;
        if (workspace is null || !pane.CanMove)
        {
            return false;
        }

        var sameGroup = ReferenceEquals(pane.Group, targetGroup);
        var effectiveIndex = insertIndex;
        if (sameGroup)
        {
            var fromIndex = targetGroup.IndexOf(pane);
            if (fromIndex < 0)
            {
                return false;
            }

            if (insertIndex.HasValue)
            {
                var adjusted = insertIndex.Value > fromIndex ? insertIndex.Value - 1 : insertIndex.Value;
                adjusted = Math.Clamp(adjusted, 0, Math.Max(0, targetGroup.Panes.Count - 1));
                if (adjusted == fromIndex)
                {
                    ActivatePane(pane);
                    return false;
                }

                effectiveIndex = adjusted;
            }
            else if (targetGroup.Panes.Count <= 1 || fromIndex == targetGroup.Panes.Count - 1)
            {
                ActivatePane(pane);
                return false;
            }
        }
        else if (insertIndex.HasValue)
        {
            effectiveIndex = Math.Clamp(insertIndex.Value, 0, targetGroup.Panes.Count);
        }

        var docked = workspace.DockPane(pane, targetGroup, DockDropZone.Center, effectiveIndex);
        if (!docked)
        {
            return false;
        }

        ActivatePane(pane);
        return true;
    }

    /// <summary>
    /// Splits <paramref name="targetGroup"/> along <paramref name="zone"/> (<see cref="DockDropZone.Left"/>,
    /// <see cref="DockDropZone.Right"/>, <see cref="DockDropZone.Top"/>, or <see cref="DockDropZone.Bottom"/>)
    /// and moves <paramref name="pane"/> into the newly created sibling group.
    /// </summary>
    public bool TrySplitDockTab(DockPane pane, DockGroup targetGroup, DockDropZone zone)
    {
        ArgumentNullException.ThrowIfNull(pane);
        ArgumentNullException.ThrowIfNull(targetGroup);

        var workspace = Workspace;
        if (workspace is null || !pane.CanMove)
        {
            return false;
        }

        if (zone is not (DockDropZone.Left or DockDropZone.Right or DockDropZone.Top or DockDropZone.Bottom))
        {
            return false;
        }

        if (ReferenceEquals(pane.Group, targetGroup) && targetGroup.Panes.Count <= 1)
        {
            return false;
        }

        var split = workspace.SplitGroup(targetGroup, pane, zone, 0.5);
        if (!split)
        {
            return false;
        }

        ActivatePane(pane);
        return true;
    }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        if (Workspace is not null)
        {
            Workspace.Changed += OnWorkspaceChanged;
            Workspace.ActivePaneChanged += OnActivePaneChanged;
        }
    }

    protected override void OnUnmount()
    {
        if (Workspace is not null)
        {
            Workspace.Changed -= OnWorkspaceChanged;
            Workspace.ActivePaneChanged -= OnActivePaneChanged;
        }

        ResetTabDragState(clearSuppressClick: true);
        _draggingSplit = null;
        _groupStripRefs.Clear();
        _groupBodyRefs.Clear();
        _tabRefs.Clear();
        _warmPaneOrderByGroup.Clear();
        _liveGroupsScratch.Clear();
        _livePanesScratch.Clear();
        _groupPaneIdsScratch.Clear();
        _warmSetScratch.Clear();
        _panesByGroupScratch.Clear();
    }

    protected override Node Build()
    {
        _ = _renderVersion;
        var rootNode = UnwrapRoot(Workspace?.Root);
        if (rootNode is null)
        {
            return EmptyContent ?? new Div { Class = "octopus-dock-empty" };
        }

        PruneStaleRefs();

        var container = new Div
        {
            Ref = _layoutRootRef,
            Class = _isDraggingTab ? "octopus-dock-layout dragging-tab" : "octopus-dock-layout",
            TabIndex = -1,
            Attributes = { ["data-slot"] = "octopus-dock-layout" },
            OnPointerMove = HandleContainerPointerMove,
            OnPointerUp = HandleContainerPointerUp,
            OnPointerCancel = HandleContainerPointerCancel,
            OnKeyDown = HandleContainerKeyDown,
            Children = [RenderDockNode(rootNode, isTopLeft: true, isTopRight: true)],
        };

        if (!string.IsNullOrEmpty(_openMenuGroupId))
        {
            container.Children.Add(new Div
            {
                Style = "position: absolute; inset: 0; z-index: 38; background-color: transparent;",
                OnPointerDown = _ =>
                {
                    _openMenuGroupId = null;
                    Bump();
                },
            });
        }

        if (_isDraggingTab && _pendingDragPane is { } draggedPane)
        {
            var rootRect = _layoutRootRef.Current?.GetBoundingRect() ?? default;
            var ghostLeft = Math.Max(4.0, _dragPointerX - rootRect.X + 10.0);
            var ghostTop = Math.Max(4.0, _dragPointerY - rootRect.Y - 12.0);
            var title = string.IsNullOrWhiteSpace(draggedPane.Title) ? draggedPane.Id : draggedPane.Title;

            var ghostChildren = new NodeList();
            if (draggedPane.Icon is { } ghostIcon)
            {
                ghostChildren.Add(new Icon { Document = ghostIcon, Size = "13px" });
            }

            ghostChildren.Add(new Text(title) { Class = "octopus-dock-tab-title" });

            container.Children.Add(new Div
            {
                Key = "dock-drag-ghost",
                Class = "octopus-dock-drag-ghost",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"position: absolute; left: {ghostLeft:0.##}px; top: {ghostTop:0.##}px; z-index: 60; pointer-events: none;"),
                Attributes =
                {
                    ["data-slot"] = "dock-drag-ghost",
                    ["data-pane-id"] = draggedPane.Id,
                },
                Children = ghostChildren,
            });
        }

        return container;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwDockLayoutView o
        && ReferenceEquals(Workspace, o.Workspace)
        && DockVersion == o.DockVersion
        && (TopBarChromeKey.HasValue && o.TopBarChromeKey.HasValue
            ? TopBarChromeKey.Value == o.TopBarChromeKey.Value
            : ReferenceEquals(TopLeading, o.TopLeading) && ReferenceEquals(TopTrailing, o.TopTrailing));

    protected override void AdoptProps(Component other)
    {
        var o = (AwDockLayoutView)other;
        if (!ReferenceEquals(Workspace, o.Workspace))
        {
            if (IsMounted && Workspace is not null)
            {
                Workspace.Changed -= OnWorkspaceChanged;
                Workspace.ActivePaneChanged -= OnActivePaneChanged;
            }

            ResetTabDragState(clearSuppressClick: true);
            _draggingSplit = null;
            _groupStripRefs.Clear();
            _groupBodyRefs.Clear();
            _tabRefs.Clear();
            _warmPaneOrderByGroup.Clear();

            Workspace = o.Workspace;

            if (IsMounted && Workspace is not null)
            {
                Workspace.Changed += OnWorkspaceChanged;
                Workspace.ActivePaneChanged += OnActivePaneChanged;
            }
        }

        TopLeading = o.TopLeading;
        TopTrailing = o.TopTrailing;
        TopBarChromeKey = o.TopBarChromeKey;
        DockVersion = o.DockVersion;
        EmptyContent = o.EmptyContent;
        OnActivatePane = o.OnActivatePane;
        OnHydratePane = o.OnHydratePane;
        OnClosePane = o.OnClosePane;
        OnDetachTabRequested = o.OnDetachTabRequested;
        OnAddTabRequested = o.OnAddTabRequested;
        OnSplitRight = o.OnSplitRight;
        OnSplitDown = o.OnSplitDown;
        OnSplitPaneRight = o.OnSplitPaneRight;
        OnSplitPaneDown = o.OnSplitPaneDown;
        OnCloseOtherTabs = o.OnCloseOtherTabs;
        OnCloseOtherPanes = o.OnCloseOtherPanes;
        OnCloseAllPanes = o.OnCloseAllPanes;
        IsPaneActiveIndicator = o.IsPaneActiveIndicator;
        OnDragStart = o.OnDragStart;
        OnTitleDoubleClick = o.OnTitleDoubleClick;
    }

    private void OnWorkspaceChanged(object? sender, EventArgs e) => Bump();

    private void OnActivePaneChanged(object? sender, DockPaneEventArgs e) => Bump();

    private void Bump()
    {
        _renderVersion++;
        Invalidate();
    }

    private static DockNode? UnwrapRoot(DockNode? node) =>
        node is DockDocumentArea area ? area.Root : node;

    private Node RenderDockNode(DockNode node, bool isTopLeft, bool isTopRight)
    {
        if (node is DockDocumentArea area && area.Root is not null)
        {
            return RenderDockNode(area.Root, isTopLeft, isTopRight);
        }

        if (node is DockSplit split)
        {
            return RenderSplit(split, isTopLeft, isTopRight);
        }

        if (node is DockGroup group)
        {
            return RenderGroup(group, isTopLeft, isTopRight);
        }

        return EmptyContent ?? new Div { Class = "octopus-dock-empty" };
    }

    private Node RenderSplit(DockSplit split, bool isTopLeft, bool isTopRight)
    {
        var isHorizontal = split.Orientation == DockOrientation.Horizontal;
        var children = new NodeList();
        var count = split.Children.Count;

        for (var i = 0; i < count; i++)
        {
            var child = split.Children[i];
            var weight = i < split.Weights.Count && split.Weights[i] > 0.01 ? split.Weights[i] : 1.0;
            var childTopLeft = isTopLeft && i == 0;
            var childTopRight = isTopRight && (isHorizontal ? i == count - 1 : i == 0);

            var slot = new Div
            {
                Key = $"split-child-{child.Id}",
                Style = string.Create(
                    CultureInfo.InvariantCulture,
                    $"display: flex; flex-direction: column; flex: {weight:0.####} 1 0px; min-width: 0; min-height: 0; overflow: hidden;"),
                Children = [RenderDockNode(child, childTopLeft, childTopRight)],
            };
            children.Add(slot);

            if (i < count - 1)
            {
                var capturedSplit = split;
                var capturedIndex = i;
                var isDragging = ReferenceEquals(_draggingSplit, capturedSplit) && _draggingIndex == capturedIndex;
                var splitterClass = isHorizontal
                    ? (isDragging ? "octopus-dock-splitter-v dragging" : "octopus-dock-splitter-v")
                    : (isDragging ? "octopus-dock-splitter-h dragging" : "octopus-dock-splitter-h");

                children.Add(new Div
                {
                    Key = $"split-div-{split.Id}-{i}",
                    Class = splitterClass,
                    Attributes = { ["data-slot"] = "octopus-dock-splitter" },
                    OnPointerDown = e =>
                    {
                        if (e.Button != PointerButtons.Left)
                        {
                            return;
                        }

                        e.StopPropagation();
                        _draggingSplit = capturedSplit;
                        _draggingIndex = capturedIndex;
                        _dragLastCoord = isHorizontal ? e.Position.X : e.Position.Y;
                        Bump();
                    },
                });
            }
        }

        return new Div
        {
            Key = $"split-{split.Id}",
            Class = isHorizontal ? "octopus-dock-split-row" : "octopus-dock-split-col",
            Attributes = { ["data-slot"] = "octopus-dock-split" },
            Children = children,
        };
    }

    private Node RenderGroup(DockGroup group, bool isTopLeft, bool isTopRight)
    {
        var activePane = group.ActivePane ?? group.Panes.FirstOrDefault();
        var isMenuOpen = string.Equals(_openMenuGroupId, group.Id, StringComparison.Ordinal);
        var capturedGroup = group;

        var stripChildren = new NodeList();

        if (isTopLeft && TopLeading is not null)
        {
            stripChildren.Add(TopLeading);
        }

        // Tabs row
        var tabsRow = new NodeList();
        foreach (var pane in group.Panes)
        {
            var capturedPane = pane;
            var isSelected = activePane is not null && ReferenceEquals(activePane, pane);
            var isDraggedTab = _isDraggingTab && ReferenceEquals(_pendingDragPane, pane);
            var tabClass = isSelected ? "octopus-dock-tab active" : "octopus-dock-tab";
            if (isDraggedTab)
            {
                tabClass += " dragging";
            }

            var tabContent = new NodeList();
            if (pane.Icon is { } paneIcon)
            {
                tabContent.Add(new Div
                {
                    Class = "octopus-dock-tab-icon",
                    Style = "display: inline-flex; align-items: center; justify-content: center; flex-shrink: 0; opacity: 0.85;",
                    Attributes = { ["data-slot"] = "dock-tab-icon" },
                    Children = [new Icon { Document = paneIcon, Size = "13px" }],
                });
            }

            var activityIndicator = ResolveActivityIndicator(pane);
            if (activityIndicator is { } activity)
            {
                tabContent.Add(new Div
                {
                    Class = "octopus-dock-tab-activity",
                    Style = $"width: 6px; height: 6px; border-radius: 50%; flex-shrink: 0; background-color: {activity.Color};",
                    Attributes =
                    {
                        ["data-slot"] = "dock-tab-activity",
                        ["data-activity"] = activity.Slug,
                    },
                });
            }

            tabContent.Add(new Text(string.IsNullOrWhiteSpace(pane.Title) ? pane.Id : pane.Title)
            {
                Class = "octopus-dock-tab-title",
            });

            if (pane.IsDirty)
            {
                tabContent.Add(new Div
                {
                    Class = "octopus-dock-tab-dirty",
                    Style = "width:6px;height:6px;border-radius:50%;flex-shrink:0;background-color:var(--arc-accent,var(--arc-foreground));",
                    Attributes = { ["data-slot"] = "dock-tab-dirty" },
                });
            }

            if (pane.CanClose)
            {
                var closeBtn = new Div
                {
                    Class = isSelected ? "octopus-dock-tab-close visible" : "octopus-dock-tab-close",
                    Attributes =
                    {
                        ["data-action"] = "dock-close-tab",
                        ["data-window-region"] = "client",
                        ["aria-label"] = AppLangResources.Get(AppLangResourceKind.CloseItem),
                    },
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        ClosePane(capturedPane);
                    },
                    Children = [new Icon { Document = ArcIcons.X, Size = "11px" }],
                };
                tabContent.Add(closeBtn);
            }

            var tabNode = new Div
            {
                Key = $"tab-{pane.Id}",
                Ref = GetOrCreateRef(_tabRefs, pane.Id),
                Class = tabClass,
                Attributes =
                {
                    ["data-slot"] = "dock-tab",
                    ["data-pane-id"] = pane.Id,
                    ["data-active"] = isSelected ? "true" : "false",
                    ["data-window-region"] = "client",
                },
                OnPointerDown = e =>
                {
                    var isContextTrigger = e.Button == PointerButtons.Right
                        || (e.Button == PointerButtons.Left && e.Modifiers.HasFlag(KeyModifiers.Control));
                    if (isContextTrigger)
                    {
                        return;
                    }

                    e.StopPropagation();
                    if (e.Button == PointerButtons.Middle && capturedPane.CanClose)
                    {
                        ClosePane(capturedPane);
                        return;
                    }

                    if (e.Button == PointerButtons.Left || e.Buttons.HasFlag(PointerButtons.Left))
                    {
                        _suppressNextTabClick = false;
                        if (capturedPane.CanMove)
                        {
                            BeginTabPress(capturedPane, capturedGroup, e);
                        }
                    }
                },
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (_suppressNextTabClick)
                    {
                        _suppressNextTabClick = false;
                        return;
                    }

                    ActivatePane(capturedPane);
                },
                Children = tabContent,
            };

            tabsRow.Add(new ContextMenu
            {
                Key = $"tab-ctx-{pane.Id}",
                Items = BuildTabContextMenuItems(capturedPane, capturedGroup),
                Children = [tabNode],
            });
        }

        stripChildren.Add(new Div
        {
            Class = "octopus-dock-tabs-row",
            Attributes = { ["data-window-region"] = "client" },
            Children = tabsRow,
        });

        // Inline "+" button right after the last tab
        var addButton = new Div
        {
            Class = "octopus-dock-add-btn",
            Attributes =
            {
                ["data-slot"] = "strip-add-button",
                ["data-action"] = "topbar-new-tab",
                ["data-window-region"] = "client",
                ["aria-label"] = AppLangResources.Get(AppLangResourceKind.NewTab),
            },
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                _openMenuGroupId = null;
                OnAddTabRequested?.Invoke(capturedGroup, e.Position.X);
            },
            Children = [new Icon { Document = ArcIcons.Plus, Size = "14px" }],
        };
        stripChildren.Add(addButton);

        // Flexible empty window-drag caption region
        var dragSpacer = new Div
        {
            Class = "octopus-dock-drag-spacer",
            Attributes =
            {
                ["data-slot"] = "octopus-titlebar-drag",
                ["data-window-region"] = "caption",
            },
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left)
                {
                    return;
                }

                var now = Environment.TickCount64;
                if (now - _lastCaptionDownMs <= 350)
                {
                    _lastCaptionDownMs = 0;
                    OnTitleDoubleClick?.Invoke();
                    return;
                }

                _lastCaptionDownMs = now;
                OnDragStart?.Invoke();
            },
        };
        stripChildren.Add(dragSpacer);

        // Right-side actions: per-group "..." split/overflow menu + TopTrailing (indicators, RunConfigs, PanelRight, captions)
        var rightActions = new NodeList
        {
            new Div
            {
                Class = isMenuOpen ? "octopus-dock-action-btn active" : "octopus-dock-action-btn",
                Attributes =
                {
                    ["data-action"] = "dock-group-menu",
                    ["data-window-region"] = "client",
                    ["aria-label"] = AppLangResources.Get(AppLangResourceKind.SplitRight),
                },
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    _openMenuGroupId = isMenuOpen ? null : capturedGroup.Id;
                    Bump();
                },
                Children = [new Icon { Document = ArcIcons.Ellipsis, Size = "14px" }],
            },
        };

        if (isTopRight && TopTrailing is not null)
        {
            rightActions.Add(TopTrailing);
        }

        stripChildren.Add(new Div
        {
            Class = "octopus-dock-strip-actions",
            Attributes = { ["data-window-region"] = "client" },
            OnPointerDown = e => e.StopPropagation(),
            Children = rightActions,
        });

        if (_isDraggingTab && string.Equals(_dropStripGroupId, group.Id, StringComparison.Ordinal))
        {
            stripChildren.Add(new Div
            {
                Key = $"tab-drop-line-{group.Id}",
                Class = "octopus-dock-tab-drop-line",
                Style = string.Create(CultureInfo.InvariantCulture, $"left: {_dropStripLineX:0.##}px;"),
                Attributes = { ["data-slot"] = "dock-tab-drop-line" },
            });
        }

        var strip = new Div
        {
            Ref = GetOrCreateRef(_groupStripRefs, group.Id),
            Class = "octopus-dock-strip",
            Attributes =
            {
                ["data-slot"] = isTopLeft ? "octopus-topbar" : "octopus-dock-strip",
                ["data-group-id"] = group.Id,
            },
            Children = stripChildren,
        };

        var contentChildren = new NodeList();
        if (activePane is not null)
        {
            OnHydratePane?.Invoke(activePane);
            var warmIds = UpdateWarmPanesForGroup(group, activePane);
            for (var i = 0; i < group.Panes.Count; i++)
            {
                var candidate = group.Panes[i];
                if (!warmIds.Contains(candidate.Id))
                {
                    continue;
                }

                var resolved = candidate.ResolveContent();
                if (resolved is null)
                {
                    continue;
                }

                var isActivePane = ReferenceEquals(candidate, activePane);
                contentChildren.Add(new Div
                {
                    Key = $"pane-host-{candidate.Id}",
                    Style = isActivePane
                        ? "display: flex; flex-direction: column; flex: 1; min-width: 0; min-height: 0; width: 100%; height: 100%;"
                        : "display: none;",
                    Attributes =
                    {
                        ["data-slot"] = "octopus-dock-pane-host",
                        ["data-pane-id"] = candidate.Id,
                        ["data-active"] = isActivePane ? "true" : "false",
                    },
                    Children = [resolved],
                });
            }
        }
        else if (EmptyContent is not null)
        {
            _warmPaneOrderByGroup.Remove(group.Id);
            contentChildren.Add(EmptyContent);
        }

        if (_isDraggingTab
            && string.Equals(_dropBodyGroupId, group.Id, StringComparison.Ordinal)
            && _dropBodyZone is { } dropZone)
        {
            var zoneSlug = dropZone switch
            {
                DockDropZone.Left => "left",
                DockDropZone.Right => "right",
                DockDropZone.Top => "top",
                DockDropZone.Bottom => "bottom",
                _ => "center",
            };

            contentChildren.Add(new Div
            {
                Key = $"drop-preview-{group.Id}",
                Class = $"octopus-dock-drop-preview {zoneSlug}",
                Attributes =
                {
                    ["data-slot"] = "dock-drop-preview",
                    ["data-drop-zone"] = zoneSlug,
                },
            });
        }

        var body = new Div
        {
            Ref = GetOrCreateRef(_groupBodyRefs, group.Id),
            Class = "octopus-dock-body",
            Attributes =
            {
                ["data-slot"] = "octopus-dock-body",
                ["data-group-id"] = group.Id,
            },
            Children = contentChildren,
        };

        var groupChildren = new NodeList { strip, body };
        if (isMenuOpen)
        {
            groupChildren.Add(BuildGroupOverflowMenu(capturedGroup, isTopRight));
        }

        return new Div
        {
            Key = $"group-{group.Id}",
            Class = "octopus-dock-group",
            Attributes =
            {
                ["data-slot"] = "octopus-dock-group",
                ["data-group-id"] = group.Id,
            },
            Children = groupChildren,
        };
    }

    private Node BuildGroupOverflowMenu(DockGroup group, bool isTopRight)
    {
        var rightOffset = isTopRight ? "42px" : "8px";
        var hasMultiple = group.Panes.Count > 1;
        var hasAny = group.Panes.Count > 0;

        var items = new NodeList
        {
            BuildMenuItem(ArcIcons.Columns2, AppLangResources.Get(AppLangResourceKind.SplitRight), enabled: hasAny, () =>
            {
                _openMenuGroupId = null;
                OnSplitRight?.Invoke(group);
                Bump();
            }),
            BuildMenuItem(ArcIcons.Rows2, AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupBelow), enabled: hasAny, () =>
            {
                _openMenuGroupId = null;
                OnSplitDown?.Invoke(group);
                Bump();
            }),
            new Div { Class = "octopus-menu-divider" },
            BuildMenuItem(ArcIcons.X, AppLangResources.Get(AppLangResourceKind.TabMenuCloseOthers), enabled: hasMultiple, () =>
            {
                _openMenuGroupId = null;
                OnCloseOtherPanes?.Invoke(group);
                Bump();
            }),
            BuildMenuItem(ArcIcons.X, AppLangResources.Get(AppLangResourceKind.TabMenuCloseAll), enabled: hasAny, () =>
            {
                _openMenuGroupId = null;
                OnCloseAllPanes?.Invoke(group);
                Bump();
            }),
        };

        return new Div
        {
            Class = "octopus-floating-menu",
            Style = $"position: absolute; top: calc(var(--octopus-top-row-height, 34px) + 2px); right: {rightOffset}; width: 176px; z-index: 42;",
            Attributes = { ["data-slot"] = "dock-group-overflow-menu" },
            OnPointerDown = e => e.StopPropagation(),
            Children = items,
        };
    }

    private static Node BuildMenuItem(AwAUI.Svg.SvgDocument icon, string label, bool enabled, Action onClick)
    {
        return new Div
        {
            Class = enabled ? "octopus-floating-menu-item" : "octopus-floating-menu-item disabled",
            OnClick = e =>
            {
                e.StopPropagation();
                if (enabled)
                {
                    onClick();
                }
            },
            Children =
            [
                new Icon { Document = icon, Size = "13px" },
                new Text(label) { Style = "flex: 1; white-space: nowrap; overflow: hidden;" },
            ],
        };
    }

    private IReadOnlyList<ArcMenuItem> BuildTabContextMenuItems(DockPane pane, DockGroup group)
    {
        var hasOtherClosable = group.Panes.Any(p => p.CanClose && !ReferenceEquals(p, pane));
        var hasAnyClosable = group.Panes.Any(static p => p.CanClose);
        var canSplitRight = OnSplitPaneRight is not null
            || OnSplitRight is not null
            || (pane.CanMove && group.Panes.Count > 1);
        var canSplitDown = OnSplitPaneDown is not null
            || OnSplitDown is not null
            || (pane.CanMove && group.Panes.Count > 1);

        return
        [
            new ArcMenuItem(
                Id: "split-right",
                Label: AppLangResources.Get(AppLangResourceKind.SplitRight),
                Icon: ArcIcons.Columns2,
                IsEnabled: canSplitRight,
                OnClick: () => SplitPaneRight(pane, group)),
            new ArcMenuItem(
                Id: "split-down",
                Label: AppLangResources.Get(AppLangResourceKind.TabMenuNewGroupBelow),
                Icon: ArcIcons.Rows2,
                IsEnabled: canSplitDown,
                OnClick: () => SplitPaneDown(pane, group)),
            new ArcMenuItem(
                Id: "open-in-new-window",
                Label: AppLangResources.Get(AppLangResourceKind.OpenInNewWindow),
                Icon: ArcIcons.ExternalLink,
                IsEnabled: OnDetachTabRequested is not null,
                OnClick: () => OnDetachTabRequested?.Invoke(pane)),
            ArcMenuItem.Separator("tab-ctx-sep-close"),
            new ArcMenuItem(
                Id: "close-tab",
                Label: AppLangResources.Get(AppLangResourceKind.CloseItem),
                Icon: ArcIcons.X,
                IsEnabled: pane.CanClose,
                OnClick: () => ClosePane(pane)),
            new ArcMenuItem(
                Id: "close-other-tabs",
                Label: AppLangResources.Get(AppLangResourceKind.TabMenuCloseOthers),
                Icon: ArcIcons.X,
                IsEnabled: hasOtherClosable,
                OnClick: () => CloseOtherPanesInGroup(pane, group)),
            new ArcMenuItem(
                Id: "close-all-tabs",
                Label: AppLangResources.Get(AppLangResourceKind.TabMenuCloseAll),
                Icon: ArcIcons.X,
                IsEnabled: hasAnyClosable,
                OnClick: () => CloseAllPanesInGroup(group)),
        ];
    }

    private (string Slug, string Color)? ResolveActivityIndicator(DockPane pane)
    {
        if (pane.Metadata.TryGetValue("activity", out var activity) && !string.IsNullOrWhiteSpace(activity))
        {
            if (activity.Equals("waiting", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("attention", StringComparison.OrdinalIgnoreCase))
            {
                return ("attention", "var(--arc-warning, #f59e0b)");
            }

            if (activity.Equals("running", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("busy", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("active", StringComparison.OrdinalIgnoreCase)
                || activity.Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                return ("running", "var(--arc-accent, #3b82f6)");
            }
        }

        if (IsPaneActiveIndicator?.Invoke(pane) == true)
        {
            return ("running", "var(--arc-accent, #3b82f6)");
        }

        return null;
    }

    private void SplitPaneRight(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneRight is not null)
        {
            OnSplitPaneRight(pane);
        }
        else if (OnSplitRight is not null)
        {
            ActivatePane(pane);
            OnSplitRight(group);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Right);
        }

        Bump();
    }

    private void SplitPaneDown(DockPane pane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnSplitPaneDown is not null)
        {
            OnSplitPaneDown(pane);
        }
        else if (OnSplitDown is not null)
        {
            ActivatePane(pane);
            OnSplitDown(group);
        }
        else
        {
            TrySplitDockTab(pane, group, DockDropZone.Bottom);
        }

        Bump();
    }

    private void CloseOtherPanesInGroup(DockPane keepPane, DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnCloseOtherTabs is not null)
        {
            OnCloseOtherTabs(keepPane);
        }
        else
        {
            var toClose = group.Panes.Where(p => p.CanClose && !ReferenceEquals(p, keepPane)).ToArray();
            foreach (var candidate in toClose)
            {
                ClosePane(candidate);
            }
        }

        Bump();
    }

    private void CloseAllPanesInGroup(DockGroup group)
    {
        _openMenuGroupId = null;
        if (OnCloseAllPanes is not null)
        {
            OnCloseAllPanes(group);
        }
        else
        {
            var toClose = group.Panes.Where(static p => p.CanClose).ToArray();
            foreach (var candidate in toClose)
            {
                ClosePane(candidate);
            }
        }

        Bump();
    }

    private void ActivatePane(DockPane pane)
    {
        OnHydratePane?.Invoke(pane);
        if (OnActivatePane is not null)
        {
            OnActivatePane(pane);
        }
        else
        {
            Workspace?.ActivatePane(pane);
        }

        Bump();
    }

    private void ClosePane(DockPane pane)
    {
        if (OnClosePane is not null)
        {
            OnClosePane(pane);
        }
        else
        {
            Workspace?.ClosePane(pane);
        }

        Bump();
    }

    private static Ref<Element> GetOrCreateRef(Dictionary<string, Ref<Element>> map, string key)
    {
        if (!map.TryGetValue(key, out var r))
        {
            r = new Ref<Element>();
            map[key] = r;
        }

        return r;
    }

    private HashSet<string> UpdateWarmPanesForGroup(DockGroup group, DockPane activePane)
    {
        if (!_warmPaneOrderByGroup.TryGetValue(group.Id, out var order))
        {
            order = new List<string>(MaxWarmMountedPanesPerGroup + 1);
            _warmPaneOrderByGroup[group.Id] = order;
        }

        _groupPaneIdsScratch.Clear();
        for (var i = 0; i < group.Panes.Count; i++)
        {
            _groupPaneIdsScratch.Add(group.Panes[i].Id);
        }

        for (var i = order.Count - 1; i >= 0; i--)
        {
            if (!_groupPaneIdsScratch.Contains(order[i]))
            {
                order.RemoveAt(i);
            }
        }

        order.Remove(activePane.Id);
        order.Add(activePane.Id);

        while (order.Count > MaxWarmMountedPanesPerGroup)
        {
            order.RemoveAt(0);
        }

        _warmSetScratch.Clear();
        for (var i = 0; i < order.Count; i++)
        {
            _warmSetScratch.Add(order[i]);
        }

        return _warmSetScratch;
    }

    private void PruneStaleRefs()
    {
        if (Workspace is null)
        {
            _groupStripRefs.Clear();
            _groupBodyRefs.Clear();
            _tabRefs.Clear();
            _warmPaneOrderByGroup.Clear();
            return;
        }

        _liveGroupsScratch.Clear();
        _livePanesScratch.Clear();
        foreach (var set in _panesByGroupScratch.Values)
        {
            set.Clear();
        }

        foreach (var group in Workspace.AllGroups())
        {
            _liveGroupsScratch.Add(group.Id);
            if (!_panesByGroupScratch.TryGetValue(group.Id, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _panesByGroupScratch[group.Id] = set;
            }

            for (var i = 0; i < group.Panes.Count; i++)
            {
                var paneId = group.Panes[i].Id;
                _livePanesScratch.Add(paneId);
                set.Add(paneId);
            }
        }

        RemoveStaleKeys(_groupStripRefs, _liveGroupsScratch);
        RemoveStaleKeys(_groupBodyRefs, _liveGroupsScratch);
        RemoveStaleKeys(_tabRefs, _livePanesScratch);

        List<string>? staleWarmGroups = null;
        foreach (var (groupId, order) in _warmPaneOrderByGroup)
        {
            if (!_liveGroupsScratch.Contains(groupId) || !_panesByGroupScratch.TryGetValue(groupId, out var memberSet))
            {
                staleWarmGroups ??= [];
                staleWarmGroups.Add(groupId);
            }
            else
            {
                for (var i = order.Count - 1; i >= 0; i--)
                {
                    if (!memberSet.Contains(order[i]))
                    {
                        order.RemoveAt(i);
                    }
                }
            }
        }

        if (staleWarmGroups is not null)
        {
            foreach (var groupId in staleWarmGroups)
            {
                _warmPaneOrderByGroup.Remove(groupId);
                _panesByGroupScratch.Remove(groupId);
            }
        }
    }

    private static void RemoveStaleKeys(Dictionary<string, Ref<Element>> map, HashSet<string> liveKeys)
    {
        List<string>? stale = null;
        foreach (var key in map.Keys)
        {
            if (!liveKeys.Contains(key))
            {
                stale ??= [];
                stale.Add(key);
            }
        }

        if (stale is null)
        {
            return;
        }

        for (var i = 0; i < stale.Count; i++)
        {
            map.Remove(stale[i]);
        }
    }

    private void BeginTabPress(DockPane pane, DockGroup group, PointerEvent e)
    {
        _pendingDragPane = pane;
        _pendingDragGroup = group;
        _dragPointerId = e.PointerId;
        _dragStartX = e.Position.X;
        _dragStartY = e.Position.Y;
        _dragPointerX = e.Position.X;
        _dragPointerY = e.Position.Y;
        _isDraggingTab = false;
        ClearDropTargets();
    }

    private void HandleContainerPointerMove(PointerEvent e)
    {
        if (_draggingSplit is not null)
        {
            var isHorizontal = _draggingSplit.Orientation == DockOrientation.Horizontal;
            var current = isHorizontal ? e.Position.X : e.Position.Y;
            var delta = current - _dragLastCoord;
            if (Math.Abs(delta) < 0.5)
            {
                return;
            }

            _dragLastCoord = current;
            var totalSize = isHorizontal
                ? Math.Max(320.0, Root?.ViewportSize.Width ?? 900.0)
                : Math.Max(240.0, Root?.ViewportSize.Height ?? 640.0);
            _draggingSplit.ResizeDivider(_draggingIndex, delta, totalSize);
            Bump();
            return;
        }

        if (_pendingDragPane is null)
        {
            return;
        }

        if (!_isDraggingTab)
        {
            if (e.PointerType == PointerType.Mouse && !e.Buttons.HasFlag(PointerButtons.Left))
            {
                ResetTabDragState(clearSuppressClick: false);
                return;
            }

            var dx = e.Position.X - _dragStartX;
            var dy = e.Position.Y - _dragStartY;
            if (Math.Sqrt((dx * dx) + (dy * dy)) <= DragThreshold)
            {
                return;
            }

            _isDraggingTab = true;
            _suppressNextTabClick = true;
            _openMenuGroupId = null;
            _layoutRootRef.Current?.SetPointerCapture(e.PointerId);
            _layoutRootRef.Current?.Focus();
        }

        _dragPointerX = e.Position.X;
        _dragPointerY = e.Position.Y;
        UpdateTabDropTarget(e.Position.X, e.Position.Y);
        Bump();
        e.StopPropagation();
    }

    private void HandleContainerPointerUp(PointerEvent e)
    {
        if (_draggingSplit is not null)
        {
            _draggingSplit = null;
            Bump();
            return;
        }

        if (_pendingDragPane is null)
        {
            return;
        }

        if (!_isDraggingTab)
        {
            ResetTabDragState(clearSuppressClick: false);
            return;
        }

        _layoutRootRef.Current?.ReleasePointerCapture(e.PointerId);
        UpdateTabDropTarget(e.Position.X, e.Position.Y);

        var draggedPane = _pendingDragPane;
        var stripGroupId = _dropStripGroupId;
        var stripInsertIndex = _dropStripInsertIndex;
        var bodyGroupId = _dropBodyGroupId;
        var bodyZone = _dropBodyZone;

        ResetTabDragState(clearSuppressClick: false);

        if (stripGroupId is not null && Workspace?.FindGroup(stripGroupId) is { } targetStripGroup)
        {
            TryReorderOrDockTab(draggedPane, targetStripGroup, stripInsertIndex);
        }
        else if (bodyGroupId is not null
            && bodyZone is { } zone
            && Workspace?.FindGroup(bodyGroupId) is { } targetBodyGroup)
        {
            if (zone == DockDropZone.Center)
            {
                if (!ReferenceEquals(draggedPane.Group, targetBodyGroup))
                {
                    TryReorderOrDockTab(draggedPane, targetBodyGroup, null);
                }
            }
            else
            {
                TrySplitDockTab(draggedPane, targetBodyGroup, zone);
            }
        }

        Bump();
        e.StopPropagation();
    }

    private void HandleContainerPointerCancel(PointerEvent e)
    {
        var changed = false;
        if (_draggingSplit is not null)
        {
            _draggingSplit = null;
            changed = true;
        }

        if (_pendingDragPane is not null || _isDraggingTab)
        {
            _layoutRootRef.Current?.ReleasePointerCapture(e.PointerId);
            ResetTabDragState(clearSuppressClick: true);
            changed = true;
        }

        if (changed)
        {
            Bump();
        }
    }

    private void HandleContainerKeyDown(KeyEvent e)
    {
        if (_isDraggingTab
            && (e.PhysicalKey == PhysicalKey.Escape || string.Equals(e.Key, "Escape", StringComparison.Ordinal)))
        {
            _layoutRootRef.Current?.ReleasePointerCapture(_dragPointerId);
            ResetTabDragState(clearSuppressClick: true);
            Bump();
            e.StopPropagation();
        }
    }

    private void UpdateTabDropTarget(double pointerX, double pointerY)
    {
        ClearDropTargets();
        if (Workspace is null || _pendingDragPane is null)
        {
            return;
        }

        var groups = Workspace.AllGroups().ToList();

        // 1. Tab strip hit-test (takes precedence for same-group and cross-group tab reorder)
        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (!_groupStripRefs.TryGetValue(group.Id, out var stripRef)
                || stripRef.Current is not { } stripEl)
            {
                continue;
            }

            var stripRect = stripEl.GetBoundingRect();
            if (stripRect.Width <= 0.0 || stripRect.Height <= 0.0 || !ContainsPoint(stripRect, pointerX, pointerY))
            {
                continue;
            }

            var insertIndex = group.Panes.Count;
            var lineViewportX = stripRect.X + 4.0;
            double? lastTabRight = null;
            var foundSlot = false;

            for (var i = 0; i < group.Panes.Count; i++)
            {
                var pane = group.Panes[i];
                if (!_tabRefs.TryGetValue(pane.Id, out var tabRef) || tabRef.Current is not { } tabEl)
                {
                    continue;
                }

                var tabRect = tabEl.GetBoundingRect();
                if (tabRect.Width <= 0.0)
                {
                    continue;
                }

                var midX = tabRect.X + (tabRect.Width * 0.5);
                if (pointerX < midX)
                {
                    insertIndex = i;
                    lineViewportX = tabRect.X - 1.0;
                    foundSlot = true;
                    break;
                }

                lastTabRight = tabRect.Right;
            }

            if (!foundSlot && lastTabRight.HasValue)
            {
                lineViewportX = lastTabRight.Value + 1.0;
            }

            _dropStripGroupId = group.Id;
            _dropStripInsertIndex = insertIndex;
            _dropStripLineX = Math.Clamp(lineViewportX - stripRect.X, 2.0, Math.Max(2.0, stripRect.Width - 4.0));
            return;
        }

        // 2. Group body hit-test (Left / Right / Top / Bottom split or Center cross-group merge)
        for (var g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            if (!_groupBodyRefs.TryGetValue(group.Id, out var bodyRef)
                || bodyRef.Current is not { } bodyEl)
            {
                continue;
            }

            var bodyRect = bodyEl.GetBoundingRect();
            if (bodyRect.Width <= 0.0 || bodyRect.Height <= 0.0 || !ContainsPoint(bodyRect, pointerX, pointerY))
            {
                continue;
            }

            var isSelfGroup = ReferenceEquals(_pendingDragPane.Group, group)
                || ReferenceEquals(_pendingDragGroup, group);
            var isSelfSinglePane = isSelfGroup && group.Panes.Count <= 1;
            var zone = ComputeBodyDropZone(
                pointerX - bodyRect.X,
                pointerY - bodyRect.Y,
                bodyRect.Width,
                bodyRect.Height,
                isSelfSinglePane);

            if (zone == DockDropZone.Center && isSelfGroup)
            {
                zone = null;
            }

            if (zone is not null)
            {
                _dropBodyGroupId = group.Id;
                _dropBodyZone = zone;
            }

            return;
        }
    }

    private static bool ContainsPoint(Rect rect, double x, double y) =>
        x >= rect.X && x <= rect.Right && y >= rect.Y && y <= rect.Bottom;

    private void ClearDropTargets()
    {
        _dropStripGroupId = null;
        _dropStripInsertIndex = 0;
        _dropStripLineX = 0.0;
        _dropBodyGroupId = null;
        _dropBodyZone = null;
    }

    private void ResetTabDragState(bool clearSuppressClick)
    {
        _pendingDragPane = null;
        _pendingDragGroup = null;
        _isDraggingTab = false;
        ClearDropTargets();
        if (clearSuppressClick)
        {
            _suppressNextTabClick = false;
        }
    }
}
