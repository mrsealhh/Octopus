using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Octopus.App.Common;

namespace Octopus.App.AgentGui;

/// <summary>The original desktop composer, shared by local and host-owned conversations.</summary>
public partial class AgentComposerView : UserControl
{
    public TextBox Input => ComposerInput;
    public bool IsPickerOpen => DataContext is IAgentComposerContext model
        && (model.Composer.IsModePickerOpen || model.Composer.IsPermissionPickerOpen || model.Composer.IsModelPickerOpen
            || model.Composer.IsEffortPickerOpen || model.Composer.IsCustomOptionsPickerOpen);

    public AgentComposerView()
    {
        InitializeComponent();
        ComposerLayoutHelper.Attach(ComposerCard);
        TextInputContextMenu.Attach(ComposerInput);
        ComposerResizeGrip.Attach(ComposerHeightGrip, ComposerInput);
        ModelSearchBox.AddHandler(KeyDownEvent, OnModelSearchKeyDown, RoutingStrategies.Tunnel);
        ModelPickerPopover.PropertyChanged += OnModelPopoverPropertyChanged;
    }

    private void OnModelPopoverPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TKCode.Arc.Popover.IsOpenProperty && e.GetNewValue<bool>() && ModelSearchBox.IsVisible)
        {
            Dispatcher.UIThread.Post(() => ModelSearchBox.Focus(), DispatcherPriority.Input);
        }
    }

    private void OnModelSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not IAgentComposerContext model) return;
        if (e.Key == Key.Enter && model.Composer.CommitModelSearch())
        {
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && model.Composer.IsModelPickerOpen)
        {
            model.Composer.IsModelPickerOpen = false;
            e.Handled = true;
        }
    }
}
