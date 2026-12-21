namespace Octopus.Localization.Generator.Tests;

public sealed class StylesheetGeneratorTests
{
    [Fact]
    public void MinifyCss_strips_comments_collapses_whitespace_and_preserves_calc_strings_and_selectors()
    {
        const string input = """
            /* Header banner comment */
            .aw-parent :hover,
            .aw-item > .aw-child {
                display: flex;
                width: calc(100% - 12px);
                font-family: "Geist Mono", 'SF Mono', monospace;
                content: "keep   spaces /* not comment */";
            }
            """;

        var minified = StylesheetGenerator.MinifyCss(input);

        Assert.DoesNotContain("Header banner", minified, StringComparison.Ordinal);
        Assert.Contains(".aw-parent :hover,.aw-item > .aw-child{", minified, StringComparison.Ordinal);
        Assert.Contains("display:flex;width:calc(100% - 12px);", minified, StringComparison.Ordinal);
        Assert.Contains("font-family:\"Geist Mono\",'SF Mono',monospace;", minified, StringComparison.Ordinal);
        Assert.Contains("content:\"keep   spaces /* not comment */\"", minified, StringComparison.Ordinal);
        Assert.EndsWith("}", minified, StringComparison.Ordinal);
        Assert.DoesNotContain(";}", minified, StringComparison.Ordinal);
    }
}
