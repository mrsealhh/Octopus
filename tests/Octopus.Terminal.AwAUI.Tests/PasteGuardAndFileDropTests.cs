using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using Xunit;

namespace Octopus.Terminal.AwAUI.Tests;

public sealed class PasteGuardAndFileDropTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("single line", 1)]
    [InlineData("single line\n", 1)]
    [InlineData("single line\r\n", 1)]
    [InlineData("a\nb", 2)]
    [InlineData("a\r\nb\r\nc\r\n", 3)]
    public void PasteGuard_CountsLinesAccurately(string text, int expected) =>
        Assert.Equal(expected, TerminalPasteGuard.CountLines(text));

    [Fact]
    public void PasteGuard_NeedsConfirmationOnlyForMultilineWithoutBracketedPaste()
    {
        Assert.True(TerminalPasteGuard.NeedsConfirmation("a\nb", bracketedPaste: false, confirmMultiline: true));
        Assert.False(TerminalPasteGuard.NeedsConfirmation("a\nb", bracketedPaste: true, confirmMultiline: true));
        Assert.False(TerminalPasteGuard.NeedsConfirmation("a\nb", bracketedPaste: false, confirmMultiline: false));
        Assert.False(TerminalPasteGuard.NeedsConfirmation("single\n", bracketedPaste: false, confirmMultiline: true));
    }

    [Fact]
    public void PasteGuard_PreviewTruncatesLinesAndColumns()
    {
        var text = "line1\n" + new string('x', 20) + "\nline3\nline4";
        var preview = TerminalPasteGuard.Preview(text, maxLines: 2, maxColumns: 10);
        Assert.Equal(4, preview.LineCount);
        Assert.Equal(2, preview.MoreLines);
        Assert.Equal(["line1", "xxxxxxxxxx…"], preview.Lines);
    }

    [Fact]
    public void FileDrop_FormatsUnixAndWindowsPathsSafely()
    {
        Assert.Equal("/tmp/file.txt", TerminalFileDrop.FormatPath("/tmp/file.txt", isWindows: false));
        Assert.Equal("'/tmp/my file.txt'", TerminalFileDrop.FormatPath("/tmp/my file.txt", isWindows: false));
        Assert.Equal("'/tmp/it'\\''s.txt'", TerminalFileDrop.FormatPath("/tmp/it's.txt", isWindows: false));
        Assert.Equal("$'/tmp/a\\nb.txt'", TerminalFileDrop.FormatPath("/tmp/a\nb.txt", isWindows: false));

        Assert.Equal("C:\\work\\a.txt", TerminalFileDrop.FormatPath("C:\\work\\a.txt", isWindows: true));
        Assert.Equal("\"C:\\my work\\a.txt\"", TerminalFileDrop.FormatPath("C:\\my work\\a.txt", isWindows: true));
        Assert.Equal("'C:\\work\\$env.txt'", TerminalFileDrop.FormatPath("C:\\work\\$env.txt", isWindows: true));

        Assert.Equal("/a '/b c'", TerminalFileDrop.FormatPaths(["/a/", "/b c"], isWindows: false));
    }

    [Fact]
    public void FileDrop_ExtractsLocalFileUrisFromDataTransfer()
    {
        var empty = new DataTransfer();
        Assert.False(TerminalFileDrop.HasFiles(empty));
        Assert.Empty(TerminalFileDrop.ExtractLocalPaths(empty));

        var withUri = new DataTransfer
        {
            Uris = [new Uri("file:///tmp/demo%20file.txt"), new Uri("https://example.com")],
        };
        Assert.True(TerminalFileDrop.HasFiles(withUri));
        var paths = TerminalFileDrop.ExtractLocalPaths(withUri);
        var path = Assert.Single(paths);
        Assert.EndsWith("demo file.txt", path, StringComparison.Ordinal);
    }

    [Fact]
    public void ClipboardImages_SavesRealPngAndQuotesPaths()
    {
        Assert.Equal("/tmp/a.png", ClipboardImages.Quote("/tmp/a.png"));
        Assert.Equal("'/Users/a b/it'\\''s.png'", ClipboardImages.Quote("/Users/a b/it's.png"));
        Assert.Equal(".png", ClipboardImages.ImageExtension("photo.PNG"));
        Assert.Null(ClipboardImages.ImageExtension("notes.txt"));

        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-awaui-clipboard-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var bmp = new Bitmap(new PixelSize(4, 4));
            bmp.Clear(Color.FromRgb(220, 50, 50));
            var saved = ClipboardImages.Save(bmp, tempDir);
            var rawPath = saved.Trim('\'');
            Assert.True(File.Exists(rawPath));
            var header = File.ReadAllBytes(rawPath);
            Assert.True(header.Length >= 8);
            Assert.Equal(0x89, header[0]);
            Assert.Equal((byte)'P', header[1]);
            Assert.Equal((byte)'N', header[2]);
            Assert.Equal((byte)'G', header[3]);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
