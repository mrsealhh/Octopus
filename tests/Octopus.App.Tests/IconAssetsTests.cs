using AwAUI.UI;
using Octopus.Agents;
using Octopus.App.Common.Icons;
using Xunit;

namespace Octopus.App.Tests;

public sealed class IconAssetsTests
{
    [Fact]
    public void Every_built_in_agent_in_catalog_has_a_valid_brand_logo_and_renders_cleanly()
    {
        using var session = AwTestApp.Fresh();
        var catalog = new AgentCatalog(session.Paths);
        Assert.True(catalog.Definitions.Count >= 62, $"Expected at least 62 built-in agents, got {catalog.Definitions.Count}.");

        var icons = new List<Node>(catalog.Definitions.Count);
        foreach (var def in catalog.Definitions)
        {
            var logo = AgentLogoStore.Instance.Get(def.Id);
            Assert.NotNull(logo);
            Assert.True(logo!.ShapeCount > 0, $"Expected at least one path in logo for '{def.Id}'.");
            Assert.False(logo.Document.IsEmpty, $"Expected non-empty SvgDocument for '{def.Id}'.");

            icons.Add(new AgentIcon { AgentId = def.Id, AgentName = def.Name, Size = 18 });
        }

        // Verify gradient and stroke logos preserve their SVG features.
        var codebuddy = AgentLogoStore.Instance.Get("codebuddy");
        Assert.NotNull(codebuddy);
        Assert.True(codebuddy!.HasGradient);

        var agoragentic = AgentLogoStore.Instance.Get("agoragentic");
        Assert.NotNull(agoragentic);
        Assert.True(agoragentic!.HasStroke);
        Assert.True(agoragentic.UsesCurrentColor);

        // Fallback tile for an unknown custom agent.
        Assert.Null(AgentLogoStore.Instance.Get("no-such-agent"));
        var fallbackTile = AgentIcon.ResolveFallbackTile("no-such-agent", "Nope");
        Assert.Equal("N", fallbackTile.Letter);
        icons.Add(new AgentIcon { AgentId = "no-such-agent", AgentName = "Nope", Size = 18 });

        using var mounted = session.MountNode(new Div
        {
            Style = "display: flex; flex-wrap: wrap; gap: 4px; width: 640px;",
            Children = [.. icons],
        });
        Assert.True(mounted.Root.FrameNumber > 0);
    }

    [Fact]
    public void PixelIcons_load_all_embedded_bitmaps_and_render_at_multiple_sizes()
    {
        using var session = AwTestApp.Fresh();
        Assert.NotEmpty(PixelIcons.All);

        foreach (var icon in PixelIcons.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(icon.Id));
            Assert.NotEmpty(icon.Rects);
            Assert.Same(icon, PixelIcons.Find(icon.Id));
            Assert.Same(icon, PixelIcons.Parse(PixelIcons.Reference(icon)));
        }

