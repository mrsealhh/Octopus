using System.Text.Json.Nodes;
using Octopus.Agents.Mcp;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Projects;

namespace Octopus.Agents.Tests;

public sealed class McpConfigInjectorSessionOverrideTests : IDisposable
{
    private readonly string _cacheDir = Directory.CreateTempSubdirectory("octopus-mcp-override-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_cacheDir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void ListSessionCandidates_RespectsScopeAndPrecedenceAndIncludesOptInCandidates()
    {
        var injector = new McpConfigInjector();
        var servers = new List<McpServerRecord>
        {
            new()
            {
                Name = "docs",
                Scope = McpScopes.Global,
                Enabled = true,
                Command = "npx",
                Args = ["global-docs"],
                AssignMode = McpAssignModes.All,
            },
            new()
            {
                Name = "docs",
                Scope = McpScopes.Project,
                ProjectPath = "/work/repo-a",
                Enabled = true,
                Command = "npx",
                Args = ["project-a-docs"],
                AssignMode = McpAssignModes.All,
            },
            new()
            {
                Name = "docs",
                Scope = McpScopes.Project,
                ProjectPath = "/work/repo-a",
                Origin = ConfigOrigins.Team,
                Enabled = true,
                Command = "npx",
                Args = ["team-docs"],
                AssignMode = McpAssignModes.All,
            },
            new()
            {
                Name = "other-repo",
                Scope = McpScopes.Project,
                ProjectPath = "/work/repo-b",
                Enabled = true,
                Command = "npx",
                Args = ["repo-b"],
                AssignMode = McpAssignModes.All,
            },
            new()
            {
                Name = "codex-only",
                Scope = McpScopes.Global,
                Enabled = true,
                Command = "uvx",
                Args = ["codex-tool"],
                AssignMode = McpAssignModes.Selected,
                AssignedAgentIds = ["codex"],
            },
            new()
            {
                Name = "paused-tool",
                Scope = McpScopes.Global,
                Enabled = false,
                Command = "uvx",
                Args = ["paused-tool"],
                AssignMode = McpAssignModes.All,
            },
        };

        var candidates = injector.ListSessionCandidates(servers, "claude", "/work/repo-a");
        Assert.Equal(3, candidates.Count);

        var docs = Assert.Single(candidates, c => c.NormalizedName == "docs");
        Assert.Equal(["project-a-docs"], docs.Record.Args);
        Assert.True(docs.IsDefaultEnabled);

        var codexOnly = Assert.Single(candidates, c => c.NormalizedName == "codex-only");
        Assert.False(codexOnly.IsDefaultEnabled);
        Assert.True(codexOnly.IsGloballyEnabled);
        Assert.False(codexOnly.IsAssignedToAgent);

        var paused = Assert.Single(candidates, c => c.NormalizedName == "paused-tool");
        Assert.False(paused.IsDefaultEnabled);
        Assert.False(paused.IsGloballyEnabled);
        Assert.True(paused.IsAssignedToAgent);
    }

    [Fact]
    public void ResolveForAgent_AppliesSessionAllowlistAndSupportsEmptyDisableAll()
    {
        var injector = new McpConfigInjector();
        var servers = new List<McpServerRecord>
        {
            new()
            {
                Name = "default-srv",
                Scope = McpScopes.Global,
                Enabled = true,
                Command = "npx",
                Args = ["default-srv"],
                AssignMode = McpAssignModes.All,
            },
            new()
            {
                Name = "codex-only",
                Scope = McpScopes.Global,
                Enabled = true,
                Command = "uvx",
                Args = ["codex-only"],
                AssignMode = McpAssignModes.Selected,
                AssignedAgentIds = ["codex"],
            },
            new()
            {
                Name = "disabled-srv",
                Scope = McpScopes.Global,
                Enabled = false,
                Command = "uvx",
                Args = ["disabled-srv"],
                AssignMode = McpAssignModes.All,
            },
        };

        // Null allowlist keeps default behavior.
        var defaultResolved = injector.ResolveForAgent(servers, "claude", "/work/repo", sessionMcpNames: null);
        Assert.Equal(["default-srv"], defaultResolved.Select(static s => s.Name).ToArray());

        // Empty allowlist disables all user/team MCP servers for this session.
        var disabledAll = injector.ResolveForAgent(servers, "claude", "/work/repo", sessionMcpNames: []);
        Assert.Empty(disabledAll);

        // Explicit allowlist can opt into unassigned or globally disabled servers and omit default ones.
        var customResolved = injector.ResolveForAgent(servers, "claude", "/work/repo", sessionMcpNames: ["codex-only", "disabled-srv"]);
        Assert.Equal(["codex-only", "disabled-srv"], customResolved.Select(static s => s.Name).ToArray());
        Assert.All(customResolved, static cfg => Assert.True(cfg.Enabled));
    }

    [Fact]
    public void PlanCliAttachment_HonorsSessionMcpOverrideForClaudeCodexAndOpenCode()
    {
        var injector = new McpConfigInjector();
        var servers = new List<McpServerRecord>
        {
            new()
            {
                Name = "alpha",
                Scope = McpScopes.Global,
                Enabled = true,
                Command = "npx",
                Args = ["alpha-mcp"],
                AssignMode = McpAssignModes.All,
            },
            new()
            {
                Name = "beta",
                Scope = McpScopes.Global,
                Enabled = false,
                Command = "uvx",
                Args = ["beta-mcp"],
                AssignMode = McpAssignModes.All,
            },
        };

        // Empty override suppresses CLI attachment completely.
        Assert.Null(injector.PlanCliAttachment("claude", servers, "/work/repo", _cacheDir, sessionMcpNames: []));
        Assert.Null(injector.PlanCliAttachment("codex", servers, "/work/repo", _cacheDir, sessionMcpNames: []));
        Assert.Null(injector.PlanCliAttachment("opencode", servers, "/work/repo", _cacheDir, sessionMcpNames: []));

        // Selecting only "beta" injects beta and omits alpha.
        var claude = injector.PlanCliAttachment("claude", servers, "/work/repo", _cacheDir, sessionMcpNames: ["beta"]);
        Assert.NotNull(claude);
        var claudeDoc = JsonNode.Parse(File.ReadAllText(claude!.Arguments[1]))!["mcpServers"]!.AsObject();
        Assert.True(claudeDoc.ContainsKey("beta"));
        Assert.False(claudeDoc.ContainsKey("alpha"));

        var codex = injector.PlanCliAttachment("codex", servers, "/work/repo", _cacheDir, sessionMcpNames: ["beta"]);
        Assert.NotNull(codex);
        Assert.Contains(codex!.Arguments, static a => a.Contains("mcp_servers.beta.command=", StringComparison.Ordinal));
        Assert.DoesNotContain(codex.Arguments, static a => a.Contains("mcp_servers.alpha.", StringComparison.Ordinal));

        var opencode = injector.PlanCliAttachment("opencode", servers, "/work/repo", _cacheDir, sessionMcpNames: ["beta"]);
        Assert.NotNull(opencode);
        var ocDoc = JsonNode.Parse(opencode!.Environment["OPENCODE_CONFIG_CONTENT"])!["mcp"]!.AsObject();
        Assert.True(ocDoc.ContainsKey("beta"));
        Assert.False(ocDoc.ContainsKey("alpha"));
    }

    [Fact]
    public void FilterLegacyAcpServers_AndSupportsCliInjection_WorkAsExpected()
    {
        var legacy = new List<AcpMcpServerConfig>
        {
            new() { Name = "legacy-a", Transport = "stdio", Command = "a", Enabled = true },
            new() { Name = "legacy-b", Transport = "stdio", Command = "b", Enabled = false },
        };

        Assert.Same(legacy, McpConfigInjector.FilterLegacyAcpServers(legacy, null));
        Assert.Empty(McpConfigInjector.FilterLegacyAcpServers(legacy, []));

        var picked = McpConfigInjector.FilterLegacyAcpServers(legacy, ["legacy-b"]);
        var single = Assert.Single(picked);
        Assert.Equal("legacy-b", single.Name);
        Assert.True(single.Enabled);

        Assert.True(McpConfigInjector.SupportsCliInjection("claude"));
        Assert.True(McpConfigInjector.SupportsCliInjection("Codex"));
        Assert.True(McpConfigInjector.SupportsCliInjection("opencode"));
        Assert.False(McpConfigInjector.SupportsCliInjection("gemini"));
        Assert.False(McpConfigInjector.SupportsCliInjection(null));
    }

    [Fact]
    public void PlanCliAttachment_CodexHttpHeaders_ForwardedViaEnvHttpHeadersWithoutLeakingSecrets()
    {
        var injector = new McpConfigInjector();
        var servers = new List<McpServerRecord>
        {
            new()
            {
                Name = "company-api",
                Transport = McpTransportKinds.Http,
                Scope = McpScopes.Global,
                Enabled = true,
                Url = "https://mcp.example.com/v1",
                Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Authorization"] = "Bearer super-secret-token",
                    ["X-Api-Key"] = "key-42",
                },
                AssignMode = McpAssignModes.Selected,
                AssignedAgentIds = ["codex"],
            },
            new()
            {
                Name = "dotted-hdr",
                Transport = McpTransportKinds.Http,
                Scope = McpScopes.Global,
                Enabled = true,
                Url = "https://mcp2.example.com/v1",
                Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["X.Tenant"] = "acme",
                    ["X-Tenant"] = "acme-dash",
                },
                AssignMode = McpAssignModes.Selected,
                AssignedAgentIds = ["codex"],
            },
        };

