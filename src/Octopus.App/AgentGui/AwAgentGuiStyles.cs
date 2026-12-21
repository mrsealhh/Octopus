using AwAUI.UI;
using Octopus.App.Common;
using Octopus.Localization;

namespace Octopus.App.AgentGui;

/// <summary>
/// Registers Arc-aligned CSS styles for the AgentGui workbench matching the frozen Avalonia reference 1:1:
/// slim Tahoe capsule header, bare empty state, Scheme-C work-cluster timeline, right-aligned user bubbles,
/// dark code blocks, streaming status pill, ActivityTray, frameless composer card with unified split
/// Engine/Model capsule, circular high-contrast Send CTA, composer footer strip, and elevated EnginePickerView.
/// </summary>
[StylesheetAsset("AwAgentGuiStyles.css")]
public static partial class AwAgentGuiStyles
{
    public const string SourceName = "octopus:agentgui/styles.css";

    public const int MaxCachedAttachmentImages = 48;
    public const long MaxCachedAttachmentBytes = 48L * 1024 * 1024;
    private const long MaxSingleAttachmentBytes = 24L * 1024 * 1024;

    private static int s_registered;
    private static readonly AwBoundedImageCache AttachmentImageCache = new(
        "agentgui-attachment",
        MaxCachedAttachmentImages,
        MaxCachedAttachmentBytes,
        MaxSingleAttachmentBytes);

    internal static int CachedAttachmentImageCount => AttachmentImageCache.Count;

    internal static long CachedAttachmentImageBytes => AttachmentImageCache.TotalBytes;

    public static void ClearAttachmentImageCache() => AttachmentImageCache.Clear();

    /// <summary>
    /// Safely loads and caches a local image attachment from disk as an AwAUI <see cref="ImageSource"/>.
    /// Returns <see langword="null"/> when the path is empty, missing, empty-byte, or unreadable so restored
    /// timeline entries without a local file gracefully fall back to a compact plain chip.
    /// </summary>
    public static ImageSource? TryLoadAttachmentImage(string? path) =>
        AttachmentImageCache.TryLoad(path);

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref s_registered, 1) == 0)
        {
            AppStyleSheets.Register(Css, SourceName);
        }
    }
}
