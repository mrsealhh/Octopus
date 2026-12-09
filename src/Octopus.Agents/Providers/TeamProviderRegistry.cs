using Octopus.Core.Agents;

namespace Octopus.Agents.Providers;

/// <summary>
/// Stable per-protocol provider identifiers for read-only Team Providers backed by <c>Octopus-Server</c>'s
/// Team AI Gateway (<c>design/team/03</c> §2.2).
/// Anthropic SDKs append <c>/v1/messages</c> to <c>.../v1/teams/{teamId}/ai</c>, while OpenAI SDKs append
/// <c>/responses</c> or <c>/chat/completions</c> to <c>.../v1/teams/{teamId}/ai/v1</c>.
/// </summary>
public static class TeamProviderIds
{
    public const string Prefix = "team:";
    public const string SourceTag = "team";

    public static string Anthropic(string teamId) => $"{Prefix}{teamId.Trim()}:anthropic";
    public static string OpenAIResponses(string teamId) => $"{Prefix}{teamId.Trim()}:openai-responses";
    public static string OpenAIChat(string teamId) => $"{Prefix}{teamId.Trim()}:openai-chat";

    public static bool IsTeamProvider(string? providerId) =>
        !string.IsNullOrWhiteSpace(providerId)
        && providerId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static bool TryParse(string? providerId, out string teamId, out ProviderProtocol protocol)
    {
        teamId = "";
        protocol = ProviderProtocol.Anthropic;
        if (!IsTeamProvider(providerId)) return false;

        var parts = providerId!.Split(':');
        if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[1])) return false;

        teamId = parts[1].Trim();
        switch (parts[2].Trim().ToLowerInvariant())
        {
            case "anthropic":
                protocol = ProviderProtocol.Anthropic;
                return true;
            case "openai-responses":
                protocol = ProviderProtocol.OpenAIResponses;
                return true;
            case "openai-chat":
                protocol = ProviderProtocol.OpenAIChat;
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// Runtime bridge returning an ephemeral loopback endpoint (backed by <see cref="CoWorkGatewayProxy"/> targeting
/// <c>Octopus-Server</c>'s <c>/v1/teams/{teamId}/ai</c> gateway) for a read-only Team Provider.
/// </summary>
public interface ITeamProviderBridge
{
    Task<CoWorkRuntimeEndpoint?> ResolveRuntimeEndpointAsync(string teamId, ProviderProtocol protocol, CancellationToken cancellationToken = default);
}

/// <summary>
/// Builds the 3 read-only per-protocol <see cref="ModelProviderRecord"/> entries for a team
/// (<c>team:{teamId}:anthropic</c>, <c>team:{teamId}:openai-responses</c>, <c>team:{teamId}:openai-chat</c>).
/// </summary>
public static class TeamProviderRecordBuilder
{
    public static IReadOnlyList<ModelProviderRecord> BuildForTeam(
        string teamId,
        string teamDisplayName,
        Uri serverBaseUrl,
        IReadOnlyList<ManagedModelSpec>? models = null,
        bool enabled = true)
    {
        if (string.IsNullOrWhiteSpace(teamId)) throw new ArgumentException("Team id is required.", nameof(teamId));
        ArgumentNullException.ThrowIfNull(serverBaseUrl);

        var id = teamId.Trim();
        var display = string.IsNullOrWhiteSpace(teamDisplayName) ? id : teamDisplayName.Trim();
        var baseStr = serverBaseUrl.AbsoluteUri.TrimEnd('/');
        var aiRoot = $"{baseStr}/v1/teams/{Uri.EscapeDataString(id)}/ai";
        var openAiRoot = aiRoot + "/v1";
        var modelList = models is { Count: > 0 } ? models.ToList() : [];
        var now = DateTimeOffset.UtcNow;

        return
        [
            new ModelProviderRecord
            {
                Id = TeamProviderIds.Anthropic(id),
                Name = $"{display} (Team · Anthropic)",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = aiRoot,
                Enabled = enabled,
                IsolateConfigDir = true,
                AllowRemoteTunnel = false,
                Source = TeamProviderIds.SourceTag,
                ExternalId = id,
                Models = [.. modelList],
                CreatedAt = now,
                ModelsSyncedAt = now,
            },
            new ModelProviderRecord
            {
                Id = TeamProviderIds.OpenAIResponses(id),
                Name = $"{display} (Team · OpenAI Responses)",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = openAiRoot,
                Enabled = enabled,
                IsolateConfigDir = true,
                AllowRemoteTunnel = false,
                Source = TeamProviderIds.SourceTag,
                ExternalId = id,
                Models = [.. modelList],
                CreatedAt = now,
                ModelsSyncedAt = now,
            },
            new ModelProviderRecord
            {
                Id = TeamProviderIds.OpenAIChat(id),
                Name = $"{display} (Team · OpenAI Chat)",
                Protocol = ProviderProtocol.OpenAIChat,
                BaseUrl = openAiRoot,
                Enabled = enabled,
                IsolateConfigDir = true,
                AllowRemoteTunnel = false,
                Source = TeamProviderIds.SourceTag,
                ExternalId = id,
                Models = [.. modelList],
                CreatedAt = now,
                ModelsSyncedAt = now,
            },
        ];
    }
}
