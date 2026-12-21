using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Octopus.Remote.Relay;

public sealed record TeamSummaryInfo(
    string Id,
    string Name,
    string? Slug,
    string Role,
    string? Plan,
    int? MemberCount,
    DateTimeOffset? CreatedAt);

public sealed record TeamConfigInfo(
    string TeamId,
    long Version,
    string? TeamConfigJson,
    string? EnforcedPolicyJson,
    string? EnforcedPolicyHash,
    DateTimeOffset? UpdatedAt);

public sealed record TeamCloudMachineInfo(
    string Id,
    string? TeamId,
    string Name,
    string? Region,
    string State,
    bool Online,
    string? DeviceId,
    string AccessLevel,
    string? PlanId,
    string? ImageVersion,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

public sealed record TeamUsageDailyRollupInfo(
    string Day,
    string? AccountId,
    string? DisplayName,
    string? Model,
    long RequestCount,
    long InputTokens,
    long OutputTokens,
    long CachedTokens,
    long TotalTokens,
    double CostUsd);

public sealed record TeamUsageRequestInfo(
    string? Id,
    string? AccountId,
    string? DisplayName,
    string? Model,
    string? AgentId,
    string? MachineId,
    long InputTokens,
    long OutputTokens,
    double CostUsd,
    string? Status,
    DateTimeOffset? CreatedAt);

public sealed record TeamUsageInfo(
    string FromDay,
    string ToDay,
    IReadOnlyList<TeamUsageDailyRollupInfo> DailyRollups,
    IReadOnlyList<TeamUsageRequestInfo> RecentRequests);

public sealed record TeamAuditEventInfo(
    string Id,
    string? TeamId,
    string Action,
    string? ActorAccountId,
    string? ActorName,
    string? TargetType,
    string? TargetId,
    string? Summary,
    string? DetailJson,
    DateTimeOffset? CreatedAt);

/// <summary>
/// NativeAOT-compatible HTTP client for <c>Octopus-Server</c> Team API endpoints (<c>/v1/teams/*</c>).
/// Shared by <c>Octopus.Host</c> (config/policy sync) and <c>Octopus.Cli</c> (<c>octopus team</c>).
/// </summary>
public static partial class RelayTeamClient
{
    private const int MaxResponseBytes = 2 * 1024 * 1024;

    private static readonly Lazy<HttpClient> HttpClientLazy = new(static () => new HttpClient(RelayHttp.CreateHandler())
    {
        Timeout = TimeSpan.FromSeconds(30),
    });

    private static HttpClient DefaultHttp => HttpClientLazy.Value;

    public static async Task<IReadOnlyList<TeamSummaryInfo>> ListTeamsAsync(
        RelayEndpoint relay,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, "v1/teams", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list teams");
        var parsed = Parse(bytes, TeamClientJsonContext.Default.TeamListWireResponse)
            ?? throw new RelayException(RelayFailure.Protocol, "The server returned an invalid teams response.");
        return [.. (parsed.Teams ?? []).Select(ToTeamSummary)];
    }

    public static async Task<TeamConfigInfo> GetTeamConfigAsync(
        RelayEndpoint relay,
        string teamId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/config", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "fetch team config");
        var parsed = Parse(bytes, TeamClientJsonContext.Default.TeamConfigWireResponse)
            ?? throw new RelayException(RelayFailure.Protocol, "The server returned an invalid team config response.");
        return new TeamConfigInfo(
            TeamId: string.IsNullOrWhiteSpace(parsed.TeamId) ? id : parsed.TeamId.Trim(),
            Version: parsed.Version,
            TeamConfigJson: parsed.TeamConfigJson,
            EnforcedPolicyJson: parsed.EnforcedPolicyJson,
            EnforcedPolicyHash: parsed.EnforcedPolicyHash,
            UpdatedAt: parsed.UpdatedAt);
    }

    public static async Task<IReadOnlyList<TeamCloudMachineInfo>> ListCloudMachinesAsync(
        RelayEndpoint relay,
        string teamId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/cloud/machines", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "list team cloud machines");
        var parsed = Parse(bytes, TeamClientJsonContext.Default.TeamCloudMachinesWireResponse)
            ?? throw new RelayException(RelayFailure.Protocol, "The server returned an invalid team cloud machines response.");
        return [.. (parsed.Machines ?? []).Select(m => ToCloudMachine(m, id))];
    }

    public static async Task<TeamCloudMachineInfo> CreateCloudMachineAsync(
        RelayEndpoint relay,
        string teamId,
        string name,
        string? region = null,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var payload = new CreateTeamCloudMachineWireRequest
        {
            Name = name,
            Region = string.IsNullOrWhiteSpace(region) ? null : region.Trim(),
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, TeamClientJsonContext.Default.CreateTeamCloudMachineWireRequest);
        var (status, bytes) = await SendAsync(HttpMethod.Post, relay, $"v1/teams/{Uri.EscapeDataString(id)}/cloud/machines", body, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "create team cloud machine");

        var envelope = Parse(bytes, TeamClientJsonContext.Default.TeamCloudMachineEnvelopeWireResponse);
        if (envelope?.Machine is { } wrapped && !string.IsNullOrWhiteSpace(wrapped.Id))
        {
            return ToCloudMachine(wrapped, id);
        }

        var direct = Parse(bytes, TeamClientJsonContext.Default.TeamCloudMachineWireItem);
        if (direct is not null && !string.IsNullOrWhiteSpace(direct.Id))
        {
            return ToCloudMachine(direct, id);
        }

        throw new RelayException(RelayFailure.Protocol, "The server returned an invalid team cloud machine response.");
    }

    public static async Task DeleteCloudMachineAsync(
        RelayEndpoint relay,
        string teamId,
        string machineId,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var mId = ValidateId(machineId, nameof(machineId));
        var (status, bytes) = await SendAsync(HttpMethod.Delete, relay, $"v1/teams/{Uri.EscapeDataString(id)}/cloud/machines/{Uri.EscapeDataString(mId)}", null, httpClient, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.NoContent) return;
        ThrowOnFailure(status, bytes, "delete team cloud machine");
    }

    public static async Task<TeamUsageInfo> GetUsageAsync(
        RelayEndpoint relay,
        string teamId,
        int days = 7,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var clampedDays = Math.Clamp(days, 1, 365);
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/usage?days={clampedDays}", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "fetch team usage");
        var parsed = Parse(bytes, TeamClientJsonContext.Default.TeamUsageWireResponse)
            ?? throw new RelayException(RelayFailure.Protocol, "The server returned an invalid team usage response.");
        return new TeamUsageInfo(
            FromDay: parsed.FromDay ?? "",
            ToDay: parsed.ToDay ?? "",
            DailyRollups: [.. (parsed.DailyRollups ?? []).Select(ToUsageRollup)],
            RecentRequests: [.. (parsed.RecentRequests ?? []).Select(ToUsageRequest)]);
    }

    public static async Task<IReadOnlyList<TeamAuditEventInfo>> GetAuditEventsAsync(
        RelayEndpoint relay,
        string teamId,
        int limit = 50,
        CancellationToken cancellationToken = default,
        HttpClient? httpClient = null)
    {
        var id = ValidateId(teamId, nameof(teamId));
        var clampedLimit = Math.Clamp(limit, 1, 500);
        var (status, bytes) = await SendAsync(HttpMethod.Get, relay, $"v1/teams/{Uri.EscapeDataString(id)}/audit?limit={clampedLimit}", null, httpClient, cancellationToken).ConfigureAwait(false);
        ThrowOnFailure(status, bytes, "fetch team audit log");
        var parsed = Parse(bytes, TeamClientJsonContext.Default.TeamAuditWireResponse)
            ?? throw new RelayException(RelayFailure.Protocol, "The server returned an invalid team audit response.");
        return [.. (parsed.Events ?? []).Select(e => ToAuditEvent(e, id))];
    }

    private static string ValidateId(string value, string paramName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("Identifier is required.", paramName)
            : value.Trim();

    private static TeamSummaryInfo ToTeamSummary(TeamSummaryWireItem item) => new(
        Id: !string.IsNullOrWhiteSpace(item.Id) ? item.Id.Trim() : (item.TeamId?.Trim() ?? ""),
        Name: string.IsNullOrWhiteSpace(item.Name) ? (item.Slug ?? item.Id ?? "") : item.Name.Trim(),
        Slug: string.IsNullOrWhiteSpace(item.Slug) ? null : item.Slug.Trim(),
        Role: !string.IsNullOrWhiteSpace(item.RoleKey)
            ? item.RoleKey.Trim()
            : !string.IsNullOrWhiteSpace(item.RoleName)
                ? item.RoleName.Trim()
                : !string.IsNullOrWhiteSpace(item.Role)
                    ? item.Role.Trim()
                    : "member",
        Plan: !string.IsNullOrWhiteSpace(item.PlanId)
            ? item.PlanId.Trim()
            : !string.IsNullOrWhiteSpace(item.Plan)
                ? item.Plan.Trim()
                : item.PlanTier?.Trim(),
        MemberCount: item.MemberCount,
        CreatedAt: item.CreatedAt);

    private static TeamCloudMachineInfo ToCloudMachine(TeamCloudMachineWireItem item, string fallbackTeamId)
    {
        var accessLevel = !string.IsNullOrWhiteSpace(item.AccessLevel)
            ? item.AccessLevel.Trim()
            : !string.IsNullOrWhiteSpace(item.MyAccessLevel)
                ? item.MyAccessLevel.Trim()
                : !string.IsNullOrWhiteSpace(item.EffectiveAccessLevel)
                    ? item.EffectiveAccessLevel.Trim()
                    : !string.IsNullOrWhiteSpace(item.DefaultAccessLevel)
                        ? item.DefaultAccessLevel.Trim()
                        : "viewer";
        return new TeamCloudMachineInfo(
            Id: item.Id?.Trim() ?? "",
            TeamId: string.IsNullOrWhiteSpace(item.TeamId) ? fallbackTeamId : item.TeamId.Trim(),
            Name: string.IsNullOrWhiteSpace(item.Name) ? (item.Id ?? "") : item.Name.Trim(),
            Region: string.IsNullOrWhiteSpace(item.Region) ? null : item.Region.Trim(),
            State: string.IsNullOrWhiteSpace(item.State) ? "unknown" : item.State.Trim(),
            Online: item.Online,
            DeviceId: string.IsNullOrWhiteSpace(item.DeviceId) ? null : item.DeviceId.Trim(),
            AccessLevel: accessLevel,
            PlanId: string.IsNullOrWhiteSpace(item.PlanId) ? null : item.PlanId.Trim(),
            ImageVersion: string.IsNullOrWhiteSpace(item.ImageVersion) ? null : item.ImageVersion.Trim(),
            CreatedAt: item.CreatedAt,
            UpdatedAt: item.UpdatedAt);
    }

    private static TeamUsageDailyRollupInfo ToUsageRollup(TeamUsageRollupWireItem item)
    {
        var total = item.TotalTokens > 0 ? item.TotalTokens : item.InputTokens + item.OutputTokens;
        var costUsd = ResolveCostUsd(item.CostUsd, item.CostMicros, item.CostCents);
        var day = !string.IsNullOrWhiteSpace(item.BillingDay)
            ? item.BillingDay.Trim()
            : (item.Day?.Trim() ?? "");
        return new TeamUsageDailyRollupInfo(
            Day: day,
            AccountId: string.IsNullOrWhiteSpace(item.AccountId) ? null : item.AccountId.Trim(),
            DisplayName: string.IsNullOrWhiteSpace(item.DisplayName) ? null : item.DisplayName.Trim(),
            Model: string.IsNullOrWhiteSpace(item.Model) ? null : item.Model.Trim(),
            RequestCount: item.RequestCount,
            InputTokens: item.InputTokens,
            OutputTokens: item.OutputTokens,
            CachedTokens: item.CachedTokens,
            TotalTokens: total,
            CostUsd: costUsd);
    }

    private static TeamUsageRequestInfo ToUsageRequest(TeamUsageRequestWireItem item) => new(
        Id: ExtractIdString(item.Id),
        AccountId: string.IsNullOrWhiteSpace(item.AccountId) ? null : item.AccountId.Trim(),
        DisplayName: string.IsNullOrWhiteSpace(item.DisplayName) ? null : item.DisplayName.Trim(),
        Model: string.IsNullOrWhiteSpace(item.Model) ? null : item.Model.Trim(),
        AgentId: string.IsNullOrWhiteSpace(item.AgentId) ? null : item.AgentId.Trim(),
        MachineId: string.IsNullOrWhiteSpace(item.MachineId) ? null : item.MachineId.Trim(),
        InputTokens: item.InputTokens,
        OutputTokens: item.OutputTokens,
        CostUsd: ResolveCostUsd(item.CostUsd, item.CostMicros, item.CostCents),
        Status: string.IsNullOrWhiteSpace(item.Status) ? null : item.Status.Trim(),
        CreatedAt: item.CreatedAt);

    private static TeamAuditEventInfo ToAuditEvent(TeamAuditEventWireItem item, string fallbackTeamId) => new(
        Id: ExtractIdString(item.Id) ?? "",
        TeamId: string.IsNullOrWhiteSpace(item.TeamId) ? fallbackTeamId : item.TeamId.Trim(),
        Action: item.Action?.Trim() ?? "",
        ActorAccountId: string.IsNullOrWhiteSpace(item.ActorAccountId) ? null : item.ActorAccountId.Trim(),
        ActorName: !string.IsNullOrWhiteSpace(item.ActorDisplayName)
            ? item.ActorDisplayName.Trim()
            : string.IsNullOrWhiteSpace(item.ActorName) ? null : item.ActorName.Trim(),
        TargetType: !string.IsNullOrWhiteSpace(item.ResourceType)
            ? item.ResourceType.Trim()
            : string.IsNullOrWhiteSpace(item.TargetType) ? null : item.TargetType.Trim(),
        TargetId: !string.IsNullOrWhiteSpace(item.ResourceId)
            ? item.ResourceId.Trim()
            : string.IsNullOrWhiteSpace(item.TargetId) ? null : item.TargetId.Trim(),
        Summary: !string.IsNullOrWhiteSpace(item.Summary)
            ? item.Summary.Trim()
            : string.IsNullOrWhiteSpace(item.Outcome) ? null : item.Outcome.Trim(),
        DetailJson: string.IsNullOrWhiteSpace(item.DetailJson) ? null : item.DetailJson,
        CreatedAt: item.CreatedAt);

    private static string? ExtractIdString(JsonElement? element)
    {
        if (element is not { } el) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(el.GetString()) ? null : el.GetString()!.Trim(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null,
        };
    }

    private static double ResolveCostUsd(double? costUsd, long? costMicros, long? costCents)
    {
        if (costUsd is { } usd && usd != 0) return usd;
        if (costMicros is { } micros && micros != 0) return micros / 1_000_000.0;
        if (costCents is { } cents && cents != 0) return cents / 100.0;
        return costUsd ?? 0.0;
    }

    private static async Task<(HttpStatusCode Status, byte[] Body)> SendAsync(
        HttpMethod method,
        RelayEndpoint relay,
        string path,
        byte[]? body,
        HttpClient? httpClient,
        CancellationToken cancellationToken)
    {
        var http = httpClient ?? DefaultHttp;
        using var request = new HttpRequestMessage(method, relay.Http(path));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(relay.Token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", relay.Token);
        }
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
        }

        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
            {
                throw new RelayException(RelayFailure.Protocol, "The server returned a response that exceeded the 2 MiB limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + read > MaxResponseBytes)
                {
                    throw new RelayException(RelayFailure.Protocol, "The server returned a response that exceeded the 2 MiB limit.");
                }
                ms.Write(buffer, 0, read);
            }
            return (response.StatusCode, ms.ToArray());
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new RelayException(
                RelayFailure.Unreachable,
                e is OperationCanceledException
                    ? "The server did not answer in time."
                    : $"The server cannot be reached: {RelayHttp.DescribeError(e)}",
                e);
        }
    }

    private static void ThrowOnFailure(HttpStatusCode status, byte[] bytes, string action)
    {
        if ((int)status is >= 200 and < 300) return;
        var error = Parse(bytes, TeamClientJsonContext.Default.TeamErrorWireResponse);
        var message = !string.IsNullOrWhiteSpace(error?.Detail)
            ? error.Detail!
            : !string.IsNullOrWhiteSpace(error?.Message)
                ? error.Message!
                : !string.IsNullOrWhiteSpace(error?.Error)
                    ? error.Error!
                    : $"The server answered {(int)status} while attempting to {action}.";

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
}

internal sealed class TeamErrorWireResponse
{
    public string? Error { get; set; }
    public string? Detail { get; set; }
    public string? Message { get; set; }
}

internal sealed class TeamListWireResponse
{
    public List<TeamSummaryWireItem>? Teams { get; set; }
}

internal sealed class TeamSummaryWireItem
{
    public string? Id { get; set; }
    public string? TeamId { get; set; }
    public string? Name { get; set; }
    public string? Slug { get; set; }
    public string? RoleKey { get; set; }
    public string? RoleName { get; set; }
    public string? Role { get; set; }
    public string? PlanId { get; set; }
    public string? Plan { get; set; }
    public string? PlanTier { get; set; }
    public int? MemberCount { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

internal sealed class TeamConfigWireResponse
{
    public string? TeamId { get; set; }
    public long Version { get; set; }
    public string? TeamConfigJson { get; set; }
    public string? EnforcedPolicyJson { get; set; }
    public string? EnforcedPolicyHash { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

internal sealed class TeamCloudMachinesWireResponse
{
    public List<TeamCloudMachineWireItem>? Machines { get; set; }
}

internal sealed class TeamCloudMachineEnvelopeWireResponse
{
    public TeamCloudMachineWireItem? Machine { get; set; }
}

internal sealed class TeamCloudMachineWireItem
{
    public string? Id { get; set; }
    public string? TeamId { get; set; }
    public string? Name { get; set; }
    public string? Region { get; set; }
    public string? State { get; set; }
    public bool Online { get; set; }
    public string? DeviceId { get; set; }
    public string? AccessLevel { get; set; }
    public string? MyAccessLevel { get; set; }
    public string? EffectiveAccessLevel { get; set; }
    public string? DefaultAccessLevel { get; set; }
    public string? PlanId { get; set; }
    public string? ImageVersion { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

internal sealed class CreateTeamCloudMachineWireRequest
{
    public string Name { get; set; } = "";
    public string? Region { get; set; }
}

internal sealed class TeamUsageWireResponse
{
    public string? FromDay { get; set; }
    public string? ToDay { get; set; }
    public List<TeamUsageRollupWireItem>? DailyRollups { get; set; }
    public List<TeamUsageRequestWireItem>? RecentRequests { get; set; }
}

internal sealed class TeamUsageRollupWireItem
{
    public string? BillingDay { get; set; }
    public string? Day { get; set; }
    public string? AccountId { get; set; }
    public string? DisplayName { get; set; }
    public string? Model { get; set; }
    public long RequestCount { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedTokens { get; set; }
    public long TotalTokens { get; set; }
    public double? CostUsd { get; set; }
    public long? CostMicros { get; set; }
    public long? CostCents { get; set; }
}

internal sealed class TeamUsageRequestWireItem
{
    public JsonElement? Id { get; set; }
    public string? AccountId { get; set; }
    public string? DisplayName { get; set; }
    public string? Model { get; set; }
    public string? AgentId { get; set; }
    public string? MachineId { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public double? CostUsd { get; set; }
    public long? CostMicros { get; set; }
    public long? CostCents { get; set; }
    public string? Status { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

internal sealed class TeamAuditWireResponse
{
    public List<TeamAuditEventWireItem>? Events { get; set; }
}

internal sealed class TeamAuditEventWireItem
{
    public JsonElement? Id { get; set; }
    public string? TeamId { get; set; }
    public string? Action { get; set; }
    public string? ActorAccountId { get; set; }
    public string? ActorDisplayName { get; set; }
    public string? ActorName { get; set; }
    public string? ResourceType { get; set; }
    public string? TargetType { get; set; }
    public string? ResourceId { get; set; }
    public string? TargetId { get; set; }
    public string? Outcome { get; set; }
    public string? Summary { get; set; }
    public string? DetailJson { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip)]
[JsonSerializable(typeof(TeamErrorWireResponse))]
[JsonSerializable(typeof(TeamListWireResponse))]
[JsonSerializable(typeof(TeamSummaryWireItem))]
[JsonSerializable(typeof(TeamConfigWireResponse))]
[JsonSerializable(typeof(TeamCloudMachinesWireResponse))]
[JsonSerializable(typeof(TeamCloudMachineEnvelopeWireResponse))]
[JsonSerializable(typeof(TeamCloudMachineWireItem))]
[JsonSerializable(typeof(CreateTeamCloudMachineWireRequest))]
[JsonSerializable(typeof(TeamUsageWireResponse))]
[JsonSerializable(typeof(TeamUsageRollupWireItem))]
[JsonSerializable(typeof(TeamUsageRequestWireItem))]
[JsonSerializable(typeof(TeamAuditWireResponse))]
[JsonSerializable(typeof(TeamAuditEventWireItem))]
internal sealed partial class TeamClientJsonContext : JsonSerializerContext;
