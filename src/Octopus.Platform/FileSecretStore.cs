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

    public bool IsAvailable => true;

    private string FilePath => Path.Combine(paths.DataDirectory, "secrets.json");

    private static string Key(string service, string name) => service + "/" + name;

    public async Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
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
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            all[Key(service, name)] = value;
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
            var all = await ReadAsync(cancellationToken).ConfigureAwait(false);
            if (all.Remove(Key(service, name))) await WriteAsync(all, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<Dictionary<string, string>> ReadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(FilePath)) return new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var json = await File.ReadAllTextAsync(FilePath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json, SecretJson.Default.DictionaryStringString) ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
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
    }
}

[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class SecretJson : JsonSerializerContext;