        var sample = PixelIcons.All[0];
        using var mounted = session.MountNode(new Div
        {
            Style = "display: flex; gap: 8px;",
            Children =
            [
                new PixelIconView { Icon = sample, Size = 16 },
                new PixelIconView { Icon = sample, Size = 24 },
                new PixelIconView { Icon = sample, Size = 48 },
            ],
        });
        Assert.True(mounted.Root.FrameNumber > 0);
    }

    [Fact]
    public void FileIconStore_resolves_names_compound_extensions_folders_and_parses_every_icon()
    {
        using var session = AwTestApp.Fresh();
        var store = FileIconStore.Instance;
        Assert.NotEmpty(store.AllIconIds);

        var csKey = FileIcons.KeyFor("Program.cs", isDirectory: false);
        var tsxTestKey = FileIcons.KeyFor("app.test.tsx", isDirectory: false);
        var folderKey = FileIcons.KeyFor("src", isDirectory: true, isExpanded: false);
        var folderOpenKey = FileIcons.KeyFor("src", isDirectory: true, isExpanded: true);

        Assert.False(string.IsNullOrWhiteSpace(csKey));
        Assert.False(string.IsNullOrWhiteSpace(tsxTestKey));
        Assert.False(string.IsNullOrWhiteSpace(folderKey));
        Assert.False(string.IsNullOrWhiteSpace(folderOpenKey));
        Assert.NotNull(FileIcons.For("Program.cs", isDirectory: false));
        Assert.NotNull(FileIcons.For("src", isDirectory: true, isExpanded: true));

        foreach (var iconId in store.AllIconIds)
        {
            var graphic = store.Get(iconId, isLight: false);
            Assert.NotNull(graphic);
            Assert.True(graphic!.ShapeCount > 0, $"Expected shapes for file icon '{iconId}'.");
            Assert.False(graphic.Document.IsEmpty, $"Expected non-empty SVG for file icon '{iconId}'.");
        }

        using var mounted = session.MountNode(new Div
        {
            Style = "display: flex; gap: 6px;",
            Children =
            [
                new FileIconView { IconKey = csKey, Size = 16 },
                new FileIconView { IconKey = tsxTestKey, Size = 16 },
                new FileIconView { IconKey = folderKey, Size = 16 },
                new FileIconView { IconKey = folderOpenKey, Size = 16 },
            ],
        });

        session.ThemeService.SetTheme("dark");
        session.PumpFrames();
        Assert.True(mounted.Root.FrameNumber > 0);
    }

    [Fact]
    public void ModelIconStore_matches_major_models_parses_every_icon_and_renders_with_fallback()
    {
        using var session = AwTestApp.Fresh();
        var store = ModelIconStore.Instance;
        Assert.NotEmpty(store.AllIconIds);

        Assert.Equal("claude", ModelIcons.KeyFor("claude-sonnet-4-5"));
        Assert.Equal("openai", ModelIcons.KeyFor("gpt-5"));
        Assert.Equal("gemini", ModelIcons.KeyFor("gemini-2.5-pro"));
        Assert.Equal("gemini", ModelIcons.KeyFor("pro", fallbackAgentId: "gemini"));
        Assert.Equal("deepseek", ModelIcons.KeyFor("deepseek-reasoner"));
        Assert.Null(ModelIcons.KeyFor("default", fallbackAgentId: "gemini"));

        foreach (var iconId in store.AllIconIds)
        {
            var graphic = store.Get(iconId);
            Assert.NotNull(graphic);
            Assert.True(graphic!.ShapeCount > 0, $"Expected shapes for model icon '{iconId}'.");
            Assert.False(graphic.Document.IsEmpty, $"Expected non-empty SVG for model icon '{iconId}'.");
        }

        // Verify radial gradient icon (kling) parses cleanly.
        var kling = store.Get("kling");
        Assert.NotNull(kling);
        Assert.True(kling!.HasGradient);

        using var mounted = session.MountNode(new Div
        {
            Style = "display: flex; gap: 6px;",
            Children =
            [
                new ModelIconView { IconKey = "claude", Size = 16 },
                new ModelIconView { IconKey = "kling", Size = 16 },
                new ModelIconView { IconKey = null, Size = 16 },
            ],
        });
        Assert.True(mounted.Root.FrameNumber > 0);
    }

    [Fact]
    public void ConnectorIconStore_parses_every_connector_logo_and_renders_brand_and_fallback_tiles()
    {
        using var session = AwTestApp.Fresh();
        var store = ConnectorIconStore.Instance;
        Assert.NotEmpty(store.AllIconIds);

        foreach (var iconId in store.AllIconIds)
        {
            var graphic = store.Get(iconId);
            Assert.NotNull(graphic);
            Assert.True(graphic!.ShapeCount > 0, $"Expected shapes for connector icon '{iconId}'.");
            Assert.False(graphic.Document.IsEmpty, $"Expected non-empty SVG for connector icon '{iconId}'.");
        }

        using var mounted = session.MountNode(new Div
        {
            Style = "display: flex; gap: 8px;",
            Children =
            [
                new ConnectorIconView { AppId = "github", Size = 32 },
                new ConnectorIconView { AppId = "supabase", Size = 32 },
                new ConnectorIconView { AppId = "unknown-custom-url", FallbackText = "MCP", Size = 32 },
            ],
        });

        session.ThemeService.SetTheme("dark");
        session.PumpFrames();
        Assert.True(mounted.Root.FrameNumber > 0);
    }
}
