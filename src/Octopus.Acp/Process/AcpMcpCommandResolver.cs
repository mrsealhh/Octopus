using Octopus.Agents;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Acp.Process;

/// <summary>
/// Resolves stdio MCP server commands (bare names like <c>npx</c> / <c>uvx</c>, <c>~/...</c> paths, or
/// working-directory-relative paths) to absolute paths before sending them to local ACP child processes.
/// The ACP specification requires <c>McpServerStdio.command</c> to be an absolute path, and strict adapters
/// such as <c>codex-acp</c> reject session startup when given relative or bare commands.
/// </summary>
public static class AcpMcpCommandResolver
{
    public static IReadOnlyList<AcpMcpServerConfig> Resolve(
        IReadOnlyList<AcpMcpServerConfig>? servers,
        IExecutableLocator? locator,
        IReadOnlyDictionary<string, string>? environment,
        string? workingDirectory,
        Action<string>? onDiagnostic = null)
    {
        return Resolve(
            servers,
            locator,
            environment,
            workingDirectory,
            homeDirectory: null,
            extraSearchDirectories: null,
            onDiagnostic: onDiagnostic);
    }

    internal static IReadOnlyList<AcpMcpServerConfig> Resolve(
        IReadOnlyList<AcpMcpServerConfig>? servers,
        IExecutableLocator? locator,
        IReadOnlyDictionary<string, string>? environment,
        string? workingDirectory,
        string? homeDirectory,
        IReadOnlyList<string>? extraSearchDirectories,
        Action<string>? onDiagnostic = null)
    {
        if (servers is not { Count: > 0 })
        {
            return servers ?? [];
        }

        var defaultHome = homeDirectory
            ?? TryGetEnvValue(environment, "HOME")
            ?? TryGetEnvValue(environment, "USERPROFILE")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var basePath = TryGetEnvValue(environment, "PATH") ?? Environment.GetEnvironmentVariable("PATH");
        var extras = extraSearchDirectories ?? AgentSearchPaths.ForThisMachine();
        var mergedBasePath = CombinePaths(basePath, extras);

        List<AcpMcpServerConfig>? updated = null;
        for (var i = 0; i < servers.Count; i++)
        {
            var server = servers[i];
            if (server is null)
            {
                continue;
            }
            var resolved = ResolveOne(server, locator, environment, mergedBasePath, defaultHome, workingDirectory, onDiagnostic);
            if (!ReferenceEquals(resolved, server))
            {
                if (updated is null)
                {
                    updated = new List<AcpMcpServerConfig>(servers.Count);
                    for (var j = 0; j < i; j++)
                    {
                        updated.Add(servers[j]);
                    }
                }
                updated.Add(resolved);
            }
            else
            {
                updated?.Add(server);
            }
        }

        return updated ?? servers;
    }

    private static AcpMcpServerConfig ResolveOne(
        AcpMcpServerConfig server,
        IExecutableLocator? locator,
        IReadOnlyDictionary<string, string>? environment,
        string? baseSearchPath,
        string? defaultHome,
        string? workingDirectory,
        Action<string>? onDiagnostic)
    {
        if (!server.Enabled || string.IsNullOrWhiteSpace(server.Command))
        {
            return server;
        }

        var rawCommand = server.Command.Trim();
        var serverHome = TryGetEnvValue(server.Env, "HOME")
            ?? TryGetEnvValue(server.Env, "USERPROFILE")
            ?? defaultHome;
        var expanded = ExpandHome(rawCommand, serverHome, key => LookupEnv(server.Env, environment, key));

        var serverPathOverride = TryGetEnvValue(server.Env, "PATH");
        var searchPath = string.IsNullOrWhiteSpace(serverPathOverride)
            ? baseSearchPath
            : PrependPath(serverPathOverride, baseSearchPath);

        var resolvedCommand = ResolveCommand(expanded, rawCommand, server.Name, locator, searchPath, workingDirectory, onDiagnostic);
        if (string.Equals(resolvedCommand, server.Command, StringComparison.Ordinal))
        {
            return server;
        }

        return new AcpMcpServerConfig
        {
            Name = server.Name,
            Transport = server.Transport,
            Command = resolvedCommand,
            Args = [.. server.Args],
            Env = new Dictionary<string, string>(server.Env),
            Url = server.Url,
            Headers = new Dictionary<string, string>(server.Headers),
            Enabled = server.Enabled,
        };
    }

