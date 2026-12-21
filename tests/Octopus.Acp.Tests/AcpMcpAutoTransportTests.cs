using Octopus.Acp.Protocol;
using Octopus.Core.Agents;

namespace Octopus.Acp.Tests;

public sealed class AcpMcpAutoTransportTests
{
    [Fact]
    public void Auto_transport_uses_http_when_agent_supports_http_and_falls_back_to_stdio_otherwise()
    {
        var config = new AcpMcpServerConfig
        {
            Name = "octopus-collab",
            Transport = "auto",
            Url = "http://127.0.0.1:51234/mcp",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer abc" },
            Command = "/usr/local/bin/octopus-signal",
            Args = ["--mcp"],
            Env = new Dictionary<string, string> { ["OCTOPUS_COLLAB_TOKEN"] = "abc" },
            Enabled = true,
        };

        var withHttp = AcpProtocolParser.SerializeMcpServers([config], new AcpMcpCapabilities { Http = true }, AcpProtocolConstants.MaxSupportedVersion);
        Assert.Single(withHttp);
        Assert.Equal("http", withHttp[0]!["type"]?.GetValue<string>());
        Assert.Equal("http://127.0.0.1:51234/mcp", withHttp[0]!["url"]?.GetValue<string>());

        var stdioOnly = AcpProtocolParser.SerializeMcpServers([config], new AcpMcpCapabilities { Http = false }, AcpProtocolConstants.MaxSupportedVersion);
        Assert.Single(stdioOnly);
        Assert.Equal("stdio", stdioOnly[0]!["type"]?.GetValue<string>());
        Assert.Equal("/usr/local/bin/octopus-signal", stdioOnly[0]!["command"]?.GetValue<string>());
    }

    [Fact]
    public void SerializeMcpServers_emits_empty_array_and_valid_typed_entries_and_filters_malformed()
    {
        var empty = AcpProtocolParser.SerializeMcpServers(null, new AcpMcpCapabilities(), AcpProtocolConstants.MaxSupportedVersion);
        Assert.NotNull(empty);
        Assert.Empty(empty);

        var servers = new List<AcpMcpServerConfig>
        {
            new()
            {
                Name = "stdio-srv",
                Transport = "stdio",
                Command = "/usr/bin/mcp-stdio",
                Args = ["--flag"],
                Env = new Dictionary<string, string> { ["TOKEN"] = "secret" },
                Enabled = true,
            },
            new()
            {
                Name = "http-fallback-stdio",
                Transport = "http",
                Url = "http://127.0.0.1:4321/mcp",
                Command = "/usr/bin/octopus-signal",
                Args = ["--mcp"],
                Enabled = true,
            },
            new()
            {
                Name = "malformed-unknown-transport",
                Transport = "websocket",
                Command = "/usr/bin/ws",
                Url = "ws://127.0.0.1:4321",
                Enabled = true,
            },
            new()
            {
                Name = "malformed-bad-url",
                Transport = "http",
                Url = "not-a-valid-url",
                Enabled = true,
            },
            new()
            {
                Name = "malformed-no-command",
                Transport = "stdio",
                Command = "   ",
                Enabled = true,
            },
            new()
            {
                Name = "disabled-srv",
                Transport = "stdio",
                Command = "/usr/bin/disabled",
                Enabled = false,
            },
        };

        var serialized = AcpProtocolParser.SerializeMcpServers(servers, new AcpMcpCapabilities { Http = false, Sse = false }, AcpProtocolConstants.MaxSupportedVersion);
        Assert.Equal(2, serialized.Count);
        foreach (var node in serialized)
        {
            var obj = Assert.IsType<System.Text.Json.Nodes.JsonObject>(node);
            Assert.Equal("stdio", obj["type"]?.GetValue<string>());
            Assert.NotNull(obj["name"]?.GetValue<string>());
            Assert.NotNull(obj["command"]?.GetValue<string>());
            Assert.IsType<System.Text.Json.Nodes.JsonArray>(obj["args"]);
            Assert.IsType<System.Text.Json.Nodes.JsonArray>(obj["env"]);
        }

        var withHttpCap = AcpProtocolParser.SerializeMcpServers(servers, new AcpMcpCapabilities { Http = true, Sse = false }, AcpProtocolConstants.MaxSupportedVersion);
        Assert.Equal(2, withHttpCap.Count);
        Assert.Equal("stdio", withHttpCap[0]!["type"]?.GetValue<string>());
        Assert.Equal("http", withHttpCap[1]!["type"]?.GetValue<string>());
        Assert.Equal("http://127.0.0.1:4321/mcp", withHttpCap[1]!["url"]?.GetValue<string>());
    }

