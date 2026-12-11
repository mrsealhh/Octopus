using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Mcp;
using Octopus.Agents.Signals;
using Octopus.App.Collab;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Plugins;
using Octopus.Plugins.Runtime;
using Octopus.Storage;

namespace Octopus.App.Plugins;

/// <summary>Result of running all enabled plugins' pre-launch hooks (<c>contributes.launchContributors</c>).</summary>
public sealed record PluginLaunchAugmentation(
    IReadOnlyList<AcpMcpServerConfig> McpServers,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string> Instructions,
    IReadOnlyList<string> PromptSuffixes)
{
    public static readonly PluginLaunchAugmentation Empty = new([], new Dictionary<string, string>(), [], []);
    public bool HasAny => McpServers.Count > 0 || Environment.Count > 0 || Instructions.Count > 0 || PromptSuffixes.Count > 0;
}

/// <summary>
/// Unified loopback Streamable HTTP MCP gateway (<c>octopus-plugins</c>) hosting in-process JS MCP tools
/// (<c>contributes.mcpTools</c>), plus dynamic/static external MCP server resolution (<c>contributes.mcpServers</c>)
/// and pre-launch augmentation (<c>contributes.launchContributors</c>) for both ACP GUI and CLI terminal agents.
/// </summary>
public sealed class PluginMcpServer : ICollabToolHandler, IPluginMcpAttachmentPlanner, IDisposable
{
    PluginMcpPlan? IPluginMcpAttachmentPlanner.PlanCliAttachment(
        string agentId,
        string itemId,
        string workingDirectory,
        string cacheDirectory,
        McpConfigInjector? mcpInjector,
        string? leaseId) =>
        PlanCliAttachment(agentId, itemId, workingDirectory, cacheDirectory, mcpInjector, leaseId) is { } r
            ? new PluginMcpPlan(r.Attachment, r.Lease)
            : null;
    public const string ServerName = "octopus-plugins";

    private const string Instructions =
        "Octopus plugin tools hosted safely inside the local Octopus workbench. " +
        "Each tool belongs to an enabled user-installed plugin and runs with the plugin's granted permissions.";

