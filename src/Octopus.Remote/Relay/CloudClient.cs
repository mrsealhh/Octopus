using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Octopus.Remote.Relay;

public sealed record CloudPlanInfo(
    string Id,
    string Name,
    int CpuMilli,
    int MemoryMb,
    int DiskGb,
    int TrafficGb,
    int? IdleMinutes,
    bool PublicPreview,
    string Pool,
    int PriceCents,
    string Currency,
    string Period,
    int MaxMachines,
    bool Available);

public sealed record CloudUsageInfo(
    string Period,
    long RxBytes,
    long TxBytes,
    long TotalTrafficBytes,
    long TrafficLimitBytes,
    double CpuSeconds,
    long DiskPeakBytes,
    long DiskLimitBytes,
    DateTimeOffset UpdatedAt);

public sealed record CloudMachineInfo(
    string Id,
    string Name,
    string PlanId,
    string? DeviceId,
    string? SandboxId,
    string PreviewSlug,
    string State,
    string Stage,
    bool Online,
    bool Throttled,
    bool AgentBusy,
    string ImageVersion,
    string? LastError,
    CloudPlanInfo Plan,
    CloudUsageInfo Usage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastActiveAt,
    DateTimeOffset? LastInputAt,
    bool UpdateAvailable = false,
    string? UpdateMode = null,
    string? CurrentVersion = null,
    string? LatestVersion = null,
    string? HostVersion = null,
    string? LatestHostVersion = null,
    bool HotUpdateSupported = false,
    string? BaseImageVersion = null,
    string? LatestBaseImageVersion = null,
    string? UpdateState = null,
    string? UpdateTargetVersion = null,
    string? UpdateError = null);

public sealed record CloudDefaultBotConfigInfo(
    string AgentId,
    string Surface,
    string Model,
    DateTimeOffset? UpdatedAt = null,
    string? UpdatedBy = null)
{
    public const string DefaultAgentId = "claude";
    public const string DefaultSurface = "gui";
    public const string DefaultModel = "deepseek-v4.1-flash";

    public static readonly CloudDefaultBotConfigInfo Default = new(DefaultAgentId, DefaultSurface, DefaultModel);

    public bool IsGui => !string.Equals(Surface, "terminal", StringComparison.OrdinalIgnoreCase);
}

public sealed record CloudPlansResult(bool Enabled, IReadOnlyList<CloudPlanInfo> Plans);

public sealed record CloudMachinesResult(bool Enabled, IReadOnlyList<CloudMachineInfo> Machines, CloudDefaultBotConfigInfo? DefaultBot = null);

public sealed record CloudPreviewInfo(string MachineId, int Port, string Url, string? HostOrPath, DateTimeOffset? ExpiresAt);

/// <summary>Client for Octopus Cloud management endpoints (<c>/v1/cloud/*</c>, design/cloud/01 §12.2).</summary>
public static class RelayCloudClient
{
    private static readonly Lazy<HttpClient> HttpClientLazy = new(static () => new HttpClient(RelayHttp.CreateHandler())
    {
        Timeout = TimeSpan.FromSeconds(30),
    });

    private static HttpClient Http => HttpClientLazy.Value;

