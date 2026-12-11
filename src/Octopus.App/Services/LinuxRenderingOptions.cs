using Avalonia;
using Avalonia.Rendering.Composition;

namespace Octopus.App.Services;

/// <summary>
/// Configures Avalonia's X11 backend for Linux desktop environments (including Wayland/XWayland sessions such as
/// KDE Plasma 6 on Kubuntu 26) and records the configured options and compositor GPU interop state in
/// <see cref="StartupTrace"/>.
/// </summary>
public static class LinuxRenderingOptions
{
    public const string RendererEnvVar = "OCTOPUS_LINUX_RENDERER";
    public const string PartialPresentationEnvVar = "OCTOPUS_LINUX_PARTIAL_PRESENTATION";
    public const string XShmEnvVar = "OCTOPUS_LINUX_XSHM";
    private const string LibGlAlwaysSoftwareEnvVar = "LIBGL_ALWAYS_SOFTWARE";

    private static readonly X11RenderingMode[] DefaultRenderingModes =
    [
        X11RenderingMode.Egl,
        X11RenderingMode.Glx,
        X11RenderingMode.Software,
    ];

    private static readonly X11RenderingMode[] SoftwareOnlyRenderingModes =
    [
        X11RenderingMode.Software,
    ];

    /// <summary>
    /// Builds <see cref="X11PlatformOptions"/> with EGL preferred over GLX (enabling partial presentation and avoiding
    /// GLX-over-XWayland sync stalls), plus MIT-SHM and retained framebuffers for fast CPU fallback.
    /// </summary>
    public static X11PlatformOptions Create(Func<string, string?>? getEnv = null)
    {
        var readEnv = getEnv ?? Environment.GetEnvironmentVariable;
        var modes = ResolveRenderingModes(readEnv(RendererEnvVar), readEnv(LibGlAlwaysSoftwareEnvVar));
        var partialPresentation = ParseBoolOrDefault(readEnv(PartialPresentationEnvVar), defaultValue: true);
        var useXShm = ParseBoolOrDefault(readEnv(XShmEnvVar), defaultValue: true);

        return new X11PlatformOptions
        {
            RenderingMode = modes,
            UsePartialPresentation = partialPresentation,
            UseXShmFramebuffer = useXShm,
            UseRetainedFramebuffer = true,
        };
    }

    internal static IReadOnlyList<X11RenderingMode> ResolveRenderingModes(string? rendererOverride, string? libGlAlwaysSoftware)
    {
        if (!string.IsNullOrWhiteSpace(rendererOverride))
        {
            var trimmed = rendererOverride.Trim();
            if (!string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
            {
                var parsed = ParseRenderingModes(trimmed);
                if (parsed.Count > 0)
                {
                    return parsed;
                }
            }
        }

        // Avalonia's EGL display does not blacklist llvmpipe: when software GL is explicitly requested,
        // skip straight to Skia CPU rendering + MIT-SHM instead of running OpenGL over llvmpipe.
        if (IsTruthy(libGlAlwaysSoftware))
        {
            return SoftwareOnlyRenderingModes;
        }

        return DefaultRenderingModes;
    }

    /// <summary>Logs the configured X11 rendering options into <see cref="StartupTrace"/>.</summary>
    public static void LogConfiguredOptions(X11PlatformOptions options)
    {
        StartupTrace.Log("linux:x11-options", FormatConfiguredOptions(options));
    }

    internal static string FormatConfiguredOptions(X11PlatformOptions options)
    {
        var requested = options.RenderingMode is { Count: > 0 } modes
            ? string.Join(',', modes)
            : "<default>";
        return $"requested={requested} partialPresentation={options.UsePartialPresentation} xshm={options.UseXShmFramebuffer} retainedFb={options.UseRetainedFramebuffer}";
    }

    /// <summary>Starts the asynchronous Linux compositor GPU interop probe without blocking startup.</summary>
    public static void StartRuntimeGraphicsProbe()
    {
        if (!OperatingSystem.IsLinux()) return;
        _ = LogRuntimeGraphicsAsync();
    }

    /// <summary>Queries the default compositor for GPU interop availability and records it in <see cref="StartupTrace"/>.</summary>
    public static async Task LogRuntimeGraphicsAsync()
    {
        if (!OperatingSystem.IsLinux()) return;

        try
        {
            var compositor = Compositor.TryGetDefaultCompositor();
            if (compositor is null)
            {
                StartupTrace.Log("linux:graphics", "compositor=<none>");
                return;
            }

            var interop = await compositor.TryGetCompositionGpuInterop().ConfigureAwait(false);
            if (interop is null)
            {
                StartupTrace.Log("linux:graphics", "gpuInterop=unavailable");
                return;
            }

            var handles = interop.SupportedImageHandleTypes is { Count: > 0 } types
                ? string.Join(',', types)
                : "<none>";
            StartupTrace.Log("linux:graphics", $"gpuInterop=available lost={interop.IsLost} handles={handles}");
        }
        catch (Exception ex)
        {
            StartupTrace.LogException("linux:graphics:error", ex);
        }
    }

    private static List<X11RenderingMode> ParseRenderingModes(string value)
    {
        var modes = new List<X11RenderingMode>();
        var tokens = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            X11RenderingMode? parsed = token.ToLowerInvariant() switch
            {
                "egl" => X11RenderingMode.Egl,
                "glx" => X11RenderingMode.Glx,
                "vulkan" => X11RenderingMode.Vulkan,
                "software" or "cpu" => X11RenderingMode.Software,
                _ => null,
            };

            if (parsed is { } mode && !modes.Contains(mode))
            {
                modes.Add(mode);
            }
        }

        // Always keep Software as a final fallback so a bad override or unavailable GPU driver never crashes startup.
        if (modes.Count > 0 && !modes.Contains(X11RenderingMode.Software))
        {
            modes.Add(X11RenderingMode.Software);
        }

        return modes;
    }

    private static bool ParseBoolOrDefault(string? value, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(value)) return defaultValue;
        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => defaultValue,
        };
    }

    private static bool IsTruthy(string? value) => ParseBoolOrDefault(value, defaultValue: false);
}
