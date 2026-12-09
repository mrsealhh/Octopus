using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents.Signals;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Mcp;
using Octopus.Platform.Unix;

namespace Octopus.Agents.Mcp;

/// <summary>
/// Resolves unified <see cref="McpServerRecord"/> entries for a given agent and project,
/// translating them both to ACP <see cref="AcpMcpServerConfig"/> and to per-CLI formats
/// (Claude <c>--mcp-config</c>, Codex <c>-c mcp_servers.*</c>, OpenCode <c>OPENCODE_CONFIG_CONTENT</c>).
/// </summary>
public sealed class McpConfigInjector
{
    public IReadOnlyList<AcpMcpServerConfig> ResolveForAgent(
        IEnumerable<McpServerRecord>? servers,
        string agentId,
        string? projectPath = null)
    {
        if (servers is null || string.IsNullOrWhiteSpace(agentId)) return [];
        var resolved = new List<AcpMcpServerConfig>();
        HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var server in OrderByPrecedence(servers))
        {
            if (server is null || !server.AppliesTo(agentId, projectPath)) continue;
            var cfg = server.ToAcpConfig();
            if (string.IsNullOrWhiteSpace(cfg.Name) || !seen.Add(cfg.Name)) continue;
            resolved.Add(cfg);
        }
        return resolved;
    }

    /// <summary>
    /// Orders MCP server records so first-seen-wins resolution enforces
    /// <c>Global User &lt; .octopus/team.json &lt; Local Project Override</c> deterministically.
    /// </summary>
    private static IEnumerable<McpServerRecord> OrderByPrecedence(IEnumerable<McpServerRecord> servers) =>
        servers.OrderBy(static server =>
        {
            if (server is null) return 3;
            if (server.IsTeamSourced) return 1;
            return McpScopes.Normalize(server.Scope) == McpScopes.Project ? 0 : 2;
        });

    /// <summary>Builds CLI arguments and environment variables to inject user MCP servers into terminal agents.</summary>
    public SignalAttachment? PlanCliAttachment(
        string agentId,
        IEnumerable<McpServerRecord>? servers,
        string? projectPath,
        string cacheDirectory)
    {
        var applicable = ResolveForAgent(servers, agentId, projectPath);
        if (applicable.Count == 0) return null;

        var id = agentId.Trim().ToLowerInvariant();
        return id switch
        {
            "claude" => BuildClaudeAttachment(applicable, cacheDirectory),
            "codex" => BuildCodexAttachment(applicable),
            "opencode" => BuildOpenCodeAttachment(applicable),
            _ => null,
        };
    }

    private static SignalAttachment? BuildClaudeAttachment(IReadOnlyList<AcpMcpServerConfig> servers, string cacheDirectory)
    {
        var mcpServers = new JsonObject();
        Dictionary<string, string> env = [with(StringComparer.Ordinal)];
        var idx = 0;

        foreach (var s in servers)
        {
            var entry = new JsonObject();
            if (s.Transport == McpTransportKinds.Stdio)
            {
                if (string.IsNullOrWhiteSpace(s.Command)) continue;
                entry["command"] = s.Command;
                if (s.Args is { Count: > 0 })
                {
                    var arr = new JsonArray();
                    foreach (var a in s.Args) arr.Add((JsonNode?)JsonValue.Create(a));
                    entry["args"] = arr;
                }
                if (s.Env is { Count: > 0 })
                {
                    var envObj = new JsonObject();
                    foreach (var (k, v) in s.Env)
                    {
                        var varName = $"OCTOPUS_MCP_{idx}_{SanitizeEnvKey(k)}";
                        env[varName] = v;
                        envObj[k] = $"${{{varName}}}";
                    }
                    entry["env"] = envObj;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(s.Url)) continue;
                entry["type"] = s.Transport;
                entry["url"] = s.Url;
                if (s.Headers is { Count: > 0 })
                {
                    var hdrObj = new JsonObject();
                    foreach (var (k, v) in s.Headers)
                    {
                        var varName = $"OCTOPUS_MCP_{idx}_HDR_{SanitizeEnvKey(k)}";
                        env[varName] = v;
                        hdrObj[k] = $"${{{varName}}}";
                    }
                    entry["headers"] = hdrObj;
                }
            }
            mcpServers[s.Name] = entry;
            idx++;
        }

        if (mcpServers.Count == 0) return null;

        var doc = new JsonObject { ["mcpServers"] = mcpServers };
        var json = doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16].ToLowerInvariant();
        var filePath = WritePrivateConfigIfChanged(cacheDirectory, $"claude-{hash}.json", json);

        return new SignalAttachment(["--mcp-config", filePath], env);
    }

    private static SignalAttachment? BuildCodexAttachment(IReadOnlyList<AcpMcpServerConfig> servers)
    {
        var args = new List<string>();
        Dictionary<string, string> env = [with(StringComparer.Ordinal)];

        foreach (var s in servers)
        {
            var key = BotCatalog.NormalizeMcpServerName(s.Name);
            if (s.Transport == McpTransportKinds.Stdio)
            {
                if (string.IsNullOrWhiteSpace(s.Command)) continue;
                args.Add("-c");
                args.Add($"mcp_servers.{key}.command={TomlString(s.Command)}");
                if (s.Args is { Count: > 0 })
                {
                    var items = string.Join(", ", s.Args.Select(TomlString));
                    args.Add("-c");
                    args.Add($"mcp_servers.{key}.args=[{items}]");
                }
                if (s.Env is { Count: > 0 })
                {
                    var envNames = new List<string>();
                    foreach (var (k, v) in s.Env)
                    {
                        env[k] = v;
                        envNames.Add(TomlString(k));
                    }
                    args.Add("-c");
                    args.Add($"mcp_servers.{key}.env_vars=[{string.Join(", ", envNames)}]");
                }
            }
            else if (!string.IsNullOrWhiteSpace(s.Url))
            {
                args.Add("-c");
                args.Add($"mcp_servers.{key}.url={TomlString(s.Url)}");
            }
        }

        return args.Count == 0 ? null : new SignalAttachment(args, env);
    }

    private static SignalAttachment? BuildOpenCodeAttachment(IReadOnlyList<AcpMcpServerConfig> servers)
    {
        var mcp = new JsonObject();
        foreach (var s in servers)
        {
            var entry = new JsonObject { ["enabled"] = true };
            if (s.Transport == McpTransportKinds.Stdio)
            {
                if (string.IsNullOrWhiteSpace(s.Command)) continue;
                entry["type"] = "local";
                var cmd = new JsonArray { (JsonNode?)JsonValue.Create(s.Command) };
                if (s.Args is not null)
                {
                    foreach (var a in s.Args) cmd.Add((JsonNode?)JsonValue.Create(a));
                }
                entry["command"] = cmd;
                if (s.Env is { Count: > 0 })
                {
                    var envObj = new JsonObject();
                    foreach (var (k, v) in s.Env) envObj[k] = v;
                    entry["environment"] = envObj;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(s.Url)) continue;
                entry["type"] = "remote";
                entry["url"] = s.Url;
                if (s.Headers is { Count: > 0 })
                {
                    var hdrObj = new JsonObject();
                    foreach (var (k, v) in s.Headers) hdrObj[k] = v;
                    entry["headers"] = hdrObj;
                }
            }
            mcp[s.Name] = entry;
        }

        if (mcp.Count == 0) return null;
        var overlay = new JsonObject { ["mcp"] = mcp }.ToJsonString();
        return new SignalAttachment([], new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OPENCODE_CONFIG_CONTENT"] = overlay,
        });
    }

    /// <summary>
    /// Whether the agent's CLI honors only a single <c>--mcp-config</c> flag. Claude Code is such a CLI:
    /// a repeated flag replaces the earlier one instead of merging with it, so separate config files must
    /// be combined into one document rather than passed side by side. Agents whose CLI accepts repeated
    /// flags must not be listed here — their arguments are left untouched.
    /// </summary>
    public static bool TakesSingleMcpConfigFlag(string agentId) =>
        string.Equals(agentId?.Trim(), "claude", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Collapses every <c>--mcp-config &lt;file-or-json&gt;</c> pair in an argument list into a single pair
    /// pointing at a merged document (<c>{ "mcpServers": { ... } }</c>), for CLIs that keep only one flag
    /// (see <see cref="TakesSingleMcpConfigFlag"/>). Each value is either a JSON file path or an inline JSON
    /// string, matching the CLI's own accepted forms. Entries from later sources win on server-name
    /// conflicts, so the managed <c>octopus-collab</c> server cannot be shadowed by a user server of the
    /// same name. The merged file is content-addressed under the cache directory and, like the other
    /// generated configs, contains <c>${VAR}</c> references rather than secrets. The arguments are returned
    /// unchanged when fewer than two pairs exist or when any source cannot be read or parsed — that keeps
    /// the CLI's previous behavior instead of silently dropping half of its servers.
    /// </summary>
    public static IReadOnlyList<string> MergeMcpConfigArguments(
        string agentId,
        IReadOnlyList<string> arguments,
        string cacheDirectory)
    {
        if (!TakesSingleMcpConfigFlag(agentId)) return arguments;

        var flagIndexes = new List<int>();
        for (var i = 0; i + 1 < arguments.Count; i++)
        {
            if (arguments[i] == "--mcp-config")
            {
                flagIndexes.Add(i);
                i++;
            }
        }
        if (flagIndexes.Count < 2) return arguments;

        var merged = new JsonObject();
        try
        {
            foreach (var index in flagIndexes)
            {
                var value = arguments[index + 1];
                var text = value.TrimStart().StartsWith('{') ? value : File.ReadAllText(value);
                if (JsonNode.Parse(text) is not JsonObject doc) return arguments;
                if (doc["mcpServers"] is not JsonObject servers) continue;
                foreach (var (name, entry) in servers)
                {
                    merged[name] = entry?.DeepClone();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return arguments;
        }
        if (merged.Count == 0) return arguments;

        var json = new JsonObject { ["mcpServers"] = merged }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16].ToLowerInvariant();
        var filePath = WritePrivateConfigIfChanged(cacheDirectory, $"claude-merged-{hash}.json", json);

        List<string> result = [with(capacity: arguments.Count)];
        var inserted = false;
        for (var i = 0; i < arguments.Count; i++)
        {
            if (i + 1 < arguments.Count && arguments[i] == "--mcp-config")
            {
                if (!inserted)
                {
                    result.Add("--mcp-config");
                    result.Add(filePath);
                    inserted = true;
                }
                i++;
                continue;
            }
            result.Add(arguments[i]);
        }
        return result;
    }

    private static string WritePrivateConfigIfChanged(string cacheDirectory, string fileName, string json)
    {
        var dir = UnixFile.EnsurePrivateDirectory(Path.Combine(cacheDirectory, "user-mcp"));
        var filePath = Path.Combine(dir, fileName);
        if (File.Exists(filePath) && string.Equals(File.ReadAllText(filePath), json, StringComparison.Ordinal))
        {
            UnixFile.StripGroupAndOtherPermissions(filePath);
            return filePath;
        }

        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using (var fs = new FileStream(filePath, options))
        using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
        {
            writer.Write(json);
        }
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        return filePath;
    }

    private static string TomlString(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string SanitizeEnvKey(string key)
    {
        var sb = new StringBuilder(key.Length);
        foreach (var ch in key)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "VAL";
    }
}
