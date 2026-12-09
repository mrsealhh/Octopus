using Octopus.Agents.Providers;
using Octopus.Core.Agents;

namespace Octopus.Agents.Tests;

public sealed class TeamProviderRegistryTests
{
    [Fact]
    public void BuildForTeam_CreatesThreeReadOnlyPerProtocolProviders_WithExactGatewayPaths()
    {
        var server = new Uri("https://octoterm.si");
        var records = TeamProviderRecordBuilder.BuildForTeam(
            "tm_12345",
            "Acme Engineering",
            server,
            [new ManagedModelSpec { Id = "claude-sonnet-4-6" }]);

        Assert.Equal(3, records.Count);

        var anthropic = records.Single(r => r.Protocol == ProviderProtocol.Anthropic);
        Assert.Equal("team:tm_12345:anthropic", anthropic.Id);
        Assert.Equal("https://octoterm.si/v1/teams/tm_12345/ai", anthropic.BaseUrl);
        Assert.Equal("team", anthropic.Source);
        Assert.False(anthropic.AllowRemoteTunnel);

        var responses = records.Single(r => r.Protocol == ProviderProtocol.OpenAIResponses);
        Assert.Equal("team:tm_12345:openai-responses", responses.Id);
        Assert.Equal("https://octoterm.si/v1/teams/tm_12345/ai/v1", responses.BaseUrl);

        var chat = records.Single(r => r.Protocol == ProviderProtocol.OpenAIChat);
        Assert.Equal("team:tm_12345:openai-chat", chat.Id);
        Assert.Equal("https://octoterm.si/v1/teams/tm_12345/ai/v1", chat.BaseUrl);

        Assert.True(TeamProviderIds.TryParse(anthropic.Id, out var parsedTeam, out var parsedProtocol));
        Assert.Equal("tm_12345", parsedTeam);
        Assert.Equal(ProviderProtocol.Anthropic, parsedProtocol);
    }
}