    [Fact]
    public void Stdio_type_discriminator_is_emitted_only_for_protocol_v2()
    {
        var config = new AcpMcpServerConfig
        {
            Name = "stdio-srv",
            Transport = "stdio",
            Command = "/usr/bin/mcp-stdio",
            Enabled = true,
        };

        var v1 = AcpProtocolParser.SerializeMcpServers([config], new AcpMcpCapabilities(), AcpProtocolConstants.ProtocolVersion);
        Assert.Single(v1);
        Assert.Null(v1[0]!["type"]);
        Assert.Equal("/usr/bin/mcp-stdio", v1[0]!["command"]?.GetValue<string>());

        var v2 = AcpProtocolParser.SerializeMcpServers([config], new AcpMcpCapabilities(), AcpProtocolConstants.MaxSupportedVersion);
        Assert.Single(v2);
        Assert.Equal("stdio", v2[0]!["type"]?.GetValue<string>());
    }

    [Fact]
    public void SerializeMcpServersWithReport_TracksLoadedSkippedUnsupportedAndInvalidServers()
    {
        var servers = new List<AcpMcpServerConfig>
        {
            new()
            {
                Name = "ok-stdio",
                Transport = "stdio",
                Command = "/usr/bin/mcp-ok",
                Enabled = true,
            },
            new()
            {
                Name = "remote-http",
                Transport = "http",
                Url = "https://mcp.example.com/rpc",
                Enabled = true,
            },
            new()
            {
                Name = "remote-sse",
                Transport = "sse",
                Url = "https://mcp.example.com/sse",
                Enabled = true,
            },
            new()
            {
                Name = "broken-stdio",
                Transport = "stdio",
                Command = "",
                Enabled = true,
            },
            new()
            {
                Name = "auto-fallback",
                Transport = "auto",
                Url = "http://127.0.0.1:5000/mcp",
                Command = "/usr/bin/bridge",
                Enabled = true,
            },
        };

        var (serialized, report) = AcpProtocolParser.SerializeMcpServersWithReport(
            servers,
            new AcpMcpCapabilities { Http = false, Sse = false },
            AcpProtocolConstants.MaxSupportedVersion);

        Assert.Equal(2, serialized.Count);
        Assert.Equal(5, report.Count);

        var ok = Assert.Single(report, r => r.Name == "ok-stdio");
        Assert.Equal(AcpMcpAttachmentState.Loaded, ok.State);
        Assert.Equal("stdio", ok.EffectiveTransport);

        var http = Assert.Single(report, r => r.Name == "remote-http");
        Assert.Equal(AcpMcpAttachmentState.SkippedUnsupportedTransport, http.State);
        Assert.Contains("HTTP", http.Reason ?? "", StringComparison.OrdinalIgnoreCase);

        var sse = Assert.Single(report, r => r.Name == "remote-sse");
        Assert.Equal(AcpMcpAttachmentState.SkippedUnsupportedTransport, sse.State);
        Assert.Contains("SSE", sse.Reason ?? "", StringComparison.OrdinalIgnoreCase);

        var broken = Assert.Single(report, r => r.Name == "broken-stdio");
        Assert.Equal(AcpMcpAttachmentState.SkippedInvalidConfig, broken.State);

        var fallback = Assert.Single(report, r => r.Name == "auto-fallback");
        Assert.Equal(AcpMcpAttachmentState.Loaded, fallback.State);
        Assert.Equal("stdio", fallback.EffectiveTransport);
    }
}
