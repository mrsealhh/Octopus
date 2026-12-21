using System.Text;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Octopus.Mobile.Remote;

namespace Octopus.Mobile.Android;

/// <summary>
/// Seals the phone's secrets (device identity, relay session tokens) inside the app's private folder using
/// AES-256-GCM backed by an Android Keystore hardware-protected key that never leaves the keystore.
/// </summary>
public sealed class KeystoreMobileStore : IMobileRemoteStore
{
    private const string Provider = "AndroidKeyStore";
    private const string Alias = "octopus.secrets";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int TagBits = 128;
    private readonly Lock _gate = new();

    public KeystoreMobileStore(string directory)
    {
        DataDirectory = directory;
        Directory.CreateDirectory(Path.Combine(directory, "secrets"));
    }

    public string DataDirectory { get; }

    private string PathOf(string name) => Path.Combine(DataDirectory, "secrets", name);

    public Task<string?> GetSecretAsync(string name, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathOf(name);
        if (!File.Exists(path)) return null;
        var sealedBytes = File.ReadAllBytes(path);
        // 1 byte: IV length, then IV, then ciphertext with GCM authentication tag.
        if (sealedBytes.Length < 2 || sealedBytes[0] == 0 || sealedBytes.Length <= 1 + sealedBytes[0]) return null;
        var iv = sealedBytes.AsSpan(1, sealedBytes[0]).ToArray();
        var cipherText = sealedBytes.AsSpan(1 + iv.Length).ToArray();
        try
        {
            lock (_gate)
            {
                var cipher = Cipher.GetInstance(Transformation)!;
                cipher.Init(CipherMode.DecryptMode, Key(), new GCMParameterSpec(TagBits, iv));
                return Encoding.UTF8.GetString(cipher.DoFinal(cipherText)!);
            }
        }
        catch (Exception ex) when (ex is GeneralSecurityException or Java.Lang.IllegalStateException)
        {
            return null;
        }
    }, cancellationToken);

    public Task SetSecretAsync(string name, string? value, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = PathOf(name);
        if (value is null)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }

        byte[] iv;
        byte[] cipherText;
        lock (_gate)
        {
            var cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.EncryptMode, Key());
            iv = cipher.GetIV()!;
            cipherText = cipher.DoFinal(Encoding.UTF8.GetBytes(value))!;
        }

        var sealedBytes = new byte[1 + iv.Length + cipherText.Length];
        sealedBytes[0] = (byte)iv.Length;
        iv.CopyTo(sealedBytes, 1);
        cipherText.CopyTo(sealedBytes, 1 + iv.Length);
        var temporary = path + ".tmp";
        File.WriteAllBytes(temporary, sealedBytes);
        File.Move(temporary, path, overwrite: true);
    }, cancellationToken);

    private static IKey Key()
    {
        var store = KeyStore.GetInstance(Provider)!;
        store.Load(null);
        if (store.GetKey(Alias, null) is { } existing) return existing;
        var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, Provider)!;
        generator.Init(new KeyGenParameterSpec.Builder(Alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .Build());
        return generator.GenerateKey()!;
    }
}
