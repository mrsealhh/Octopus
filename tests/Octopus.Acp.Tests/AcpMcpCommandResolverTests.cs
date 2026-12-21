using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Acp.Tests;

public class AcpMcpCommandResolverTests
{
    private sealed class RecordingLocator(Func<string, string?, IReadOnlyList<string>> finder) : IExecutableLocator
    {
        public List<(string Name, string? PathVariable)> Calls { get; } = [];

        public IReadOnlyList<string> FindAll(string name, string? pathVariable)
        {
            Calls.Add((name, pathVariable));
            return finder(name, pathVariable);
        }
    }

    [Fact]
    public void Resolves_bare_stdio_command_from_launch_path_without_mutating_input()
    {
        var resolvedNpx = Path.Combine(Path.GetTempPath(), "homebrew-bin", "npx");
        var locator = new RecordingLocator((name, _) => name == "npx" ? [resolvedNpx] : []);
        var original = new AcpMcpServerConfig
        {
            Name = "playwright",
            Transport = "stdio",
            Command = "npx",
            Args = ["-y", "@playwright/mcp@latest"],
            Env = new Dictionary<string, string> { ["NODE_ENV"] = "production" },
            Enabled = true,
        };
        var env = new Dictionary<string, string> { ["PATH"] = "/opt/homebrew/bin:/usr/bin" };

        var result = AcpMcpCommandResolver.Resolve(
            [original],
            locator,
            env,
            Path.GetTempPath(),
            homeDirectory: Path.GetTempPath(),
            extraSearchDirectories: []);

        Assert.Single(result);
        Assert.NotSame(original, result[0]);
        Assert.Equal("npx", original.Command);
        Assert.Equal(resolvedNpx, result[0].Command);
        Assert.Equal(["-y", "@playwright/mcp@latest"], result[0].Args);
        Assert.Equal("production", result[0].Env["NODE_ENV"]);
        Assert.Single(locator.Calls);
        Assert.Equal("npx", locator.Calls[0].Name);
        Assert.Equal("/opt/homebrew/bin:/usr/bin", locator.Calls[0].PathVariable);
    }

    [Fact]
    public void Resolves_auto_transport_fallback_command_and_leaves_url_only_and_disabled_unchanged()
    {
        var resolvedNpx = Path.Combine(Path.GetTempPath(), "bin", "npx");
        var locator = new RecordingLocator((name, _) => name == "npx" ? [resolvedNpx] : []);
        var autoServer = new AcpMcpServerConfig
        {
            Name = "hybrid",
            Transport = "auto",
            Url = "http://127.0.0.1:4321/mcp",
            Command = "npx",
            Args = ["bridge"],
            Enabled = true,
        };
        var httpOnly = new AcpMcpServerConfig
        {
            Name = "remote",
            Transport = "http",
            Url = "https://example.com/mcp",
            Enabled = true,
        };
        var disabled = new AcpMcpServerConfig
        {
            Name = "disabled-stdio",
            Transport = "stdio",
            Command = "npx",
            Enabled = false,
        };

        var result = AcpMcpCommandResolver.Resolve(
            [autoServer, httpOnly, disabled],
            locator,
            new Dictionary<string, string> { ["PATH"] = "/usr/local/bin" },
            Path.GetTempPath(),
            homeDirectory: Path.GetTempPath(),
            extraSearchDirectories: []);

        Assert.Equal(3, result.Count);
        Assert.Equal(resolvedNpx, result[0].Command);
        Assert.Same(httpOnly, result[1]);
        Assert.Same(disabled, result[2]);
    }

