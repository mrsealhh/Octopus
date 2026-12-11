using System.Text.Json.Nodes;
using Octopus.App.Plugins;
using TKCode.Arc;
using TKCode.Arc.DesignTokens;
using Xunit;

namespace Octopus.App.Tests.Plugins;

public sealed class PluginDialogSizingTests
{
    [Fact]
    public void ResolveDialogSizing_uses_defaults_and_maps_size_presets_to_panel_tokens()
    {
        var sm = WorkbenchModule.ResolveDialogSizing("sm", null, null, null);
        Assert.Equal(ControlSize.Small, sm.Size);
        Assert.Equal(DialogSurfaceTokenKind.PanelWidthSM, sm.WidthToken);
        Assert.Null(sm.PanelWidth);
        Assert.Null(sm.Height);
        Assert.Equal(WorkbenchModule.DialogDefaultMaxHeight, sm.MaxHeight);

        var md = WorkbenchModule.ResolveDialogSizing("md", null, null, null);
        Assert.Equal(ControlSize.Medium, md.Size);
        Assert.Equal(DialogSurfaceTokenKind.PanelWidthMD, md.WidthToken);

        var lg = WorkbenchModule.ResolveDialogSizing("lg", null, null, null);
        Assert.Equal(ControlSize.Large, lg.Size);
        Assert.Equal(DialogSurfaceTokenKind.PanelWidthLG, lg.WidthToken);
    }

    [Fact]
    public void ResolveDialogSizing_clamps_bounds_and_ignores_non_positive_or_non_finite_values()
    {
        var tooSmall = WorkbenchModule.ResolveDialogSizing("sm", 50, 100, null);
        Assert.Equal(WorkbenchModule.DialogMinWidth, tooSmall.PanelWidth);
        Assert.Equal(WorkbenchModule.DialogMinHeight, tooSmall.Height);
        Assert.Equal(WorkbenchModule.DialogDefaultMaxHeight, tooSmall.MaxHeight);

        var tooLarge = WorkbenchModule.ResolveDialogSizing("lg", 5000, 4000, null);
        Assert.Equal(WorkbenchModule.DialogMaxWidth, tooLarge.PanelWidth);
        Assert.Equal(WorkbenchModule.DialogMaxHeight, tooLarge.Height);
        Assert.Equal(WorkbenchModule.DialogMaxHeight, tooLarge.MaxHeight);

        var invalid = WorkbenchModule.ResolveDialogSizing("md", double.NaN, -10, double.PositiveInfinity);
        Assert.Null(invalid.PanelWidth);
        Assert.Null(invalid.Height);
        Assert.Equal(WorkbenchModule.DialogDefaultMaxHeight, invalid.MaxHeight);
    }

    [Fact]
    public void ResolveDialogSizing_distinguishes_explicit_height_and_maxHeight()
    {
        // maxHeight alone keeps Height unset so short dialogs shrink to content.
        var flexible = WorkbenchModule.ResolveDialogSizing("md", 800, null, 900);
        Assert.Equal(800, flexible.PanelWidth);
        Assert.Null(flexible.Height);
        Assert.Equal(900, flexible.MaxHeight);

        // Explicit height taller than default 640 raises MaxHeight so it is not clipped.
        var tall = WorkbenchModule.ResolveDialogSizing("md", 800, 900, null);
        Assert.Equal(900, tall.Height);
        Assert.Equal(900, tall.MaxHeight);

        // When both height and maxHeight are specified, height is capped by maxHeight.
        var capped = WorkbenchModule.ResolveDialogSizing("md", 800, 1000, 720);
        Assert.Equal(720, capped.Height);
        Assert.Equal(720, capped.MaxHeight);
    }

    [Fact]
    public void TryReadPositiveDouble_handles_integers_floats_parsed_json_and_invalid_nodes()
    {
        Assert.Equal(800d, WorkbenchModule.TryReadPositiveDouble(JsonValue.Create(800)));
        Assert.Equal(900d, WorkbenchModule.TryReadPositiveDouble(JsonValue.Create(900L)));
        Assert.Equal(640.5d, WorkbenchModule.TryReadPositiveDouble(JsonValue.Create(640.5)));
        var parsed = JsonNode.Parse("""{"w": 800, "h": 640.5, "zero": 0, "neg": -5}""")!;
        Assert.Equal(800d, WorkbenchModule.TryReadPositiveDouble(parsed["w"]));
        Assert.Equal(640.5d, WorkbenchModule.TryReadPositiveDouble(parsed["h"]));
        Assert.Null(WorkbenchModule.TryReadPositiveDouble(parsed["zero"]));
        Assert.Null(WorkbenchModule.TryReadPositiveDouble(parsed["neg"]));
        Assert.Null(WorkbenchModule.TryReadPositiveDouble(JsonValue.Create(0)));
        Assert.Null(WorkbenchModule.TryReadPositiveDouble(JsonValue.Create(-120)));
        Assert.Null(WorkbenchModule.TryReadPositiveDouble(JsonValue.Create("800")));
        Assert.Null(WorkbenchModule.TryReadPositiveDouble(null));
    }
}
