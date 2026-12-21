using AwA.Arc;
using Octopus.Core.Settings;
using StreamMark.AwAUI;
using StreamMark.AwAUI.Extensions;
using StreamMark.AwAUI.Plugins;
using StreamMark.AwAUI.Rendering;
using StreamMark.Core.Pacing;
using StreamMark.Mermaid;
using StreamMark.RaTeX;

namespace Octopus.App.AgentGui;

/// <summary>
/// Shared factory for StreamMark <see cref="MarkdownServices"/> used across Octopus AgentGui timelines,
/// assembling Monarch syntax highlighting, Mermaid diagrams, and RaTeX math rendering.
/// </summary>
public static class AwMarkdownServicesFactory
{
    [ThreadStatic]
    private static MarkdownServices? s_sharedServices;

    /// <summary>
    /// Thread-affine shared <see cref="MarkdownServices"/> instance with Highlight + Mermaid + RaTeX plugins.
    /// Scoped per UI thread so StreamMark's internal <c>State&lt;T&gt;</c> observers never cross UI threads
    /// (AwAUI design/38) while keeping a single shared instance on the main desktop UI thread.
    /// </summary>
    public static MarkdownServices Shared => s_sharedServices ??= Create();

    /// <summary>Creates a fresh <see cref="MarkdownServices"/> configured with Octopus's standard plugin suite.</summary>
    public static MarkdownServices Create() => new()
    {
        Plugins = new IMarkdownPlugin[]
        {
            new MarkdownHighlightPlugin(),
            new MermaidPlugin(),
            new RaTeXPlugin(),
        },
        ContextMenu = true,
    };

    /// <summary>Creates a streaming <see cref="MarkdownStream"/> with smooth pacing and optional tail fade-in.</summary>
    public static MarkdownStream CreateStream(
        MarkdownServices? services = null,
        bool smooth = true,
        TimeSpan? fadeDuration = null)
    {
        var effectiveServices = services ?? Shared;
        return effectiveServices.CreateStream(smooth: smooth, fadeDuration: fadeDuration);
    }

    /// <summary>
    /// Maps Octopus's persisted <see cref="StreamRevealEffectValues"/> and <see cref="StreamRevealUnitValues"/>
    /// to StreamMark's <see cref="StreamRevealOptions"/> (defaults to smooth tail fade-in).
    /// </summary>
    public static StreamRevealOptions CreateStreamRevealOptions(
        string? effect = null,
        string? unit = null,
        TimeSpan? duration = null)
    {
        var normalizedEffect = StreamRevealEffectValues.Normalize(effect);
        var normalizedUnit = StreamRevealUnitValues.Normalize(unit);

        var kind = normalizedEffect switch
        {
            StreamRevealEffectValues.None => StreamRevealKind.None,
            StreamRevealEffectValues.SoftEdge => StreamRevealKind.SoftEdge,
            StreamRevealEffectValues.Decode => StreamRevealKind.Decode,
            StreamRevealEffectValues.PixelTrail => StreamRevealKind.PixelTrail,
            StreamRevealEffectValues.BlurIn => StreamRevealKind.BlurIn,
            StreamRevealEffectValues.Rise => StreamRevealKind.Rise,
            _ => StreamRevealKind.Fade,
        };

        var revealUnit = normalizedUnit switch
        {
            StreamRevealUnitValues.Word => StreamRevealUnit.Word,
            StreamRevealUnitValues.Phrase => StreamRevealUnit.Phrase,
            _ => StreamRevealUnit.Letter,
        };

        return new StreamRevealOptions
        {
            Kind = kind,
            Unit = revealUnit,
            Duration = duration ?? TimeSpan.FromMilliseconds(180),
        };
    }
}
