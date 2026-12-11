using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Settings;
using Octopus.Core.Usage;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class InlineAiClientTests
{
    private static InlineAiRequest SampleRequest(
        InlineAiMode mode = InlineAiMode.Edit,
        string? preferredProviderId = null,
        string? preferredModelId = null) =>
        new(
            Mode: mode,
            Prompt: "Increment value by 1",
            FilePath: "Program.cs",
            LanguageId: "csharp",
            Prefix: "class Program\n{\n",
            SelectedText: "    var x = 1;",
            Suffix: "\n}\n",
            StartLine: 3,
            EndLine: 3,
            ProjectPath: "/repo/demo",
            PreferredProviderId: preferredProviderId,
            PreferredModelId: preferredModelId);

    [Fact]
    public async Task OpenAiChat_streams_sse_applies_auth_headers_and_reports_token_usage()
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var providers = new ModelProviderService(store, secrets);
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "openai-test",
            Name = "OpenAI Test",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.example.test/v1",
            Headers = new Dictionary<string, string> { ["X-Custom-Header"] = "octo-inline" },
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "gpt-4o-mini", Enabled = true }],
        }, newApiKey: "sk-openai-secret");

        var budget = new RecordingBudgetGuard();
        Uri? capturedUri = null;
        string? capturedAuth = null;
        string? capturedCustom = null;
        string? capturedBody = null;

        var sse = string.Join("\n",
        [
            ": keep-alive",
            "data: {\"choices\":[{\"delta\":{\"content\":\"```csharp\\n\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"    var x = 2;\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"\\n```\"}}]}",
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":120,\"completion_tokens\":30,\"total_tokens\":150}}",
            "data: [DONE]",
            "",
        ]);

        using var http = new HttpClient(new StubHttpHandler((req, ct) =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedCustom = req.Headers.TryGetValues("X-Custom-Header", out var vals) ? string.Join(",", vals) : null;
            capturedBody = req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult();

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
            return Task.FromResult(resp);
        }));

        var client = new InlineAiClient(providers, budgetGuard: budget, httpClient: http);
        var resolved = await client.ResolveBackendAsync();
        Assert.NotNull(resolved);
        Assert.Equal("openai-test", resolved.ProviderId);
        Assert.Equal("gpt-4o-mini", resolved.ModelId);
        Assert.False(resolved.IsCoWork);

        var sb = new StringBuilder();
        await foreach (var chunk in client.StreamAsync(SampleRequest()))
        {
            sb.Append(chunk.TextDelta);
        }

        Assert.Equal("https://api.example.test/v1/chat/completions", capturedUri?.AbsoluteUri);
        Assert.Equal("Bearer sk-openai-secret", capturedAuth);
        Assert.Equal("octo-inline", capturedCustom);
        Assert.NotNull(capturedBody);
        using (var doc = JsonDocument.Parse(capturedBody))
        {
            Assert.Equal("gpt-4o-mini", doc.RootElement.GetProperty("model").GetString());
            Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        }

        Assert.Equal("    var x = 2;", InlineAiResponseParser.StripCodeFences(sb.ToString()));
        Assert.Equal(1, budget.CheckCalls);
        Assert.False(budget.LastIsBackground);
        Assert.Equal([150L], budget.ReportedTokens);
    }

    [Fact]
    public async Task Anthropic_streams_sse_applies_headers_and_reports_combined_token_usage()
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var providers = new ModelProviderService(store, secrets);
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "anthropic-test",
            Name = "Anthropic Test",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://anthropic.example.test",
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "claude-sonnet-4-6", Enabled = true }],
        }, newApiKey: "sk-ant-secret");

        var budget = new RecordingBudgetGuard();
        Uri? capturedUri = null;
        string? capturedVersion = null;
        string? capturedApiKey = null;

        var sse = string.Join("\n",
        [
            "event: message_start",
            "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"usage\":{\"input_tokens\":210,\"output_tokens\":0}}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"    var x = \"}}",
            "",
            "event: content_block_delta",
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"2;\"}}",
            "",
            "event: message_delta",
            "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":45}}",
            "",
            "event: message_stop",
            "data: {\"type\":\"message_stop\"}",
            "",
        ]);

        using var http = new HttpClient(new StubHttpHandler((req, _) =>
        {
            capturedUri = req.RequestUri;
            capturedVersion = req.Headers.TryGetValues("anthropic-version", out var v) ? v.FirstOrDefault() : null;
            capturedApiKey = req.Headers.TryGetValues("x-api-key", out var k) ? k.FirstOrDefault() : null;

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
        }));

        var client = new InlineAiClient(providers, budgetGuard: budget, httpClient: http);
        var sb = new StringBuilder();
        await foreach (var chunk in client.StreamAsync(SampleRequest()))
        {
            sb.Append(chunk.TextDelta);
        }

        Assert.Equal("https://anthropic.example.test/v1/messages", capturedUri?.AbsoluteUri);
        Assert.Equal("2023-06-01", capturedVersion);
        Assert.Equal("sk-ant-secret", capturedApiKey);
        Assert.Equal("    var x = 2;", sb.ToString());
        Assert.Equal([255L], budget.ReportedTokens);
    }

    [Fact]
    public async Task CoWorkGatewayProxy_fallback_streams_anthropic_sse_when_no_api_key_provider_exists()
    {
        var upstreamPort = FreePort();
        using var upstreamListener = new HttpListener();
        upstreamListener.Prefixes.Add($"http://127.0.0.1:{upstreamPort}/");
        upstreamListener.Start();

        string? upstreamAuth = null;
        string? upstreamPath = null;
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await upstreamListener.GetContextAsync(); }
                catch { break; }

                upstreamAuth = ctx.Request.Headers["Authorization"];
                upstreamPath = ctx.Request.RawUrl;

                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.SendChunked = true;
                var payload = Encoding.UTF8.GetBytes(
                    "event: message_start\n"
                    + "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":50}}}\n\n"
                    + "event: content_block_delta\n"
                    + "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"hello from cowork\"}}\n\n"
                    + "event: message_delta\n"
                    + "data: {\"type\":\"message_delta\",\"usage\":{\"output_tokens\":12}}\n\n"
                    + "event: message_stop\n"
                    + "data: {\"type\":\"message_stop\"}\n\n");
                await ctx.Response.OutputStream.WriteAsync(payload);
                await ctx.Response.OutputStream.FlushAsync();
                ctx.Response.Close();
            }
        });

        try
        {
            using var proxy = new CoWorkGatewayProxy(
                (_, _) => Task.FromResult<CoWorkGatewayUpstream?>(
                    new CoWorkGatewayUpstream(new Uri($"http://127.0.0.1:{upstreamPort}"), "jwt-cowork-inline", DateTimeOffset.UtcNow.AddHours(1))));
            proxy.EnsureStarted();

            var providers = new ModelProviderService(new InMemoryProviderStore(), new MemorySecretStore());
            var budget = new RecordingBudgetGuard();
            var client = new InlineAiClient(providers, budgetGuard: budget, coworkProxy: proxy);

            var resolved = await client.ResolveBackendAsync();
            Assert.NotNull(resolved);
            Assert.True(resolved.IsCoWork);
            Assert.Equal(ProviderProtocol.Anthropic, resolved.Protocol);

            var text = new StringBuilder();
            await foreach (var chunk in client.StreamAsync(SampleRequest(InlineAiMode.Ask)))
            {
                text.Append(chunk.TextDelta);
            }

            Assert.Equal("hello from cowork", text.ToString());
            Assert.Equal("/v1/messages", upstreamPath);
            Assert.Equal("Bearer jwt-cowork-inline", upstreamAuth);
            Assert.Equal([62L], budget.ReportedTokens);
        }
        finally
        {
            serverCts.Cancel();
            upstreamListener.Stop();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
    }

    [Fact]
    public async Task Budget_guard_blocks_request_before_http_dispatch_and_fallback_model_overrides_model()
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var providers = new ModelProviderService(store, secrets);
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "openai-budget",
            Name = "OpenAI",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.example.test/v1",
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "gpt-5", Enabled = true }],
        }, newApiKey: "sk-key");

        var httpCalls = 0;
        string? sentModel = null;
        using var http = new HttpClient(new StubHttpHandler((req, ct) =>
        {
            Interlocked.Increment(ref httpCalls);
            var body = req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(body);
            sentModel = doc.RootElement.GetProperty("model").GetString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\ndata: [DONE]\n", Encoding.UTF8, "text/event-stream"),
            });
        }));

        // 1. Hard pause blocks before HTTP dispatch.
        var guard = new UsageBudgetGuard(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 5.0,
            Action = UsageBudgetActions.PauseAllAgents,
        });
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 6.0, MonthUsd: 6.0));

        var blockedClient = new InlineAiClient(providers, budgetGuard: guard, httpClient: http);
        var ex = await Assert.ThrowsAsync<InlineAiBudgetBlockedException>(async () =>
        {
            await foreach (var _ in blockedClient.StreamAsync(SampleRequest()))
            {
            }
        });
        Assert.Contains("daily spend", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, httpCalls);

        // 2. FallbackModel policy allows request but downgrades model to FallbackModelId.
        guard.UpdateSettings(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 5.0,
            Action = UsageBudgetActions.FallbackModel,
            FallbackModelId = "gpt-4o-mini",
        });

        var output = new StringBuilder();
        await foreach (var chunk in blockedClient.StreamAsync(SampleRequest()))
        {
            output.Append(chunk.TextDelta);
        }
        Assert.Equal(1, httpCalls);
        Assert.Equal("gpt-4o-mini", sentModel);
        Assert.Equal("ok", output.ToString());
    }

    [Fact]
    public async Task Cancellation_aborts_active_stream_cleanly()
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var providers = new ModelProviderService(store, secrets);
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "openai-cancel",
            Name = "OpenAI",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.example.test/v1",
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "gpt-4o-mini", Enabled = true }],
        }, newApiKey: "sk-key");

        using var streamGate = new BlockingStream("data: {\"choices\":[{\"delta\":{\"content\":\"first\"}}]}\n");
        using var http = new HttpClient(new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(streamGate)
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream") },
            },
        })));

        var client = new InlineAiClient(providers, httpClient: http);
        using var cts = new CancellationTokenSource();
        var received = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var chunk in client.StreamAsync(SampleRequest(), cts.Token))
            {
                received.Add(chunk.TextDelta);
                cts.Cancel();
            }
        });

        Assert.Equal(["first"], received);
    }

    [Fact]
    public void NormalizeCompletion_strips_fences_and_prefix_suffix_overlap()
    {
        var fenced = "```csharp\nvar x = 42;\n```";
        Assert.Equal("= 42", InlineAiResponseParser.NormalizeCompletion(fenced, "var x ", ";\nConsole.WriteLine(x);"));

        Assert.Equal("return a + b;", InlineAiResponseParser.NormalizeCompletion("<cursor />return a + b;", "    ", ""));
        Assert.Equal("", InlineAiResponseParser.NormalizeCompletion("   \n  ", "foo", "bar"));
    }

    [Fact]
    public void ExtractFirstCodeBlock_parses_fenced_blocks_and_returns_null_when_absent()
    {
        var md = "Here is a fix:\n```csharp\nint Add(int a, int b) => a + b;\n```\nHope that helps!";
        Assert.Equal("int Add(int a, int b) => a + b;", InlineAiResponseParser.ExtractFirstCodeBlock(md));
        Assert.Null(InlineAiResponseParser.ExtractFirstCodeBlock("Just prose with no code block."));
    }

    [Fact]
    public async Task CompleteAsync_uses_background_budget_check_and_respects_pause_background_policy()
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var providers = new ModelProviderService(store, secrets);
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "openai-fim",
            Name = "OpenAI",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.example.test/v1",
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "gpt-4o-mini", Enabled = true }],
        }, newApiKey: "sk-fim");

        var httpCalls = 0;
        using var http = new HttpClient(new StubHttpHandler((_, _) =>
        {
            Interlocked.Increment(ref httpCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"return x * 2;\"}}],\"usage\":{\"total_tokens\":21}}\ndata: [DONE]\n",
                    Encoding.UTF8,
                    "text/event-stream"),
            });
        }));

        // PauseBackgroundOnly blocks background Tab completions while still allowing explicit interactive Cmd+K!
        var guard = new UsageBudgetGuard(new UsageBudgetSettings
        {
            Enabled = true,
            DailyLimitUsd = 5.0,
            Action = UsageBudgetActions.PauseBackgroundOnly,
        });
        guard.ReportSpend(new UsageSpendSnapshot(TodayUsd: 6.0, WeekUsd: 6.0, MonthUsd: 6.0));

        var client = new InlineAiClient(providers, budgetGuard: guard, httpClient: http);
        var req = new InlineAiCompletionRequest("Calc.cs", "csharp", "int Double(int x) {\n    ", "\n}", 2, 5);
        await Assert.ThrowsAsync<InlineAiBudgetBlockedException>(() => client.CompleteAsync(req));
        Assert.Equal(0, httpCalls);

        // When under budget, CompleteAsync succeeds and returns normalized completion.
        guard.UpdateSettings(new UsageBudgetSettings { Enabled = false });
        var result = await client.CompleteAsync(req);
        Assert.Equal(1, httpCalls);
        Assert.Equal("return x * 2;", result);
    }

    [Fact]
    public async Task StreamChatAsync_sends_multi_turn_history_and_active_file_context()
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var providers = new ModelProviderService(store, secrets);
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "openai-chat",
            Name = "OpenAI",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.example.test/v1",
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "gpt-4o-mini", Enabled = true }],
        }, newApiKey: "sk-chat");

        string? capturedBody = null;
        using var http = new HttpClient(new StubHttpHandler((req, ct) =>
        {
            capturedBody = req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"Use `TryParse`.\"}}]}\ndata: [DONE]\n",
                    Encoding.UTF8,
                    "text/event-stream"),
            });
        }));

        var client = new InlineAiClient(providers, httpClient: http);
        var chatReq = new InlineAiChatRequest(
            History: [new("user", "What does Parse do?"), new("assistant", "It calls int.Parse.")],
            UserMessage: "How to make it safe?",
            FilePath: "Parser.cs",
            LanguageId: "csharp",
            DocumentText: "int Parse(string s) => int.Parse(s);",
            SelectedText: "int.Parse(s)",
            CursorLine: 1,
            SelectionStartLine: 1,
            SelectionEndLine: 1,
            IncludeFileContext: true);

        var sb = new StringBuilder();
        await foreach (var chunk in client.StreamChatAsync(chatReq))
        {
            sb.Append(chunk.TextDelta);
        }

        Assert.Equal("Use `TryParse`.", sb.ToString());
        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        var messages = doc.RootElement.GetProperty("messages");
        Assert.Equal(4, messages.GetArrayLength()); // system + 2 history + 1 user
        Assert.Contains("Parser.cs", messages[0].GetProperty("content").GetString()!);
        Assert.Contains("int.Parse(s)", messages[0].GetProperty("content").GetString()!);
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
        Assert.Equal("How to make it safe?", messages[3].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Unavailable_when_no_providers_or_cowork_configured()
    {
        var providers = new ModelProviderService(new InMemoryProviderStore(), new MemorySecretStore());
        var client = new InlineAiClient(providers);

        Assert.Null(await client.ResolveBackendAsync());
        await Assert.ThrowsAsync<InlineAiUnavailableException>(async () =>
        {
            await foreach (var _ in client.StreamAsync(SampleRequest()))
            {
            }
        });
    }

    [Theory]
    [InlineData("    return x + 1;", "    return x + 1;")]
    [InlineData("```csharp\n    return x + 1;\n```", "    return x + 1;")]
    [InlineData("```ts\nconst a = 1;\nconst b = 2;\n```\n  ", "const a = 1;\nconst b = 2;")]
    [InlineData("```python\r\ndef f():\r\n    return 42\r\n```\r\n", "def f():\n    return 42")]
    [InlineData("~~~json\n{\"ok\": true}\n~~~", "{\"ok\": true}")]
    [InlineData("````markdown\n```cs\nvar x = 1;\n```\n````", "```cs\nvar x = 1;\n```")]
    [InlineData("```csharp", "")]
    [InlineData("```csharp\nint x = 1;", "int x = 1;")]
    [InlineData("\n\n```csharp\nint x = 1;\n```\n", "int x = 1;")]
    [InlineData("var md = \"```json\\n{}\\n```\";", "var md = \"```json\\n{}\\n```\";")]
    public void StripCodeFences_parses_fenced_and_raw_responses_deterministically(string raw, string expected)
    {
        Assert.Equal(expected, InlineAiResponseParser.StripCodeFences(raw));
    }

    [Fact]
    public void InlineAiSettings_round_trips_through_source_generated_OctopusJsonContext()
    {
        var model = new AppSettingsModel
        {
            InlineAi = new InlineAiSettings
            {
                ProviderId = "prov-1",
                ModelId = "claude-sonnet-4-6",
            },
        };

        var json = JsonSerializer.Serialize(model, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
        var roundTripped = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());

        Assert.NotNull(roundTripped);
        Assert.Equal("prov-1", roundTripped.InlineAi.ProviderId);
        Assert.Equal("claude-sonnet-4-6", roundTripped.InlineAi.ModelId);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class BlockingStream(string initialChunk) : Stream
    {
        private readonly byte[] _initial = Encoding.UTF8.GetBytes(initialChunk);
        private int _sent;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent < _initial.Length)
            {
                var toCopy = Math.Min(buffer.Length, _initial.Length - _sent);
                _initial.AsMemory(_sent, toCopy).CopyTo(buffer);
                _sent += toCopy;
                return toCopy;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class RecordingBudgetGuard : IUsageBudgetGuard
    {
        public int CheckCalls { get; private set; }
        public bool LastIsBackground { get; private set; }
        public List<long> ReportedTokens { get; } = [];

        public UsageBudgetSettings CurrentSettings { get; } = new();
        public UsageBudgetStatus CurrentStatus { get; } = new(false, false, null, null, 0, 0, UsageBudgetActions.PauseAllAgents, 0, 0, 0, 0, false, 0, null, null, null);
        public UsageSpendSnapshot CurrentSpend { get; } = new(0, 0, 0);

#pragma warning disable CS0067
        public event EventHandler<UsageBudgetStatus>? Changed;
        public event EventHandler<UsageBudgetStatus>? Tripped;
#pragma warning restore CS0067

        public void UpdateSettings(UsageBudgetSettings settings) { }
        public void ReportSpend(UsageSpendSnapshot snapshot) { }
        public void ReportTurnTokens(long totalTokens) => ReportedTokens.Add(totalTokens);

        public UsageBudgetDecision CheckLaunch(string? agentId = null, string? projectPath = null, bool isBackground = false, bool consumeOneTimeBypass = false)
        {
            CheckCalls++;
            LastIsBackground = isBackground;
            return UsageBudgetDecision.Permit;
        }

        public void GrantOneTimeBypass(int runs = 1) { }
        public void GrantTemporaryBypass(TimeSpan duration) { }
        public void ResetBypass() { }
        public void ClearSpikeAlert() { }
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public bool IsAvailable => true;
        public string BackendName => "memory";

        public Task<string?> GetAsync(string service, string account, CancellationToken cancellationToken = default) =>
            Task.FromResult(_values.TryGetValue($"{service}:{account}", out var value) ? value : null);

        public Task SetAsync(string service, string account, string value, CancellationToken cancellationToken = default)
        {
            _values[$"{service}:{account}"] = value;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken = default)
        {
            _values.Remove($"{service}:{account}");
            return Task.CompletedTask;
        }
    }
}
