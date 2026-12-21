using System.Globalization;

namespace Octopus.App.Appearance;

/// <summary>
/// UI-agnostic 4-edge spacing measurement using Avalonia's constructor order (Left, Top, Right, Bottom)
/// and formatting to standard CSS shorthand order (top right bottom left).
/// </summary>
public readonly record struct CssThickness
{
    public CssThickness(double uniform)
        : this(uniform, uniform, uniform, uniform)
    {
    }

    public CssThickness(double horizontal, double vertical)
        : this(horizontal, vertical, horizontal, vertical)
    {
    }

    public CssThickness(double left, double top, double right, double bottom)
    {
        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
    }

    public double Left { get; }
    public double Top { get; }
    public double Right { get; }
    public double Bottom { get; }

    public static CssThickness Zero { get; } = new(0);

    public string ToCss()
    {
        if (Left == Top && Top == Right && Right == Bottom)
        {
            return Px(Top);
        }

        if (Top == Bottom && Left == Right)
        {
            return $"{Px(Top)} {Px(Right)}";
        }

        return $"{Px(Top)} {Px(Right)} {Px(Bottom)} {Px(Left)}";
    }

    public override string ToString() => ToCss();

    private static string Px(double value) =>
        value == 0 ? "0px" : value.ToString("0.##", CultureInfo.InvariantCulture) + "px";
}
