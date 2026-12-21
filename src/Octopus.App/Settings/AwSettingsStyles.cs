using AwAUI.UI;
using Octopus.Localization;

namespace Octopus.App.Settings;

/// <summary>
/// Registers Arc-aligned static CSS styles for Octopus Settings Center pages, rows, groups, cards,
/// and modals. Registered lazily on first access so it never requires touching <c>OctopusAwApplication.cs</c>.
/// </summary>
[StylesheetAsset("AwSettingsStyles.css")]
public static partial class AwSettingsStyles
{
    public const string SourceName = "octopus:settings/styles.css";

    private static int s_registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.Register(Css, SourceName);
        }
    }
}
