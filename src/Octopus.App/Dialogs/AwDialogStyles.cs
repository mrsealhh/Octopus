using AwAUI.UI;
using Octopus.Localization;

namespace Octopus.App.Dialogs;

/// <summary>Registers Arc-aligned static CSS styles for core modal dialogs (1:1 parity with Avalonia dialogs 09l–09r).</summary>
[StylesheetAsset("AwDialogStyles.css")]
public static partial class AwDialogStyles
{
    public const string SourceName = "octopus:dialogs/styles.css";

    private static int s_registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