    public static async Task<CloudPlansResult?> GetPlansAsync(RelayEndpoint relay, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, "v1/cloud/plans", null, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound) return null;
        ThrowOnFailure(status, bytes, "list cloud plans");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudPlansResponse);
        return parsed is null
            ? throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud plans response.")
            : new CloudPlansResult(parsed.Enabled, [.. (parsed.Plans ?? []).Select(ToPlan)]);
    }

    private sealed record CachedDefaultBotEntry(CloudDefaultBotConfigInfo Config, string? ETag, DateTimeOffset ExpiresAt);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedDefaultBotEntry> DefaultBotCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan DefaultBotCacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Fetches the administrator-configured Cloud default Bot config (<c>/v1/cloud/default-bot-config</c>)
    /// using an in-memory TTL cache plus HTTP <c>If-None-Match</c>/<c>304 Not Modified</c> revalidation.
    /// </summary>
    public static async Task<CloudDefaultBotConfigInfo> GetDefaultBotConfigAsync(RelayEndpoint relay, CancellationToken cancellationToken = default)
    {
        var uri = relay.Http("v1/cloud/default-bot-config");
        var cacheKey = uri.GetLeftPart(UriPartial.Authority);
        var now = DateTimeOffset.UtcNow;
        if (DefaultBotCache.TryGetValue(cacheKey, out var cached) && now < cached.ExpiresAt)
        {
            return cached.Config;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(relay.Token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", relay.Token);
        }
        if (cached?.ETag is { Length: > 0 } etag)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        try
        {
            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null)
            {
                var refreshed = cached with { ExpiresAt = DateTimeOffset.UtcNow + DefaultBotCacheTtl };
                DefaultBotCache[cacheKey] = refreshed;
                return refreshed.Config;
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return cached?.Config ?? CloudDefaultBotConfigInfo.Default;
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            ThrowOnFailure(response.StatusCode, bytes, "fetch cloud default bot config");
            var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudDefaultBotConfigPayload);
            var resolved = ToDefaultBotConfig(parsed) ?? CloudDefaultBotConfigInfo.Default;
            var responseEtag = response.Headers.ETag?.Tag;
            DefaultBotCache[cacheKey] = new CachedDefaultBotEntry(resolved, responseEtag, DateTimeOffset.UtcNow + DefaultBotCacheTtl);
            return resolved;
        }
        catch (HttpRequestException) when (cached is not null)
        {
            return cached.Config;
        }
    }

    public static async Task<CloudMachinesResult?> ListMachinesAsync(RelayEndpoint relay, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, "v1/cloud/machines", null, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound) return null;
        ThrowOnFailure(status, bytes, "list cloud machines");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudMachinesResponse)
            ?? throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud machines response.");
        var defaultBot = ToDefaultBotConfig(parsed.DefaultBot);
        if (defaultBot is not null)
        {
            var cacheKey = relay.Http("v1/cloud/machines").GetLeftPart(UriPartial.Authority);
            DefaultBotCache[cacheKey] = new CachedDefaultBotEntry(defaultBot, null, DateTimeOffset.UtcNow + DefaultBotCacheTtl);
        }
        return new CloudMachinesResult(parsed.Enabled, [.. (parsed.Machines ?? []).Select(ToMachine)], defaultBot);
    }

    public static async Task<CloudMachineInfo> CreateMachineAsync(RelayEndpoint relay, string? name = null, string? planId = null, string? region = null, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new CreateCloudMachinePayload { Name = name, PlanId = planId, Region = region }, CloudClientJsonContext.Default.CreateCloudMachinePayload);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, "v1/cloud/machines", body, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "provision cloud machine");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudMachineEnvelopeResponse);
        return parsed?.Machine is { } m ? ToMachine(m) : throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud machine response.");
    }

    public static async Task<CloudMachineInfo> GetMachineAsync(RelayEndpoint relay, string machineId, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/cloud/machines/{Uri.EscapeDataString(machineId)}", null, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "get cloud machine");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudMachineEnvelopeResponse);
        return parsed?.Machine is { } m ? ToMachine(m) : throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud machine response.");
    }

    public static async Task<CloudMachineInfo> StartMachineAsync(RelayEndpoint relay, string machineId, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/cloud/machines/{Uri.EscapeDataString(machineId)}/start", "{}"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "start cloud machine");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudMachineEnvelopeResponse);
        return parsed?.Machine is { } m ? ToMachine(m) : throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud machine response.");
    }

    public static async Task<CloudMachineInfo> StopMachineAsync(RelayEndpoint relay, string machineId, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/cloud/machines/{Uri.EscapeDataString(machineId)}/stop", "{}"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "stop cloud machine");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudMachineEnvelopeResponse);
        return parsed?.Machine is { } m ? ToMachine(m) : throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud machine response.");
    }

    public static async Task<CloudMachineInfo> UpdateMachineAsync(RelayEndpoint relay, string machineId, string? mode = null, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new UpdateCloudMachinePayload { Mode = mode }, CloudClientJsonContext.Default.UpdateCloudMachinePayload);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/cloud/machines/{Uri.EscapeDataString(machineId)}/update", body, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "update cloud machine");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudMachineEnvelopeResponse);
        return parsed?.Machine is { } m ? ToMachine(m) : throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud machine response.");
    }

    public static async Task<CloudMachineInfo> ResetMachineAsync(RelayEndpoint relay, string machineId, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/cloud/machines/{Uri.EscapeDataString(machineId)}/reset", "{}"u8.ToArray(), cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "reset cloud machine");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudMachineEnvelopeResponse);
        return parsed?.Machine is { } m ? ToMachine(m) : throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud machine response.");
    }

    public static async Task DeleteMachineAsync(RelayEndpoint relay, string machineId, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Delete, relay, $"v1/cloud/machines/{Uri.EscapeDataString(machineId)}", null, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.NoContent) return;
        ThrowOnFailure(status, bytes, "delete cloud machine");
    }

    public static async Task<CloudPreviewInfo> CreatePreviewAsync(RelayEndpoint relay, string machineId, int port, CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new CreateCloudPreviewPayload { Port = port }, CloudClientJsonContext.Default.CreateCloudPreviewPayload);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/cloud/machines/{Uri.EscapeDataString(machineId)}/previews", body, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "create cloud preview");
        var parsed = Parse(bytes, CloudClientJsonContext.Default.CloudPreviewResponse);
        return parsed is { Url.Length: > 0 }
            ? new CloudPreviewInfo(parsed.MachineId ?? machineId, parsed.Port > 0 ? parsed.Port : port, parsed.Url!, parsed.HostOrPath, parsed.ExpiresAt)
            : throw new RelayException(RelayFailure.Protocol, "The relay returned an invalid cloud preview response.");
    }

    private static async Task<(HttpStatusCode Status, byte[] Body)> SendAsync(HttpMethod method, RelayEndpoint relay, string path, byte[]? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, relay.Http(path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", relay.Token);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
        }

        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var bytes = response.Content.Headers.ContentLength > 256 * 1024
                ? []
                : await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return (response.StatusCode, bytes);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new RelayException(RelayFailure.Unreachable, e is OperationCanceledException ? "The relay did not answer in time." : $"The relay cannot be reached: {RelayHttp.DescribeError(e)}", e);
        }
    }

    private static void ThrowOnFailure(HttpStatusCode status, byte[] bytes, string action)
    {
        if ((int)status is >= 200 and < 300) return;
        var error = Parse(bytes, CloudClientJsonContext.Default.CloudErrorResponse);
        var message = !string.IsNullOrWhiteSpace(error?.Detail)
            ? error.Detail!
            : !string.IsNullOrWhiteSpace(error?.Error)
                ? error.Error!
                : $"The relay answered {(int)status} while attempting to {action}.";

        throw status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new RelayException(RelayFailure.Unauthorized, message),
            HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => new RelayException(RelayFailure.Busy, message),
            HttpStatusCode.NotFound => new RelayException(RelayFailure.HostOffline, message),
            _ => new RelayException(RelayFailure.Protocol, message),
        };
    }

    private static T? Parse<T>(byte[] bytes, JsonTypeInfo<T> type) where T : class
    {
        if (bytes.Length == 0) return null;
        try { return JsonSerializer.Deserialize(bytes, type); }
        catch (JsonException) { return null; }
    }

    private static CloudPlanInfo ToPlan(CloudPlanPayload p) => new(
        p.Id ?? "free",
        p.Name ?? "Free",
        p.CpuMilli,
        p.MemoryMb,
        p.DiskGb,
        p.TrafficGb,
        p.IdleMinutes,
        p.PublicPreview,
        p.Pool ?? "free",
        p.PriceCents,
        p.Currency ?? "USD",
        p.Period ?? "month",
        p.MaxMachines,
        p.Available);

    private static CloudDefaultBotConfigInfo? ToDefaultBotConfig(CloudDefaultBotConfigPayload? p)
    {
        if (p is null || string.IsNullOrWhiteSpace(p.AgentId) || string.IsNullOrWhiteSpace(p.Model)) return null;
        var surface = string.Equals(p.Surface?.Trim(), "terminal", StringComparison.OrdinalIgnoreCase)
            ? "terminal"
            : CloudDefaultBotConfigInfo.DefaultSurface;
        return new CloudDefaultBotConfigInfo(p.AgentId.Trim(), surface, p.Model.Trim(), p.UpdatedAt, p.UpdatedBy);
    }

    private static CloudUsageInfo ToUsage(CloudUsagePayload? u) => u is null
        ? new CloudUsageInfo("", 0, 0, 0, 0, 0, 0, 0, DateTimeOffset.UtcNow)
        : new CloudUsageInfo(u.Period ?? "", u.RxBytes, u.TxBytes, u.TotalTrafficBytes, u.TrafficLimitBytes, u.CpuSeconds, u.DiskPeakBytes, u.DiskLimitBytes, u.UpdatedAt);

    private static CloudMachineInfo ToMachine(CloudMachinePayload m) => new(
        m.Id ?? "",
        m.Name ?? "Octopus Cloud",
        m.PlanId ?? "free",
        m.DeviceId,
        m.SandboxId,
        m.PreviewSlug ?? "",
        m.State ?? "",
        m.Stage ?? "",
        m.Online,
        m.Throttled,
        m.AgentBusy,
        m.ImageVersion ?? "",
        m.LastError,
        m.Plan is not null ? ToPlan(m.Plan) : new CloudPlanInfo(m.PlanId ?? "free", "Free", 2000, 4096, 20, 100, 30, false, "free", 0, "USD", "month", 1, true),
        ToUsage(m.Usage),
        m.CreatedAt,
        m.UpdatedAt,
        m.LastActiveAt,
        m.LastInputAt,
        m.UpdateAvailable,
        m.UpdateMode,
        m.CurrentVersion,
        m.LatestVersion,
        m.HostVersion,
        m.LatestHostVersion,
        m.HotUpdateSupported,
        m.BaseImageVersion,
        m.LatestBaseImageVersion,
        m.UpdateState,
        m.UpdateTargetVersion,
        m.UpdateError);
}

