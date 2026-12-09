using System.Buffers;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Core.Usage;

namespace Octopus.Agents.Providers;

/// <summary>
/// Deterministic helpers for parsing inline AI edit responses without reflection.
/// </summary>
public static class InlineAiResponseParser
{
    /// <summary>
    /// Strips an outer markdown code fence (<c>```</c> or <c>~~~</c>) from an LLM code-edit response while preserving
    /// exact leading indentation of the code inside. Non-fenced responses are returned normalized to LF unchanged.
    /// </summary>
    public static string StripCodeFences(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return "";
        }

        var normalized = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        // Skip leading blank lines only when inspecting whether the response opens with a markdown fence.
        var scanStart = 0;
        while (scanStart < normalized.Length)
        {
            var lineEnd = normalized.IndexOf('\n', scanStart);
            var lineSpan = lineEnd < 0
                ? normalized.AsSpan(scanStart)
                : normalized.AsSpan(scanStart, lineEnd - scanStart);
            if (!lineSpan.IsWhiteSpace())
            {
                break;
            }
            if (lineEnd < 0)
            {
                return normalized;
            }
            scanStart = lineEnd + 1;
        }

        var firstLineEnd = normalized.IndexOf('\n', scanStart);
        var firstLine = firstLineEnd < 0
            ? normalized.AsSpan(scanStart)
            : normalized.AsSpan(scanStart, firstLineEnd - scanStart);

        if (!TryParseOpeningFence(firstLine, out var fenceChar, out var fenceLength))
        {
            return normalized;
        }

        // Opening fence line has not finished streaming yet (e.g. "```csharp").
        if (firstLineEnd < 0)
        {
            return "";
        }

        var body = normalized.AsSpan(firstLineEnd + 1);

        // Find the last non-whitespace line and strip it if it is a matching closing fence.
        var trimmedEnd = body.Length;
        while (trimmedEnd > 0 && char.IsWhiteSpace(body[trimmedEnd - 1]))
        {
            trimmedEnd--;
        }

        if (trimmedEnd == 0)
        {
            return "";
        }

        var lastNewline = body[..trimmedEnd].LastIndexOf('\n');
        var lastLineStart = lastNewline < 0 ? 0 : lastNewline + 1;
        var lastLine = body[lastLineStart..trimmedEnd];

        if (IsClosingFence(lastLine, fenceChar, fenceLength))
        {
            if (lastNewline < 0)
            {
                return "";
            }
            return body[..lastNewline].ToString();
        }

