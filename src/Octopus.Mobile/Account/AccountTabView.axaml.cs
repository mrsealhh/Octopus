using Avalonia.Controls;

namespace Octopus.Mobile.Account;

/// <summary>
/// "我的" (Me / Account) tab content: signed-in identity card, CoWork wallet, desktop quick modules,
/// account/server rows, preferences/diagnostics/updates, and sign-out/delete triggers.
/// Bound to <see cref="AccountPageViewModel"/>; hosted by <see cref="AccountPage"/> and the 4-tab shell.
/// </summary>
public sealed partial class AccountTabView : UserControl
{
    public AccountTabView()
    {
        InitializeComponent();
    }
}
