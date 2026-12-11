using System.Collections.Concurrent;
using System.Text;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Host;

/// <summary>
/// File-backed <see cref="ISecretStore"/> for headless cloud containers where no OS keyring (D-Bus/libsecret) exists,
/// with a lock-free read-through / write-through memory cache so repeated lookups (IM channels, bot connectors,
/// model providers, relay session checks) avoid redundant disk I/O and JSON parsing.
/// <list type="bullet">
/// <item>
/// Remote identity &amp; relay session secrets (<c>Octopus/remote</c>: <c>device-key</c>, <c>relay-session</c>,
/// <c>access-password</c>) continue to read and write their 0600 files under <c>&lt;DataDirectory&gt;/remote/</c> so
/// existing cloud hosts keep their identity, active relay session, and access password seamlessly across upgrades and
/// hot-update rollbacks.
/// </item>
/// <item>
/// All other secrets (model provider API keys, MCP credentials, run-configuration secrets, bot/plugin secrets, etc.)
/// are persisted in 0600 <c>&lt;DataDirectory&gt;/secrets.json</c> via <see cref="FileSecretStore"/>.
/// </item>
/// </list>
/// </summary>
internal sealed class CloudSecretStore(IAppPaths paths) : ISecretStore
{
    private const string RemoteService = "Octopus/remote";
    private const string DeviceKeyName = "device-key";
    private const string RelaySessionName = "relay-session";
    private const string AccessPasswordName = "access-password";

    private readonly FileSecretStore _fileStore = new(paths);
    private readonly SemaphoreSlim _remoteGate = new(1, 1);
    private readonly ConcurrentDictionary<(string Service, string Name), string?> _cache = new();

    public bool IsAvailable => true;

    public async Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default)
    {
        var key = (service, name);
        if (_cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        if (TryResolveRemoteFilePath(service, name) is { } filePath)
        {
            await _remoteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_cache.TryGetValue(key, out cached))
                {
                    return cached;
                }

                if (File.Exists(filePath))
                {
                    var text = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
                    var value = ShouldTrim(name) ? text.Trim() : text;
                    _cache[key] = value;
                    return value;
                }
            }
            finally
            {
                _remoteGate.Release();
            }
        }

        var loaded = await _fileStore.GetAsync(service, name, cancellationToken).ConfigureAwait(false);
        _cache[key] = loaded;
        return loaded;
    }

    public async Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default)
    {
        var key = (service, name);
        if (TryResolveRemoteFilePath(service, name) is { } filePath)
        {
            await _remoteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await WriteRemoteFileAtomicAsync(filePath, value, cancellationToken).ConfigureAwait(false);
                _cache[key] = ShouldTrim(name) ? value.Trim() : value;
            }
            finally
            {
                _remoteGate.Release();
            }

            await _fileStore.DeleteAsync(service, name, cancellationToken).ConfigureAwait(false);
            return;
        }

        await _fileStore.SetAsync(service, name, value, cancellationToken).ConfigureAwait(false);
        _cache[key] = value;
    }

    public async Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default)
    {
        var key = (service, name);
        if (TryResolveRemoteFilePath(service, name) is { } filePath)
        {
            await _remoteGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
                _cache[key] = null;
            }
            finally
            {
                _remoteGate.Release();
            }
        }

        await _fileStore.DeleteAsync(service, name, cancellationToken).ConfigureAwait(false);
        _cache[key] = null;
    }

    private string? TryResolveRemoteFilePath(string service, string name)
    {
        if (!string.Equals(service, RemoteService, StringComparison.Ordinal))
        {
            return null;
        }

        var fileName = name switch
        {
            DeviceKeyName => "device.key",
            RelaySessionName => "relay.session",
            AccessPasswordName => "access-password",
            _ => null,
        };

        return fileName is null ? null : Path.Combine(paths.DataDirectory, "remote", fileName);
    }

    private static bool ShouldTrim(string name) => name is DeviceKeyName or AccessPasswordName;

    private static async Task WriteRemoteFileAtomicAsync(string filePath, string value, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = filePath + ".tmp";
        var bytes = Encoding.UTF8.GetBytes(value);
        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken).ConfigureAwait(false);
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
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            UnixFile.StripGroupAndOtherPermissions(temp);
        }

        File.Move(temp, filePath, overwrite: true);
    }
}
