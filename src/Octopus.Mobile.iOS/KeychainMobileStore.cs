using Octopus.Mobile.Remote;
using Security;

namespace Octopus.Mobile.iOS;

/// <summary>
/// Stores sensitive mobile credentials in the iOS Keychain (<c>AfterFirstUnlockThisDeviceOnly</c>),
/// keeping device keys non-migratable across device backups while ordinary data lives in <see cref="DataDirectory"/>.
/// </summary>
public sealed class KeychainMobileStore : IMobileRemoteStore
{
    private const string Service = "com.aidotnet.octopus.mobile";

    public KeychainMobileStore(string directory)
    {
        DataDirectory = directory;
        Directory.CreateDirectory(directory);
    }

    public string DataDirectory { get; }

    private static SecRecord Query(string name) => new(SecKind.GenericPassword) { Service = Service, Account = name };

    public Task<string?> GetSecretAsync(string name, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var found = SecKeyChain.QueryAsData(Query(name), wantPersistentReference: false, out var status);
        if (status == SecStatusCode.ItemNotFound || found is null) return Task.FromResult<string?>(null);
        if (status != SecStatusCode.Success) throw new IOException($"The keychain did not give the secret {name}: {status}.");
        return Task.FromResult<string?>(found.ToString(NSStringEncoding.UTF8));
    }

    public Task SetSecretAsync(string name, string? value, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (value is null)
        {
            var removed = SecKeyChain.Remove(Query(name));
            if (removed is not (SecStatusCode.Success or SecStatusCode.ItemNotFound))
            {
                throw new IOException($"The keychain did not remove the secret {name}: {removed}.");
            }

            return Task.CompletedTask;
        }

        // Update in place first so a transient Keychain failure never deletes an existing secret.
        var data = NSData.FromString(value, NSStringEncoding.UTF8);
        var updated = SecKeyChain.Update(Query(name), new SecRecord
        {
            ValueData = data,
            Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly,
        });
        if (updated == SecStatusCode.Success) return Task.CompletedTask;
        if (updated != SecStatusCode.ItemNotFound)
        {
            throw new IOException($"The keychain did not update the secret {name}: {updated}.");
        }

        var added = SecKeyChain.Add(new SecRecord(SecKind.GenericPassword)
        {
            Service = Service,
            Account = name,
            ValueData = data,
            Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly,
        });
        if (added == SecStatusCode.DuplicateItem)
        {
            var retried = SecKeyChain.Update(Query(name), new SecRecord
            {
                ValueData = data,
                Accessible = SecAccessible.AfterFirstUnlockThisDeviceOnly,
            });
            if (retried == SecStatusCode.Success) return Task.CompletedTask;
            throw new IOException($"The keychain did not update the secret {name}: {retried}.");
        }

        if (added != SecStatusCode.Success)
        {
            throw new IOException($"The keychain did not keep the secret {name}: {added}.");
        }

        return Task.CompletedTask;
    }
}
