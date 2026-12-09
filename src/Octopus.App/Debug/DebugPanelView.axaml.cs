using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Octopus.App.Debug;

public partial class DebugPanelView : UserControl
{
    public DebugPanelView()
    {
        InitializeComponent();
        ConsoleInputBox.AddHandler(KeyDownEvent, OnConsoleInputKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnPanelKeyDown, RoutingStrategies.Bubble);
    }

    private void OnConsoleInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not DebugPanelViewModel vm) return;
        if (!string.IsNullOrEmpty(ConsoleInputBox.Text))
        {
            vm.ConsoleInput = ConsoleInputBox.Text;
        }
        vm.EvaluateConsoleCommand.Execute(null);
        e.Handled = true;
    }

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || DataContext is not DebugPanelViewModel vm) return;
        var mods = e.KeyModifiers;
        if (e.Key == Key.F5 && mods == KeyModifiers.None)
        {
            vm.StartOrContinueCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F10 && mods == KeyModifiers.None && vm.CanStep)
        {
            vm.StepOverCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F11 && mods == KeyModifiers.None && vm.CanStep)
        {
            vm.StepInCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.F11 && mods == KeyModifiers.Shift && vm.CanStep)
        {
            vm.StepOutCommand.Execute(null);
            e.Handled = true;
        }
    }
}