    private static readonly TimeSpan ToolCallTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LaunchHookTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Sensitive process/runtime environment variables that launch contributors may never override.</summary>
    private static readonly HashSet<string> BlockedEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "LD_PRELOAD", "LD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES", "DYLD_LIBRARY_PATH", "DYLD_FRAMEWORK_PATH",
        "NODE_OPTIONS", "PYTHONPATH", "RUBYOPT", "PERL5OPT", "BASH_ENV", "ENV", "ZDOTDIR",
        CollabMcpServer.TokenEnvVariable, CollabMcpServer.UrlEnvVariable, "OCTOPUS_SIGNAL_TOKEN", "OCTOPUS_SIGNAL_HTTP_URL",
    };

    private sealed record RuntimeToolMeta(string? Name, string? Description, JsonObject? InputSchema);

    private readonly PluginManager _manager;
    private readonly IProjectService? _projects;
    private readonly ISettingsStore? _settings;
    private readonly CollabMcpServer _server;
    private readonly ConcurrentDictionary<(string PluginId, string ToolId), RuntimeToolMeta> _toolMeta = new();
    private readonly object _mapGate = new();
    private Dictionary<string, (PluginHost Host, McpToolContribution Tool)> _toolLookup = new(StringComparer.Ordinal);
    private bool _disposed;

    public PluginMcpServer(PluginManager manager, IProjectService? projects = null, ISettingsStore? settings = null)
    {
        _manager = manager;
        _projects = projects;
        _settings = settings;
        _server = new CollabMcpServer(ServerName, Instructions, BuildToolSchemas);
        _server.AttachHandler(this);
    }

    public bool IsRunning => _server.IsRunning;
    public string? EndpointUrl => _server.EndpointUrl;

    public bool Start() => !_disposed && _server.Start();

    public void SetToolMeta(PluginHost plugin, string toolId, string? name, string? description, JsonObject? inputSchema)
    {
        if (!plugin.Manifest.Contributes.McpTools.Any(t => t.Id == toolId)) return;
        _toolMeta[(plugin.Id, toolId)] = new RuntimeToolMeta(name, description, inputSchema?.DeepClone() as JsonObject);
    }

    public void RemoveToolMeta(PluginHost plugin, string toolId) =>
        _toolMeta.TryRemove((plugin.Id, toolId), out _);

    public void RemoveAll(PluginHost plugin)
    {
        foreach (var key in _toolMeta.Keys.Where(k => k.PluginId == plugin.Id).ToList())
        {
            _toolMeta.TryRemove(key, out _);
        }
    }

    /// <summary>True when at least one enabled plugin with <c>mcp.tools</c> permission declares a matching tool.</summary>
    public bool HasToolsFor(string agentId, string? projectPath) =>
        EnumerateEligibleTools(agentId, projectPath).Any();

    /// <summary>
    /// Ensures the local gateway is running and mints a per-session lease + <see cref="AcpMcpServerConfig"/> for ACP.
    /// Returns null when no enabled plugin provides MCP tools for this agent/project.
    /// </summary>
    public (AcpMcpServerConfig Config, IDisposable Lease)? TryBuildAcpGatewayLease(
        string itemId,
        string agentId,
        string? projectPath,
        string? forwarderExecutable,
        string? leaseId = null)
    {
        if (_disposed || !HasToolsFor(agentId, projectPath)) return null;
        if (!Start()) return null;
        return _server.TryBuildAcpServerConfigLease(itemId, forwarderExecutable, leaseId);
    }

    /// <summary>Resolves static and dynamic <c>contributes.mcpServers</c> from enabled plugins holding <c>mcp.servers</c>.</summary>
    public async Task<IReadOnlyList<AcpMcpServerConfig>> ResolveExternalMcpServersAsync(
        string agentId,
        string? projectPath,
        string? itemId,
        CancellationToken ct = default)
    {
        var results = new List<AcpMcpServerConfig>();
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];

        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("mcp.servers")) continue;
            foreach (var contribution in host.Manifest.Contributes.McpServers)
            {
                if (!MatchesTarget(contribution.Agents, contribution.When, agentId, projectPath)) continue;

                AcpMcpServerConfig? resolved = null;
                if (contribution.Dynamic)
                {
                    resolved = await ResolveDynamicServerAsync(host, contribution, agentId, projectPath, itemId, ct).ConfigureAwait(false);
                }
                else
                {
                    resolved = ToAcpConfig(contribution);
                }

                if (resolved is { Enabled: true } && !string.IsNullOrWhiteSpace(resolved.Name) && seen.Add(resolved.Name))
                {
                    results.Add(resolved);
                }
            }
        }
        return results;
    }

    /// <summary>Runs all enabled plugins' <c>contributes.launchContributors</c> before an agent session starts.</summary>
    public async Task<PluginLaunchAugmentation> RunLaunchContributorsAsync(
        string agentId,
        string? projectPath,
        string? itemId,
        CancellationToken ct = default)
    {
        var mcpServers = new List<AcpMcpServerConfig>();
        Dictionary<string, string> env = [with(StringComparer.Ordinal)];
        var instructions = new List<string>();
        var suffixes = new List<string>();

        var context = new JsonObject
        {
            ["agentId"] = agentId,
            ["projectPath"] = projectPath,
            ["itemId"] = itemId,
        };

        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("agents.launchHooks")) continue;
            if (host.Manifest.Contributes.LaunchContributors.Count == 0) continue;

            var active = await _manager.EnsureActiveAsync(host.Id, ct).ConfigureAwait(false);
            if (active is null) continue;

            foreach (var contributor in host.Manifest.Contributes.LaunchContributors)
            {
                if (!active.Providers.Contains(("launchContributor", contributor.Id))) continue;
                try
                {
                    var json = await active.InvokeAsync(
                        $"agent.launch:{contributor.Id}",
                        new JsonArray(context.DeepClone()),
                        LaunchHookTimeout,
                        ct).ConfigureAwait(false);
                    if (JsonNode.Parse(json) is not JsonObject obj) continue;

                    if (obj["instructions"]?.GetValue<string>() is { Length: > 0 } inst)
                    {
                        instructions.Add(inst);
                    }
                    if (obj["promptSuffix"]?.GetValue<string>() is { Length: > 0 } suffix)
                    {
                        suffixes.Add(suffix);
                    }
                    if (obj["env"] is JsonObject envObj)
                    {
                        foreach (var (k, v) in envObj)
                        {
                            if (string.IsNullOrWhiteSpace(k) || BlockedEnvKeys.Contains(k)) continue;
                            if (v is JsonValue val && val.TryGetValue<string>(out var sv))
                            {
                                env[k] = sv;
                            }
                        }
                    }
                    if (active.Grants.Has("mcp.servers") && obj["mcpServers"] is JsonArray serverArr)
                    {
                        foreach (var node in serverArr)
                        {
                            if (node is JsonObject so && ParseAcpServerConfig(so, null) is { Enabled: true } cfg)
                            {
                                mcpServers.Add(cfg);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
                {
                    active.Write(PluginLogLevel.Warn, $"launchContributor {contributor.Id}: {ex.Message}");
                }
            }
        }

        return mcpServers.Count == 0 && env.Count == 0 && instructions.Count == 0 && suffixes.Count == 0
            ? PluginLaunchAugmentation.Empty
            : new PluginLaunchAugmentation(mcpServers, env, instructions, suffixes);
    }

    /// <summary>
    /// Plans a CLI attachment (flags + env) injecting both the <c>octopus-plugins</c> gateway (when tools exist)
    /// and any resolved external plugin MCP servers into terminal agent launches (Claude / Codex / OpenCode).
    /// </summary>
    public (SignalAttachment Attachment, IDisposable? Lease)? PlanCliAttachment(
        string agentId,
        string itemId,
        string? projectPath,
        string cacheDirectory,
        McpConfigInjector? injector = null,
        string? leaseId = null)
    {
        var records = new List<McpServerRecord>();
        IDisposable? gatewayLease = null;

        if (!_disposed && HasToolsFor(agentId, projectPath) && Start())
        {
            var effectiveLeaseId = string.IsNullOrWhiteSpace(leaseId) ? CollabMcpServer.NewLeaseId() : leaseId;
            if (_server.TryIssueLease(itemId, effectiveLeaseId, out var token, out var endpointUrl, out var gen))
            {
                gatewayLease = new ActionDisposable(() => _server.RevokeLease(itemId, effectiveLeaseId, gen));
                records.Add(new McpServerRecord
                {
                    Id = ServerName,
                    Name = ServerName,
                    Transport = McpTransportKinds.Http,
                    Url = endpointUrl,
                    Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Authorization"] = $"Bearer {token}",
                    },
                    Enabled = true,
                });
            }
        }

        // Static plugin external MCP servers are available synchronously for CLI launches.
        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("mcp.servers")) continue;
            foreach (var c in host.Manifest.Contributes.McpServers)
            {
                if (c.Dynamic || !MatchesTarget(c.Agents, c.When, agentId, projectPath)) continue;
                records.Add(ToMcpRecord(c));
            }
        }

        if (records.Count == 0)
        {
            gatewayLease?.Dispose();
            return null;
        }

        var attachment = (injector ?? new McpConfigInjector()).PlanCliAttachment(agentId, records, projectPath, cacheDirectory);
        if (attachment is null)
        {
            gatewayLease?.Dispose();
            return null;
        }
        return (attachment, gatewayLease);
    }

    /// <summary>Returns a read-only JSON summary of user + plugin MCP servers for <c>octopus.mcp.listServers()</c>.</summary>
    public JsonArray ListConfiguredServersJson()
    {
        var arr = new JsonArray();
        if (_settings is not null)
        {
            foreach (var s in _settings.Current.Agents.McpServers)
            {
                arr.Add((JsonNode)new JsonObject
                {
                    ["id"] = s.Id,
                    ["name"] = s.Name,
                    ["transport"] = s.Transport,
                    ["enabled"] = s.Enabled,
                    ["source"] = "user",
                });
            }
        }
        foreach (var host in ActiveHosts())
        {
            foreach (var s in host.Manifest.Contributes.McpServers)
            {
                arr.Add((JsonNode)new JsonObject
                {
                    ["id"] = s.Id,
                    ["name"] = s.Name,
                    ["transport"] = s.Transport,
                    ["dynamic"] = s.Dynamic,
                    ["enabled"] = host.Grants.Has("mcp.servers"),
                    ["source"] = "plugin",
                    ["pluginId"] = host.Id,
                });
            }
            foreach (var t in host.Manifest.Contributes.McpTools)
            {
                arr.Add((JsonNode)new JsonObject
                {
                    ["id"] = t.Id,
                    ["name"] = NormalizeToolName(host.Id, t),
                    ["transport"] = "hosted-tool",
                    ["enabled"] = host.Grants.Has("mcp.tools"),
                    ["source"] = "plugin",
                    ["pluginId"] = host.Id,
                });
            }
        }
        return arr;
    }

    // ---------------------------------------------------------------- ICollabToolHandler (MCP gateway)

    public JsonArray ListTools() => BuildToolSchemas();

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        (PluginHost Host, McpToolContribution Tool) target;
        lock (_mapGate)
        {
            if (!_toolLookup.TryGetValue(toolName, out target))
            {
                BuildToolSchemas();
                if (!_toolLookup.TryGetValue(toolName, out target))
                {
                    return McpError($"Unknown plugin MCP tool \"{toolName}\".");
                }
            }
        }

        if (!target.Host.Grants.Has("mcp.tools"))
        {
            return McpError($"Plugin \"{target.Host.Id}\" does not have the \"mcp.tools\" permission.");
        }

        var active = await _manager.EnsureActiveAsync(target.Host.Id, cancellationToken).ConfigureAwait(false);
        if (active is null)
        {
            return McpError($"Plugin \"{target.Host.Id}\" failed to activate.");
        }
        if (!active.Providers.Contains(("mcpTool", target.Tool.Id)))
        {
            return McpError($"Plugin \"{target.Host.Id}\" did not call octopus.mcp.registerTool('{target.Tool.Id}', ...).");
        }

        var callerContext = BuildCallerContext(callerItemId);
        try
        {
            var rawJson = await active.InvokeAsync(
                $"mcp.tool:{target.Tool.Id}",
                new JsonArray(arguments?.DeepClone() ?? new JsonObject(), callerContext),
                ToolCallTimeout,
                cancellationToken).ConfigureAwait(false);
            return NormalizeMcpResult(rawJson);
        }
        catch (TimeoutException)
        {
            return McpError($"Plugin MCP tool \"{toolName}\" timed out after {ToolCallTimeout.TotalSeconds:0}s.");
        }
        catch (PluginInvokeException ex)
        {
            return McpError($"Plugin MCP tool \"{toolName}\" failed: {ex.Message}");
        }
    }

    private JsonArray BuildToolSchemas()
    {
        var schemas = new JsonArray();
        Dictionary<string, (PluginHost, McpToolContribution)> lookup = [with(StringComparer.Ordinal)];

        foreach (var (host, tool) in EnumerateEligibleTools(agentId: null, projectPath: null))
        {
            _toolMeta.TryGetValue((host.Id, tool.Id), out var meta);
            var exposedName = NormalizeToolName(host.Id, tool, meta?.Name);
            if (!lookup.TryAdd(exposedName, (host, tool))) continue;

            var language = _settings?.Current.Appearance.Language;
            var description = !string.IsNullOrWhiteSpace(meta?.Description)
                ? meta!.Description!
                : (tool.Localized.Pick(language, "description") ?? tool.Description);
            JsonObject inputSchema;
            if (meta?.InputSchema is not null)
            {
                inputSchema = (JsonObject)meta.InputSchema.DeepClone();
            }
            else if (!string.IsNullOrWhiteSpace(tool.InputSchemaJson))
            {
                try { inputSchema = JsonNode.Parse(tool.InputSchemaJson) as JsonObject ?? DefaultInputSchema(); }
                catch (JsonException) { inputSchema = DefaultInputSchema(); }
            }
            else
            {
                inputSchema = DefaultInputSchema();
            }

            schemas.Add((JsonNode)new JsonObject
            {
                ["name"] = exposedName,
                ["description"] = $"[{host.Manifest.NameFor(language)}] {description}".Trim(),
                ["inputSchema"] = inputSchema,
            });
        }

        lock (_mapGate)
        {
            _toolLookup = lookup;
        }
        return schemas;
    }

    // ---------------------------------------------------------------- helpers

    private IEnumerable<(PluginHost Host, McpToolContribution Tool)> EnumerateEligibleTools(string? agentId, string? projectPath)
    {
        foreach (var host in ActiveHosts())
        {
            if (!host.Grants.Has("mcp.tools")) continue;
            foreach (var tool in host.Manifest.Contributes.McpTools)
            {
                if (agentId is not null && !MatchesTarget(tool.Agents, tool.When, agentId, projectPath)) continue;
                yield return (host, tool);
            }
        }
    }

    private IEnumerable<PluginHost> ActiveHosts() =>
        _manager.Hosts.Where(h => h.State is not (PluginHostState.Failed or PluginHostState.Stopped));

    private async Task<AcpMcpServerConfig?> ResolveDynamicServerAsync(
        PluginHost host,
        McpServerContribution contribution,
        string agentId,
        string? projectPath,
        string? itemId,
        CancellationToken ct)
    {
        var active = await _manager.EnsureActiveAsync(host.Id, ct).ConfigureAwait(false);
        if (active is null || !active.Providers.Contains(("mcpServer", contribution.Id))) return null;
        try
        {
            var ctx = new JsonObject
            {
                ["agentId"] = agentId,
                ["projectPath"] = projectPath,
                ["itemId"] = itemId,
                ["serverId"] = contribution.Id,
            };
            var json = await active.InvokeAsync($"mcp.server:{contribution.Id}", new JsonArray(ctx), LaunchHookTimeout, ct).ConfigureAwait(false);
            if (JsonNode.Parse(json) is not JsonObject obj) return null;
            return ParseAcpServerConfig(obj, contribution);
        }
        catch (Exception ex) when (ex is PluginInvokeException or TimeoutException or OperationCanceledException or JsonException)
        {
            active.Write(PluginLogLevel.Warn, $"mcpServer {contribution.Id}: {ex.Message}");
            return null;
        }
    }

    private JsonObject BuildCallerContext(string callerItemId)
    {
        var ctx = new JsonObject { ["itemId"] = callerItemId };
        if (_projects is not null)
        {
            foreach (var p in _projects.Projects)
            {
                var item = p.Items.FirstOrDefault(i => i.Id == callerItemId);
                if (item is null) continue;
                ctx["projectId"] = p.Id;
                ctx["projectName"] = p.Name;
                ctx["projectPath"] = item.WorkingDirectory ?? p.Path;
                ctx["agentId"] = item.AgentId;
                break;
            }
        }
        return ctx;
    }

    private static bool MatchesTarget(IReadOnlyList<string> agents, string? when, string agentId, string? projectPath)
    {
        if (agents.Count > 0 && !agents.Any(a => string.Equals(a, agentId, StringComparison.OrdinalIgnoreCase) || a == "*"))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(when) || when.Equals("any", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (when.Equals("hasProject", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(projectPath);
        }
        return true;
    }

    private static string NormalizeToolName(string pluginId, McpToolContribution tool, string? overrideName = null)
    {
        var raw = !string.IsNullOrWhiteSpace(overrideName) ? overrideName!
            : !string.IsNullOrWhiteSpace(tool.Name) ? tool.Name
            : $"{pluginId}_{tool.Id}";
        var chars = raw.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray();
        return new string(chars);
    }

    private static JsonObject DefaultInputSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
    };

    private static JsonObject NormalizeMcpResult(string rawJson)
    {
        try
        {
            var node = JsonNode.Parse(rawJson);
            if (node is JsonObject obj && obj["content"] is JsonArray)
            {
                return obj;
            }
            var text = node switch
            {
                null => "",
                JsonValue v when v.TryGetValue<string>(out var s) => s,
                _ => node.ToJsonString(),
            };
            return new JsonObject
            {
                ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text }),
            };
        }
        catch (JsonException)
        {
            return new JsonObject
            {
                ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = rawJson }),
            };
        }
    }

    private static JsonObject McpError(string message) => new()
    {
        ["isError"] = true,
        ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = message }),
    };

    private static AcpMcpServerConfig ToAcpConfig(McpServerContribution c) => new()
    {
        Name = c.Name.Trim(),
        Transport = McpTransportKinds.Normalize(c.Transport),
        Command = string.IsNullOrWhiteSpace(c.Command) ? null : c.Command.Trim(),
        Args = [.. c.Args],
        Env = new Dictionary<string, string>(c.Env, StringComparer.Ordinal),
        Url = string.IsNullOrWhiteSpace(c.Url) ? null : c.Url.Trim(),
        Headers = new Dictionary<string, string>(c.Headers, StringComparer.OrdinalIgnoreCase),
        Enabled = true,
    };

    private static McpServerRecord ToMcpRecord(McpServerContribution c) => new()
    {
        Id = c.Id,
        Name = c.Name,
        Transport = c.Transport,
        Command = c.Command,
        Args = [.. c.Args],
        Env = new Dictionary<string, string>(c.Env, StringComparer.Ordinal),
        Url = c.Url,
        Headers = new Dictionary<string, string>(c.Headers, StringComparer.OrdinalIgnoreCase),
        Enabled = true,
    };

    private static AcpMcpServerConfig? ParseAcpServerConfig(JsonObject obj, McpServerContribution? defaults)
    {
        if (obj["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var enabled) && !enabled)
        {
            return null;
        }
        var name = (obj["name"]?.GetValue<string>() ?? defaults?.Name)?.Trim();
        if (string.IsNullOrWhiteSpace(name)) return null;
        var rawTransport = (obj["transport"]?.GetValue<string>()
            ?? obj["type"]?.GetValue<string>()
            ?? defaults?.Transport)?.Trim().ToLowerInvariant();
        var command = (obj["command"]?.GetValue<string>() ?? defaults?.Command)?.Trim();
        var url = (obj["url"]?.GetValue<string>() ?? defaults?.Url)?.Trim();
        var transport = string.IsNullOrWhiteSpace(rawTransport)
            ? (!string.IsNullOrWhiteSpace(command) ? McpTransportKinds.Stdio : !string.IsNullOrWhiteSpace(url) ? McpTransportKinds.Http : McpTransportKinds.Stdio)
            : rawTransport;
        if (transport is not (McpTransportKinds.Stdio or McpTransportKinds.Http or McpTransportKinds.Sse or "auto"))
        {
            return null;
        }
        if (transport == McpTransportKinds.Stdio && string.IsNullOrWhiteSpace(command)) return null;
        if (transport is McpTransportKinds.Http or McpTransportKinds.Sse
            && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
        {
            return null;
        }
        if (transport == "auto" && string.IsNullOrWhiteSpace(command) && string.IsNullOrWhiteSpace(url)) return null;

        var args = new List<string>(defaults?.Args ?? []);
        if (obj["args"] is JsonArray argArr)
        {
            args.Clear();
            foreach (var a in argArr)
            {
                if (a is JsonValue av && av.TryGetValue<string>(out var s)) args.Add(s);
            }
        }
        var env = new Dictionary<string, string>(defaults?.Env ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        if (obj["env"] is JsonObject envObj)
        {
            foreach (var (k, v) in envObj)
            {
                if (v is JsonValue vv && vv.TryGetValue<string>(out var s)) env[k] = s;
            }
        }
        var headers = new Dictionary<string, string>(defaults?.Headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        if (obj["headers"] is JsonObject hdrObj)
        {
            foreach (var (k, v) in hdrObj)
            {
                if (v is JsonValue hv && hv.TryGetValue<string>(out var s)) headers[k] = s;
            }
        }
        return new AcpMcpServerConfig
        {
            Name = name,
            Transport = transport,
            Command = command,
            Args = args,
            Env = env,
            Url = url,
            Headers = headers,
            Enabled = true,
        };
    }

    private sealed class ActionDisposable(Action action) : IDisposable
    {
        private Action? _action = action;
        public void Dispose() => Interlocked.Exchange(ref _action, null)?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _server.Dispose();
    }
}
