using AwAUI.UI;
using Octopus.Localization;

namespace Octopus.App.Plugins.Marketplace;

/// <summary>
/// Registers 1:1 Arc-aligned CSS styles for the Plugin Marketplace sidebar, browse overview,
/// color theme card, plugin cards grid, detail inspector, and Skill authoring modal.
/// Registered lazily on first access so no changes outside <c>Plugins/Marketplace/</c> are required.
/// </summary>
[StylesheetAsset("AwPluginMarketplaceStyles.css")]
public static partial class AwPluginMarketplaceStyles
{
    public const string SourceName = "octopus:plugins/marketplace.css";

    private static int s_registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.Register(Css, SourceName);
        }
    }
}
