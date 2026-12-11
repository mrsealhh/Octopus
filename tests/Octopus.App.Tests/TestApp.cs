using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Signals;
using Octopus.App.Appearance;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;
using TKCode.Arc;
using TKCode.Arc.Localization;
using Xunit;

// Keep one dispatcher for the assembly. Recreating it between cases lets a background completion claim the UI dispatcher.
// FreshApp resets the services, theme and windows for each sequential case.
[assembly: AvaloniaTestApplication(typeof(Octopus.App.Tests.TestApp))]
[assembly: AvaloniaTestFramework]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]
[assembly: CollectionBehavior(DisableTestParallelization = true)]
[assembly: Octopus.App.Tests.FreshApp]

namespace Octopus.App.Tests;

/// <summary>The headless test host: the real app with in-memory stores and a temporary data folder.</summary>
public static class TestApp
{
    private static ITabContentRegistry? s_activeTabs;
    private static readonly HashSet<Window> OpenWindows = [];
    private static IDisposable? s_trackOpened;
    private static IDisposable? s_trackClosed;

    /// <summary>A new container (empty in-memory stores, a new data folder) for the test that is about to run.</summary>
    public static void Fresh()
    {
        ReleaseActiveTabs();
        CloseWindows();
        AppHost.Reset();
        var theme = AppHost.Get<ThemeService>();
        ArcLanguage.Set(Octopus.App.Localization.AppLanguages.Initial);
        ArcTheme.Apply(theme.ApplyStartupTheme);
        // Publish the restored density and workbench resources together. Each individual write
        // would otherwise notify the shared application's resource subscribers between cases.
        var app = Application.Current!;
        var resources = app.Resources;
        resources.RemoveOwner(app);
        try
        {
            theme.Track();
        }
        finally
        {
            resources.AddOwner(app);
        }
    }

    /// <summary>Drops the container of the test that ran: active tabs release, watchers stop, the data folder goes.</summary>
    public static void Dispose()
    {
        ReleaseActiveTabs();
        CloseWindows();
        AppHost.Reset();
    }

    private static void CloseWindows()
    {
        foreach (var window in OpenWindows.ToArray().Reverse())
        {
            var mascots = window.GetVisualDescendants().OfType<ThemeMascotOverlay>().ToArray();
            // Detach before shutdown, which MainWindow may complete asynchronously or cancel.
            window.Content = null;
            window.Close();
            Assert.All(mascots, mascot => Assert.False(mascot.IsTimerRunning));
        }
        OpenWindows.Clear();
        Dispatcher.UIThread.RunJobs();
    }

