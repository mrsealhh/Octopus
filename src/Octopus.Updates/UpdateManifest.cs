using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Core.Updates;

namespace Octopus.Updates;

/// <summary>
/// <c>update.json</c>, published with every release and signed (design/10-自动更新.md §5.1). The channel is not in it:
/// a version with <c>-preview.N</c> is a preview.
/// </summary>
public sealed class UpdateManifest
{
    private Dictionary<string, UpdateAsset> _assets = new(StringComparer.OrdinalIgnoreCase);

    public int Schema { get; set; } = 1;
    public string Version { get; set; } = "";
    public DateTimeOffset? PublishedAt { get; set; }
    /// <summary>The release page: its notes, and the downloads for an install that cannot update itself.</summary>
    public string? NotesUrl { get; set; }
    /// <summary>Keyed case-insensitively by target: <c>win-x64</c>, <c>osx-arm64</c>, <c>osx-x64</c>, <c>linux-x64</c>.</summary>
    public Dictionary<string, UpdateAsset> Assets
    {
        get => _assets;
        set => _assets = NormalizeAssets(value);
    }

    /// <summary>Looks up the asset for <paramref name="target"/> case-insensitively.</summary>
    public UpdateAsset? FindAsset(string target) =>
        string.IsNullOrWhiteSpace(target) ? null : _assets.GetValueOrDefault(target);

    private static Dictionary<string, UpdateAsset> NormalizeAssets(Dictionary<string, UpdateAsset>? source)
    {
        if (source is null) return new Dictionary<string, UpdateAsset>(StringComparer.OrdinalIgnoreCase);
        if (ReferenceEquals(source.Comparer, StringComparer.OrdinalIgnoreCase)) return source;
        var normalized = new Dictionary<string, UpdateAsset>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, asset) in source)
        {
            normalized[key] = asset;
        }
        return normalized;
    }
}

/// <summary>One downloadable package of a release.</summary>
public sealed class UpdateAsset
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
    /// <summary>Lowercase hex.</summary>
    public string Sha256 { get; set; } = "";
}

/// <summary>A newer release found for this install.</summary>
/// <param name="Asset">
/// The package for this platform. Feeds skip releases missing the requested target, so feed offers always include an
/// asset; null is only used for synthetic offers (such as a restored pending update or a release-page-only offer).
/// </param>
public sealed record UpdateOffer(AppVersion Version, UpdateManifest Manifest, UpdateAsset? Asset)
{
    /// <summary>
    /// The release notes as Markdown: the notes of this release and of every older release the person has not installed
    /// yet (a heading per version when there are several). Null when the releases carry none. They come from the release
    /// text on GitHub, not from the signed manifest: they are only ever shown, never acted on.
    /// </summary>
    public string? Notes { get; init; }

    public string? NotesUrl => Manifest.NotesUrl;
    public DateTimeOffset? PublishedAt => Manifest.PublishedAt;
}

/// <summary>A downloaded, verified and prepared update waiting for the app to quit (<c>updates/pending.json</c>).</summary>
public sealed class PendingUpdate
{
    public string Version { get; set; } = "";
    /// <summary>The downloaded package.</summary>
    public string Package { get; set; } = "";
    /// <summary>What the installer installs from (the package itself, or the app unpacked from it).</summary>
    public string Prepared { get; set; } = "";
    public string? NotesUrl { get; set; }
    /// <summary>The release notes (Markdown), kept so a restart in between still has them to show.</summary>
    public string? Notes { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    /// <summary>
    /// Downloaded because the person asked ("download and update"); false for a download auto mode started, which is
    /// then only installed while auto mode is on.
    /// </summary>
    public bool Approved { get; set; }
    /// <summary>True once the helper was started; the next start then reads its outcome.</summary>
    public bool Launched { get; set; }
    /// <summary>How many times the helper ran without the version changing.</summary>
    public int Failures { get; set; }
}

/// <summary><c>updates/state.json</c>: runtime update timing state. Not in settings.json, which holds choices only.</summary>
public sealed class UpdateCheckState
{
    public DateTimeOffset? LastCheckedAt { get; set; }
    /// <summary>UTC baseline for periodic deferral (advanced after updates install, automatic checks succeed, or deferral is enabled).</summary>
    public DateTimeOffset? CooldownBaselineAt { get; set; }
    /// <summary>UTC deadline set when the user explicitly defers/snoozes an offered or ready update.</summary>
    public DateTimeOffset? DeferredUntil { get; set; }
}

/// <summary>The part of GitHub's "list releases" answer the feed reads.</summary>
public sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("assets")] public List<GitHubReleaseAsset> Assets { get; set; } = [];
}

public sealed class GitHubReleaseAsset
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
}

/// <summary>Response of <c>GET /v1/updates/check</c> from Octopus Server.</summary>
public sealed class ServerUpdateCheckResponse
{
    public bool UpdateAvailable { get; set; }
    public string? LatestVersion { get; set; }
    public string? Tag { get; set; }
    public string? Version { get; set; }
    public string? Channel { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? NotesUrl { get; set; }
    /// <summary>Base64-encoded exact raw bytes of <c>update.json</c>, verified with <see cref="ManifestVerifier"/>.</summary>
    public string? Manifest { get; set; }
    /// <summary>Base64 DER ECDSA signature from <c>update.json.sig</c>.</summary>
    public string? Signature { get; set; }
    public List<ServerUpdateChangelogEntry>? Changelog { get; set; }
}

public sealed class ServerUpdateChangelogEntry
{
    public string Version { get; set; } = "";
    public DateTimeOffset? PublishedAt { get; set; }
    public string? Notes { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip)]
[JsonSerializable(typeof(UpdateManifest))]
[JsonSerializable(typeof(PendingUpdate))]
[JsonSerializable(typeof(UpdateCheckState))]
[JsonSerializable(typeof(List<GitHubRelease>))]
[JsonSerializable(typeof(ServerUpdateCheckResponse))]
internal sealed partial class UpdatesJsonContext : JsonSerializerContext;
