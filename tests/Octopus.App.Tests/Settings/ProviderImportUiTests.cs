using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Dialects;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Launcher;
using Octopus.App.Services;
using Octopus.App.Settings.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class ProviderImportUiTests
{
    [AvaloniaFact]
    public async Task Editing_a_provider_preserves_or_updates_its_explicit_model_vendor()
    {
        var service = new ModelProviderService(new InMemoryProviderStore(), new MemorySecretStore());
        var provider = await service.SaveAsync(new ModelProviderRecord
        {
            Name = "Local provider",
            BaseUrl = "https://provider.example.com",
            ModelVendor = "anthropic",
        });
        var editor = new ProviderEditorViewModel(provider, false, false, service, AppHost.Get<IAgentCatalog>(), () => { });
        Assert.Equal("anthropic", editor.ModelVendor);
        editor.Name = "Renamed provider";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("anthropic", Assert.Single(service.ListProviders()).ModelVendor);

        editor.ModelVendor = " OpenAI ";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("openai", Assert.Single(service.ListProviders()).ModelVendor);

        editor.ModelVendor = "";
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(Assert.Single(service.ListProviders()).ModelVendor);
    }

    [AvaloniaFact]
    public async Task Import_dialog_never_probes_network_on_open_and_commits_selected_endpoints()
    {
        var probeCount = 0;
        var countingHttp = new HttpClient(new CountingHandler(() => Interlocked.Increment(ref probeCount)));
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var service = new ModelProviderService(store, secrets, countingHttp);
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = new SettingsTestSupport.FakeScanner("claude", "codex");

        var uri = new Uri("octopus://provider/import?v=1&baseUrl=https://relay.example.com&apiKey=sk-ui-secret-42&name=NewAPI&source=new-api");
        Assert.True(ProviderImportLink.TryParse(uri, out var payload, out var error), error);

        var vm = new ProviderImportDialogViewModel(payload!, service, catalog, scanner);
        var view = new ProviderImportDialogView(vm);
        var window = new Window { Width = 640, Height = 640, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();

            // Security invariant: zero outbound HTTP requests before explicit user action.
            Assert.Equal(0, Volatile.Read(ref probeCount));
            Assert.Equal("relay.example.com", vm.TargetHostSummary);
            Assert.Equal("HTTPS ✓", vm.SecurityBadgeText);
            Assert.Equal(2, vm.SelectedCount);
            Assert.True(vm.CanImport);

            // Commit without fetching remote models -> saves 2 providers & stores keys in secret store.
            vm.FetchRemoteModels = false;
            var ok = await vm.ImportAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(ok);
            Assert.True(vm.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref probeCount));

            var saved = service.ListProviders();
            Assert.Equal(2, saved.Count);
            Assert.Contains(saved, p => p.Protocol == ProviderProtocol.Anthropic && p.BaseUrl == "https://relay.example.com");
            Assert.Contains(saved, p => p.Protocol == ProviderProtocol.OpenAIResponses && p.BaseUrl == "https://relay.example.com/v1");
            foreach (var p in saved)
            {
                Assert.Equal("sk-ui-secret-42", await service.ReadSecretAsync(p.Id));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Draft_bridge_prefills_providers_editor_both_before_and_after_view_model_creation()
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var service = new ModelProviderService(store, secrets);
        var bridge = new ProviderImportDraftBridge();

        var draft = new ProviderEditorDraftRequest(
            new ModelProviderRecord
            {
                Name = "Bridge Relay",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "https://bridge.example.com",
            },
            InitialApiKey: "sk-bridge-key",
            IsNew: true);

        // Case 1: published before Settings page opens.
        bridge.Publish(draft);
        using var vm = new ProvidersSettingsViewModel(
            service,
            AppHost.Get<IAgentCatalog>(),
            new SettingsTestSupport.FakeScanner("claude"),
            draftBridge: bridge);
        Dispatcher.UIThread.RunJobs();

        Assert.True(vm.IsEditing);
        Assert.Equal("Bridge Relay", vm.Editor!.Name);
        Assert.Equal("sk-bridge-key", vm.Editor.ApiKeyInput);

        // Case 2: published while Settings page is already open.
        vm.Editor.CancelCommand.Execute(null);
        Assert.False(vm.IsEditing);

        bridge.Publish(new ProviderEditorDraftRequest(
            new ModelProviderRecord
            {
                Name = "Second Relay",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://second.example.com/v1",
            },
            InitialApiKey: "sk-second",
            IsNew: true));
        Dispatcher.UIThread.RunJobs();

        Assert.True(vm.IsEditing);
        Assert.Equal("Second Relay", vm.Editor!.Name);
        Assert.Equal("sk-second", vm.Editor.ApiKeyInput);
    }

    [Fact]
    public async Task ProtocolActivation_forwards_large_12kib_provider_import_uri()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = "oct-big-" + Guid.NewGuid().ToString("N")[..8];
        var received = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = ProtocolActivation.StartServer(uri => received.TrySetResult(uri), pipe);

        var bigData = new string('A', 12_000);
        var uri = new Uri($"octopus://provider/import?v=1&data={bigData}");
        Assert.True(ProtocolActivation.TryForwardToRunningInstance(uri, pipe, timeoutMs: 1000));

        var delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(uri.AbsoluteUri, delivered.AbsoluteUri);
    }

    [AvaloniaFact]
    public async Task Provider_editor_infers_backfills_and_auto_fills_model_efforts_while_preserving_custom_ones()
    {
        const string remoteJson = """
            {
              "data": [
                { "id": "claude-opus-4-6", "context_window": 200000 },
                { "id": "claude-haiku-4-5" },
                { "id": "deepseek-chat" },
                { "id": "gpt-5.4" }
              ]
            }
            """;
        var http = new HttpClient(new StaticJsonHandler(remoteJson));
        var service = new ModelProviderService(new InMemoryProviderStore(), new MemorySecretStore(), http);
        var provider = await service.SaveAsync(new ModelProviderRecord
        {
            Name = "Custom Relay",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://relay.example.com",
            Models =
            [
                // Legacy model imported before effort inference existed (SupportedEfforts == null)
                new ManagedModelSpec { Id = "claude-opus-4-6", Enabled = true, SupportedEfforts = null },
                // User-customized model that must not be overwritten during /models fetch
                new ManagedModelSpec { Id = "claude-haiku-4-5", Enabled = true, SupportedEfforts = ["low"], ContextWindow = 100000 },
            ],
        });

        var editor = new ProviderEditorViewModel(provider, false, false, service, AppHost.Get<IAgentCatalog>(), () => { });

        // Legacy unset model clearly reports Auto mode before fetch/apply.
        var opusRow = editor.Models.Single(m => m.Id == "claude-opus-4-6");
        Assert.True(opusRow.IsAutoEfforts);

        // Fetch /models adds new models with inferred efforts AND backfills the legacy unset row without overwriting custom rows.
        await editor.FetchModelsCommand.ExecuteAsync(null);
        Assert.False(opusRow.IsAutoEfforts);
        Assert.Equal(["low", "medium", "high", "xhigh", "max"], opusRow.ToSpec().SupportedEfforts);
        Assert.Equal(200000, opusRow.ToSpec().ContextWindow);

        var haikuRow = editor.Models.Single(m => m.Id == "claude-haiku-4-5");
        Assert.Equal(["low"], haikuRow.ToSpec().SupportedEfforts);
        Assert.Equal(100000, haikuRow.ToSpec().ContextWindow);

        var dsRow = editor.Models.Single(m => m.Id == "deepseek-chat");
        Assert.Equal(["low", "medium"], dsRow.ToSpec().SupportedEfforts);

        var gptRow = editor.Models.Single(m => m.Id == "gpt-5.4");
        Assert.Equal(["low", "medium", "high", "xhigh"], gptRow.ToSpec().SupportedEfforts);

        // Manually adding a model infers its model-appropriate efforts instead of hardcoding 3 levels.
        editor.NewModelId = "claude-sonnet-4-6";
        editor.AddModelCommand.Execute(null);
        var sonnetRow = editor.Models.Single(m => m.Id == "claude-sonnet-4-6");
        Assert.Equal(["low", "medium", "high", "xhigh"], sonnetRow.ToSpec().SupportedEfforts);

        // One-click AutoFillEfforts refreshes every row to its recommended set.
        editor.AutoFillEffortsCommand.Execute(null);
        Assert.Equal(["low", "medium", "high"], haikuRow.ToSpec().SupportedEfforts);
    }

    [AvaloniaFact]
    public void Launcher_and_composer_narrow_efforts_for_legacy_custom_provider_models()
    {
        var catalog = AppHost.Get<IAgentCatalog>();
        var compiler = AppHost.Get<IAgentCommandCompiler>();
        var discovery = AppHost.Get<IModelDiscovery>();
        var claude = catalog.Find("claude")!;

        var customAnthropic = new ModelProviderRecord
        {
            Id = "custom-anth",
            Name = "Custom Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.example.com",
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-4-6", Enabled = true, SupportedEfforts = null },
                new ManagedModelSpec { Id = "claude-haiku-4-5", Enabled = true, SupportedEfforts = null },
                new ManagedModelSpec { Id = "deepseek-chat", Enabled = true, SupportedEfforts = null },
            ],
        };

        using var launch = new AgentLaunchViewModel(
            claude,
            new AgentProfile(),
            PermissionModes.Default,
            compiler,
            discovery,
            executable: null,
            launch: _ => { },
            compatibleProviders: [customAnthropic],
            preferredBackendRef: AgentBackendRefs.Provider(customAnthropic.Id));

        launch.SelectedModelId = "deepseek-chat";
        Assert.Equal(["", "low", "medium"], launch.Efforts.Select(e => e.Id).ToList());

        launch.SelectedModelId = "claude-haiku-4-5";
        Assert.Equal(["", "low", "medium", "high"], launch.Efforts.Select(e => e.Id).ToList());

        launch.SelectedModelId = "claude-opus-4-6";
        Assert.Equal(["", "low", "medium", "high", "xhigh", "max"], launch.Efforts.Select(e => e.Id).ToList());

        // Pre-connect composer also respects managed provider efforts when switching models.
        var composer = new AgentComposerCapabilities(
            claude,
            AppHost.Get<AcpDialectRegistry>().Resolve(claude.Acp?.Dialect),
            PermissionModes.Default,
            initialModelId: "deepseek-chat",
            initialEffortId: "max",
            initialFast: false);
        composer.ApplyManagedProviderEfforts(customAnthropic);
        Assert.Equal(["low", "medium"], composer.EffortChoices.Select(e => e.Id).ToList());
    }

    private sealed class StaticJsonHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class CountingHandler(Action onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class InMemoryProviderStore : IProviderStore
    {
        public ProvidersDocument Current { get; private set; } = new();
        public Exception? LastError => null;
        public event EventHandler? Changed;
        public void Load() { }
        public void Update(Action<ProvidersDocument> mutate)
        {
            mutate(Current);
            Current = JsonProviderStore.Normalize(Current);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);
        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string account, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.TryGetValue($"{service}:{account}", out var v) ? v : null);
        public Task SetAsync(string service, string account, string secret, CancellationToken cancellationToken = default)
        {
            _map[$"{service}:{account}"] = secret;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken = default)
        {
            _map.Remove($"{service}:{account}");
            return Task.CompletedTask;
        }
    }
}
