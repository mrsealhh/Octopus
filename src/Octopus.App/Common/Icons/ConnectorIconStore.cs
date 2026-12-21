using System.Collections.Concurrent;
using System.Text.Json;

namespace Octopus.App.Common.Icons;

/// <summary>
/// Loads the built-in Bot connector product logos (<c>Assets/ConnectorIcons/connector-icons.json</c>) once and
/// parses each logo's <see cref="ModelIconGraphic"/> lazily on first use. NativeAOT-safe via source-generated JSON.
/// </summary>
public sealed class ConnectorIconStore
{
    private const string ResourceName = "Octopus.App.Assets.ConnectorIcons.connector-icons.json";

    public static ConnectorIconStore Instance { get; } = new();

    private readonly HashSet<string> _knownIconIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ModelIconStore.RawIcon> _rawIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ModelIconGraphic?> _graphics = new(StringComparer.OrdinalIgnoreCase);

    private ConnectorIconStore()
    {
        try
        {
            using var stream = typeof(ConnectorIconStore).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null)
            {
                return;
            }

            var bundle = JsonSerializer.Deserialize(stream, ModelIconStore.ModelIconJsonContext.Default.RawBundle);
            if (bundle?.Icons is null)
            {
                return;
            }

            foreach (var (k, v) in bundle.Icons)
            {
                _knownIconIds.Add(k);
                _rawIcons[k] = v;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            // Missing or broken resource falls back cleanly to the letter badge.
        }
    }

    public IReadOnlyCollection<string> AllIconIds => _knownIconIds;

    public bool Contains(string? appId) => !string.IsNullOrEmpty(appId) && _knownIconIds.Contains(appId);

    public ModelIconGraphic? Get(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId))
        {
            return null;
        }

        return _graphics.GetOrAdd(appId.Trim(), id =>
            _rawIcons.TryRemove(id, out var raw) ? ModelIconStore.ParseRawGraphic(raw) : null);
    }
}
