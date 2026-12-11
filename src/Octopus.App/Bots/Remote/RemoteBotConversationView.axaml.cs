using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;

namespace Octopus.App.Bots.Remote;

public partial class RemoteBotConversationView : UserControl
{
    private RemoteBotConversationViewModel? _model;
    private TextBox ComposerInput => ComposerView.Input;

    public RemoteBotConversationView()
    {
        InitializeComponent();
        TimelineView.JumpToBottomCommand = new RelayCommand(() => TimelineView.QueueScrollToBottom(force: true));
        ComposerInput.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        DataContextChanged += (_, _) => BindModel();
        AttachedToVisualTree += (_, _) => BindModel();
        DetachedFromVisualTree += (_, _) => UnbindModel();
    }

    private void BindModel()
    {
        UnbindModel();
        _model = DataContext as RemoteBotConversationViewModel;
        _model?.Entries.CollectionChanged += OnEntriesChanged;
        _model?.FocusComposerRequested += FocusComposer;
        TimelineView.QueueScrollToBottom(force: true);
    }

    private void UnbindModel()
    {
        _model?.Entries.CollectionChanged -= OnEntriesChanged;
        _model?.FocusComposerRequested -= FocusComposer;
        _model = null;
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_model?.Entries.Count == 0) TimelineView.IsPinnedToBottom = true;
        TimelineView.QueueScrollToBottom(force: false);
    }

    private void OnLoadEarlierClick(object? sender, RoutedEventArgs e) => TimelineView.IsPinnedToBottom = false;

    private void FocusComposer() => Dispatcher.UIThread.Post(() =>
    {
        ComposerInput.Focus();
        ComposerInput.CaretIndex = ComposerInput.Text?.Length ?? 0;
    });

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is not { } model) return;
        if (e.Key == Key.Escape && model.ScriptPreview.IsOpen)
        {
            model.ScriptPreview.Close();
            e.Handled = true;
            return;
        }
        if (ComposerInput.GetVisualDescendants().OfType<TextPresenter>().Any(p => !string.IsNullOrEmpty(p.PreeditText))) return;
        if (e.KeyModifiers == KeyModifiers.None && model.IsConnected && !ComposerView.IsPickerOpen)
        {
            if ((e.Key == Key.Up && model.NavigateHistoryUp()) || (e.Key == Key.Down && model.NavigateHistoryDown()))
            {
                e.Handled = true;
                return;
            }
        }
        if (e.Key != Key.Enter) return;
        var action = Octopus.App.AgentGui.ComposerSendShortcut.ClassifyEnter(
            e.Key,
            e.KeyModifiers,
            model.ComposerSendShortcutMode,
            supportsSendNow: false);
        if (action != Octopus.App.AgentGui.ComposerEnterAction.Send) return;
        if (!model.CanSend)
        {
            if (model.ComposerSendShortcutMode == Octopus.Core.Settings.ComposerSendShortcuts.ModEnter)
            {
                e.Handled = true;
            }
            return;
        }
        e.Handled = true;
        TimelineView.QueueScrollToBottom(force: true);
        _ = model.SendCommand.ExecuteAsync(null);
    }
}
