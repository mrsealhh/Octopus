using AwAUI;
using AwAUI.Svg;

namespace Octopus.App.Common.Icons;

/// <summary>A parsed agent brand logo backed by an immutable <see cref="SvgDocument"/> shared across all icon instances.</summary>
public sealed class AgentLogo
{
    public AgentLogo(
        Rect viewBox,
        SvgDocument document,
        int shapeCount,
        bool hasGradient,
        bool hasStroke)
    {
        ViewBox = viewBox;
        Document = document ?? throw new ArgumentNullException(nameof(document));
        ShapeCount = shapeCount;
        HasGradient = hasGradient;
        HasStroke = hasStroke;
    }

    /// <summary>The trimmed artwork coordinate space.</summary>
    public Rect ViewBox { get; }

    /// <summary>Pre-parsed immutable AwAUI SVG document ready for vector rendering.</summary>
    public SvgDocument Document { get; }

    /// <summary>Number of visible path shapes in the logo.</summary>
    public int ShapeCount { get; }

    /// <summary>True when at least one shape uses a gradient fill.</summary>
    public bool HasGradient { get; }

    /// <summary>True when at least one shape uses a stroke.</summary>
    public bool HasStroke { get; }

    /// <summary>True when any shape binds to <c>currentColor</c>.</summary>
    public bool UsesCurrentColor => Document.UsesCurrentColor;
}
