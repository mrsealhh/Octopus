using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.Terminal.Avalonia;
using TKCode.Arc;

namespace Octopus.App.Explorer.Files;

/// <summary>The file tree: a click opens a folder or a file (Enter too), the context menu acts on the row under the pointer.</summary>
public partial class FileTreeView : UserControl
{
    private FileTreeViewModel? _model;
    private FileNodeViewModel? _dropHighlightNode;
    private string? _lastDropTargetDir;
    private object? _lastDragSource;
    private Point _lastDragPoint;
    private bool _hasLastDragPoint;

    public FileTreeView()
    {
        InitializeComponent();
        Tree.ChildrenSelector = static node => (node as FileNodeViewModel)?.Children;
        Tree.HeaderSelector = static node => (node as FileNodeViewModel)?.Name;
        Tree.ItemExpanded += OnItemExpanded;
        Tree.ItemCollapsed += OnItemCollapsed;
        Tree.ItemInvoked += OnItemInvoked;
        Tree.AddHandler(KeyDownEvent, OnTreeKeyDown, RoutingStrategies.Tunnel);
        Tree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel);
        Tree.AddHandler(ContextRequestedEvent, OnTreeContextRequested, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDropAsync);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ClearDropHighlight();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            ClearDropHighlight();
            _model.CopyRequested -= OnCopyRequested;
            _model.CollapseAllRequested -= OnCollapseAllRequested;
        }
        _model = DataContext as FileTreeViewModel;
        if (_model is null) return;
        _model.CopyRequested += OnCopyRequested;
        _model.CollapseAllRequested += OnCollapseAllRequested;

        MenuFactory.Attach(Tree,
        [
            new(AppLangResources.Get(AppLangResourceKind.ExplorerOpen), _model.OpenContextCommand, Glyph: ArcIcons.FileText),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerReveal), _model.RevealContextCommand, SeparatorBefore: true, Glyph: ArcIcons.FolderOpen),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath), _model.CopyContextPathCommand, Glyph: ArcIcons.Copy),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerCopyRelativePath), _model.CopyContextRelativePathCommand, Glyph: ArcIcons.Link),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerNewFileMenu), _model.NewFileHereCommand, SeparatorBefore: true, Glyph: ArcIcons.FilePlus),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerNewFolderMenu), _model.NewFolderHereCommand, Glyph: ArcIcons.Folder),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerUploadFilesMenu), _model.UploadFilesHereCommand, SeparatorBefore: true, Glyph: ArcIcons.Upload),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerUploadFoldersMenu), _model.UploadFoldersHereCommand, Glyph: ArcIcons.FolderOpen),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerRenameMenu), _model.RenameContextCommand, SeparatorBefore: true, Glyph: ArcIcons.Pencil),
            new(AppLangResources.Get(AppLangResourceKind.ExplorerDeleteMenu), _model.DeleteContextCommand, IsDestructive: true, Glyph: ArcIcons.Trash2),
        ]);
    }

    private void OnItemExpanded(object? sender, TreeViewItemEventArgs e)
    {
        if (e.Item is not FileNodeViewModel node) return;
        node.IsExpanded = true;
        _ = _model?.EnsureLoadedAsync(node);
    }

    private void OnItemCollapsed(object? sender, TreeViewItemEventArgs e)
    {
        if (e.Item is FileNodeViewModel node) node.IsExpanded = false;
    }

    private void OnCollapseAllRequested(object? sender, EventArgs e) => Tree.CollapseAll();

    private void OnItemInvoked(object? sender, TreeViewItemEventArgs e)
    {
        if (e.Item is FileNodeViewModel node) _model?.RequestOpen(node);
    }

    private void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model?.SelectedNode is not { } node) return;
        if (e.Key == Key.F2 && e.KeyModifiers == KeyModifiers.None)
        {
            _model.ContextNode = node;
            if (_model.RenameContextCommand.CanExecute(null))
            {
                _model.RenameContextCommand.Execute(null);
                e.Handled = true;
            }
        }
        else if ((e.Key == Key.Delete && e.KeyModifiers == KeyModifiers.None)
                 || (OperatingSystem.IsMacOS() && e.Key == Key.Back && e.KeyModifiers == KeyModifiers.Meta))
        {
            _model.ContextNode = node;
            if (_model.DeleteContextCommand.CanExecute(null))
            {
                _model.DeleteContextCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    /// <summary>The row under the pointer becomes the target of the context menu (and is selected, like a file manager does).</summary>
    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_model is null) return;
        var props = e.GetCurrentPoint(Tree).Properties;
        var isContextClick = props.IsRightButtonPressed
                             || (OperatingSystem.IsMacOS() && props.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Control));
        if (!isContextClick) return;
        SetContextTarget(NodeAt(e.Source) ?? NodeAtPoint(e.GetPosition(Tree)));
    }

    /// <summary>
    /// Ensures <see cref="FileTreeViewModel.ContextNode"/> is updated before the context menu opens, covering right-click,
    /// macOS Ctrl+Click, and keyboard invocation (Shift+F10 / Menu key).
    /// </summary>
    private void OnTreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_model is null) return;
        if (e.TryGetPosition(Tree, out var pos))
        {
            SetContextTarget(NodeAt(e.Source) ?? NodeAtPoint(pos));
        }
        else
        {
            _model.ContextNode = _model.SelectedNode;
        }
    }

    private void SetContextTarget(FileNodeViewModel? node)
    {
        if (_model is null) return;
        _model.ContextNode = node;
        if (node is not null) _model.SelectedNode = node;
    }

    private FileNodeViewModel? NodeAtPoint(Point point) =>
        Tree.InputHitTest(point) is { } hit ? NodeAt(hit) : null;

    /// <summary>
    /// Resolves the row model from any hit element inside a tree row — including the row's label template, right-side
    /// blank space, and left-side indent / chevron area drawn by <c>TreeViewRow</c> itself.
    /// </summary>
    private static FileNodeViewModel? NodeAt(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual.DataContext is FileNodeViewModel node) return node;
            if (visual is Control control)
            {
                foreach (var child in control.GetVisualChildren())
                {
                    if (child is ContentPresenter { Content: FileNodeViewModel presented }) return presented;
                }
            }
        }
        for (var element = source as StyledElement; element is not null; element = element.Parent)
        {
            if (element.DataContext is FileNodeViewModel node) return node;
        }
        return null;
    }

    private async void OnCopyRequested(object? sender, string text)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (_model?.Root is null || !TerminalFileDrop.HasFiles(e.DataTransfer))
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            ClearDropHighlight();
            return;
        }

        var pos = e.GetPosition(Tree);
        if (_hasLastDragPoint
            && ReferenceEquals(e.Source, _lastDragSource)
            && Math.Abs(pos.X - _lastDragPoint.X) < 2
            && Math.Abs(pos.Y - _lastDragPoint.Y) < 2
            && _lastDropTargetDir is not null)
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
            return;
        }
        _lastDragSource = e.Source;
        _lastDragPoint = pos;
        _hasLastDragPoint = true;

        var hovered = NodeAt(e.Source) ?? NodeAtPoint(pos);
        var resolved = _model.ResolveDropTarget(hovered);
        if (resolved is null)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            ClearDropHighlight();
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        UpdateDropHighlight(resolved.Value.TargetDirectory, resolved.Value.HighlightNode, resolved.Value.DisplayName);
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => ClearDropHighlight();

    private async void OnDropAsync(object? sender, DragEventArgs e)
    {
        var hovered = NodeAt(e.Source) ?? NodeAtPoint(e.GetPosition(Tree));
        var resolved = _model?.ResolveDropTarget(hovered);
        // Extract local paths synchronously before any await: the platform disposes the drag payload on return.
        var paths = TerminalFileDrop.ExtractLocalPaths(e.DataTransfer);
        ClearDropHighlight();

        if (_model is null || resolved is null || paths.Count == 0)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        try
        {
            await _model.UploadPathsAsync(paths, resolved.Value.TargetDirectory);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("explorer:drop-upload", ex);
        }
    }

    private void UpdateDropHighlight(string targetDir, FileNodeViewModel? folderNode, string displayName)
    {
        if (_model is null) return;
        if (string.Equals(_lastDropTargetDir, targetDir, StringComparison.Ordinal) && ReferenceEquals(_dropHighlightNode, folderNode))
        {
            return;
        }
        _lastDropTargetDir = targetDir;
        if (!ReferenceEquals(_dropHighlightNode, folderNode))
        {
            _dropHighlightNode?.IsDropTarget = false;
            _dropHighlightNode = folderNode;
            _dropHighlightNode?.IsDropTarget = true;
        }
        _model.IsDropTargetRoot = folderNode is null;
        _model.DropHintText = AppLangResources.Format(AppLangResourceKind.ExplorerDropIntoHint, displayName);
    }

    private void ClearDropHighlight()
    {
        _lastDropTargetDir = null;
        _lastDragSource = null;
        _hasLastDragPoint = false;
        _dropHighlightNode?.IsDropTarget = false;
        _dropHighlightNode = null;
        if (_model is not null)
        {
            _model.IsDropTargetRoot = false;
            _model.DropHintText = "";
        }
    }
}
