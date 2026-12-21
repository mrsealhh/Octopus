using AwAUI;
using AwAUI.Graphics;

namespace Octopus.Terminal.AwAUI;

/// <summary>
/// Draws U+23FA (⏺, the message marker Claude Code prints on macOS) as a plain filled circle in the text color.
/// Without this the renderer may route it to a color emoji font (such as Apple Color Emoji's blue rounded square),
/// which does not match iTerm2 or Terminal.app.
/// </summary>
public sealed class RecordCircleGlyph
{
    public const int Codepoint = 0x23FA;

    public static readonly RecordCircleGlyph Instance = new();

    public bool Handles(int codepoint) => codepoint == Codepoint;

    public float ComputeRadius(float cellHeight) => MathF.Max(1.5f, cellHeight * 0.22f);

    public void Draw(DrawingContext drawingContext, Rect cellBounds, Color color)
    {
        var radius = ComputeRadius(cellBounds.Height);
        var center = new Point(cellBounds.X + (cellBounds.Width * 0.5f), cellBounds.Y + (cellBounds.Height * 0.5f));
        drawingContext.FillCircle(center, radius, color);
    }
}
