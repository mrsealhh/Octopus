using Avalonia;
using Octopus.App.Services;
using Xunit;

namespace Octopus.App.Tests;

public sealed class LinuxRenderingOptionsTests
{
    [Fact]
    public void Create_DefaultsPreferEglWithPartialPresentationAndShmFallback()
    {
        var options = LinuxRenderingOptions.Create(_ => null);

        Assert.Equal([X11RenderingMode.Egl, X11RenderingMode.Glx, X11RenderingMode.Software], options.RenderingMode);
        Assert.True(options.UsePartialPresentation);
        Assert.True(options.UseXShmFramebuffer);
        Assert.True(options.UseRetainedFramebuffer);
    }

    [Fact]
    public void Create_LibGlAlwaysSoftwareSkipsHardwareOpenGl()
    {
        var env = new Dictionary<string, string?> { ["LIBGL_ALWAYS_SOFTWARE"] = "1" };
        var options = LinuxRenderingOptions.Create(name => env.GetValueOrDefault(name));

        Assert.Equal([X11RenderingMode.Software], options.RenderingMode);
        Assert.True(options.UseXShmFramebuffer);
        Assert.True(options.UseRetainedFramebuffer);
    }

    [Theory]
    [InlineData("glx", new[] { X11RenderingMode.Glx, X11RenderingMode.Software })]
    [InlineData("egl", new[] { X11RenderingMode.Egl, X11RenderingMode.Software })]
    [InlineData("vulkan", new[] { X11RenderingMode.Vulkan, X11RenderingMode.Software })]
    [InlineData("software", new[] { X11RenderingMode.Software })]
    [InlineData("CPU", new[] { X11RenderingMode.Software })]
    [InlineData("vulkan, egl, vulkan", new[] { X11RenderingMode.Vulkan, X11RenderingMode.Egl, X11RenderingMode.Software })]
    [InlineData("auto", new[] { X11RenderingMode.Egl, X11RenderingMode.Glx, X11RenderingMode.Software })]
    [InlineData("unknown-backend", new[] { X11RenderingMode.Egl, X11RenderingMode.Glx, X11RenderingMode.Software })]
    public void ResolveRenderingModes_RespectsOverrideAndPreservesSoftwareFallback(string overrideValue, X11RenderingMode[] expected)
    {
        var actual = LinuxRenderingOptions.ResolveRenderingModes(overrideValue, libGlAlwaysSoftware: null);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ResolveRenderingModes_ExplicitOverrideWinsOverLibGlAlwaysSoftware()
    {
        var actual = LinuxRenderingOptions.ResolveRenderingModes("glx", libGlAlwaysSoftware: "1");

        Assert.Equal([X11RenderingMode.Glx, X11RenderingMode.Software], actual);
    }

    [Fact]
    public void Create_AllowsDisablingPartialPresentationAndXShmViaEnvironment()
    {
        var env = new Dictionary<string, string?>
        {
            [LinuxRenderingOptions.PartialPresentationEnvVar] = "0",
            [LinuxRenderingOptions.XShmEnvVar] = "false",
        };
        var options = LinuxRenderingOptions.Create(name => env.GetValueOrDefault(name));

        Assert.False(options.UsePartialPresentation);
        Assert.False(options.UseXShmFramebuffer);
        Assert.True(options.UseRetainedFramebuffer);
    }

    [Fact]
    public void FormatConfiguredOptions_IncludesModesAndFlags()
    {
        var options = LinuxRenderingOptions.Create(_ => null);

        var formatted = LinuxRenderingOptions.FormatConfiguredOptions(options);

        Assert.Equal("requested=Egl,Glx,Software partialPresentation=True xshm=True retainedFb=True", formatted);
    }
}
