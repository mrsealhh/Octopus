using AwA.Arc.Terminal;
using AwAUI;
using AwAUI.Graphics;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class LinksAndSelectionTests
{
    private static LinkRow MakeRow(string text, bool wraps = false, bool cont = false)
    {
        var cells = new string?[text.Length];
        for (var i = 0; i < text.Length; i++) cells[i] = text[i].ToString();
        return new LinkRow(cells, wraps, cont);
    }

    [Fact]
    public void TerminalLinks_FindsUrlsAcrossSoftWrappedRowsAndTrimsPunctuation()
    {
        LinkRow[] rows =
        [
            MakeRow("see (https://example.com/path/to/", wraps: true),
            MakeRow("resource_(1)). done", cont: true),
        ];

        var hit = TerminalLinks.Find(rows.Length, i => rows[i], 0, 10);
        Assert.NotNull(hit);
        Assert.Equal("https://example.com/path/to/resource_(1)", hit.Url);
        Assert.Equal(2, hit.Spans.Count);
        Assert.Equal(new CellSpan(0, 5, 32), hit.Spans[0]);
        Assert.Equal(new CellSpan(1, 0, 11), hit.Spans[1]);
    }

    [Fact]
    public void TerminalLinks_FindsFilePathWithLineAndColumnWhenExists()
    {
        LinkRow[] rows = [MakeRow("error in src/Program.cs:42:7 here")];

        var missing = TerminalLinks.Find(1, i => rows[i], 0, 12, _ => false);
        Assert.Null(missing);

        var hit = TerminalLinks.Find(1, i => rows[i], 0, 12, p => p == "src/Program.cs");
        Assert.NotNull(hit);
        Assert.True(hit.IsPath);
        Assert.Equal("src/Program.cs", hit.Url);
        Assert.Equal(42, hit.Line);
        Assert.Equal(7, hit.Column);
    }

    [Fact]
    public void TerminalLinks_FindsOsc8HyperlinksAndExtractsWebUrlsFromFrame()
    {
        using var core = TerminalCore.Create(new TerminalCoreOptions(new TerminalSize(80, 10)));
        core.Write("Open \u001b]8;;https://octoterm.si/docs\u0007Docs\u001b]8;;\u0007 or https://awaui.com/.\r\n"u8);
        var frame = core.CaptureFrame(force: true)!;

        var osc8 = TerminalLinks.Find(frame, 0, 6);
        Assert.NotNull(osc8);
        Assert.True(osc8.IsHyperlink);
        Assert.Equal("https://octoterm.si/docs", osc8.Url);

        var plain = TerminalLinks.Find(frame, 0, 16);
        Assert.NotNull(plain);
        Assert.False(plain.IsHyperlink);
        Assert.Equal("https://awaui.com/", plain.Url);

        var urls = TerminalLinks.ExtractWebUrls(frame);
        Assert.Contains("https://awaui.com/", urls);
        Assert.Contains("https://octoterm.si/docs", urls);
    }

    [Fact]
    public void SelectionOverlay_InvalidatesOnlyOnChangeAndDrawsCleanly()
    {
        var invalidations = 0;
        var overlay = new SelectionOverlay(() => invalidations++);

        Assert.False(overlay.Update(null));
        Assert.Equal(0, invalidations);

        var frame = new FrameSnapshot
        {
            Generation = 1,
            Columns = 40,
            Rows = [],
            Cursor = new CursorState(0, 0, true, false, CursorStyle.Block),
            Palette = TerminalPalettes.Dark,
            Scrollbar = new ScrollbarState(10, 0, 10),
            Selection = [new CellSpan(0, 2, 10)],
            Search = new SearchHighlights([new CellSpan(1, 0, 4)], [new CellSpan(1, 0, 4)], 1, 0),
        };

        Assert.True(overlay.Update(frame));
        Assert.Equal(1, invalidations);

        // Same array references -> no extra repaint.
        Assert.False(overlay.Update(frame));
        Assert.Equal(1, invalidations);

        Assert.True(overlay.SetLink(new LinkHit("https://example.com", [new CellSpan(2, 0, 15)])));
        Assert.Equal(2, invalidations);

        overlay.SetSelectionColor(Color.FromRgba(100, 150, 255, 128));
        Assert.Equal(3, invalidations);

        using var dc = new DrawingContext();
        var ctx = new TerminalRenderContext(frame, CellMetrics.FromFont(13f, 1.2), new Rect(0, 0, 400, 200), 8f, null, 1f);
        overlay.Render(dc, in ctx);
        Assert.True(dc.CommandByteLength > 0);
    }

    [Fact]
    public void RecordCircleGlyph_HandlesU23FAAndDrawsCircle()
    {
        Assert.True(RecordCircleGlyph.Instance.Handles(0x23FA));
        Assert.False(RecordCircleGlyph.Instance.Handles('A'));

        using var dc = new DrawingContext();
        RecordCircleGlyph.Instance.Draw(dc, new Rect(10, 10, 8, 16), Color.White);
        Assert.True(dc.CommandByteLength > 0);
    }

    [Fact]
    public void TerminalPalettes_NormalizesOpaqueSelectionColorToTranslucent()
    {
        var opaque = Color.FromRgb(0x22, 0x88, 0xFF);
        var normalized = TerminalPalettes.NormalizeSelectionColor(opaque);
        Assert.NotNull(normalized);
        Assert.False(normalized.Value.IsOpaque);

        var translucent = Color.FromRgba(0x22, 0x88, 0xFF, 0x40);
        Assert.Equal(translucent, TerminalPalettes.NormalizeSelectionColor(translucent));
    }
}