        return body.ToString();
    }

    private static bool TryParseOpeningFence(ReadOnlySpan<char> line, out char fenceChar, out int fenceLength)
    {
        fenceChar = default;
        fenceLength = 0;

        var trimmed = line.Trim();
        if (trimmed.Length < 3)
        {
            return false;
        }

        var ch = trimmed[0];
        if (ch is not ('`' or '~'))
        {
            return false;
        }

        var count = 0;
        while (count < trimmed.Length && trimmed[count] == ch)
        {
            count++;
        }

        if (count < 3)
        {
            return false;
        }

        // Info string after backtick fences must not contain backticks (CommonMark spec).
        var info = trimmed[count..];
        if (ch == '`' && info.Contains('`'))
        {
            return false;
        }

        fenceChar = ch;
        fenceLength = count;
        return true;
    }

    private static bool IsClosingFence(ReadOnlySpan<char> line, char fenceChar, int minLength)
    {
        var trimmed = line.Trim();
        if (trimmed.Length < minLength)
        {
            return false;
        }

        for (var i = 0; i < trimmed.Length; i++)
        {
            if (trimmed[i] != fenceChar)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// NativeAOT-safe direct streaming LLM client supporting OpenAI Chat Completions (<c>/chat/completions</c>) and
/// Anthropic Messages (<c>/v1/messages</c>), with managed provider / CoWork credential resolution and
/// <see cref="IUsageBudgetGuard"/> enforcement.
/// </summary>
public sealed class InlineAiClient : IInlineAiClient
{
    private const string BudgetAgentId = "inline-ai";
    private const string DefaultAnthropicModel = "claude-sonnet-4-6";
    private const string DefaultOpenAiModel = "gpt-4o-mini";
    private const int DefaultAnthropicMaxTokens = 4096;

    private static readonly Lazy<HttpClient> SharedRemoteHttp = new(() => new HttpClient(new HttpClientHandler
    {
        UseProxy = true,
    })
    { Timeout = Timeout.InfiniteTimeSpan });

    private static readonly Lazy<HttpClient> SharedLoopbackHttp = new(() => new HttpClient(new HttpClientHandler
    {
        UseProxy = false,
    })
    { Timeout = Timeout.InfiniteTimeSpan });

    private readonly IModelProviderService _providers;
    private readonly IUsageBudgetGuard? _budgetGuard;
    private readonly Func<ICoWorkProviderBridge?>? _coworkAccessor;
    private readonly CoWorkGatewayProxy? _coworkProxy;
    private readonly HttpClient? _httpClient;

    public InlineAiClient(
        IModelProviderService providers,
        IUsageBudgetGuard? budgetGuard = null,
        ICoWorkProviderBridge? cowork = null,
        CoWorkGatewayProxy? coworkProxy = null,
        HttpClient? httpClient = null,
        Func<ICoWorkProviderBridge?>? coworkFactory = null)
    {
        _providers = providers ?? throw new ArgumentNullException(nameof(providers));
        _budgetGuard = budgetGuard;
        _coworkAccessor = coworkFactory ?? (cowork is null ? null : () => cowork);
        _coworkProxy = coworkProxy;
        _httpClient = httpClient;
    }

    private ICoWorkProviderBridge? Cowork => _coworkAccessor?.Invoke();

    public async Task<InlineAiResolvedBackend?> ResolveBackendAsync(
        string? preferredProviderId = null,
        string? preferredModelId = null,
        CancellationToken cancellationToken = default)
    {
        var target = await ResolveTargetAsync(preferredProviderId, preferredModelId, fallbackModelId: null, cancellationToken)
            .ConfigureAwait(false);
        return target?.Info;
    }

    public async IAsyncEnumerable<InlineAiStreamChunk> StreamAsync(
        InlineAiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        string? budgetFallbackModel = null;
        if (_budgetGuard is not null)
        {
            var decision = _budgetGuard.CheckLaunch(
                agentId: BudgetAgentId,
                projectPath: request.ProjectPath,
                isBackground: false);
            if (!decision.Allowed)
            {
                throw new InlineAiBudgetBlockedException(decision.BlockedReason ?? "Usage budget limit reached.");
            }
            if (!string.IsNullOrWhiteSpace(decision.OverrideModelId))
            {
                budgetFallbackModel = decision.OverrideModelId;
            }
        }

        var target = await ResolveTargetAsync(
            request.PreferredProviderId,
            request.PreferredModelId,
            budgetFallbackModel,
            cancellationToken).ConfigureAwait(false)
            ?? throw new InlineAiUnavailableException("No enabled API-key model provider or CoWork backend is configured.");

        var endpointUrl = BuildEndpointUrl(target.Record.Protocol, target.BaseUrl);
        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out var endpointUri)
            || endpointUri.Scheme is not ("http" or "https"))
        {
            throw new InlineAiException($"Invalid provider endpoint URL: '{endpointUrl}'.");
        }

        var systemPrompt = BuildSystemPrompt(request.Mode);
        var userPrompt = BuildUserPrompt(request);
        var payload = target.Record.Protocol == ProviderProtocol.Anthropic
            ? BuildAnthropicRequestBody(target.Info.ModelId, systemPrompt, userPrompt)
            : BuildOpenAiChatRequestBody(target.Info.ModelId, systemPrompt, userPrompt);

        var client = _httpClient ?? (endpointUri.IsLoopback ? SharedLoopbackHttp.Value : SharedRemoteHttp.Value);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpointUri);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        ModelProviderService.ApplyAuthHeaders(httpRequest, target.Record, target.ApiKey);
        httpRequest.Content = new ByteArrayContent(payload);
        httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };

        using var response = await client
            .SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var detail = TryExtractErrorMessage(errorBody) ?? response.ReasonPhrase ?? "Request failed";
            throw new InlineAiException($"HTTP {(int)response.StatusCode}: {detail}");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var isJsonFallback = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);

        if (isJsonFallback)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var chunk = target.Record.Protocol == ProviderProtocol.Anthropic
                ? ParseAnthropicSingleResponse(body)
                : ParseOpenAiSingleResponse(body);
            if (chunk.TotalTokens is > 0)
            {
                _budgetGuard?.ReportTurnTokens(chunk.TotalTokens.Value);
            }
            if (chunk.TextDelta.Length > 0 || chunk.TotalTokens is > 0)
            {
                yield return chunk;
            }
            yield break;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

        if (target.Record.Protocol == ProviderProtocol.Anthropic)
        {
            await foreach (var chunk in ReadAnthropicSseAsync(reader, cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
        else
        {
            await foreach (var chunk in ReadOpenAiSseAsync(reader, cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
    }

    private sealed record ResolvedTarget(
        InlineAiResolvedBackend Info,
        ModelProviderRecord Record,
        string BaseUrl,
        string? ApiKey);

    private async Task<ResolvedTarget?> ResolveTargetAsync(
        string? preferredProviderId,
        string? preferredModelId,
        string? fallbackModelId,
        CancellationToken cancellationToken)
    {
        var effectivePreferredModel = !string.IsNullOrWhiteSpace(preferredModelId)
            ? preferredModelId.Trim()
            : (!string.IsNullOrWhiteSpace(fallbackModelId) ? fallbackModelId.Trim() : null);

        // 1. Explicit provider preference from InlineAiSettings or request override.
        if (!string.IsNullOrWhiteSpace(preferredProviderId))
        {
            var explicitRecord = _providers.Find(preferredProviderId.Trim());
            if (explicitRecord is { Enabled: true } && IsSupportedProtocol(explicitRecord.Protocol))
            {
                var resolved = await TryMaterializeProviderAsync(explicitRecord, effectivePreferredModel, cancellationToken)
                    .ConfigureAwait(false);
                if (resolved is not null)
                {
                    return resolved;
                }
            }
        }

        var allProviders = _providers.ListProviders();

        // 2. Auto-pick first enabled non-CoWork API-key (or loopback local) provider with a supported wire protocol.
        foreach (var provider in allProviders)
        {
            if (!provider.Enabled || !IsSupportedProtocol(provider.Protocol) || CoWorkProviderIds.IsCoWorkProvider(provider.Id))
            {
                continue;
            }

            var resolved = await TryMaterializeProviderAsync(provider, effectivePreferredModel, cancellationToken)
                .ConfigureAwait(false);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        // 3. Auto-pick enabled CoWork managed provider (preferring Anthropic then OpenAI Chat).
        foreach (var provider in allProviders
            .Where(p => p.Enabled && IsSupportedProtocol(p.Protocol) && CoWorkProviderIds.IsCoWorkProvider(p.Id))
            .OrderBy(p => p.Protocol == ProviderProtocol.Anthropic ? 0 : 1))
        {
            var resolved = await TryMaterializeProviderAsync(provider, effectivePreferredModel, cancellationToken)
                .ConfigureAwait(false);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        // 4. Direct CoWork bridge / loopback proxy fallback when no provider record exists yet.
        var directCoWork = await TryResolveDirectCoWorkAsync(effectivePreferredModel, cancellationToken).ConfigureAwait(false);
        return directCoWork;
    }

    private async Task<ResolvedTarget?> TryMaterializeProviderAsync(
        ModelProviderRecord provider,
        string? preferredModelId,
        CancellationToken cancellationToken)
    {
        var isCoWork = CoWorkProviderIds.IsCoWorkProvider(provider.Id);
        string baseUrl;
        string? apiKey;

        if (isCoWork)
        {
            var runtime = await ResolveCoWorkRuntimeAsync(provider.Protocol, cancellationToken).ConfigureAwait(false);
            if (runtime is null)
            {
                return null;
            }
            baseUrl = runtime.BaseUrl;
            apiKey = runtime.LocalApiKey;
        }
        else
        {
            baseUrl = ResolveBaseUrl(provider.Protocol, provider.BaseUrl);
            apiKey = await _providers.ReadSecretAsync(provider.Id, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(apiKey) && !IsLoopbackUrl(baseUrl))
            {
                return null;
            }
        }

        var modelId = PickModelId(provider, preferredModelId);
        var info = new InlineAiResolvedBackend(
            provider.Id,
            provider.Name,
            provider.Protocol,
            modelId,
            isCoWork);
        return new ResolvedTarget(info, provider, baseUrl, apiKey);
    }

    private async Task<ResolvedTarget?> TryResolveDirectCoWorkAsync(
        string? preferredModelId,
        CancellationToken cancellationToken)
    {
        var runtime = await ResolveCoWorkRuntimeAsync(ProviderProtocol.Anthropic, cancellationToken).ConfigureAwait(false);
        if (runtime is null)
        {
            return null;
        }

        var modelId = string.IsNullOrWhiteSpace(preferredModelId) ? DefaultAnthropicModel : preferredModelId.Trim();
        var record = new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Anthropic,
            Name = "CoWork",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = runtime.BaseUrl,
            Enabled = true,
        };
        var info = new InlineAiResolvedBackend(
            record.Id,
            record.Name,
            record.Protocol,
            modelId,
            IsCoWork: true);
        return new ResolvedTarget(info, record, runtime.BaseUrl, runtime.LocalApiKey);
    }

    private async Task<CoWorkRuntimeEndpoint?> ResolveCoWorkRuntimeAsync(
        ProviderProtocol protocol,
        CancellationToken cancellationToken)
    {
        if (Cowork is { IsSignedIn: true } bridge)
        {
            var runtime = await bridge.ResolveRuntimeEndpointAsync(protocol, cancellationToken).ConfigureAwait(false);
            if (runtime is not null)
            {
                return runtime;
            }
        }

        if (_coworkProxy is { Port: > 0 } proxy)
        {
            var url = protocol == ProviderProtocol.Anthropic ? proxy.AnthropicBaseUrl : proxy.OpenAiBaseUrl;
            if (!string.IsNullOrWhiteSpace(url))
            {
                return new CoWorkRuntimeEndpoint(url, proxy.LocalApiKey);
            }
        }

        return null;
    }

    private static bool IsSupportedProtocol(ProviderProtocol protocol) =>
        protocol is ProviderProtocol.OpenAIChat or ProviderProtocol.Anthropic;

    private static string ResolveBaseUrl(ProviderProtocol protocol, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().TrimEnd('/');
        }
        return protocol == ProviderProtocol.Anthropic
            ? "https://api.anthropic.com"
            : "https://api.openai.com/v1";
    }

    internal static string BuildEndpointUrl(ProviderProtocol protocol, string baseUrl)
    {
        var trimmed = ResolveBaseUrl(protocol, baseUrl);
        if (protocol == ProviderProtocol.Anthropic)
        {
            if (trimmed.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }
            return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? $"{trimmed}/messages"
                : $"{trimmed}/v1/messages";
        }

        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        return $"{trimmed}/chat/completions";
    }

    private static bool IsLoopbackUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    private static string PickModelId(ModelProviderRecord provider, string? preferredModelId)
    {
        if (!string.IsNullOrWhiteSpace(preferredModelId))
        {
            return preferredModelId.Trim();
        }

        var enabledModel = provider.Models.FirstOrDefault(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id));
        if (enabledModel is not null)
        {
            return enabledModel.Id.Trim();
        }

        var anyModel = provider.Models.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.Id));
        if (anyModel is not null)
        {
            return anyModel.Id.Trim();
        }

        return provider.Protocol == ProviderProtocol.Anthropic ? DefaultAnthropicModel : DefaultOpenAiModel;
    }

    private static string BuildSystemPrompt(InlineAiMode mode) => mode == InlineAiMode.Edit
        ? "You are an expert inline code editor. Output ONLY the exact replacement code for the target selection or cursor position. Do not include explanations, prose, or markdown code fences. Preserve the surrounding indentation and code style."
        : "You are a concise, accurate code assistant embedded in a source code editor. Answer the user's question about the provided code using clean Markdown.";

    private static string BuildUserPrompt(InlineAiRequest request)
    {
        var sb = new StringBuilder(1024);
        sb.Append("File: ").AppendLine(request.FilePath);
        sb.Append("Language: ").AppendLine(request.LanguageId);
        sb.Append("Selection lines: ").Append(request.StartLine).Append('-').Append(request.EndLine).AppendLine();
        sb.AppendLine();

        if (!string.IsNullOrEmpty(request.Prefix))
        {
            sb.AppendLine("<prefix>");
            sb.AppendLine(request.Prefix);
            sb.AppendLine("</prefix>");
            sb.AppendLine();
        }

        sb.AppendLine(string.IsNullOrEmpty(request.SelectedText) ? "<cursor />" : "<selection>");
        if (!string.IsNullOrEmpty(request.SelectedText))
        {
            sb.AppendLine(request.SelectedText);
            sb.AppendLine("</selection>");
        }
        sb.AppendLine();

        if (!string.IsNullOrEmpty(request.Suffix))
        {
            sb.AppendLine("<suffix>");
            sb.AppendLine(request.Suffix);
            sb.AppendLine("</suffix>");
            sb.AppendLine();
        }

        sb.Append(request.Mode == InlineAiMode.Edit ? "Edit instruction: " : "Question: ");
        sb.Append(request.Prompt.Trim());
        return sb.ToString();
    }

    internal static byte[] BuildOpenAiChatRequestBody(string modelId, string systemPrompt, string userPrompt)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("model", modelId);
        writer.WriteBoolean("stream", true);
        writer.WriteStartObject("stream_options");
        writer.WriteBoolean("include_usage", true);
        writer.WriteEndObject();
        writer.WriteStartArray("messages");
        writer.WriteStartObject();
        writer.WriteString("role", "system");
        writer.WriteString("content", systemPrompt);
        writer.WriteEndObject();
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteString("content", userPrompt);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal static byte[] BuildAnthropicRequestBody(string modelId, string systemPrompt, string userPrompt)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("model", modelId);
        writer.WriteNumber("max_tokens", DefaultAnthropicMaxTokens);
        writer.WriteBoolean("stream", true);
        writer.WriteString("system", systemPrompt);
        writer.WriteStartArray("messages");
        writer.WriteStartObject();
        writer.WriteString("role", "user");
        writer.WriteString("content", userPrompt);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    private async IAsyncEnumerable<InlineAiStreamChunk> ReadOpenAiSseAsync(
        StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long reportedTotal = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!TryExtractSseData(line, out var data))
            {
                continue;
            }

            if (string.Equals(data, "[DONE]", StringComparison.Ordinal))
            {
                break;
            }

            var parsed = ParseOpenAiSsePayload(data);
            if (parsed.ErrorMessage is not null)
            {
                throw new InlineAiException(parsed.ErrorMessage);
            }

            if (parsed.TotalTokens is > 0)
            {
                reportedTotal = parsed.TotalTokens.Value;
            }

            if (parsed.TextDelta.Length > 0 || parsed.TotalTokens is > 0)
            {
                yield return new InlineAiStreamChunk(
                    parsed.TextDelta,
                    parsed.InputTokens,
                    parsed.OutputTokens,
                    parsed.TotalTokens);
            }
        }

        if (reportedTotal > 0)
        {
            _budgetGuard?.ReportTurnTokens(reportedTotal);
        }
    }

    private async IAsyncEnumerable<InlineAiStreamChunk> ReadAnthropicSseAsync(
        StreamReader reader,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long inputTokens = 0;
        long outputTokens = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (!TryExtractSseData(line, out var data))
            {
                continue;
            }

            var parsed = ParseAnthropicSsePayload(data);
            if (parsed.ErrorMessage is not null)
            {
                throw new InlineAiException(parsed.ErrorMessage);
            }

            if (parsed.InputTokens is > 0)
            {
                inputTokens = parsed.InputTokens.Value;
            }
            if (parsed.OutputTokens is > 0)
            {
                outputTokens = parsed.OutputTokens.Value;
            }

            if (parsed.TextDelta.Length > 0)
            {
                yield return new InlineAiStreamChunk(parsed.TextDelta);
            }

            if (parsed.IsMessageStop)
            {
                break;
            }
        }

        var total = inputTokens + outputTokens;
        if (total > 0)
        {
            _budgetGuard?.ReportTurnTokens(total);
            yield return new InlineAiStreamChunk("", inputTokens > 0 ? inputTokens : null, outputTokens > 0 ? outputTokens : null, total);
        }
    }

    internal static bool TryExtractSseData(string line, out string data)
    {
        if (!line.StartsWith("data:", StringComparison.Ordinal))
        {
            data = "";
            return false;
        }

        var rest = line.AsSpan(5);
        if (rest.Length > 0 && rest[0] == ' ')
        {
            rest = rest[1..];
        }

        data = rest.TrimEnd().ToString();
        return data.Length > 0;
    }

    private readonly record struct ParsedSseEvent(
        string TextDelta,
        long? InputTokens = null,
        long? OutputTokens = null,
        long? TotalTokens = null,
        bool IsMessageStop = false,
        string? ErrorMessage = null);

    private static ParsedSseEvent ParseOpenAiSsePayload(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ParsedSseEvent("");
            }

            if (TryGetNestedErrorMessage(root, out var error))
            {
                return new ParsedSseEvent("", ErrorMessage: error);
            }

            var deltaText = "";
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            {
                foreach (var choice in choices.EnumerateArray())
                {
                    if (choice.ValueKind != JsonValueKind.Object) continue;
                    if (choice.TryGetProperty("delta", out var delta)
                        && delta.ValueKind == JsonValueKind.Object
                        && delta.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.String)
                    {
                        var piece = content.GetString();
                        if (!string.IsNullOrEmpty(piece))
                        {
                            deltaText += piece;
                        }
                    }
                }
            }

            long? inputTokens = null;
            long? outputTokens = null;
            long? totalTokens = null;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                inputTokens = TryGetInt64(usage, "prompt_tokens") ?? TryGetInt64(usage, "input_tokens");
                outputTokens = TryGetInt64(usage, "completion_tokens") ?? TryGetInt64(usage, "output_tokens");
                totalTokens = TryGetInt64(usage, "total_tokens");
                if (totalTokens is null && (inputTokens is not null || outputTokens is not null))
                {
                    totalTokens = (inputTokens ?? 0) + (outputTokens ?? 0);
                }
            }

            return new ParsedSseEvent(deltaText, inputTokens, outputTokens, totalTokens);
        }
        catch (JsonException)
        {
            return new ParsedSseEvent("");
        }
    }

    private static ParsedSseEvent ParseAnthropicSsePayload(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ParsedSseEvent("");
            }

            var eventType = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString()
                : null;

            if (string.Equals(eventType, "error", StringComparison.Ordinal)
                && TryGetNestedErrorMessage(root, out var error))
            {
                return new ParsedSseEvent("", ErrorMessage: error);
            }

            if (string.Equals(eventType, "content_block_delta", StringComparison.Ordinal)
                && root.TryGetProperty("delta", out var delta)
                && delta.ValueKind == JsonValueKind.Object)
            {
                var deltaType = delta.TryGetProperty("type", out var dt) && dt.ValueKind == JsonValueKind.String
                    ? dt.GetString()
                    : null;
                if (string.Equals(deltaType, "text_delta", StringComparison.Ordinal)
                    && delta.TryGetProperty("text", out var textEl)
                    && textEl.ValueKind == JsonValueKind.String)
                {
                    return new ParsedSseEvent(textEl.GetString() ?? "");
                }
            }

            if (string.Equals(eventType, "message_start", StringComparison.Ordinal)
                && root.TryGetProperty("message", out var msg)
                && msg.ValueKind == JsonValueKind.Object
                && msg.TryGetProperty("usage", out var startUsage)
                && startUsage.ValueKind == JsonValueKind.Object)
            {
                var input = (TryGetInt64(startUsage, "input_tokens") ?? 0)
                    + (TryGetInt64(startUsage, "cache_creation_input_tokens") ?? 0)
                    + (TryGetInt64(startUsage, "cache_read_input_tokens") ?? 0);
                var output = TryGetInt64(startUsage, "output_tokens");
                return new ParsedSseEvent("", input > 0 ? input : null, output);
            }

            if (string.Equals(eventType, "message_delta", StringComparison.Ordinal)
                && root.TryGetProperty("usage", out var deltaUsage)
                && deltaUsage.ValueKind == JsonValueKind.Object)
            {
                var input = TryGetInt64(deltaUsage, "input_tokens");
                var output = TryGetInt64(deltaUsage, "output_tokens");
                return new ParsedSseEvent("", input, output);
            }

            if (string.Equals(eventType, "message_stop", StringComparison.Ordinal))
            {
                return new ParsedSseEvent("", IsMessageStop: true);
            }

            return new ParsedSseEvent("");
        }
        catch (JsonException)
        {
            return new ParsedSseEvent("");
        }
    }

    private static InlineAiStreamChunk ParseOpenAiSingleResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (TryGetNestedErrorMessage(root, out var error))
            {
                throw new InlineAiException(error);
            }

            var text = "";
            if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
            {
                foreach (var choice in choices.EnumerateArray())
                {
                    if (choice.ValueKind == JsonValueKind.Object
                        && choice.TryGetProperty("message", out var message)
                        && message.ValueKind == JsonValueKind.Object
                        && message.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.String)
                    {
                        text += content.GetString() ?? "";
                    }
                }
            }

            long? input = null, output = null, total = null;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                input = TryGetInt64(usage, "prompt_tokens") ?? TryGetInt64(usage, "input_tokens");
                output = TryGetInt64(usage, "completion_tokens") ?? TryGetInt64(usage, "output_tokens");
                total = TryGetInt64(usage, "total_tokens") ?? ((input is not null || output is not null) ? (input ?? 0) + (output ?? 0) : null);
            }

            return new InlineAiStreamChunk(text, input, output, total);
        }
        catch (JsonException)
        {
            return new InlineAiStreamChunk("");
        }
    }

    private static InlineAiStreamChunk ParseAnthropicSingleResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (TryGetNestedErrorMessage(root, out var error))
            {
                throw new InlineAiException(error);
            }

            var sb = new StringBuilder();
            if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (block.ValueKind == JsonValueKind.Object
                        && block.TryGetProperty("type", out var typeEl)
                        && typeEl.ValueKind == JsonValueKind.String
                        && string.Equals(typeEl.GetString(), "text", StringComparison.Ordinal)
                        && block.TryGetProperty("text", out var textEl)
                        && textEl.ValueKind == JsonValueKind.String)
                    {
                        sb.Append(textEl.GetString());
                    }
                }
            }

            long? input = null, output = null, total = null;
            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                input = (TryGetInt64(usage, "input_tokens") ?? 0)
                    + (TryGetInt64(usage, "cache_creation_input_tokens") ?? 0)
                    + (TryGetInt64(usage, "cache_read_input_tokens") ?? 0);
                output = TryGetInt64(usage, "output_tokens") ?? 0;
                total = input + output;
            }

            return new InlineAiStreamChunk(sb.ToString(), input > 0 ? input : null, output > 0 ? output : null, total > 0 ? total : null);
        }
        catch (JsonException)
        {
            return new InlineAiStreamChunk("");
        }
    }

    private static string? TryExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (TryGetNestedErrorMessage(doc.RootElement, out var message))
            {
                return message;
            }
        }
        catch (JsonException)
        {
        }

        var trimmed = body.Trim();
        return trimmed.Length <= 240 ? trimmed : trimmed[..240];
    }

    private static bool TryGetNestedErrorMessage(JsonElement root, out string message)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.String && error.GetString() is { Length: > 0 } str)
            {
                message = str;
                return true;
            }
            if (error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var msgEl)
                && msgEl.ValueKind == JsonValueKind.String
                && msgEl.GetString() is { Length: > 0 } msg)
            {
                message = msg;
                return true;
            }
        }

        message = "";
        return false;
    }

    private static long? TryGetInt64(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var val)
            ? val
            : null;
}