    private static void ReleaseActiveTabs()
    {
        var tabs = Interlocked.Exchange(ref s_activeTabs, null);
        if (tabs is null)
        {
            return;
        }
        var release = tabs.ReleaseAllAsync();
        if (!release.IsCompleted)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!release.IsCompleted && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                if (!release.IsCompleted)
                {
                    Thread.Sleep(5);
                }
            }
        }
        Dispatcher.UIThread.RunJobs();
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        s_trackOpened ??= Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => OpenWindows.Add(window));
        s_trackClosed ??= Window.WindowClosedEvent.AddClassHandler<Window>((window, _) => OpenWindows.Remove(window));
        // Tests must never read or change the person's own projects and settings.
        AppHost.Reset();
        // Plugins and the signal hub start only in the tests about them.
        Octopus.App.Plugins.PluginStartup.AutoStart = false;
        AppHost.ConfigureOverrides = services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IProjectStore, RecordingProjectStore>());
            services.AddSingleton(p => (RecordingProjectStore)p.GetRequiredService<IProjectStore>());
            services.Replace(ServiceDescriptor.Singleton<ISettingsStore, InMemorySettingsStore>());
            services.Replace(ServiceDescriptor.Singleton<IAccountStore, InMemoryAccountStore>());
            services.Replace(ServiceDescriptor.Singleton<IBotStore, InMemoryBotStore>());
            services.Replace(ServiceDescriptor.Singleton<IProjectScheduleStore, InMemoryProjectScheduleStore>());
            services.Replace(ServiceDescriptor.Singleton<IAppPaths>(_ => new TempAppPaths()));
            // Tests never touch the real keychain.
            services.Replace(ServiceDescriptor.Singleton<ISecretStore, MemorySecretStore>());
            // Global-credential agents can also have token files under home; keep those inside the temporary home too.
            services.Replace(ServiceDescriptor.Singleton<IAgentAccountService>(p => new AgentAccountService(
                p.GetRequiredService<IAccountStore>(),
                p.GetRequiredService<IAppPaths>(),
                p.GetRequiredService<ISecretStore>(),
                p.GetRequiredService<IShellCommandBuilder>(),
                p.GetService<ISignalHub>(),
                ((TempAppPaths)p.GetRequiredService<IAppPaths>()).Home)));
            // Plugins' agent data scopes (~/.claude, ~/.codex…) resolve under the temporary folder, never the real home.
            services.Replace(ServiceDescriptor.Singleton(p => new Octopus.Plugins.Security.UserHome(((TempAppPaths)p.GetRequiredService<IAppPaths>()).Home)));
            // Managed git worktrees (~/.octopus/workspaces) and Bot homes (~/.octopus/bots) resolve under the temporary folder in tests, never the real home.
            services.Replace(ServiceDescriptor.Singleton(p => new Octopus.App.Services.Workspaces.WorkspaceRootOptions(((TempAppPaths)p.GetRequiredService<IAppPaths>()).Home)));
            services.Replace(ServiceDescriptor.Singleton(p => new Octopus.App.Bots.BotRootOptions(((TempAppPaths)p.GetRequiredService<IAppPaths>()).Home)));
            // Scheduled automatic workspace cleanup stays off by default in tests unless explicitly started.
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.Services.Workspaces.WorkspaceCleanupOptions { AutoStart = false }));
            // Star prompt and CoWork prompt background timers stay off by default in tests unless explicitly configured.
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.StarPrompt.StarPromptOptions { AutoStart = false }));
            services.Replace(ServiceDescriptor.Singleton(new Octopus.App.CoWorkPrompt.CoWorkPromptOptions { AutoStart = false }));
            // No real process, no scan of the machine, no system dialogs.
            services.Replace(ServiceDescriptor.Singleton<ITerminalConnectionFactory, FakeTerminalConnectionFactory>());
            services.AddSingleton(p => (FakeTerminalConnectionFactory)p.GetRequiredService<ITerminalConnectionFactory>());
            services.Replace(ServiceDescriptor.Singleton<IAcpSessionFactory, FakeAcpSessionFactory>());
            services.AddSingleton(p => (FakeAcpSessionFactory)p.GetRequiredService<IAcpSessionFactory>());
            // ACP resolution stays offline and deterministic: never probe login shells, host npm/npx/uvx, or the public registry.
            services.Replace(ServiceDescriptor.Singleton(p => new AcpRegistryClient(
                p.GetRequiredService<IAppPaths>(),
                new HttpClient(new OfflineHttpMessageHandler()))));
            services.Replace(ServiceDescriptor.Singleton(p => new AcpAdapterInstaller(
                p.GetRequiredService<IAppPaths>(),
                p.GetRequiredService<AcpRegistryClient>(),
                new HttpClient(new OfflineHttpMessageHandler()))));
            services.Replace(ServiceDescriptor.Singleton(p => new AcpLaunchResolver(
                new TestAcpExecutableLocator(
                    p.GetRequiredService<IAppPaths>(),
                    p.GetRequiredService<IAgentCatalog>(),
                    p.GetRequiredService<AcpAdapterInstaller>()),
                new TestAcpLoginEnvironment(p.GetRequiredService<IAppPaths>().CacheDirectory),
                systemProxy: null,
                adapterInstaller: p.GetRequiredService<AcpAdapterInstaller>(),
                shellCommandBuilder: p.GetService<IShellCommandBuilder>(),
                dialects: p.GetRequiredService<AcpDialectRegistry>())));
            services.Replace(ServiceDescriptor.Singleton<ITabContentRegistry>(p =>
            {
                var registry = ActivatorUtilities.CreateInstance<TabContentRegistry>(p);
                s_activeTabs = registry;
                return registry;
            }));
            services.Replace(ServiceDescriptor.Singleton<IAgentScanner>(new FakeAgentScanner("claude", "opencode", "codex")));
            services.Replace(ServiceDescriptor.Singleton<IAgentInstaller, FakeAgentInstaller>());
            services.AddSingleton(p => (FakeAgentInstaller)p.GetRequiredService<IAgentInstaller>());
            services.Replace(ServiceDescriptor.Singleton<IModelDiscovery, FakeModelDiscovery>());
            services.AddSingleton(p => (FakeModelDiscovery)p.GetRequiredService<IModelDiscovery>());
            services.Replace(ServiceDescriptor.Singleton<Octopus.Agents.Sessions.IAgentSessionService, FakeAgentSessionService>());
            services.AddSingleton(p => (FakeAgentSessionService)p.GetRequiredService<Octopus.Agents.Sessions.IAgentSessionService>());
            services.Replace(ServiceDescriptor.Singleton<Octopus.App.Files.Lsp.ILanguageServerManager, FakeLanguageServerManager>());
            services.AddSingleton(p => (FakeLanguageServerManager)p.GetRequiredService<Octopus.App.Files.Lsp.ILanguageServerManager>());
            services.Replace(ServiceDescriptor.Singleton<IDialogService, FakeDialogService>());
            services.AddSingleton(p => (FakeDialogService)p.GetRequiredService<IDialogService>());
            services.Replace(ServiceDescriptor.Singleton<IAppIcon, NoAppIcon>()); // never touch the real Dock
            services.Replace(ServiceDescriptor.Singleton<IWindowGlass, NoWindowGlass>()); // never touch native windows in headless tests
            services.Replace(ServiceDescriptor.Singleton<IAutoStartService, FakeAutoStartService>()); // never touch real OS login items
            services.AddSingleton(p => (FakeAutoStartService)p.GetRequiredService<IAutoStartService>());
            services.Replace(ServiceDescriptor.Singleton<IPickerService, FakePickerService>());
            // Model prices never come from the network in tests: an empty catalog, so the built-in table answers.
            services.Replace(ServiceDescriptor.Singleton(p => new Octopus.Plugins.Usage.ModelPriceCatalog(
                p.GetRequiredService<Octopus.Plugins.PluginPaths>(), _ => Task.FromResult<Stream>(new MemoryStream("{}"u8.ToArray())))));
            // The updater stays off in every configuration (CI tests a Release build): no request ever leaves a test.
            services.Replace(ServiceDescriptor.Singleton(new Octopus.Updates.UpdateOptions { CurrentVersion = null, IsDevelopment = true }));
            services.AddSingleton(p => (FakePickerService)p.GetRequiredService<IPickerService>());
        };
        return AppBuilder.Configure<App>()
                         .UseArcApp()
                         // Skia draws for real, so the screenshot tests can capture frames; nothing opens on screen.
                         .UseSkia()
                         .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    private sealed class TempAppPaths : IAppPaths, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("octopus-tests-").FullName;
        public string DataDirectory => Path.Combine(_root, "data");
        public string CacheDirectory => Path.Combine(_root, "cache");
        /// <summary>A stand-in for the user's home, beside (not inside) the protected data directory.</summary>
        public string Home => Path.Combine(_root, "home");

        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch (IOException) { }
        }
    }

    private sealed class OfflineHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException($"External network access is disabled in Octopus.App.Tests ({request.RequestUri}).");
    }

    private sealed class TestAcpLoginEnvironment(string cacheDirectory) : ILoginEnvironment
    {
        private readonly IReadOnlyDictionary<string, string> _environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
        {
            ["PATH"] = Path.Combine(cacheDirectory, "test-acp-adapters"),
        };

        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_environment);
    }

    private sealed class TestAcpExecutableLocator : IExecutableLocator
    {
        private readonly string _adapterDir;
        private readonly AcpAdapterInstaller _installer;
        private readonly Dictionary<string, (string AgentId, AgentAcpAdapterSpec Adapter)> _catalogAdapters;

        public TestAcpExecutableLocator(IAppPaths paths, IAgentCatalog catalog, AcpAdapterInstaller installer)
        {
            _adapterDir = Path.Combine(paths.CacheDirectory, "test-acp-adapters");
            _installer = installer;
            _catalogAdapters = new Dictionary<string, (string, AgentAcpAdapterSpec)>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var definition in catalog.Definitions)
            {
                if (definition.Acp is not { Adapter: { } adapter }
                    || !string.Equals(definition.Acp.Mode, "adapter", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                foreach (var executable in adapter.Executables)
                {
                    if (!string.IsNullOrWhiteSpace(executable))
                    {
                        _catalogAdapters.TryAdd(executable, (definition.Id, adapter));
                    }
                }
            }
        }

        public IReadOnlyList<string> FindAll(string name, string? pathOverride = null)
        {
            if (string.IsNullOrWhiteSpace(name) || !_catalogAdapters.TryGetValue(name, out var entry))
            {
                return [];
            }
            if (_installer.FindCachedExecutable(entry.AgentId, entry.Adapter) is not null)
            {
                return [];
            }
            var fileName = OperatingSystem.IsWindows() && !name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? $"{name}.cmd"
                : name;
            return [Path.Combine(_adapterDir, fileName)];
        }
    }
}
