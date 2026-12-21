using System.Security.Cryptography;
using System.Text;
using Octopus.Mobile.Remote;

namespace Octopus.Mobile.Ohos;

/// <summary>
/// HarmonyOS secret sealing seam. Defaults to sandbox-private AES-256-GCM (<see cref="FileBackedAesGcmSecretCipher"/>);
/// swap in a HUKS (<c>@kit.UniversalKeystoreKit</c> / <c>libhuks_ndk.z.so</c>) implementation without touching callers.
/// </summary>
public interface IOhosSecretCipher
{
    byte[] Encrypt(string secretName, ReadOnlySpan<byte> plaintext);

    byte[]? Decrypt(string secretName, ReadOnlySpan<byte> sealedData);
}

/// <summary>
/// Sandbox-private AES-256-GCM cipher backed by a 0600 atomic master key.
/// Wire format: <c>[version:1][nonce:12][tag:16][ciphertext:N]</c> with <c>secretName</c> bound as AAD.
/// </summary>
internal sealed class FileBackedAesGcmSecretCipher(string secretsDirectory) : IOhosSecretCipher
{
    private const byte FormatVersion = 1;
    private const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int HeaderSizeBytes = 1 + NonceSizeBytes + TagSizeBytes;
    private const string MasterKeyFileName = ".master.key";

    private readonly string _masterKeyPath = Path.Combine(secretsDirectory, MasterKeyFileName);
    private readonly Lock _gate = new();
    private byte[]? _cachedKey;

    public byte[] Encrypt(string secretName, ReadOnlySpan<byte> plaintext)
    {
        var key = GetOrCreateMasterKey();
        var associatedData = Encoding.UTF8.GetBytes(secretName);
        var sealedData = new byte[HeaderSizeBytes + plaintext.Length];
        sealedData[0] = FormatVersion;

        var nonce = sealedData.AsSpan(1, NonceSizeBytes);
        var tag = sealedData.AsSpan(1 + NonceSizeBytes, TagSizeBytes);
        var ciphertext = sealedData.AsSpan(HeaderSizeBytes);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
        return sealedData;
    }

    public byte[]? Decrypt(string secretName, ReadOnlySpan<byte> sealedData)
    {
        if (sealedData.Length < HeaderSizeBytes || sealedData[0] != FormatVersion)
        {
            return null;
        }

        var key = TryLoadMasterKey();
        if (key is null)
        {
            return null;
        }

        var associatedData = Encoding.UTF8.GetBytes(secretName);
        var nonce = sealedData.Slice(1, NonceSizeBytes);
        var tag = sealedData.Slice(1 + NonceSizeBytes, TagSizeBytes);
        var ciphertext = sealedData.Slice(HeaderSizeBytes);
        var plaintext = new byte[ciphertext.Length];

        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return plaintext;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private byte[]? TryLoadMasterKey()
    {
        lock (_gate)
        {
            if (_cachedKey is not null)
            {
                return _cachedKey;
            }

            if (!File.Exists(_masterKeyPath))
            {
                return null;
            }

            try
            {
                var bytes = File.ReadAllBytes(_masterKeyPath);
                if (bytes.Length != KeySizeBytes)
                {
                    return null;
                }

                _cachedKey = bytes;
                return _cachedKey;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private byte[] GetOrCreateMasterKey()
    {
        lock (_gate)
        {
            if (_cachedKey is not null)
            {
                return _cachedKey;
            }

            if (File.Exists(_masterKeyPath))
            {
                var existing = File.ReadAllBytes(_masterKeyPath);
                if (existing.Length == KeySizeBytes)
                {
                    OhosMobileStore.TryRestrictFilePermissions(_masterKeyPath);
                    _cachedKey = existing;
                    return _cachedKey;
                }
            }

            var generated = RandomNumberGenerator.GetBytes(KeySizeBytes);
            OhosMobileStore.WriteFileAtomically(_masterKeyPath, generated);
            _cachedKey = generated;
            return _cachedKey;
        }
    }
}

/// <summary>
/// HarmonyOS persistent encrypted secret store writing sealed credentials into
/// <c>DataDirectory/secrets/</c> with 0600 permissions and atomic temp-file replacement.
/// </summary>
public sealed class OhosMobileStore : IMobileRemoteStore
{
    private const string SecretsFolderName = "secrets";
    private readonly string _secretsDirectory;
    private readonly IOhosSecretCipher _cipher;
    private readonly Lock _gate = new();

    public OhosMobileStore(string dataDirectory, IOhosSecretCipher? cipher = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        DataDirectory = dataDirectory;
        _secretsDirectory = Path.Combine(dataDirectory, SecretsFolderName);
        _cipher = cipher ?? new FileBackedAesGcmSecretCipher(_secretsDirectory);
        EnsureSecureDirectory(_secretsDirectory);
    }

    public string DataDirectory { get; }

    public Task<string?> GetSecretAsync(string name, CancellationToken cancellationToken = default)
    {
        var path = ResolveSecretPath(name);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                byte[] sealedBytes;
                try
                {
                    sealedBytes = File.ReadAllBytes(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return null;
                }

                var plaintext = _cipher.Decrypt(name, sealedBytes);
                return plaintext is null ? null : Encoding.UTF8.GetString(plaintext);
            }
        }, cancellationToken);
    }

    public Task SetSecretAsync(string name, string? value, CancellationToken cancellationToken = default)
    {
        var path = ResolveSecretPath(name);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (value is null)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }

                    return;
                }

                EnsureSecureDirectory(_secretsDirectory);
                var sealedBytes = _cipher.Encrypt(name, Encoding.UTF8.GetBytes(value));
                WriteFileAtomically(path, sealedBytes);
            }
        }, cancellationToken);
    }

    private string ResolveSecretPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name is "." or ".."
            || name.StartsWith('.')
            || name.IndexOfAny(['/', '\\', '\0']) >= 0)
        {
            throw new ArgumentException("Invalid secret name.", nameof(name));
        }

        return Path.Combine(_secretsDirectory, name + ".bin");
    }

    internal static void EnsureSecureDirectory(string directory)
    {
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    directory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }
        }
    }

    internal static void WriteFileAtomically(string path, ReadOnlySpan<byte> content)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            EnsureSecureDirectory(directory);
        }

        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(tempPath, options))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            TryRestrictFilePermissions(tempPath);
            File.Move(tempPath, path, overwrite: true);
            TryRestrictFilePermissions(path);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    internal static void TryRestrictFilePermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
    }
}
