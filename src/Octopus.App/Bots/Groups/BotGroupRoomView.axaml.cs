using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.AgentGui;
using Octopus.App.Services;
using StreamMark.Avalonia.Extensions;

namespace Octopus.App.Bots.Groups;

public partial class BotGroupRoomView : UserControl
{
    private BotGroupRoomViewModel? _model;
    private ScrollViewer? _transcriptScroller;
    private bool _followTail = true;
    private bool _scrollQueued;
    private bool _restoringAnchor;

    public BotGroupRoomView()
    {
        InitializeComponent();
        MarkdownServices.SetServices(this, MarkdownImageCacheService.TryCurrent?.DefaultServices ?? AgentMarkdownLinks.DefaultServices);
        ComposerInput.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        TranscriptList.TemplateApplied += (_, e) => HookTranscriptScroller(e.NameScope.Find<ScrollViewer>("PART_ScrollViewer"));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.ScrollToBottomRequested -= OnScrollToBottomRequested;
            _model.HistoryPrepending -= OnHistoryPrepending;
            _model.FocusComposerRequested -= OnFocusComposerRequested;
        }
        _model = DataContext as BotGroupRoomViewModel;
        if (_model is not null)
        {
            _model.ScrollToBottomRequested += OnScrollToBottomRequested;
            _model.HistoryPrepending += OnHistoryPrepending;
            _model.FocusComposerRequested += OnFocusComposerRequested;
        }
        _model?.ShowLatestPage();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookTranscriptScroller(TranscriptList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault());
        _model?.ShowLatestPage();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _transcriptScroller?.ScrollChanged -= OnTranscriptScrollChanged;
        _transcriptScroller = null;
        _model?.IsMentionPopupOpen = false;
    }

    private void HookTranscriptScroller(ScrollViewer? scroller)
    {
        if (ReferenceEquals(scroller, _transcriptScroller)) return;
        _transcriptScroller?.ScrollChanged -= OnTranscriptScrollChanged;
        _transcriptScroller = scroller;
        _transcriptScroller?.ScrollChanged += OnTranscriptScrollChanged;
        QueueScrollToEnd();
    }

    private void OnTranscriptScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (sender is not ScrollViewer scroller || scroller.Viewport.Height <= 0 || _restoringAnchor) return;
        var remaining = scroller.Extent.Height - scroller.Viewport.Height - scroller.Offset.Y;
        ScrollToBottomButton.IsVisible = remaining > 90;
        var layoutClamp = Math.Max(0, e.ViewportDelta.Y) + Math.Max(0, -e.ExtentDelta.Y);
        if (e.OffsetDelta.Y < -layoutClamp - 0.5 && remaining > 1)
        {
            _followTail = false;
            _model?.KeepVisibleHistory();
            if (scroller.Offset.Y <= 96 && _model is { HasEarlier: true } room)
            {
                // Collection changes must happen outside the ScrollViewer's layout pass.
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_followTail && !_restoringAnchor && _model == room && _transcriptScroller == scroller
                        && scroller.Offset.Y <= 96 && room.LoadEarlierCommand.CanExecute(null))
                    {
                        room.LoadEarlierCommand.Execute(null);
                    }
                }, DispatcherPriority.Background);
            }
        }
        else if (e.OffsetDelta.Y > 0 && remaining <= 1)
        {
            _followTail = true;
        }
        if (_followTail && remaining > 1 && (e.ExtentDelta.Y != 0 || e.ViewportDelta.Y != 0))
            QueueScrollToEnd();
    }

    private void OnHistoryPrepending(object? sender, EventArgs e)
    {
        if (_transcriptScroller is not { } scroller) return;
        _followTail = false;
        foreach (var container in TranscriptList.GetRealizedContainers())
        {
            if (container.DataContext is not BotGroupMessageItemViewModel message
                || container.TranslatePoint(default, scroller) is not { } position
                || position.Y + container.Bounds.Height <= 0 || position.Y >= scroller.Bounds.Height
                || container.TranslatePoint(default, this) is not { } anchor)
            {
                continue;
            }

            _restoringAnchor = true;
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (_followTail || _transcriptScroller != scroller || !TranscriptList.Items.Contains(message)) return;
                    TranscriptList.UpdateLayout();
                    if (TranscriptList.ContainerFromItem(message) is null)
                    {
                        TranscriptList.ScrollIntoView(message);
                        TranscriptList.UpdateLayout();
                    }
                    if (TranscriptList.ContainerFromItem(message)?.TranslatePoint(default, this) is { } current)
                        scroller.Offset = scroller.Offset.WithY(scroller.Offset.Y + current.Y - anchor.Y);
                }
                finally { _restoringAnchor = false; }
            }, DispatcherPriority.Background);
            break;
        }
    }

    private void OnScrollToBottomButtonClick(object? sender, RoutedEventArgs e) => _model?.ShowLatestPage();

    private void OnScrollToBottomRequested(object? sender, bool force)
    {
        if (force) _followTail = true;
        QueueScrollToEnd();
    }

    private void QueueScrollToEnd()
    {
        if (!_followTail || _scrollQueued || _transcriptScroller is null) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            if (!_followTail || _transcriptScroller is not { } scroller) return;
            scroller.ScrollToEnd();
            ScrollToBottomButton.IsVisible = false;
        }, DispatcherPriority.Background);
    }

    private void OnFocusComposerRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ComposerInput.Focus();
            var textLen = ComposerInput.Text?.Length ?? 0;
            var caret = _model is not null ? Math.Clamp(_model.ComposerCaretIndex, 0, textLen) : textLen;
            ComposerInput.CaretIndex = caret;
        }, DispatcherPriority.Input);
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null)
        {
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_model.IsMentionPopupOpen || _model.IsReplyPickerOpen || _model.IsPermissionPickerOpen || _model.IsImpactedFilesOpen)
            {
                _model.IsMentionPopupOpen = false;
                _model.IsReplyPickerOpen = false;
                _model.IsPermissionPickerOpen = false;
                _model.IsImpactedFilesOpen = false;
                e.Handled = true;
                return;
            }
        }

        if (_model.IsMentionPopupOpen)
        {
            if (e.Key == Key.Up && _model.MoveMentionSelection(-1))
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && _model.MoveMentionSelection(1))
            {
                e.Handled = true;
                return;
            }
            if ((e.Key == Key.Tab || (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
                && _model.CommitSelectedMention())
            {
                e.Handled = true;
                return;
            }
        }
        else if (e.KeyModifiers == KeyModifiers.None)
        {
            if (e.Key == Key.Up && _model.NavigateHistoryUp())
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && _model.NavigateHistoryDown())
            {
                e.Handled = true;
                return;
            }
        }

        var quickApproveModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.Enter
            && e.KeyModifiers.HasFlag(quickApproveModifier)
            && string.IsNullOrWhiteSpace(_model.ComposerText)
            && _model.TryApproveSelectedPrimary())
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            var mode = Octopus.App.AgentGui.ComposerSendShortcut.ResolveMode();
            var action = Octopus.App.AgentGui.ComposerSendShortcut.ClassifyEnter(
                e.Key,
                e.KeyModifiers,
                mode,
                supportsSendNow: false);
            if (action == Octopus.App.AgentGui.ComposerEnterAction.Send)
            {
                if (_model.CanSend)
                {
                    e.Handled = true;
                    _ = _model.SendAsync();
                }
                else if (mode == Octopus.Core.Settings.ComposerSendShortcuts.ModEnter)
                {
                    e.Handled = true;
                }
            }
        }
    }
}
