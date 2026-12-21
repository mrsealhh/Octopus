using System.Text.Json.Serialization;

namespace Octopus.Agents.Accounts;

/// <summary>
/// Versioned envelope for one machine-wide agent credential snapshot inside <c>ISecretStore</c>. Older snapshots
/// stored only the raw third-party keyring value in the same slot; the format marker lets the service tell them apart.
/// </summary>
internal sealed class GlobalCredentialSnapshot
{
    public const string FormatValue = "octopus-global-credential-v1";

    public string? Format { get; set; }

    public string? KeyringCredential { get; set; }

    /// <summary>Absolute credential-file path to its full text content. Missing entries mean the file did not exist.</summary>
    public Dictionary<string, string> CredentialFiles { get; set; } = new(StringComparer.Ordinal);
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GlobalCredentialSnapshot))]
internal sealed partial class GlobalCredentialSnapshotJsonContext : JsonSerializerContext;
