using Avalonia.Controls;

namespace Octopus.App.Dialogs;

public sealed partial class FanOutDispatchDialog : UserControl
{
    public FanOutDispatchDialog()
    {
        InitializeComponent();
    }

    public FanOutDispatchDialog(FanOutDispatchViewModel model) : this()
    {
        DataContext = model;
    }
}
