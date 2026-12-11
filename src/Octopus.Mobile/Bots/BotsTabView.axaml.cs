using Avalonia.Controls;

namespace Octopus.Mobile.Bots;

/// <summary>
/// "Bot" tab content: cross-host Bot Groups and expandable Bot cards with search, status filters,
/// active chats, and quick actions (design: octopus-mobile-inbox-tab-spec.md §12).
/// Bound to <see cref="BotsTabViewModel"/>; hosted by the 4-tab shell.
/// </summary>
public sealed partial class BotsTabView : UserControl
{
    public BotsTabView()
    {
        InitializeComponent();
    }
}