internal sealed class CreateCloudMachinePayload
{
    public string? Name { get; set; }
    public string? PlanId { get; set; }
    public string? Region { get; set; }
}

internal sealed class UpdateCloudMachinePayload
{
    public string? Mode { get; set; }
}

internal sealed class CloudErrorResponse
{
    public string? Error { get; set; }
    public string? Detail { get; set; }
}

internal sealed class CloudPlanPayload
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public int CpuMilli { get; set; }
    public int MemoryMb { get; set; }
    public int DiskGb { get; set; }
    public int TrafficGb { get; set; }
    public int? IdleMinutes { get; set; }
    public bool PublicPreview { get; set; }
    public string? Pool { get; set; }
    public int PriceCents { get; set; }
    public string? Currency { get; set; }
    public string? Period { get; set; }
    public int MaxMachines { get; set; }
    public bool Available { get; set; }
}

internal sealed class CloudUsagePayload
{
    public string? Period { get; set; }
    public long RxBytes { get; set; }
    public long TxBytes { get; set; }
    public long TotalTrafficBytes { get; set; }
    public long TrafficLimitBytes { get; set; }
    public double CpuSeconds { get; set; }
    public long DiskPeakBytes { get; set; }
    public long DiskLimitBytes { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class CloudMachinePayload
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? PlanId { get; set; }
    public string? DeviceId { get; set; }
    public string? SandboxId { get; set; }
    public string? PreviewSlug { get; set; }
    public string? State { get; set; }
    public string? Stage { get; set; }
    public bool Online { get; set; }
    public bool Throttled { get; set; }
    public bool AgentBusy { get; set; }
    public string? ImageVersion { get; set; }
    public string? LastError { get; set; }
    public CloudPlanPayload? Plan { get; set; }
    public CloudUsagePayload? Usage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastActiveAt { get; set; }
    public DateTimeOffset? LastInputAt { get; set; }
    public bool UpdateAvailable { get; set; }
    public string? UpdateMode { get; set; }
    public string? CurrentVersion { get; set; }
    public string? LatestVersion { get; set; }
    public string? HostVersion { get; set; }
    public string? LatestHostVersion { get; set; }
    public bool HotUpdateSupported { get; set; }
    public string? BaseImageVersion { get; set; }
    public string? LatestBaseImageVersion { get; set; }
    public string? UpdateState { get; set; }
    public string? UpdateTargetVersion { get; set; }
    public string? UpdateError { get; set; }
}

internal sealed class CloudPlansResponse
{
    public bool Enabled { get; set; }
    public List<CloudPlanPayload>? Plans { get; set; }
}

internal sealed class CloudDefaultBotConfigPayload
{
    public string? AgentId { get; set; }
    public string? Surface { get; set; }
    public string? Model { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

internal sealed class CloudMachinesResponse
{
    public bool Enabled { get; set; }
    public List<CloudMachinePayload>? Machines { get; set; }
    public CloudDefaultBotConfigPayload? DefaultBot { get; set; }
}

internal sealed class CloudMachineEnvelopeResponse
{
    public CloudMachinePayload? Machine { get; set; }
}

internal sealed class CreateCloudPreviewPayload
{
    public int Port { get; set; }
}

internal sealed class CloudPreviewResponse
{
    public string? MachineId { get; set; }
    public int Port { get; set; }
    public string? Url { get; set; }
    public string? HostOrPath { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CreateCloudMachinePayload))]
[JsonSerializable(typeof(UpdateCloudMachinePayload))]
[JsonSerializable(typeof(CreateCloudPreviewPayload))]
[JsonSerializable(typeof(CloudErrorResponse))]
[JsonSerializable(typeof(CloudDefaultBotConfigPayload))]
[JsonSerializable(typeof(CloudPlansResponse))]
[JsonSerializable(typeof(CloudMachinesResponse))]
[JsonSerializable(typeof(CloudMachineEnvelopeResponse))]
[JsonSerializable(typeof(CloudPreviewResponse))]
internal sealed partial class CloudClientJsonContext : JsonSerializerContext;
