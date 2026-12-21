using AwAUI.Svg;

namespace Octopus.App.Shell;

/// <summary>
/// Crisp Lucide SVG icons used by the shell chrome and launcher that are not exposed on <c>AwA.Arc.ArcIcons</c>.
/// </summary>
internal static class AwShellIcons
{
    public static SvgDocument PanelLeftClose { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect width="18" height="18" x="3" y="3" rx="2"/><path d="M9 3v18"/><path d="m16 15-3-3 3-3"/></svg>""");

    public static SvgDocument PanelLeftOpen { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><rect width="18" height="18" x="3" y="3" rx="2"/><path d="M9 3v18"/><path d="m14 9 3 3-3 3"/></svg>""");

    public static SvgDocument SquareTerminal { get; } = SvgDocument.Parse(
        """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m7 11 2-2-2-2"/><path d="M11 13h4"/><rect width="18" height="18" x="3" y="3" rx="2" ry="2"/></svg>""");
}
