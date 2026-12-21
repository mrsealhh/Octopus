using AwA.Arc;
using AwAUI.UI;
using StreamMark.AwAUI.Extensions;
using StreamMark.Mermaid;

namespace Octopus.Mobile.Common;

/// <summary>
/// Mobile Markdown rendering helper wiring <see cref="AwA.Arc.Markdown"/> with Monarch code highlighting
/// and native <see cref="MermaidPlugin"/> diagram support (zero browser/WebView dependency).
/// </summary>
public static class MobileMarkdownRenderer
{
    private static readonly Lazy<MarkdownServices> SharedServices = new(CreateServices);

    public static MarkdownServices Services => SharedServices.Value;

    public static MarkdownServices CreateServices() => new()
    {
        Plugins = [new MarkdownHighlightPlugin(), new MermaidPlugin()],
    };

    public static Node Build(string markdown, double fontSize = 14.0, string? className = null) =>
        new Markdown
        {
            Text = markdown ?? string.Empty,
            Services = Services,
            FontSize = fontSize,
            UseMonarchHighlighting = true,
            OpensLinks = true,
            Class = className,
        };
}
