using System.Collections.Concurrent;
using System.Text;
using Octopus.Core;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;

namespace Octopus.Mobile.Remote;

/// <summary>
/// Persistent storage seam for the AwAUI mobile remote client: a data directory for paired hosts and
/// server settings, plus an async secret store for the device key and relay refresh token.
/// Platform heads supply OS keystore/keychain/HUKS implementations; <see cref="FileMobileRemoteStore"/>
/// and <see cref="InMemoryMobileRemoteStore"/> serve desktop preview and deterministic tests.
/// </summary>
public interface IMobileRemoteStore
{
    string DataDirectory { get; }
    Task<string?> GetSecretAsync(string name, CancellationToken cancellationToken = default);
    /// <summary>Persists the secret value; passing null deletes the secret.</summary>
    Task SetSecretAsync(string name, string? value, CancellationToken cancellationToken = default);
}

/// <summary>File-backed store keeping secrets as user-only files under <c>{DataDirectory}/secrets/</c>.</summary>
public sealed class FileMobileRemoteStore(string directory) : IMobileRemoteStore
{
    public string DataDirectory { get; } = directory ?? throw new ArgumentNullException(nameof(directory));

    private string PathOf(string name) => Path.Combine(DataDirectory, "secrets", name);

    public async Task<string?> GetSecretAsync(string name, CancellationToken cancellationToken = default)
    {
        var path = PathOf(name);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false) : null;
    }

    public async Task SetSecretAsync(string name, string? value, CancellationToken cancellationToken = default)
    {
        var path = PathOf(name);
        if (value is null)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            return;
        }

        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(value), cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>In-memory secret store paired with a caller-supplied directory (for headless tests and ephemeral previews).</summary>
public sealed class InMemoryMobileRemoteStore(string dataDirectory) : IMobileRemoteStore
{
    private readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public string DataDirectory { get; } = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));

    public Task<string?> GetSecretAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult(_secrets.TryGetValue(name, out var value) ? value : null);

    public Task SetSecretAsync(string name, string? value, CancellationToken cancellationToken = default)
    {
        if (value is null)
        {
            _secrets.TryRemove(name, out _);
        }
        else
        {
            _secrets[name] = value;
        }

        return Task.CompletedTask;
    }
}

/// <summary>Adapts <see cref="IMobileRemoteStore"/> to <see cref="IKeyVault"/> and <see cref="IRelaySessionStore"/>.</summary>
internal sealed class MobileRemoteVault(IMobileRemoteStore store) : IKeyVault, IRelaySessionStore
{
    private const string SessionSecretName = "relay-session";

    public bool IsAvailable => true;
    public Task<string?> GetAsync(string name) => store.GetSecretAsync(name);
    public Task SetAsync(string name, string value) => store.SetSecretAsync(name, value);
    public Task<string?> LoadAsync() => store.GetSecretAsync(SessionSecretName);
    public Task SaveAsync(string? value) => store.SetSecretAsync(SessionSecretName, value);
}

/// <summary>Compile-time build constants for the AwAUI mobile remote stack.</summary>
public static class MobileRemoteBuild
{
    public static string? ServiceUrl => ServiceEndpoints.OfficialServiceUrl;
}

/// <summary>
/// Lightweight file-backed settings for the mobile remote client: custom relay server (<c>server.txt</c>)
/// and local-only mode flag (<c>mode.txt</c>).
/// </summary>
public sealed class MobileRemoteSettings
{
    private const string LocalToken = "local";
    private readonly string _serverFile;
    private readonly string _modeFile;
    private string _custom;
    private bool _localOnly;

    public MobileRemoteSettings(string directory, string? official)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _serverFile = Path.Combine(directory, "server.txt");
        _modeFile = Path.Combine(directory, "mode.txt");
        Official = RelayAccountClient.ParseUrl(official) is null ? null : official?.Trim();
        var kept = Read(_serverFile);
        _custom = IsOfficial(kept) ? string.Empty : kept;
        _localOnly = string.Equals(Read(_modeFile), LocalToken, StringComparison.Ordinal);
    }

    public string? Official { get; }

    public string Custom => _custom;

    public string Server => _custom.Length > 0 ? _custom : Official ?? string.Empty;

    public bool LocalOnly
    {
        get => _localOnly;
        set
        {
            if (_localOnly == value) return;
            _localOnly = value;
            Write(_modeFile, value ? LocalToken : string.Empty);
            LocalOnlyChanged?.Invoke();
        }
    }

    public event Action? LocalOnlyChanged;

    public void Use(string server)
    {
        var typed = (server ?? string.Empty).Trim();
        _custom = IsOfficial(typed) ? string.Empty : typed;
        Write(_serverFile, _custom);
    }

    private bool IsOfficial(string server) =>
        Official is not null
        && RelayAccountClient.ParseUrl(server) is { } url
        && url == RelayAccountClient.ParseUrl(Official);

    private static string Read(string file)
    {
        try
        {
            return File.Exists(file) ? File.ReadAllText(file).Trim() : string.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static void Write(string file, string text)
    {
        string? temp = null;
        try
        {
            var directory = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                temp = Path.Combine(directory, $".{Path.GetFileName(file)}.{Guid.NewGuid():N}.tmp");
                File.WriteAllText(temp, text);
                File.Move(temp, file, overwrite: true);
                temp = null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            if (temp is not null)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }
}
