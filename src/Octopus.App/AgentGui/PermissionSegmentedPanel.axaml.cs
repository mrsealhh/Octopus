using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Octopus.App.AgentGui;

/// <summary>Event arguments raised when a permission mode is chosen inside <see cref="PermissionSegmentedPanel"/>.</summary>
public sealed class PermissionPickedEventArgs(RoutedEvent routedEvent, string permissionId) : RoutedEventArgs(routedEvent)
{
    public string PermissionId { get; } = permissionId;
}

/// <summary>
/// Segmented icon-track permission selector with live hover preview of the mode's title and description.
/// Reused in both the floating Permissions overlay inside <see cref="EnginePickerView"/> and the standalone
/// composer permission popover.
/// </summary>
public sealed partial class PermissionSegmentedPanel : UserControl
{
    public static readonly RoutedEvent<PermissionPickedEventArgs> PermissionPickedEvent =
        RoutedEvent.Register<PermissionSegmentedPanel, PermissionPickedEventArgs>(nameof(PermissionPicked), RoutingStrategies.Bubble);

    public PermissionSegmentedPanel()
    {
        InitializeComponent();
    }

    public event EventHandler<PermissionPickedEventArgs>? PermissionPicked
    {
        add => AddHandler(PermissionPickedEvent, value);
        remove => RemoveHandler(PermissionPickedEvent, value);
    }

    private void OnSegmentClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: ComposerChoiceItem item }) return;
        var args = new PermissionPickedEventArgs(PermissionPickedEvent, item.Id);
        RaiseEvent(args);
        if (!args.Handled)
        {
            item.SelectCommand.Execute(null);
        }
    }

    private void OnSegmentPointerEntered(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: ComposerChoiceItem item } && DataContext is AgentComposerCapabilities composer)
        {
            composer.HoveredPermissionId = item.Id;
        }
    }

    private void OnSegmentPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is Control { DataContext: ComposerChoiceItem item }
            && DataContext is AgentComposerCapabilities composer
            && string.Equals(composer.HoveredPermissionId, item.Id, StringComparison.Ordinal))
        {
            composer.HoveredPermissionId = null;
        }
    }
}
