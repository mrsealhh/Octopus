using Avalonia;
using Avalonia.Controls;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// "动态" (Activity) tab content: cross-host attention &amp; risk-gated approvals (A/B/C/D),
/// recent activity (working + recently completed), and all-clear / no-devices empty states
/// (design: octopus-mobile-inbox-tab-spec.md §2–§6).
/// </summary>
public sealed partial class ActivityTabView : UserControl
{
    public static readonly StyledProperty<bool> ShowEmptyStatesProperty =
        AvaloniaProperty.Register<ActivityTabView, bool>(nameof(ShowEmptyStates), false);

    public ActivityTabView()
    {
        InitializeComponent();
    }

    /// <summary>When true (MainTabsPage), renders Activity-specific All-Clear &amp; No-Devices cards; false inside legacy HostsPage.</summary>
    public bool ShowEmptyStates
    {
        get => GetValue(ShowEmptyStatesProperty);
        set => SetValue(ShowEmptyStatesProperty, value);
    }
}
