using System.Text.Json;
using System.Text.Json.Serialization;
using Octopus.Platform.Unix;

namespace Octopus.Platform;

/// <summary>
/// Secrets in one file inside the data folder (<c>secrets.json</c>, owner-only on Unix): for an isolated instance
/// (<c>OCTOPUS_DATA_DIR</c>) that must not touch the OS keystore of the person's own install but still has to keep
/// provider API keys and the like. The key is not encrypted; the folder it sits in is the boundary.
/// </summary>
public sealed class FileSecretStore(IAppPaths paths) : ISecretStore
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, string>? _cache;
    private bool _cacheFileExists;
    private long _cacheFileLength;
    private long _cacheLastWriteUtcTicks;

    public bool IsAvailable => true;

    private string FilePath => Path.Combine(paths.DataDirectory, "secrets.json");

    private static string Key(string service, string name) => service + "/" + name;

    public async Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadCachedAsync(cancellationToken).ConfigureAwait(false);
            return all.TryGetValue(Key(service, name), out var value) ? value : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadCachedAsync(cancellationToken).ConfigureAwait(false);
            var all = new Dictionary<string, string>(current, StringComparer.Ordinal)
            {
                [Key(service, name)] = value,
            };
            await WriteAsync(all, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = await ReadCachedAsync(cancellationToken).ConfigureAwait(false);
            var key = Key(service, name);
            if (!current.ContainsKey(key)) return;
            var all = new Dictionary<string, string>(current, StringComparer.Ordinal);
            all.Remove(key);
            await WriteAsync(all, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> ReadCachedAsync(CancellationToken cancellationToken)
    {
        var info = new FileInfo(FilePath);
        if (!info.Exists)
        {
            if (_cache is not null && !_cacheFileExists)
            {
                return _cache;
            }
            _cache = new Dictionary<string, string>(StringComparer.Ordinal);
            _cacheFileExists = false;
            _cacheFileLength = 0;
            _cacheLastWriteUtcTicks = 0;
            return _cache;
        }

        var length = info.Length;
        var lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
        if (_cache is not null
            && _cacheFileExists
            && _cacheFileLength == length
            && _cacheLastWriteUtcTicks == lastWriteUtcTicks)
        {
            return _cache;
        }

        Dictionary<string, string> loaded;
        try
        {
            var json = await File.ReadAllTextAsync(FilePath, cancellationToken).ConfigureAwait(false);
            loaded = JsonSerializer.Deserialize(json, SecretJson.Default.DictionaryStringString)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            loaded = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        _cache = loaded;
        _cacheFileExists = true;
        _cacheFileLength = length;
        _cacheLastWriteUtcTicks = lastWriteUtcTicks;
        return loaded;
    }

    private async Task WriteAsync(Dictionary<string, string> all, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = FilePath + ".tmp";
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(all, SecretJson.Default.DictionaryStringString), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await using (var stream = new FileStream(temp, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                await JsonSerializer.SerializeAsync(stream, all, SecretJson.Default.DictionaryStringString, cancellationToken).ConfigureAwait(false);
            }
            UnixFile.StripGroupAndOtherPermissions(temp);
        }
        File.Move(temp, FilePath, overwrite: true);

        var info = new FileInfo(FilePath);
        _cache = all;
        _cacheFileExists = info.Exists;
        _cacheFileLength = info.Exists ? info.Length : 0;
        _cacheLastWriteUtcTicks = info.Exists ? info.LastWriteTimeUtc.Ticks : 0;
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class SecretJson : JsonSerializerContext;
