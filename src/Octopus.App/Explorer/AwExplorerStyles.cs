using AwAUI.UI;
using Octopus.Localization;

namespace Octopus.App.Explorer;

/// <summary>
/// Registers 1:1 Avalonia-parity CSS styles for the right Explorer panel: borderless top tab strip with
/// dark pill switcher and Git change count badge, project header + 6 action icons, Name/Content segmented
/// control, 23px file tree rows with 150ms chevron rotation and Git status dots, refined Git/Sessions/Collab/
/// Schedules/Tunnels views, and subtle tab-switch transitions.
/// </summary>
[StylesheetAsset("AwExplorerStyles.css")]
public static partial class AwExplorerStyles
{
    public const string SourceName = "octopus:explorer/styles.css";

    private static int s_registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
