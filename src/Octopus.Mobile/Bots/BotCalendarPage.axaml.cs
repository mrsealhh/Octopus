using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Bots;

/// <summary>Mobile Bot Calendar &amp; Follow-up agenda page (Phase 3 §4.5).</summary>
public partial class BotCalendarPage : Page
{
    public BotCalendarPage(BotCalendarViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