        var attachment = injector.PlanCliAttachment("codex", servers, "/work/repo", _cacheDir);
        Assert.NotNull(attachment);

        // Secrets must live in environment variables, never in plaintext CLI arguments.
        Assert.DoesNotContain(attachment!.Arguments, static a => a.Contains("super-secret-token", StringComparison.Ordinal));
        Assert.DoesNotContain(attachment.Arguments, static a => a.Contains("key-42", StringComparison.Ordinal));

        Assert.Contains("mcp_servers.company-api.url=\"https://mcp.example.com/v1\"", attachment.Arguments);
        Assert.Contains("mcp_servers.company-api.env_http_headers.Authorization=\"OCTOPUS_MCP_0_HDR_AUTHORIZATION\"", attachment.Arguments);
        Assert.Contains("mcp_servers.company-api.env_http_headers.X-Api-Key=\"OCTOPUS_MCP_0_HDR_X_API_KEY\"", attachment.Arguments);
        Assert.Equal("Bearer super-secret-token", attachment.Environment["OCTOPUS_MCP_0_HDR_AUTHORIZATION"]);
        Assert.Equal("key-42", attachment.Environment["OCTOPUS_MCP_0_HDR_X_API_KEY"]);

        // Non-bare TOML header names fall back to an inline table and colliding sanitized keys get distinct env vars.
        Assert.Contains("mcp_servers.dotted-hdr.url=\"https://mcp2.example.com/v1\"", attachment.Arguments);
        var inlineArg = Assert.Single(attachment.Arguments, static a => a.StartsWith("mcp_servers.dotted-hdr.env_http_headers={", StringComparison.Ordinal));
        Assert.Contains("\"X.Tenant\"=\"OCTOPUS_MCP_1_HDR_X_TENANT\"", inlineArg, StringComparison.Ordinal);
        Assert.Contains("\"X-Tenant\"=\"OCTOPUS_MCP_1_HDR_X_TENANT_2\"", inlineArg, StringComparison.Ordinal);
        Assert.Equal("acme", attachment.Environment["OCTOPUS_MCP_1_HDR_X_TENANT"]);
        Assert.Equal("acme-dash", attachment.Environment["OCTOPUS_MCP_1_HDR_X_TENANT_2"]);
    }
}
