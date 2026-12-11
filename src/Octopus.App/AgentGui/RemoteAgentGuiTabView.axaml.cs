using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Common;
using Octopus.Terminal.Avalonia;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;

namespace Octopus.App.AgentGui;

public partial class RemoteAgentGuiTabView : UserControl, ITabContent
{
    private RemoteAgentGuiTabViewModel? _model;
    private readonly ComposerRichPaste _richPaste;
    private bool _isAttached;
    private bool _isHostVisible = true;

    public RemoteAgentGuiTabView()
    {
        InitializeComponent();
        DataTemplates.AddRange(TimelineView.DataTemplates);
        _richPaste = new ComposerRichPaste(ComposerInput);
        TextInputContextMenu.Attach(ComposerInput, TryPasteClipboardImageAsync);
        ComposerLayoutHelper.Attach(ComposerCard, ComposerFooterCaption);
        ComposerResizeGrip.Attach(ComposerHeightGrip, ComposerInput);
        ComposerInput.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnTabKeyDown, RoutingStrategies.Tunnel);
        TimelineView.LinkTargetOpenRequested += OnTimelineLinkTargetOpenRequested;
        TimelineView.PlanPreviewRequested += OnTimelinePlanPreviewRequested;
        MarkdownServices.SetServices(PlanPreviewModal, MarkdownImageCacheService.TryCurrent?.AgentServices ?? AgentMarkdownLinks.Services);
        PlanPreviewModal.AddHandler(TKCode.Arc.Markdown.LinkClickedEvent, OnPlanModalMarkdownLinkClicked);
        PlanPreviewModal.AddHandler(TextSegmentView.ImageClickedEvent, OnPlanModalImageClicked);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDropAsync);
    }

    private void OnTimelineLinkTargetOpenRequested(object? sender, ResolvedFileTarget target) =>
        _model?.OpenRemoteMarkdownLink(target.Path, target.Line, target.Column);

    private void OnTimelinePlanPreviewRequested(object? sender, PlanPreviewRequest request) =>
        _model?.OpenPlanPreview(request.Title, request.Markdown);

    private void OnPlanModalImageClicked(object? sender, ImageClickedEventArgs e) =>
        ConversationImageViewer.EnsureOverlayLayer(this);

    private void OnPlanModalMarkdownLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        if (_model is null) return;
        if (AgentMarkdownLinks.ResolveRemoteTarget(e.Url, _model.WorkingDirectory) is not { } target) return;
        e.Handled = true;
        _model.OpenRemoteMarkdownLink(target.Path, target.Line, target.Column);
    }

    private void OnPlanPreviewBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, PlanPreviewModal) && _model?.PlanPreview.IsOpen == true)
        {
            e.Handled = true;
            _model.PlanPreview.Close();
        }
    }

    private void OnTabKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null) return;
        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.M && e.KeyModifiers == primaryMod && _model.Composer.ShowModelSelector)
        {
            _model.Composer.IsModelPickerOpen = !_model.Composer.IsModelPickerOpen;
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        if (_model.EnginePicker is { IsOpen: true, HasOpenSubOverlay: true } picker)
        {
            // First Esc folds any open sub-overlay (permissions, mode, or provider); the next one closes the picker.
            e.Handled = true;
            picker.CloseSubOverlays();
            return;
        }
        if (_model.Composer.IsModelPickerOpen)
        {
            e.Handled = true;
            _model.Composer.IsModelPickerOpen = false;
            ComposerInput.Focus();
            return;
        }
        if (_model.PlanPreview.IsOpen)
        {
            e.Handled = true;
            _model.PlanPreview.Close();
            return;
        }
        if (_model.ScriptPreview.IsOpen)
        {
            e.Handled = true;
            _model.ScriptPreview.Close();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.ScrollToBottomRequested -= OnScrollToBottom;
            _model.FocusComposerRequested -= OnFocusComposerRequested;
        }
        _model = DataContext as RemoteAgentGuiTabViewModel;
        if (_model is not null)
        {
            var hostId = !string.IsNullOrWhiteSpace(_model.HostId) ? _model.HostId : _model.Project.RemoteHost;
            TimelineView.RemoteHostId = hostId;
            if (!string.IsNullOrWhiteSpace(hostId))
            {
                var cache = MarkdownImageCacheService.TryCurrent;
                cache?.RegisterRemoteHost(hostId);
                if (cache is not null) MarkdownServices.SetServices(PlanPreviewModal, cache.AgentServices);
                MarkdownServices.SetImageBaseUri(PlanPreviewModal, RemoteMarkdownImageUri.BuildBaseUri(hostId, _model.WorkingDirectory));
            }
            _model.ScrollToBottomRequested += OnScrollToBottom;
            _model.FocusComposerRequested += OnFocusComposerRequested;
            TryStartIfVisible();
            if (_isAttached) PinAndScrollToBottomOnEntry();
        }
        else
        {
            TimelineView.RemoteHostId = null;
            MarkdownServices.SetImageBaseUri(PlanPreviewModal, null);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        TryStartIfVisible();
        PinAndScrollToBottomOnEntry();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        DropOverlay.IsVisible = false;
        if (_model is not null)
        {
            _model.CloseInlinePickers();
            if (_model.PlanPreview.IsOpen) _model.PlanPreview.Close();
            if (_model.ScriptPreview.IsOpen) _model.ScriptPreview.Close();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && _isAttached && change.GetNewValue<bool>())
        {
            PinAndScrollToBottomOnEntry();
        }
    }

    private void PinAndScrollToBottomOnEntry()
    {
        if (_model is null) return;
        _model.IsPinnedToBottom = true;
        TimelineView.QueueScrollToBottom(force: true);
    }

    private void TryStartIfVisible()
    {
        if (_isAttached && _isHostVisible && IsVisible) _model?.EnsureStarted();
    }

    private void OnFocusComposerRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var caret = _model?.ComposerCaretIndex ?? ComposerInput.CaretIndex;
            ComposerInput.Focus();
            ComposerInput.CaretIndex = Math.Clamp(caret, 0, ComposerInput.Text?.Length ?? 0);
        }, DispatcherPriority.Input);
    }

    private void OnScrollToBottom(object? sender, bool force)
    {
        if (_isHostVisible && _isAttached) TimelineView.QueueScrollToBottom(force);
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null) return;

        // Cmd/Ctrl+Shift+V pastes the clipboard's plain text only: no rich-text links, no image.
        if (ComposerRichPaste.IsPlainPasteGesture(e.Key, e.KeyModifiers))
        {
            e.Handled = true;
            _richPaste.PastePlain();
            return;
        }

        var pasteModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.V && e.KeyModifiers.HasFlag(pasteModifier) && _model.SupportsUpload)
        {
            _ = TryPasteClipboardImageAsync();
            return;
        }

        var pickerOpen = _model.IsCommandPopupOpen || _model.IsMentionPopupOpen;

        if (e.Key == Key.Escape)
        {
            if (_model.PlanPreview.IsOpen)
            {
                e.Handled = true;
                _model.PlanPreview.Close();
                return;
            }
            if (_model.ScriptPreview.IsOpen)
            {
                e.Handled = true;
                _model.ScriptPreview.Close();
                return;
            }
            if (pickerOpen)
            {
                e.Handled = true;
                _model.DismissInlinePickers();
                return;
            }
            if (_model.IsTurnActive)
            {
                e.Handled = true;
                _ = _model.CancelTurnAsync();
                return;
            }
        }

        if (pickerOpen)
        {
            if (e.Key == Key.Up && _model.MovePickerSelection(-1))
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && _model.MovePickerSelection(1))
            {
                e.Handled = true;
                return;
            }
            if ((e.Key == Key.Tab || (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
                && _model.CommitSelectedPickerItem())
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

        if (e.Key == Key.Enter)
        {
            var action = ComposerSendShortcut.ClassifyEnter(e.Key, e.KeyModifiers, _model.ComposerSendShortcutMode);
            if (action == ComposerEnterAction.SendNow)
            {
                e.Handled = true;
                if (_model.CanSend)
                {
                    _ = _model.SendPromptNowAsync();
                }
            }
            else if (action == ComposerEnterAction.Send)
            {
                if (_model.CanSend)
                {
                    e.Handled = true;
                    _ = _model.SendPromptAsync();
                }
                else if (_model.ComposerSendShortcutMode == Octopus.Core.Settings.ComposerSendShortcuts.ModEnter)
                {
                    e.Handled = true;
                }
            }
        }
    }

    private async Task TryPasteClipboardImageAsync()
    {
        if (_model is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            var formats = await clipboard.GetDataFormatsAsync();
            if (!formats.Contains(DataFormat.Bitmap)) return;
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is null) return;
            using var ms = new MemoryStream();
            bitmap.Save(ms, PngBitmapEncoderOptions.Default);
            await _model.AttachImageBytesAsync(ms.ToArray(), $"paste-{DateTime.Now:HHmmss}.png");
        }
        catch
        {
            // Ignore clipboard errors; text paste proceeds normally.
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var canDrop = _model is { SupportsUpload: true } && TerminalFileDrop.HasFiles(e.DataTransfer);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        DropOverlay.IsVisible = canDrop;
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => DropOverlay.IsVisible = false;

    private async void OnDropAsync(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        var paths = TerminalFileDrop.ExtractLocalPaths(e.DataTransfer);
        if (_model is not { SupportsUpload: true } || paths.Count == 0)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        try
        {
            await _model.AttachFilePathsAsync(paths);
            ComposerInput.Focus();
        }
        catch
        {
            // Ignore unexpected I/O errors during async drop attachment.
        }
    }

    public Task<bool> HasRunningChildAsync() => _model?.HasRunningChildAsync() ?? Task.FromResult(false);

    public Task CloseAsync() => _model?.CloseAsync() ?? Task.CompletedTask;

    public Task RestartAsync() => _model?.RestartAsync() ?? Task.CompletedTask;

    public void FocusContent() => ComposerInput.Focus();

    public void SetHostVisible(bool visible)
    {
        if (_isHostVisible == visible) return;
        _isHostVisible = visible;
        if (!visible)
        {
            if (_model is not null)
            {
                _model.CloseInlinePickers();
                if (_model.PlanPreview.IsOpen) _model.PlanPreview.Close();
                if (_model.ScriptPreview.IsOpen) _model.ScriptPreview.Close();
            }
            return;
        }
        if (_isAttached && IsVisible)
        {
            _model?.EnsureStarted();
            if (_model?.IsPinnedToBottom == true)
            {
                TimelineView.QueueScrollToBottom(force: false);
            }
        }
    }
}
