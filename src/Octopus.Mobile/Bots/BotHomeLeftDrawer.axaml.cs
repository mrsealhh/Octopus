using Avalonia.Controls;

namespace Octopus.Mobile.Bots;

/// <summary>
/// Left navigation drawer content for root-mode <see cref="BotHomePage"/> (rollback/A-B mode).
/// Extracted from BotHomePage.axaml so BotHomePage stays lean (design: octopus-mobile-inbox-tab-spec.md §9 &amp; §12).
/// </summary>
public sealed partial class BotHomeLeftDrawer : UserControl
{
    public BotHomeLeftDrawer()
    {
        InitializeComponent();
    }
}
