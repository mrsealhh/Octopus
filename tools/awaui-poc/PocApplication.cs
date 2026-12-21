using AwA.Arc;
using AwA.Arc.Dock;
using AwA.Arc.Fonts;
using AwA.Arc.Terminal;
using AwA.Arc.Themes.Corners;
using AwA.Arc.Video;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.Poc.Localization;

namespace Octopus.Poc;

public sealed class PocApplication : Application
{
    public override void Initialize()
    {
        ArcTheme.Register();
        ArcBundleControls.Register();
        ArcEditorControls.Register();
        ArcDockControls.Register();
        ArcTerminalControls.Register();
        ArcVideoControls.Register();

        ArcTheme.Apply(builder => builder
            .Dark()
            .Accent(ArcAccentPreset.Blue)
            .Corners(ArcCornerStyle.Half)
            .UseArcFonts());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        switch (Lifetime)
        {
            case DesktopApplicationLifetime desktop:
                desktop.MainWindow = new Window(new WindowOptions
                {
                    Title = PocLangResources.Get(PocLangResourceKind.AppTitle),
                    Size = new Size(1280, 840),
                })
                {
                    Content = new PocShell(),
                };
                break;

            case SingleViewApplicationLifetime singleView:
                singleView.MainView = new PocShell();
                break;
        }
    }
}
