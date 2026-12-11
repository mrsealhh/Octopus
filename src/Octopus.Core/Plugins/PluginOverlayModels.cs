namespace Octopus.Core.Plugins;

/// <summary>Host anchor where a plugin visual overlay attaches (all non-interactive, IsHitTestVisible = false).</summary>
public enum OverlayAnchor
{
    ComposerAbove,
    ComposerInside,
    ComposerBorder,
    WorkspaceBackground,
}

/// <summary>Particle silhouette supported by the host L1 particle overlay engine.</summary>
public enum OverlayParticleShape
{
    Circle,
    Snowflake,
    Petal,
    Rain,
    Spark,
    Star,
}

/// <summary>Coordinate mode for L2 declarative Canvas 2D draw operations.</summary>
public enum OverlayCoordinateSpace
{
    Pixels,
    Relative,
}

/// <summary>One color stop for a declarative overlay gradient.</summary>
public sealed record OverlayGradientStop(string Color, float Position);

/// <summary>
/// C# 15 closed hierarchy of declarative Skia Canvas 2D draw commands (L2 overlays).
/// Because all direct subclasses are <c>sealed</c> in this assembly, Skia render dispatch is statically exhaustive.
/// </summary>
public closed record class CanvasDrawOp;

public sealed record class CanvasCircleOp(
    float X,
    float Y,
    float Radius,
    string? Fill = null,
    string? Stroke = null,
    float StrokeWidth = 1f,
    float Opacity = 1f) : CanvasDrawOp;

public sealed record class CanvasRectOp(
    float X,
    float Y,
    float Width,
    float Height,
    float Radius = 0f,
    string? Fill = null,
    string? Stroke = null,
    float StrokeWidth = 1f,
    float Opacity = 1f) : CanvasDrawOp;

public sealed record class CanvasLineOp(
    float X1,
    float Y1,
    float X2,
    float Y2,
    string Color,
    float StrokeWidth = 1f,
    float Opacity = 1f) : CanvasDrawOp;

public sealed record class CanvasPathOp(
    string SvgPath,
    string? Fill = null,
    string? Stroke = null,
    float StrokeWidth = 1f,
    float Opacity = 1f) : CanvasDrawOp;

public sealed record class CanvasLinearGradientRectOp(
    float X,
    float Y,
    float Width,
    float Height,
    float Radius,
    float X0,
    float Y0,
    float X1,
    float Y1,
    IReadOnlyList<OverlayGradientStop> Stops,
    float Opacity = 1f) : CanvasDrawOp;

public sealed record class CanvasRadialGlowOp(
    float X,
    float Y,
    float Radius,
    string Color,
    float Opacity = 1f) : CanvasDrawOp;

/// <summary>
/// C# 15 closed hierarchy of declarative visual overlay layers rendered natively on Skia by the host.
/// </summary>
public closed record class OverlayLayerSpec;

/// <summary>L1 declarative 2D particle emitter (snow, sakura petals, rain, fireflies, stars).</summary>
public sealed record class ParticleLayerSpec(
    OverlayParticleShape Shape = OverlayParticleShape.Circle,
    int Count = 32,
    IReadOnlyList<string>? Colors = null,
    float MinSize = 1.0f,
    float MaxSize = 3.2f,
    float Speed = 1.0f,
    float Wind = 0.15f,
    float Sway = 1.0f,
    float BandHeight = 88f,
    float Opacity = 0.9f,
    bool AccelerateOnAgentWorking = false) : OverlayLayerSpec;

/// <summary>L1 declarative rounded-border gradient glow / aurora rim.</summary>
public sealed record class GradientBorderLayerSpec(
    IReadOnlyList<string> Colors,
    float Thickness = 1.5f,
    float Glow = 0.65f,
    bool Animated = true,
    float Speed = 1.0f,
    float Opacity = 0.9f) : OverlayLayerSpec;

/// <summary>L2 declarative Skia Canvas 2D vector drawing layer.</summary>
public sealed record class CanvasLayerSpec(
    OverlayCoordinateSpace CoordinateSpace,
    IReadOnlyList<CanvasDrawOp> Ops,
    float Opacity = 1f) : OverlayLayerSpec;

/// <summary>One registered overlay contributed at runtime by a plugin via <c>overlays.register</c>.</summary>
public sealed record PluginOverlaySpec(
    string PluginId,
    string OverlayId,
    OverlayAnchor Anchor,
    IReadOnlyList<OverlayLayerSpec> Layers,
    float Opacity = 1f,
    int ZIndex = 0,
    bool Enabled = true);
