using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>
/// Stores non-secret model provider metadata and pinned launch presets in <c>&lt;DataDirectory&gt;/providers.json</c>.
/// Write failures are recorded in <see cref="LastError"/>, never thrown. When constructed with a non-zero write delay,
/// rapid mutations are coalesced onto a background thread and flushed on <see cref="Flush"/> or <see cref="Dispose"/>.
/// </summary>
public sealed class JsonProviderStore : IProviderStore, IDisposable
{
    /// <summary>Default debounce window for desktop app background writes.</summary>
    public static readonly TimeSpan DefaultWriteDelay = TimeSpan.FromMilliseconds(300);

    private readonly string _path;
    private readonly TimeSpan _writeDelay;
    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private ProvidersDocument _current = new();
    private Timer? _timer;
    private byte[]? _lastWrittenUtf8;
    private bool _dirty;
    private bool _disposed;
    private volatile bool _loaded;

    public JsonProviderStore(IAppPaths paths)
        : this(paths, TimeSpan.Zero)
    {
    }

    public JsonProviderStore(IAppPaths paths, TimeSpan writeDelay)
    {
        _path = Path.Combine(paths.DataDirectory, "providers.json");
        _writeDelay = writeDelay > TimeSpan.Zero ? writeDelay : TimeSpan.Zero;
    }

    public ProvidersDocument Current
    {
        get
        {
            EnsureLoaded();
            return _current;
        }
    }

    public Exception? LastError { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        Flush();
        ProvidersDocument loaded;
        lock (_writeGate)
        {
            loaded = Read();
            _lastWrittenUtf8 = null;
        }
        lock (_gate)
        {
            _current = loaded;
            _loaded = true;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<ProvidersDocument> mutate)
    {
        EnsureLoaded();
        var writeNow = false;
        lock (_gate)
        {
            mutate(_current);
            _current = Normalize(_current);
            _dirty = true;
            if (_writeDelay == TimeSpan.Zero || _disposed)
            {
                writeNow = true;
            }
            else
            {
                _timer ??= new Timer(_ => WritePending());
                _timer.Change(_writeDelay, Timeout.InfiniteTimeSpan);
            }
        }
        if (writeNow)
        {
            WritePending();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Flush()
    {
        lock (_gate)
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        WritePending();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
        WritePending();
    }

    private void WritePending()
    {
        lock (_writeGate)
        {
            byte[] utf8;
            lock (_gate)
            {
                if (!_dirty)
                {
                    return;
                }
                _dirty = false;
                utf8 = JsonSerializer.SerializeToUtf8Bytes(_current, OctopusJsonContext.FileTypeInfo<ProvidersDocument>());
            }

            if (_lastWrittenUtf8 is not null && utf8.AsSpan().SequenceEqual(_lastWrittenUtf8))
            {
                LastError = null;
                return;
            }

            try
            {
                AtomicFile.WriteAllBytes(_path, utf8);
                _lastWrittenUtf8 = utf8;
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
            }
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_writeGate)
        {
            if (_loaded) return;
            var loaded = Read();
            lock (_gate)
            {
                if (_loaded) return;
                _current = loaded;
                _loaded = true;
            }
        }
    }

    private ProvidersDocument Read()
    {
        if (!File.Exists(_path) || !AtomicFile.TryReadAllText(_path, out var text)) return new ProvidersDocument();
        try
        {
            return Normalize(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<ProvidersDocument>()));
        }
        catch (JsonException)
        {
            AtomicFile.Quarantine(_path);
            return new ProvidersDocument();
        }
    }

    public static ProvidersDocument Normalize(ProvidersDocument? document)
    {
        document ??= new ProvidersDocument();
        document.Providers ??= [];
        HashSet<string> seenProviders = [with(StringComparer.Ordinal)];
        document.Providers.RemoveAll(p =>
            p is null
            || string.IsNullOrWhiteSpace(p.Id)
            || !seenProviders.Add(p.Id.Trim()));

        foreach (var provider in document.Providers)
        {
            provider.Id = provider.Id.Trim();
            provider.Name = string.IsNullOrWhiteSpace(provider.Name) ? provider.Id : provider.Name.Trim();
            provider.ModelVendor = string.IsNullOrWhiteSpace(provider.ModelVendor) ? null : provider.ModelVendor.Trim().ToLowerInvariant();
            provider.BaseUrl = (provider.BaseUrl ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrWhiteSpace(provider.AuthEnvPreference)) provider.AuthEnvPreference = null;
            else provider.AuthEnvPreference = provider.AuthEnvPreference.Trim();
            if (string.IsNullOrWhiteSpace(provider.ExternalId)) provider.ExternalId = null;
            else provider.ExternalId = provider.ExternalId.Trim();
            if (string.IsNullOrWhiteSpace(provider.Source)) provider.Source = null;
            else provider.Source = provider.Source.Trim();

            provider.Headers ??= [];
            foreach (var key in provider.Headers.Keys.Where(k => string.IsNullOrWhiteSpace(k)).ToList())
            {
                provider.Headers.Remove(key);
            }

            provider.Models ??= [];
            HashSet<string> seenModels = [with(StringComparer.Ordinal)];
            provider.Models.RemoveAll(m =>
                m is null
                || string.IsNullOrWhiteSpace(m.Id)
                || !seenModels.Add(m.Id.Trim()));

            foreach (var model in provider.Models)
            {
                model.Id = model.Id.Trim();
                model.DisplayName = string.IsNullOrWhiteSpace(model.DisplayName) ? null : model.DisplayName.Trim();
                if (model.SupportedEfforts is { Count: > 0 })
                {
                    model.SupportedEfforts = model.SupportedEfforts
                        .Where(e => !string.IsNullOrWhiteSpace(e))
                        .Select(e => e.Trim().ToLowerInvariant())
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    if (model.SupportedEfforts.Count == 0) model.SupportedEfforts = null;
                }
                else
                {
                    model.SupportedEfforts = null;
                }
            }
        }

        document.PinnedPresets ??= [];
        HashSet<string> seenPresets = [with(StringComparer.Ordinal)];
        document.PinnedPresets.RemoveAll(p =>
            p is null
            || string.IsNullOrWhiteSpace(p.Id)
            || string.IsNullOrWhiteSpace(p.AgentId)
            || string.IsNullOrWhiteSpace(p.BackendRef)
            || !seenPresets.Add(p.Id.Trim()));

        foreach (var preset in document.PinnedPresets)
        {
            preset.Id = preset.Id.Trim();
            preset.AgentId = preset.AgentId.Trim();
            preset.BackendRef = preset.BackendRef.Trim();
            preset.ModelId = string.IsNullOrWhiteSpace(preset.ModelId) ? null : preset.ModelId.Trim();
            preset.Effort = string.IsNullOrWhiteSpace(preset.Effort) ? null : preset.Effort.Trim();
            preset.CustomLabel = string.IsNullOrWhiteSpace(preset.CustomLabel) ? null : preset.CustomLabel.Trim();
        }

        return document;
    }
}
