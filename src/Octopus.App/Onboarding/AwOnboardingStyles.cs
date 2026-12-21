using AwAUI.UI;
using Octopus.Core.Agents;
using Octopus.Localization;

namespace Octopus.App.Onboarding;

/// <summary>Payload emitted when the user finishes onboarding and launches their first agent session.</summary>
public sealed record AwOnboardingLaunchRequest(
    string? ProjectId,
    string ProjectPath,
    string ProjectName,
    string AgentId,
    string? BackendRef,
    AgentSurface Surface = AgentSurface.Gui,
    bool MakeDefault = true,
    string? LayoutPreset = null);

/// <summary>Registers Arc-aligned CSS for the 6-stage fullscreen Octopus First-Run Onboarding Wizard.</summary>
[StylesheetAsset("AwOnboardingStyles.css")]
public static partial class AwOnboardingStyles
{
    public const string SourceName = "octopus:onboarding/styles.css";

    private static int s_registered;

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.RegisterOrUpdate(Css, SourceName);
        }
    }
}
