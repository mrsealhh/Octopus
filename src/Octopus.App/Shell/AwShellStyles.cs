using AwAUI.UI;
using Octopus.Localization;

namespace Octopus.App.Shell;

/// <summary>
/// Registers the Arc-aligned workbench shell, overlay, sidebar, unified dock workspace, launcher popover,
/// magnetic peek, detached capsule, Quick Jump palette, layout customizer, and modal dialog stylesheets once
/// into AwAUI's <see cref="AppStyleSheets"/>.
/// </summary>
[StylesheetAsset("AwShellStyles.css")]
public static partial class AwShellStyles
{
    public const string SourceName = "octopus:shell/workbench.css";
    private static int s_registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
