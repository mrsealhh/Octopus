using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Octopus.App.Common;

namespace Octopus.App.AgentGui;

/// <summary>The composer's unified agent / provider / model / effort / permissions picker: one capsule that opens one popover.</summary>
public partial class EnginePickerView : UserControl
{
    public EnginePickerView()
    {
        InitializeComponent();
        EngineSearchBox.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
        EnginePopover.PropertyChanged += OnPopoverPropertyChanged;
    }

    private void OnPopoverPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TKCode.Arc.Popover.IsOpenProperty && e.GetNewValue<bool>())
        {
            Dispatcher.UIThread.Post(() => EngineSearchBox.Focus(), DispatcherPriority.Input);
        }
    }

    private void OnInlineEffortPicked(object? sender, InlineEffortPickedEventArgs e)
    {
        if (DataContext is not EnginePickerViewModel picker) return;
        e.Handled = true;
        _ = picker.CommitModelWithEffortAsync(e.ModelId, e.EffortIndex);
    }

    private void OnOverlayScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not EnginePickerViewModel picker) return;
        if (picker.CloseSubOverlays())
        {
            e.Handled = true;
        }
    }

    private void OnOverlayPermissionPicked(object? sender, PermissionPickedEventArgs e)
    {
        if (DataContext is not EnginePickerViewModel picker) return;
        e.Handled = true;
        picker.SelectPermissionFromOverlay(e.PermissionId);
    }

    private void OnOverlayModeClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not EnginePickerViewModel picker) return;
        if (sender is not Control { DataContext: ComposerChoiceItem item }) return;
        e.Handled = true;
        picker.SelectModeFromOverlay(item.Id);
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not EnginePickerViewModel picker) return;
        switch (e.Key)
        {
            case Key.Escape when picker.CloseSubOverlays():
                e.Handled = true;
                break;
            case Key.Up when picker.MoveHighlight(-1):
            case Key.Down when picker.MoveHighlight(1):
                e.Handled = true;
                break;
            case Key.Left or Key.Right
                when (string.IsNullOrEmpty(picker.SearchQuery) || e.KeyModifiers.HasFlag(KeyModifiers.Alt)) && StepEffort(picker, e.Key == Key.Right ? 1 : -1):
                e.Handled = true;
                break;
            case Key.Enter when picker.CommitHighlighted():
                e.Handled = true;
                break;
        }
    }

    private static bool StepEffort(EnginePickerViewModel picker, int delta)
    {
        if (!picker.ShowEffort || picker.EffortLabels.Count <= 1) return false;
        var next = Math.Clamp(picker.EffortIndex + delta, 0, picker.EffortLabels.Count - 1);
        if (next == picker.EffortIndex) return false;
        picker.EffortIndex = next;
        return true;
    }
}
