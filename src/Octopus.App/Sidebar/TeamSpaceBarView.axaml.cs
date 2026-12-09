using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Octopus.App.Sidebar;

public partial class TeamSpaceBarView : UserControl
{
    public TeamSpaceBarView()
    {
        InitializeComponent();
    }

    private void OnSpaceOptionClicked(object? sender, RoutedEventArgs e)
    {
        SpaceSwitcherButton.Flyout?.Hide();
    }
}
