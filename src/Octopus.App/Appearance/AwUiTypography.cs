using System.Globalization;
using AwA.Arc.Fonts;
using Octopus.Core.Settings;

namespace Octopus.App.Appearance;

/// <summary>Normalized user typography overrides for the desktop UI (null fields follow theme/density defaults).</summary>
public sealed record AwUiTypographySpec(string? FontFamily, double? FontSize)
{
    public static AwUiTypographySpec Default { get; } = new(null, null);

    public bool HasCustomFontFamily => !string.IsNullOrWhiteSpace(FontFamily);

    public bool HasCustomFontSize => FontSize is not null;

    public bool IsDefault => !HasCustomFontFamily && !HasCustomFontSize;

    public static AwUiTypographySpec From(AppearanceSettings? appearance) =>
        appearance is null
            ? Default
            : new(
                AppearanceSettings.NormalizeFontFamily(appearance.FontFamily),
                AppearanceSettings.NormalizeFontSize(appearance.FontSize));
}

/// <summary>Derived typography ramp and text-row heights computed from a custom base UI font size (8–24).</summary>
public sealed record AwUiTypographyScale(
    double TypeXS,
    double TypeSM,
    double TypeBase,
    double TypeLG,
    double TypeXL,
    double Type2XL,
    double DockTabFontSize,
    double SidebarRowFontSize,
    double ControlSizeSM,
    double ControlSizeMD,
    double ControlSizeLG,
    double SelectOptionHeight,
    double DockTabHeight,
    double SidebarRowHeight,
    double SidebarNestedRowHeight,
    double SidebarSectionHeaderHeight)
{
    public static AwUiTypographyScale Compute(AwUiDensityMetrics metrics, double fontSize)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        var clamped = AppearanceSettings.NormalizeFontSize(fontSize)
            ?? Math.Clamp(metrics.TypeBase, AppearanceSettings.MinFontSize, AppearanceSettings.MaxFontSize);
        var scale = clamped / metrics.TypeBase;
        var heightScale = Math.Max(1.0, scale);

        return new AwUiTypographyScale(
            TypeXS: Round(Math.Max(7.0, metrics.TypeXS * scale)),
            TypeSM: Round(Math.Max(7.0, metrics.TypeSM * scale)),
            TypeBase: clamped,
            TypeLG: Round(Math.Max(clamped + 1.0, metrics.TypeLG * scale)),
            TypeXL: Round(Math.Max(clamped + 2.0, metrics.TypeXL * scale)),
            Type2XL: Round(Math.Max(clamped + 4.0, 24.0 * scale)),
            DockTabFontSize: Round(Math.Max(7.0, metrics.DockTabFontSize * scale)),
            SidebarRowFontSize: Round(Math.Max(7.0, metrics.SidebarRowFontSize * scale)),
            ControlSizeSM: Round(metrics.ControlSizeSM * heightScale),
            ControlSizeMD: Round(metrics.ControlSizeMD * heightScale),
            ControlSizeLG: Round(metrics.ControlSizeLG * heightScale),
            SelectOptionHeight: Round(metrics.SelectOptionHeight * heightScale),
            DockTabHeight: Round(metrics.DockTabHeight * heightScale),
            SidebarRowHeight: Round(metrics.SidebarRowHeight * heightScale),
            SidebarNestedRowHeight: Round(metrics.SidebarNestedRowHeight * heightScale),
            SidebarSectionHeaderHeight: Round(metrics.SidebarSectionHeaderHeight * heightScale));
    }

    private static double Round(double value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);
}

/// <summary>Builds CSS custom property overrides for user-configured interface font and font size.</summary>
public static class AwUiTypography
{
    public const string PresetSlot = "octopus.typography";

    /// <summary>Validates and normalizes a CSS font-family value; unsafe or blank values fall back to null.</summary>
    public static string? TryNormalizeCssFontFamily(string? fontFamily)
    {
        var normalized = AppearanceSettings.NormalizeFontFamily(fontFamily);
        if (normalized is null)
        {
            return null;
        }

        foreach (var ch in normalized)
        {
            if (char.IsControl(ch) || ch is ';' or '{' or '}' or '<' or '>')
            {
                return null;
            }
        }

        return normalized;
    }

    /// <summary>Computes the effective top-row / dock tab strip height so enlarged dock tabs never clip inside their strip.</summary>
    public static double ResolveTopRowHeight(AwUiDensityMetrics metrics, AwUiTypographySpec typography)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(typography);
        var fontSize = AppearanceSettings.NormalizeFontSize(typography.FontSize);
        if (fontSize is null || fontSize.Value <= metrics.TypeBase)
        {
            return metrics.TopRowHeight;
        }