    private static string ResolveCommand(
        string expanded,
        string rawCommand,
        string serverName,
        IExecutableLocator? locator,
        string? searchPath,
        string? workingDirectory,
        Action<string>? onDiagnostic)
    {
        if (Path.IsPathFullyQualified(expanded))
        {
            // On Windows a fully qualified command may omit its PATHEXT extension (e.g. "...\npx" -> "...\npx.cmd").
            if (locator is not null && !File.Exists(expanded))
            {
                var found = locator.FindAll(expanded, searchPath);
                if (found.Count > 0)
                {
                    return EnsureAbsoluteIfRelative(found[0], workingDirectory);
                }
            }
            return expanded;
        }

        if (expanded.AsSpan().IndexOfAny('/', '\\') >= 0)
        {
            if (!string.IsNullOrWhiteSpace(workingDirectory) && Path.IsPathFullyQualified(workingDirectory))
            {
                var combined = Path.GetFullPath(expanded, workingDirectory);
                if (locator is not null)
                {
                    var found = locator.FindAll(combined, searchPath);
                    if (found.Count > 0)
                    {
                        return EnsureAbsoluteIfRelative(found[0], workingDirectory);
                    }
                }
                return combined;
            }
            return expanded;
        }

        if (locator is not null)
        {
            var found = locator.FindAll(expanded, searchPath);
            if (found.Count > 0)
            {
                return EnsureAbsoluteIfRelative(found[0], workingDirectory);
            }
            onDiagnostic?.Invoke(
                $"MCP server '{serverName}' command '{rawCommand}' could not be resolved to an absolute path from PATH.");
        }

        return expanded;
    }

    private static string EnsureAbsoluteIfRelative(string candidate, string? workingDirectory)
    {
        if (string.IsNullOrEmpty(candidate)
            || Path.IsPathFullyQualified(candidate)
            || candidate.StartsWith('/'))
        {
            return candidate;
        }
        return !string.IsNullOrWhiteSpace(workingDirectory) && Path.IsPathFullyQualified(workingDirectory)
            ? Path.GetFullPath(candidate, workingDirectory)
            : Path.GetFullPath(candidate);
    }

    private static string ExpandHome(string command, string? home, Func<string, string?> getEnv)
    {
        if ((command.StartsWith("~/", StringComparison.Ordinal) || command.StartsWith("~\\", StringComparison.Ordinal))
            && !string.IsNullOrEmpty(home))
        {
            return AgentSearchPaths.Expand(command, home, getEnv);
        }
        return command;
    }

    private static string? LookupEnv(
        IReadOnlyDictionary<string, string>? primary,
        IReadOnlyDictionary<string, string>? secondary,
        string key) =>
        TryGetEnvValue(primary, key)
        ?? TryGetEnvValue(secondary, key)
        ?? Environment.GetEnvironmentVariable(key);

    private static string? TryGetEnvValue(IReadOnlyDictionary<string, string>? env, string key)
    {
        if (env is null || env.Count == 0)
        {
            return null;
        }
        if (env.TryGetValue(key, out var exact) && !string.IsNullOrWhiteSpace(exact))
        {
            return exact;
        }
        foreach (var (k, v) in env)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v))
            {
                return v;
            }
        }
        return null;
    }

    private static string? PrependPath(string prefix, string? existing)
    {
        if (string.IsNullOrWhiteSpace(existing))
        {
            return prefix;
        }
        var extraEntries = existing.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        return CombinePaths(prefix, extraEntries);
    }

    private static string? CombinePaths(string? path, IReadOnlyList<string> extras)
    {
        if (extras.Count == 0)
        {
            return path;
        }
        var seen = new HashSet<string>(
            (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries),
            StringComparer.Ordinal);
        var added = new List<string>();
        foreach (var dir in extras)
        {
            if (!string.IsNullOrWhiteSpace(dir) && seen.Add(dir))
            {
                added.Add(dir);
            }
        }
        if (added.Count == 0)
        {
            return path;
        }
        return string.IsNullOrWhiteSpace(path)
            ? string.Join(Path.PathSeparator, added)
            : $"{path}{Path.PathSeparator}{string.Join(Path.PathSeparator, added)}";
    }
}
