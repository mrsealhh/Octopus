using Avalonia.Controls;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// "设备" (Devices) tab content: Cloud error/provision/hero cards, online local computers with 1-tap project chips,
/// unpaired/offline hosts, other account devices, and empty state (design: octopus-mobile-inbox-tab-spec.md §12).
/// Bound to <see cref="HostsViewModel"/>; hosted by <see cref="HostsPage"/> and later by the 4-tab shell.
/// </summary>
public sealed partial class DevicesTabView : UserControl
{
    public DevicesTabView()
    {
        InitializeComponent();
    }
}
