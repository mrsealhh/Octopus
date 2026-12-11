using Octopus.Platform.MacOS;

namespace Octopus.Platform.Tests;

/// <summary>
/// The real keystore: writes one item, reads it back, replaces it and deletes it. It touches the user's login keychain,
/// so it runs only when <c>OCTOPUS_KEYCHAIN_TESTS=1</c>.
/// </summary>
public class SecretStoreTests
{
    [Fact]
    public async Task The_macOS_keychain_keeps_replaces_and_forgets_a_secret()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("OCTOPUS_KEYCHAIN_TESTS") != "1") return;
        var ct = TestContext.Current.CancellationToken;
        var store = new MacSecretStore();
        var service = "Octopus/test." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Assert.Null(await store.GetAsync(service, "token", ct));
            await store.SetAsync(service, "token", "första ✓", ct);
            Assert.Equal("första ✓", await store.GetAsync(service, "token", ct));
            await store.SetAsync(service, "token", "second", ct);
            Assert.Equal("second", await store.GetAsync(service, "token", ct));
        }
        finally
        {
            await store.DeleteAsync(service, "token", ct);
        }
        Assert.Null(await store.GetAsync(service, "token", ct));
        await store.DeleteAsync(service, "token", ct);
    }

    [Fact]
    public async Task The_memory_store_behaves_like_a_keystore()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new MemorySecretStore();
        Assert.Null(await store.GetAsync("s", "n", ct));
        await store.SetAsync("s", "n", "v", ct);
        Assert.Equal("v", await store.GetAsync("s", "n", ct));
        Assert.Null(await store.GetAsync("other", "n", ct));
        await store.DeleteAsync("s", "n", ct);
        Assert.Null(await store.GetAsync("s", "n", ct));
    }
}

public class FileSecretStoreTests
{
    [Fact]
    public async Task The_file_store_keeps_replaces_and_forgets_a_secret_across_instances()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "octopus-secrets-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var paths = new FixedAppPaths(root);
            var store = new FileSecretStore(paths);
            Assert.True(store.IsAvailable);
            Assert.Null(await store.GetAsync("s", "n", ct));
            await store.SetAsync("s", "n", "första ✓", ct);
            await store.SetAsync("s", "other", "x", ct);
            await store.SetAsync("s", "n", "second", ct);
            Assert.Equal("second", await new FileSecretStore(paths).GetAsync("s", "n", ct));
            await store.DeleteAsync("s", "n", ct);
            Assert.Null(await store.GetAsync("s", "n", ct));
            Assert.Equal("x", await store.GetAsync("s", "other", ct));
            await store.DeleteAsync("s", "n", ct);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task The_file_store_creates_missing_data_directory_on_write()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "octopus-secrets-new-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new FileSecretStore(new UncreatedAppPaths(root));
            await store.SetAsync("Octopus/providers", "p1", "sk-new", ct);
            Assert.Equal("sk-new", await store.GetAsync("Octopus/providers", "p1", ct));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class UncreatedAppPaths(string root) : IAppPaths
    {
        public string DataDirectory => Path.Combine(root, "nested");
        public string CacheDirectory => Path.Combine(root, "cache");
    }
}

public class FallbackSecretStoreTests
{
    private sealed class ExternalAwareStore(string? initialExternal) : ISecretStore
    {
        private string? _external = initialExternal;

        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("normal");
        public Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> GetExternalAsync(ExternalKeyringSlot slot, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(_external);
        public Task SetExternalAsync(ExternalKeyringSlot slot, string value, CancellationToken cancellationToken = default)
        {
            _external = value;
            return Task.CompletedTask;
        }

        public Task DeleteExternalAsync(ExternalKeyringSlot slot, CancellationToken cancellationToken = default)
        {
            _external = null;
            return Task.CompletedTask;
        }
    }

    private sealed class BrokenStore : ISecretStore
    {
        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default) => throw new IOException("boom");
        public Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default) =>
            throw new IOException("boom");
        public Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default) => throw new IOException("boom");
    }

    [Fact]
    public async Task A_missing_or_failing_keystore_falls_back_to_the_second_store()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var primary in new ISecretStore[] { new NoSecretStore(), new BrokenStore() })
        {
            var fallback = new MemorySecretStore();
            var store = new FallbackSecretStore(primary, fallback);
            Assert.True(store.IsAvailable);
            Assert.Null(await store.GetAsync("s", "n", ct));
            await store.SetAsync("s", "n", "v", ct);
            Assert.Equal("v", await store.GetAsync("s", "n", ct));
            Assert.Equal("v", await fallback.GetAsync("s", "n", ct));
            await store.DeleteAsync("s", "n", ct);
            Assert.Null(await store.GetAsync("s", "n", ct));
        }
    }

    [Fact]
    public async Task External_keyring_slots_keep_the_primary_store_platform_naming()
    {
        var ct = TestContext.Current.CancellationToken;
        var slot = new ExternalKeyringSlot("gemini", "antigravity", "gemini:antigravity", "username");
        var fallback = new MemorySecretStore();
        var store = new FallbackSecretStore(new ExternalAwareStore("external"), fallback);

        Assert.Equal("external", await store.GetExternalAsync(slot, ct));

        await store.SetExternalAsync(slot, "fallback-value", ct);
        Assert.Equal("fallback-value", await store.GetExternalAsync(slot, ct));
        Assert.Null(await fallback.GetAsync(slot.Service, slot.Account, ct));
    }

    [Fact]
    public async Task External_keyring_slots_never_use_the_fallback_file_a_cli_cannot_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var slot = new ExternalKeyringSlot("gemini", "antigravity", "gemini:antigravity", "username");
        var fallback = new MemorySecretStore();
        var missing = new FallbackSecretStore(new NoSecretStore(), fallback);

        Assert.Null(await missing.GetExternalAsync(slot, ct));
        await Assert.ThrowsAsync<NotSupportedException>(() => missing.SetExternalAsync(slot, "value", ct));
        await missing.DeleteExternalAsync(slot, ct);
        Assert.Null(await fallback.GetAsync(slot.Service, slot.Account, ct));

        var broken = new FallbackSecretStore(new BrokenStore(), fallback);
        await Assert.ThrowsAsync<IOException>(() => broken.GetExternalAsync(slot, ct));
        await Assert.ThrowsAsync<IOException>(() => broken.SetExternalAsync(slot, "value", ct));
        await Assert.ThrowsAsync<IOException>(() => broken.DeleteExternalAsync(slot, ct));
        Assert.Null(await fallback.GetAsync(slot.Service, slot.Account, ct));
    }

    [Fact]
    public async Task A_working_keystore_is_preferred_and_clears_the_stale_fallback_copy()
    {
        var ct = TestContext.Current.CancellationToken;
        var primary = new MemorySecretStore();
        var fallback = new MemorySecretStore();
        await fallback.SetAsync("s", "n", "old", ct);
        var store = new FallbackSecretStore(primary, fallback);
        Assert.Equal("old", await store.GetAsync("s", "n", ct));
        await store.SetAsync("s", "n", "new", ct);
        Assert.Equal("new", await primary.GetAsync("s", "n", ct));
        Assert.Null(await fallback.GetAsync("s", "n", ct));
        Assert.Equal("new", await store.GetAsync("s", "n", ct));
    }
}
