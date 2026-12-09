using Avalonia;
using Avalonia.Media;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Localization;
using TKCode.Arc;
using TKCode.Arc.Fonts;
using TKCode.Arc.Themes.Corners;

namespace Octopus.App;

/// <summary>
/// How the app sets up Avalonia and Arc, in one place: every host (the desktop Program.cs, a test host) starts from
/// <c>AppBuilder.Configure&lt;App&gt;()</c>, picks its platform and calls <see cref="UseArcApp"/>.
/// </summary>
public static class AppSetup
{
    /// <summary>
    /// Bundled SFNT fallback for Avalonia's <c>$Default</c> font family (#211).
    /// Prevents Linux setups where Skia's platform default is empty and <c>SystemFonts[0]</c> resolves to an
    /// unreadable Type 1-only family (e.g. Bitstream Charter) from throwing during text shaping.
    /// </summary>
    public const string DefaultFontFamilyName = "fonts:Inter#Inter";

    /// <summary>Bundled monospace font family registered by <c>WithArcFonts</c>.</summary>
    public const string BundledMonoFontFamilyName = "fonts:GeistMono#Geist Mono";

    /// <summary>Fonts, Arc's packages and the theme of the first frame.</summary>
    public static AppBuilder UseArcApp(this AppBuilder builder) =>
        builder.WithInterFont()
               .WithArcFonts()
               .With(new FontManagerOptions
               {
                   DefaultFamilyName = DefaultFontFamilyName,
                   FontFamilyMappings = new Dictionary<string, FontFamily>(StringComparer.OrdinalIgnoreCase)
                   {
                       ["Geist Mono"] = new(BundledMonoFontFamilyName),
                   },
               })
               .UseArc(arc => arc
                   .UseLanguages(AppLanguages.Initial, AppLanguages.Supported)
                   .UseArcMarkdown()                                                   // Markdown rendering for AgentTimelineView, MarkdownViewerView and UpdateNotesView
                   .UseArcRichTextEditor(static rte => rte.UseRichTextEditor())        // RichTextEditor for Markdown document editing
                   .UseArcBlocksApp(static blocks => blocks.UseSettings().UseSidebar()) // trim-safe selective Blocks.App (Settings + Sidebar only)
                   .UseArcSpecial(static special => special
                       .UseBranchGraph()
                       .UseInkFluid()
                       .UseDotGrid()
                       .UseGlassCard()
                       .UseMorphLoader()
                       .UseCelebrateButton())                                           // trim-safe selective Special
                   .UseArcSpecialAi(static specialAi => specialAi
                       .UseImageReveal()
                       .UseAiSpark())                                                   // trim-safe selective Special.Ai
                   .UseArcHighlighting() // Monarch syntax highlighting for CodeBlock, the Markdown editor and fenced code
                   .UseArcCodeEditor()   // Monaco-based code editor for editable source and config file tabs
                   .UseArcDock()         // the workspace: tab groups and splits
                   .UseArcCorners()      // compact corners: the whole app is a dense tool, not a landing page
                   .UsePackage("Octopus", static p => TKCode.Arc.Generated.Octopus.ArcGeneratedAssets.AddTo(p)) // own text + Arc controls
                   .WithTheme(AppHost.Get<ThemeService>().ApplyStartupTheme)); // saved appearance + accent, before the first frame
}
