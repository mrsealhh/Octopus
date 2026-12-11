using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.Core.Projects;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Motion;

namespace Octopus.App.Sidebar;

public partial class ItemRowView : UserControl
{
    private const double LiftScale = 1.015;

    private ItemRowViewModel? _model;
    private ScaleTransform? _dragScale;
    private TranslateTransform? _dragTranslate;
    private MotionValue<double>? _dragOffsetMotion;
    private MotionValue<double>? _dragScaleMotion;
    private int _offsetGeneration;
    private int _scaleGeneration;

    public ItemRowView()
    {
        InitializeComponent();
        Editor.PropertyChanged += OnEditorPropertyChanged;
    }

    internal double CurrentDragOffsetY => _dragTranslate?.Y ?? 0;

    internal bool IsDragging => Classes.Contains("dragging");

    /// <summary>Shows where a dragged top-level session would be inserted relative to this row group.</summary>
    public void ShowDropMark(DropMark mark)
    {
        BeforeLine.IsVisible = mark == DropMark.Before;
        AfterLine.IsVisible = mark == DropMark.After;
    }

    /// <summary>Lifts or lands this row group with subtle elevation and spring scale while dragging.</summary>
    public void SetDragging(bool dragging)
    {
        Classes.Set("dragging", dragging);
        var targetScale = dragging ? LiftScale : 1.0;
        var generation = ++_scaleGeneration;

        if (!dragging && _dragScale is null)
        {
            return;
        }

        EnsureDragTransforms();
        if (ArcMotion.GetEffectiveLevel(this) != ArcMotionLevel.Full || !this.IsAttachedToVisualTree())
        {
            _dragScaleMotion?.Jump(targetScale);
            _dragScale!.ScaleX = targetScale;
            _dragScale.ScaleY = targetScale;
            return;
        }

        if (_dragScaleMotion is null)
        {
            _dragScaleMotion = new MotionValue<double>(this, _dragScale!.ScaleX, MotionVectors.Double);
            _dragScaleMotion.Changed += s =>
            {
                if (_dragScale is not null)
                {
                    _dragScale.ScaleX = s;
                    _dragScale.ScaleY = s;
                }
            };
        }
        _ = AnimateScaleAsync(generation, targetScale);
    }

    /// <summary>Sets this row's vertical drag translation immediately (used for 1:1 pointer tracking).</summary>
    internal void SetDragOffset(double y)
    {
        _offsetGeneration++;
        EnsureDragTransforms();
        _dragOffsetMotion?.Jump(y);
        _dragTranslate!.Y = y;
    }

    /// <summary>Springs this row's vertical drag translation to <paramref name="targetY"/>.</summary>
    internal Task<bool> AnimateDragOffsetAsync(double targetY)
    {
        var generation = ++_offsetGeneration;
        EnsureDragTransforms();

        if (ArcMotion.GetEffectiveLevel(this) != ArcMotionLevel.Full || !this.IsAttachedToVisualTree())
        {
            _dragOffsetMotion?.Jump(targetY);
            _dragTranslate!.Y = targetY;
            return Task.FromResult(true);
        }

        if (_dragOffsetMotion is null)
        {
            _dragOffsetMotion = new MotionValue<double>(this, _dragTranslate!.Y, MotionVectors.Double);
            _dragOffsetMotion.Changed += y => _dragTranslate?.Y = y;
        }
        return RunOffsetAnimationAsync(generation, targetY);
    }

    /// <summary>Stops active drag motion and clears temporary transforms on this row.</summary>
    internal void ResetDragMotion()
    {
        _offsetGeneration++;
        _scaleGeneration++;
        Classes.Set("dragging", false);
        _dragOffsetMotion?.Dispose();
        _dragOffsetMotion = null;
        _dragScaleMotion?.Dispose();
        _dragScaleMotion = null;
        _dragTranslate = null;
        _dragScale = null;
        RowRoot.RenderTransform = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ResetDragMotion();
    }

