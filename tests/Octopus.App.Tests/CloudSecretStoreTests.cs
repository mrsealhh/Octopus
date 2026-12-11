using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents.Providers;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Host;
using Octopus.Platform;
using Octopus.Runtime.Headless;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CloudSecretStoreTests
{
    [Fact]
    public void Cloud_host_overrides_register_available_cloud_secret_store()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-cloud-di-").FullName;
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton<IAppPaths>(new FixedAppPaths(tempDir));
            services.AddSingleton<ISecretStore, NoSecretStore>();

            Octopus.Host.Program.ConfigureCloudOverrides(services, new CloudHostOptions { DataDirectory = tempDir });

            using var provider = services.BuildServiceProvider();
            var secrets = provider.GetRequiredService<ISecretStore>();
            Assert.IsType<CloudSecretStore>(secrets);
            Assert.True(secrets.IsAvailable);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Cloud_secret_store_preserves_legacy_remote_files_across_upgrade_and_rollback()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-cloud-remote-").FullName;
        try
        {
            var paths = new FixedAppPaths(tempDir);

            // Simulate a pre-upgrade cloud host (NoSecretStore) that created files under <DataDirectory>/remote/.
            string expectedDeviceId;
            using (var legacyIdentity = await new RemoteIdentityProvider(paths, new NoSecretStore()).GetAsync())
            {
                expectedDeviceId = legacyIdentity.Id;
            }
            var legacyIdentityProvider = new RemoteIdentityProvider(paths, new NoSecretStore());
            await legacyIdentityProvider.SaveSecretAsync("access-password", "CLOUD-PASS-1234");
            var relaySessionFile = Path.Combine(paths.DataDirectory, "remote", "relay.session");
            await File.WriteAllTextAsync(relaySessionFile, "{\"refreshToken\":\"rt-v1\"}", ct);

            // Upgrade to CloudSecretStore: existing identity, relay session, and access password must all be preserved.
            var cloudSecrets = new CloudSecretStore(paths);
            Assert.True(cloudSecrets.IsAvailable);

            var upgradedIdentityProvider = new RemoteIdentityProvider(paths, cloudSecrets);
            using var upgradedIdentity = await upgradedIdentityProvider.GetAsync();
            Assert.Equal(expectedDeviceId, upgradedIdentity.Id);
            Assert.Equal("CLOUD-PASS-1234", await upgradedIdentityProvider.LoadSecretAsync("access-password"));
            Assert.Equal("{\"refreshToken\":\"rt-v1\"}", await cloudSecrets.GetAsync("Octopus/remote", "relay-session", ct));

            // Rotating relay session or password updates the remote/ files in place (safe for rollback) without creating secrets.json.
            await cloudSecrets.SetAsync("Octopus/remote", "relay-session", "{\"refreshToken\":\"rt-v2\"}", ct);
            await upgradedIdentityProvider.SaveSecretAsync("access-password", "CLOUD-PASS-5678");

            Assert.Equal("{\"refreshToken\":\"rt-v2\"}", await File.ReadAllTextAsync(relaySessionFile, ct));
            Assert.Equal("CLOUD-PASS-5678", (await File.ReadAllTextAsync(Path.Combine(paths.DataDirectory, "remote", "access-password"), ct)).Trim());
            Assert.False(File.Exists(Path.Combine(paths.DataDirectory, "secrets.json")));

            // Deleting relay session removes the remote file cleanly.
            await cloudSecrets.DeleteAsync("Octopus/remote", "relay-session", ct);
            Assert.False(File.Exists(relaySessionFile));
            Assert.Null(await cloudSecrets.GetAsync("Octopus/remote", "relay-session", ct));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Cloud_secret_store_persists_provider_api_keys_for_remote_push()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-cloud-providers-").FullName;
        try
        {
            var paths = new FixedAppPaths(tempDir);
            var cloudSecrets = new CloudSecretStore(paths);
            var providerStore = new JsonProviderStore(paths);
            providerStore.Load();
            var service = new ModelProviderService(providerStore, cloudSecrets);

            var saved = await service.SaveAsync(new ModelProviderRecord
            {
                Id = "custom-openai",
                Name = "Custom OpenAI",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://api.example.com/v1",
                Enabled = true,
            }, newApiKey: "sk-cloud-secret-42", cancellationToken: ct);

            Assert.Equal("custom-openai", saved.Id);
            Assert.True(await service.HasSecretAsync("custom-openai", ct));
            Assert.Equal("sk-cloud-secret-42", await service.ReadSecretAsync("custom-openai", ct));

            var secretsFile = Path.Combine(paths.DataDirectory, "secrets.json");
            Assert.True(File.Exists(secretsFile));
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(secretsFile);
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            }

            // Re-open with a fresh store/service to verify persistence across host restarts.
            var reloadedStore = new JsonProviderStore(paths);
            reloadedStore.Load();
            var reloadedService = new ModelProviderService(reloadedStore, new CloudSecretStore(paths));
            Assert.Equal("sk-cloud-secret-42", await reloadedService.ReadSecretAsync("custom-openai", ct));

            // Removing the provider deletes its secret as well.
            await reloadedService.RemoveAsync("custom-openai", ct);
            Assert.False(await reloadedService.HasSecretAsync("custom-openai", ct));
            Assert.Null(await reloadedService.ReadSecretAsync("custom-openai", ct));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Model_provider_service_read_secret_returns_null_when_secret_store_unavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-no-secret-").FullName;
        try
        {
            var paths = new FixedAppPaths(tempDir);
            var store = new JsonProviderStore(paths);
            store.Load();
            var service = new ModelProviderService(store, new NoSecretStore());

            Assert.Null(await service.ReadSecretAsync("any-provider", ct));
            Assert.False(await service.HasSecretAsync("any-provider", ct));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Cloud_secret_store_caches_reads_and_invalidates_on_write_and_delete()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Directory.CreateTempSubdirectory("octopus-cloud-cache-").FullName;
        try
        {
            var paths = new FixedAppPaths(tempDir);
            var store = new CloudSecretStore(paths);

            await store.SetAsync("plugin:qqbot", "appSecret", "secret-v1", ct);
            Assert.Equal("secret-v1", await store.GetAsync("plugin:qqbot", "appSecret", ct));

            // Remove underlying secrets.json; cached read still succeeds without hitting disk.
            File.Delete(Path.Combine(paths.DataDirectory, "secrets.json"));
            Assert.Equal("secret-v1", await store.GetAsync("plugin:qqbot", "appSecret", ct));

            // Updating invalidates & refreshes cache and persists again.
            await store.SetAsync("plugin:qqbot", "appSecret", "secret-v2", ct);
            Assert.Equal("secret-v2", await store.GetAsync("plugin:qqbot", "appSecret", ct));

            // Deleting clears cache immediately.
            await store.DeleteAsync("plugin:qqbot", "appSecret", ct);
            Assert.Null(await store.GetAsync("plugin:qqbot", "appSecret", ct));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Cloud_host_runtime_loads_builtin_plugins_and_channels_with_jaunt()
    {
        var tempDir = Directory.CreateTempSubdirectory("octopus-cloud-jaunt-").FullName;
        try
        {
            var builtinRoot = Path.Combine(AppContext.BaseDirectory, "BuiltinPlugins");
            Assert.True(Directory.Exists(builtinRoot), $"Expected BuiltinPlugins at {builtinRoot}");

            var services = new ServiceCollection();
            if (OperatingSystem.IsMacOS()) Octopus.Platform.MacOS.MacOSPlatformServiceCollectionExtensions.AddMacOSPlatform(services);
            else if (OperatingSystem.IsWindows()) Octopus.Platform.Windows.WindowsPlatformServiceCollectionExtensions.AddWindowsPlatform(services);
            else Octopus.Platform.Linux.LinuxPlatformServiceCollectionExtensions.AddLinuxPlatform(services);

            services.AddOctopusHeadlessRuntime(new Octopus.Runtime.Headless.HeadlessRuntimeOptions
            {
                BuiltinPluginRoots = [builtinRoot],
            });
            services.Replace(ServiceDescriptor.Singleton<Octopus.Plugins.Runtime.IPluginRuntimeFactory, Octopus.Plugins.Jaunt.JauntPluginRuntimeFactory>());
            Octopus.Host.Program.ConfigureCloudOverrides(services, new CloudHostOptions { DataDirectory = tempDir });

            await using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<ISettingsStore>().Load();
            provider.GetRequiredService<IPluginStateStore>().Load();

            var catalog = provider.GetRequiredService<Octopus.Plugins.Catalog.IPluginCatalog>();
            catalog.Refresh();
            var packages = catalog.Packages;
            Assert.Contains(packages, p => p.Manifest?.Id == "octopus.channel-qqbot");
            Assert.Contains(packages, p => p.Manifest?.Id == "octopus.channel-feishu");
            Assert.Contains(packages, p => p.Manifest?.Id == "octopus.agent-usage");

            var channels = provider.GetRequiredService<Octopus.App.Bots.Channels.BotChannelRuntime>();
            var channelProviders = channels.DiscoverProviders();
            Assert.NotEmpty(channelProviders);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