    [Fact]
    public void Prepends_server_specific_path_override_ahead_of_launch_path()
    {
        var customBin = Path.Combine(Path.GetTempPath(), "custom-node", "bin");
        var customNpx = Path.Combine(customBin, "npx");
        var locator = new RecordingLocator((name, pathVar) =>
            name == "npx" && pathVar is not null && pathVar.StartsWith(customBin, StringComparison.Ordinal)
                ? [customNpx]
                : []);
        var server = new AcpMcpServerConfig
        {
            Name = "custom-mcp",
            Transport = "stdio",
            Command = "npx",
            Env = new Dictionary<string, string> { ["PATH"] = customBin },
            Enabled = true,
        };

        var result = AcpMcpCommandResolver.Resolve(
            [server],
            locator,
            new Dictionary<string, string> { ["PATH"] = "/usr/bin" },
            Path.GetTempPath(),
            homeDirectory: Path.GetTempPath(),
            extraSearchDirectories: []);

        Assert.Equal(customNpx, result[0].Command);
        Assert.Single(locator.Calls);
        Assert.Equal($"{customBin}{Path.PathSeparator}/usr/bin", locator.Calls[0].PathVariable);
    }

    [Fact]
    public void Expands_tilde_and_resolves_working_directory_relative_commands()
    {
        var homeDir = Path.Combine(Path.GetTempPath(), "octo-mcp-home");
        var workDir = Path.Combine(Path.GetTempPath(), "octo-mcp-work");
        var locator = new RecordingLocator((_, _) => []);

        var tildeServer = new AcpMcpServerConfig
        {
            Name = "home-mcp",
            Transport = "stdio",
            Command = "~/bin/my-mcp",
            Enabled = true,
        };
        var relativeServer = new AcpMcpServerConfig
        {
            Name = "repo-mcp",
            Transport = "stdio",
            Command = "./scripts/mcp-server.sh",
            Enabled = true,
        };

        var result = AcpMcpCommandResolver.Resolve(
            [tildeServer, relativeServer],
            locator,
            new Dictionary<string, string>(),
            workDir,
            homeDirectory: homeDir,
            extraSearchDirectories: []);

        Assert.Equal(Path.Combine(homeDir, "bin", "my-mcp"), result[0].Command);
        Assert.Equal(Path.GetFullPath("./scripts/mcp-server.sh", workDir), result[1].Command);
    }

    [Fact]
    public void Emits_diagnostic_and_keeps_original_command_when_not_found_on_path()
    {
        var diagnostics = new List<string>();
        var locator = new RecordingLocator((_, _) => []);
        var server = new AcpMcpServerConfig
        {
            Name = "missing-uvx",
            Transport = "stdio",
            Command = "uvx",
            Enabled = true,
        };

        var result = AcpMcpCommandResolver.Resolve(
            [server],
            locator,
            new Dictionary<string, string> { ["PATH"] = "/usr/bin" },
            Path.GetTempPath(),
            homeDirectory: Path.GetTempPath(),
            extraSearchDirectories: [],
            onDiagnostic: diagnostics.Add);

        Assert.Same(server, result[0]);
        Assert.Contains(diagnostics, d => d.Contains("missing-uvx", StringComparison.Ordinal)
            && d.Contains("uvx", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Non_absolute_mcp_command_error_retries_session_new_without_unresolved_servers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var absoluteCommand = Path.Combine(Path.GetTempPath(), "bin", "npx");
        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new AcpDialectRegistry().Resolve("codex-acp"),
                McpServers =
                [
                    new AcpMcpServerConfig
                    {
                        Name = "playwright",
                        Transport = "stdio",
                        Command = absoluteCommand,
                        Args = ["-y", "@playwright/mcp@latest"],
                        Enabled = true,
                    },
                    new AcpMcpServerConfig
                    {
                        Name = "uninstalled-uvx",
                        Transport = "stdio",
                        Command = "uvx",
                        Args = ["mcp-server-git"],
                        Enabled = true,
                    },
                    new AcpMcpServerConfig
                    {
                        Name = "remote-http",
                        Transport = "http",
                        Url = "http://127.0.0.1:8765/mcp",
                        Enabled = true,
                    },
                ],
            });

        var diagnostics = new List<string>();
        runtime.EventReceived += evt =>
        {
            if (evt is AcpDiagnosticEvent d)
            {
                diagnostics.Add(d.Message);
            }
        };

        var mcpServerCounts = new List<int>();
        var secondServerNames = new List<string>();
        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };
            async Task SendAsync(JsonNode node) => await writer.WriteLineAsync(node.ToJsonString());