        var s = AwUiTypographyScale.Compute(metrics, fontSize.Value);
        var stripPadding = Math.Max(0, metrics.TopRowHeight - metrics.DockTabHeight);
        return Math.Max(metrics.TopRowHeight, Round(s.DockTabHeight + stripPadding));
    }

    /// <summary>Writes font family, scaled typography tokens, and enlarged text-row heights into <paramref name="target"/>.</summary>
    public static void WriteCssVariables(
        IDictionary<string, string> target,
        AwUiDensityMetrics metrics,
        AwUiTypographySpec typography)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(typography);

        var validFontFamily = TryNormalizeCssFontFamily(typography.FontFamily);
        if (validFontFamily is not null)
        {
            var stack = BuildCustomFontStack(validFontFamily);
            target["--arc-font-body"] = stack;
            target["--arc-font-display"] = stack;
        }
        else
        {
            target["--arc-font-body"] = ArcFonts.GeistFontStack;
            target["--arc-font-display"] = ArcFonts.GeistFontStack;
        }

        target["--arc-font-mono"] = ArcFonts.GeistMonoFontStack;
        target["--arc-type-2xl"] = Px(24);

        var fontSize = AppearanceSettings.NormalizeFontSize(typography.FontSize);
        if (fontSize is { } size)
        {
            var s = AwUiTypographyScale.Compute(metrics, size);
            target["--arc-type-xs"] = Px(s.TypeXS);
            target["--arc-type-sm"] = Px(s.TypeSM);
            target["--arc-type-base"] = Px(s.TypeBase);
            target["--arc-type-lg"] = Px(s.TypeLG);
            target["--arc-type-xl"] = Px(s.TypeXL);
            target["--arc-type-2xl"] = Px(s.Type2XL);
            target["--arc-dock-tab-font-size"] = Px(s.DockTabFontSize);
            target["--arc-sidebar-row-font-size"] = Px(s.SidebarRowFontSize);

            if (size > metrics.TypeBase)
            {
                target["--arc-control-sm"] = Px(s.ControlSizeSM);
                target["--arc-control-md"] = Px(s.ControlSizeMD);
                target["--arc-control-lg"] = Px(s.ControlSizeLG);
                target["--arc-select-option-height"] = Px(s.SelectOptionHeight);
                target["--arc-dock-tab-height"] = Px(s.DockTabHeight);
                target["--arc-sidebar-row-height"] = Px(s.SidebarRowHeight);
                target["--arc-sidebar-nested-row-height"] = Px(s.SidebarNestedRowHeight);
                target["--arc-sidebar-section-header-height"] = Px(s.SidebarSectionHeaderHeight);

                var heightScale = size / metrics.TypeBase;
                var topRowHeight = ResolveTopRowHeight(metrics, typography);
                target["--octopus-top-row-height"] = Px(topRowHeight);
                target["--arc-dock-strip-height"] = Px(topRowHeight);
                target["--octopus-item-row-height"] = Px(Round(metrics.ItemRowHeight * heightScale));
                target["--octopus-file-tree-row-height"] = Px(Round(metrics.FileTreeRowHeight * heightScale));
                target["--octopus-git-group-height"] = Px(Round(metrics.GitGroupHeight * heightScale));
                target["--octopus-git-row-height"] = Px(Round(metrics.GitRowHeight * heightScale));
                target["--octopus-search-row-height"] = Px(Round(metrics.SearchRowHeight * heightScale));
                target["--octopus-launcher-row-height"] = Px(Round(metrics.LauncherRowHeight * heightScale));
                target["--octopus-launcher-model-row-height"] = Px(Round(metrics.LauncherModelRowHeight * heightScale));
                var composerControlHeight = Round(metrics.AgentGuiComposerControlHeight * heightScale);
                target["--octopus-agent-gui-composer-control-height"] = Px(composerControlHeight);
                target["--octopus-agent-gui-composer-capsule-inner-height"] = Px(Math.Max(16, composerControlHeight - 6));
                target["--octopus-agent-gui-composer-send-button-size"] = Px(Round(metrics.AgentGuiComposerSendButtonSize * heightScale));
                target["--octopus-agent-gui-composer-line-height"] = Px(Round(metrics.AgentGuiComposerLineHeight * heightScale));
            }
        }
        else
        {
            target["--arc-dock-strip-height"] = Px(ResolveTopRowHeight(metrics, typography));
        }
    }

    private static string BuildCustomFontStack(string family)
    {
        if (family.Contains(',', StringComparison.Ordinal))
        {
            return family;
        }

        var quoted = family.StartsWith('"') || family.StartsWith('\'')
            ? family
            : $"\"{family.Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        return $"{quoted}, {ArcFonts.GeistFontStack}";
    }

    private static double Round(double value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);

    private static string Px(double value) =>
        value.ToString("0.##", CultureInfo.InvariantCulture) + "px";
}
