using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Octopus.Remote.Relay;

/// <summary>Zero-plaintext mobile push token &amp; preference registration payload (<c>PUT /v1/devices/me/push-token</c>).</summary>
public sealed class PushTokenRegistrationPayload
{
    public string Provider { get; set; } = "";
    public string Token { get; set; } = "";
    public string? LiveActivityToken { get; set; }
    public bool Sandbox { get; set; }
    public string? Locale { get; set; }
    public string NotificationTier { get; set; } = "all";
    public bool NotifyApprovals { get; set; } = true;
    public bool NotifyCompleted { get; set; } = true;
    public bool NotifyFailed { get; set; } = true;
    public bool QuietHoursEnabled { get; set; }
    public int QuietHoursStartHour { get; set; } = 23;
    public int QuietHoursEndHour { get; set; } = 8;
    public int TimezoneOffsetMinutes { get; set; }
    public List<string>? MutedHostIds { get; set; }
}

/// <summary>Response from <c>GET/PUT /v1/devices/me/push-status</c>.</summary>
public sealed record PushStatusResult(bool Registered, string? Provider, IReadOnlyList<string> ProvidersConfigured);

/// <summary>Strictly zero-plaintext host status/approval notification event (<c>POST /v1/hosts/me/events/notify</c>).</summary>
public sealed class HostNotifyEventPayload
{
    public string EventKind { get; set; } = "";
    public string HostName { get; set; } = "";
    public string? Risk { get; set; }
    public int RunningCount { get; set; }
    public int PendingApprovalCount { get; set; }
    public int ErrorCount { get; set; }
    public string? ProjectId { get; set; }
    public string? ItemId { get; set; }
    public string? EntryId { get; set; }
}

/// <summary>Response from <c>POST /v1/hosts/me/events/notify</c>.</summary>
public sealed record HostNotifyEventResult(int Delivered, int Skipped, bool ProvidersConfigured);

/// <summary>NativeAOT-safe HTTP client for <c>Octopus-Server</c> zero-plaintext mobile push endpoints (Phase 5 Step 5B).</summary>
public static class RelayPushClient
{
    private static readonly Lazy<HttpClient> HttpClientLazy = new(static () => new HttpClient(RelayHttp.CreateHandler())
    {
        Timeout = TimeSpan.FromSeconds(15),
    });

    private static HttpClient Http => HttpClientLazy.Value;

    public static async Task<PushStatusResult?> RegisterPushTokenAsync(
        RelayEndpoint relay,
        PushTokenRegistrationPayload payload,
        CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, PushClientJsonContext.Default.PushTokenRegistrationPayload);
        var (status, bytes) = await SendAsync(HttpMethod.Put, relay, "v1/devices/me/push-token", body, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound) return null;
        ThrowOnFailure(status, bytes, "register push token");
        var parsed = Parse(bytes, PushClientJsonContext.Default.PushStatusWireResponse);
        return parsed is null ? null : new PushStatusResult(parsed.Registered, parsed.Provider, parsed.ProvidersConfigured ?? []);
    }

    public static async Task DeletePushTokenAsync(RelayEndpoint relay, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Delete, relay, "v1/devices/me/push-token", null, cancellationToken).ConfigureAwait(false);
        if (status is HttpStatusCode.NotFound or HttpStatusCode.NoContent or HttpStatusCode.OK) return;
        ThrowOnFailure(status, bytes, "delete push token");
    }

    public static async Task<PushStatusResult?> GetPushStatusAsync(RelayEndpoint relay, CancellationToken cancellationToken = default)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, "v1/devices/me/push-status", null, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound) return null;
        ThrowOnFailure(status, bytes, "query push status");
        var parsed = Parse(bytes, PushClientJsonContext.Default.PushStatusWireResponse);
        return parsed is null ? null : new PushStatusResult(parsed.Registered, parsed.Provider, parsed.ProvidersConfigured ?? []);
    }

    public static async Task<HostNotifyEventResult?> SendHostEventAsync(
        RelayEndpoint relay,
        HostNotifyEventPayload payload,
        CancellationToken cancellationToken = default)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, PushClientJsonContext.Default.HostNotifyEventPayload);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, "v1/hosts/me/events/notify", body, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound) return null;
        ThrowOnFailure(status, bytes, "dispatch host notification event");
        var parsed = Parse(bytes, PushClientJsonContext.Default.HostNotifyWireResponse);
        return parsed is null ? null : new HostNotifyEventResult(parsed.Delivered, parsed.Skipped, parsed.ProvidersConfigured);
    }

    private static async Task<(HttpStatusCode Status, byte[] Body)> SendAsync(
        HttpMethod method,
        RelayEndpoint relay,
        string relativePath,
        byte[]? jsonBody,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, relay.Http(relativePath));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(relay.Token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", relay.Token);
        }
        if (jsonBody is not null)
        {
            request.Content = new ByteArrayContent(jsonBody);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        return (response.StatusCode, bytes);
    }

    private static void ThrowOnFailure(HttpStatusCode status, byte[] bytes, string action)
    {
        if ((int)status is >= 200 and < 300) return;
        var failure = status switch
        {
            HttpStatusCode.Unauthorized => RelayFailure.Unauthorized,
            HttpStatusCode.TooManyRequests => RelayFailure.Busy,
            _ => RelayFailure.Protocol,
        };
        throw new RelayException(failure, $"Failed to {action} (HTTP {(int)status}).");
    }

    private static T? Parse<T>(byte[] bytes, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) where T : class
    {
        if (bytes.Length == 0) return null;
        try
        {
            return JsonSerializer.Deserialize(bytes, typeInfo);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

internal sealed class PushStatusWireResponse
{
    public bool Registered { get; set; }
    public string? Provider { get; set; }
    public List<string>? ProvidersConfigured { get; set; }
}

internal sealed class HostNotifyWireResponse
{
    public int Delivered { get; set; }
    public int Skipped { get; set; }
    public bool ProvidersConfigured { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PushTokenRegistrationPayload))]
[JsonSerializable(typeof(HostNotifyEventPayload))]
[JsonSerializable(typeof(PushStatusWireResponse))]
[JsonSerializable(typeof(HostNotifyWireResponse))]
internal sealed partial class PushClientJsonContext : JsonSerializerContext;