            using var initDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = initDoc.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = 2,
                    ["agentCapabilities"] = new JsonObject
                    {
                        ["mcpCapabilities"] = new JsonObject { ["http"] = true },
                    },
                },
            });

            using var firstNewDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            mcpServerCounts.Add(firstNewDoc.RootElement.GetProperty("params").GetProperty("mcpServers").GetArrayLength());
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = firstNewDoc.RootElement.GetProperty("id").GetInt32(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32602,
                    ["message"] = "Invalid params: MCP server command must be an absolute path: uvx",
                },
            });

            using var secondNewDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            var secondServers = secondNewDoc.RootElement.GetProperty("params").GetProperty("mcpServers");
            mcpServerCounts.Add(secondServers.GetArrayLength());
            foreach (var server in secondServers.EnumerateArray())
            {
                secondServerNames.Add(server.GetProperty("name").GetString() ?? "");
            }
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = secondNewDoc.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["sessionId"] = "sess-codex-ok" },
            });
        }, ct);

        var started = await runtime.StartSessionAsync(Path.GetTempPath(), cancellationToken: ct);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal("sess-codex-ok", started.SessionId);
        Assert.Equal([3, 2], mcpServerCounts);
        Assert.Equal(["playwright", "remote-http"], secondServerNames);
        Assert.Contains(diagnostics, d => d.Contains("retrying session/new", StringComparison.OrdinalIgnoreCase)
            && d.Contains("uninstalled-uvx", StringComparison.Ordinal)
            && d.Contains("uvx", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Non_absolute_mcp_command_error_in_error_data_retries_session_load_without_unresolved_servers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var absoluteCommand = Path.Combine(Path.GetTempPath(), "bin", "node");
        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new AcpDialectRegistry().Resolve("codex-acp"),
                McpServers =
                [
                    new AcpMcpServerConfig
                    {
                        Name = "good-node",
                        Transport = "stdio",
                        Command = absoluteCommand,
                        Args = ["server.js"],
                        Enabled = true,
                    },
                    new AcpMcpServerConfig
                    {
                        Name = "bare-npx",
                        Transport = "stdio",
                        Command = "npx",
                        Args = ["-y", "some-mcp"],
                        Enabled = true,
                    },
                ],
            });

        var methods = new List<string>();
        var serverCounts = new List<int>();
        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };
            async Task SendAsync(JsonNode node) => await writer.WriteLineAsync(node.ToJsonString());

            using var initDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = initDoc.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = 2,
                    ["agentCapabilities"] = new JsonObject
                    {
                        ["loadSession"] = true,
                    },
                },
            });

            using var firstLoadDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            methods.Add(firstLoadDoc.RootElement.GetProperty("method").GetString() ?? "");
            serverCounts.Add(firstLoadDoc.RootElement.GetProperty("params").GetProperty("mcpServers").GetArrayLength());
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = firstLoadDoc.RootElement.GetProperty("id").GetInt32(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32602,
                    ["message"] = "Invalid params",
                    ["data"] = "MCP server command must be an absolute path: npx",
                },
            });

            using var secondLoadDoc = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            methods.Add(secondLoadDoc.RootElement.GetProperty("method").GetString() ?? "");
            serverCounts.Add(secondLoadDoc.RootElement.GetProperty("params").GetProperty("mcpServers").GetArrayLength());
            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = secondLoadDoc.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["sessionId"] = "sess-codex-loaded" },
            });
        }, ct);

        var started = await runtime.StartSessionAsync(Path.GetTempPath(), resumeSessionId: "sess-codex-loaded", cancellationToken: ct);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(10), ct);

        Assert.Equal("sess-codex-loaded", started.SessionId);
        Assert.Equal(["session/load", "session/load"], methods);
        Assert.Equal([2, 1], serverCounts);
    }
}
