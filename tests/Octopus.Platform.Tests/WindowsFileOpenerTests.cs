using Octopus.Platform.Windows;

namespace Octopus.Platform.Tests;

public class WindowsFileOpenerTests
{
    [Theory]
    [InlineData(@"C:\Users\Alice\My Projects\demo", @"/select,""C:\Users\Alice\My Projects\demo""")]
    [InlineData(@"D:/work/my app/", @"/select,""D:\work\my app""")]
    [InlineData(@"D:\work\demo\", @"/select,""D:\work\demo""")]
    [InlineData(@"\\fileserver\share\team repo\", @"/select,""\\fileserver\share\team repo""")]
    public void Reveal_quotes_only_path_and_normalizes_separators(string input, string expected)
    {
        Assert.Equal(expected, WindowsFileOpener.BuildRevealArguments(input));
    }

    [Theory]
    [InlineData(@"C:\", @"""C:\""")]
    [InlineData(@"C:", @"""C:\""")]
    [InlineData(@"D:/", @"""D:\""")]
    [InlineData(@"\\fileserver\share\", @"""\\fileserver\share""")]
    public void Reveal_opens_drive_and_share_roots_directly(string input, string expected)
    {
        Assert.Equal(expected, WindowsFileOpener.BuildRevealArguments(input));
    }

    [Theory]
    [InlineData(@"D:/work/my app/", @"""D:\work\my app""")]
    [InlineData(@"C:\", @"""C:\""")]
    public void Open_normalizes_and_quotes_path(string input, string expected)
    {
        Assert.Equal(expected, WindowsFileOpener.BuildOpenArguments(input));
    }
}