    private void EnsureDragTransforms()
    {
        if (_dragTranslate is not null && _dragScale is not null)
        {
            return;
        }
        _dragScale = new ScaleTransform(1.0, 1.0);
        _dragTranslate = new TranslateTransform(0.0, 0.0);
        RowRoot.RenderTransformOrigin = RelativePoint.Center;
        RowRoot.RenderTransform = new TransformGroup
        {
            Children =
            {
                _dragScale,
                _dragTranslate,
            },
        };
    }

    private async Task AnimateScaleAsync(int generation, double targetScale)
    {
        if (_dragScaleMotion is not { } motion)
        {
            return;
        }
        var arrived = await motion.AnimateTo(targetScale, MotionSpec.Spring(ArcSpring.Snappy));
        if (arrived && generation == _scaleGeneration && _dragScale is not null)
        {
            _dragScale.ScaleX = targetScale;
            _dragScale.ScaleY = targetScale;
        }
    }

    private async Task<bool> RunOffsetAnimationAsync(int generation, double targetY)
    {
        if (_dragOffsetMotion is not { } motion)
        {
            return false;
        }
        var arrived = await motion.AnimateTo(targetY, MotionSpec.Spring(ArcSpring.Snappy));
        if (arrived && generation == _offsetGeneration && _dragTranslate is not null)
        {
            _dragTranslate.Y = targetY;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Returns true when <paramref name="source"/> is an interactive control that should handle its own pointer press
    /// (expand/collapse pills, inline rename editor, or a nested child row) instead of starting a drag on this row.
    /// </summary>
    internal bool ShouldIgnoreDragStart(Visual? source)
    {
        if (source is null) return true;
        if (_model is null || !_model.CanReorder || _model.IsRenaming) return true;

        // Only initiate top-level drag from the primary RowButton (excluding SpawnedChildren gutter, SubagentListView, and Editor).
        if (!ReferenceEquals(source, RowButton) && !RowButton.IsVisualAncestorOf(source)) return true;

        // Ignore secondary action/toggle buttons inside the row (children pill / subagent pill / pop-out / close),
        // while allowing RowButton and DragHandle.
        return IsFromNestedButton(source);
    }

    /// <summary>
    /// Returns true when a double-tap originated inside a nested action/toggle button
    /// (such as close, pop-out, children toggle, or subagents toggle) rather than the row body.
    /// </summary>
    internal bool ShouldIgnoreDoubleTap(object? source) =>
        source is Visual visual && IsFromNestedButton(visual);

    private bool IsFromNestedButton(Visual source)
    {
        var button = source.FindAncestorOfType<Avalonia.Controls.Button>(includeSelf: true);
        return button is not null && !ReferenceEquals(button, RowButton);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _model?.PropertyChanged -= OnModelChanged;
        _model = DataContext as ItemRowViewModel;
        if (_model is null)
        {
            return;
        }
        _model.PropertyChanged += OnModelChanged;
        AttachContextMenu(_model);
    }

    internal static List<MenuFactory.Entry> MenuOf(ItemRowViewModel model)
    {
        // Close sits right under Rename so it is visible the moment the menu opens (issue #292); the destructive
        // style stays. The four ordering rows collapse into one Sort submenu to keep the menu short.
        var entries = new List<MenuFactory.Entry>
        {
            new(AppLangResources.Get(AppLangResourceKind.Rename), model.BeginRenameCommand, Glyph: ArcIcons.Pencil),
            new(AppLangResources.Get(AppLangResourceKind.CloseItem), model.CloseCommand, IsDestructive: true, Glyph: ArcIcons.X),
        };
        if (model.CanRestart)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.Restart), model.RestartCommand, SeparatorBefore: true, Glyph: ArcIcons.RotateCw));
        }
        entries.Add(new(AppLangResources.Get(AppLangResourceKind.MoveToRightGroup), model.MoveToNewGroupCommand, SeparatorBefore: !model.CanRestart, Glyph: ArcIcons.PanelRight));
        if (model.CanOpenInNewWindow)
        {
            entries.Add(new(
                model.OpenInNewWindowTooltip,
                model.OpenInNewWindowCommand,
                Glyph: Lucide.Geometry(LucideIconKind.ExternalLink)));
        }

        if (model.Item.Kind is ProjectItemKind.Terminal or ProjectItemKind.Agent)
        {
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.RevealInFileManager), model.RevealWorkingDirectoryCommand, SeparatorBefore: true, Glyph: ArcIcons.FolderOpen));
            entries.Add(new(AppLangResources.Get(AppLangResourceKind.ExplorerCopyPath), model.CopyWorkingDirectoryPathCommand, Glyph: ArcIcons.Copy));
        }

        if (model.CanReorder)
        {
            var pinLabel = AppLangResources.Get(model.IsPinned ? AppLangResourceKind.UnpinItem : AppLangResourceKind.PinItem);
            var pinGlyph = Lucide.Geometry(model.IsPinned ? LucideIconKind.PinOff : LucideIconKind.Pin);
            var sortChildren = new List<MenuFactory.Entry>
            {
                new(pinLabel, model.TogglePinCommand, Glyph: pinGlyph),
                new(AppLangResources.Get(AppLangResourceKind.MoveItemToTop), model.MoveToTopCommand, Glyph: Lucide.Geometry(LucideIconKind.ArrowUpToLine)),
                new(AppLangResources.Get(AppLangResourceKind.MoveItemToBottom), model.MoveToBottomCommand, Glyph: Lucide.Geometry(LucideIconKind.ArrowDownToLine)),
                new(AppLangResources.Get(AppLangResourceKind.ResetAutoOrder), model.ResetAutoOrderCommand, Glyph: Lucide.Geometry(LucideIconKind.RotateCcw)),
            };
            entries.Add(new MenuFactory.Entry(AppLangResources.Get(AppLangResourceKind.SortSubmenu), null, SeparatorBefore: true, Glyph: Lucide.Geometry(LucideIconKind.ArrowUpDown)) { Children = sortChildren });
        }

        if (model.CanFetchBackWorkspace)
        {
            entries.Add(new(model.FetchBackWorkspaceLabel, model.FetchBackWorkspaceCommand, SeparatorBefore: true, Glyph: Lucide.Geometry(LucideIconKind.Download)));
        }
        if (model.CanRemoveWorkspace)
        {
            entries.Add(new(model.RemoveWorkspaceLabel, model.RemoveWorkspaceCommand, SeparatorBefore: !model.CanFetchBackWorkspace, Glyph: ArcIcons.Trash2));
        }

        return entries;
    }

    private void AttachContextMenu(ItemRowViewModel model) => MenuFactory.Attach(RowButton, MenuOf(model));

    private void OnModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_model is null) return;
        if (e.PropertyName == nameof(ItemRowViewModel.IsRenaming) && _model.IsRenaming)
        {
            var title = _model.Title;
            UiContext.PostToUi(() =>
            {
                if (_model is not { IsRenaming: true }) return;
                Editor.Value = title;
                Editor.BeginEdit();
            }, DispatcherPriority.Input);
        }
        else if (e.PropertyName is nameof(ItemRowViewModel.IsPinned)
            or nameof(ItemRowViewModel.IsDetachedWindow)
            or nameof(ItemRowViewModel.CanReorder)
            or nameof(ItemRowViewModel.IsManualOrder)
            or nameof(ItemRowViewModel.CanMoveToTop)
            or nameof(ItemRowViewModel.CanMoveToBottom))
        {
            AttachContextMenu(_model);
        }
    }

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ShouldIgnoreDoubleTap(e.Source))
        {
            return;
        }
        _model?.BeginRenameCommand.Execute(null);
    }

    private void OnTextCommitted(object? sender, InlineEditCommittedEventArgs e) => _model?.CommitRename(e.NewValue);

    private void OnEditorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == InlineEdit.IsEditingProperty && e.GetNewValue<bool>() == false && _model is { IsRenaming: true })
        {
            _model.IsRenaming = false;
        }
    }

    private void OnEditCanceled(object? sender, RoutedEventArgs e)
    {
        _model?.IsRenaming = false;
    }
}
