using Octopus.Core.Agents;

namespace Octopus.App.Remote;

/// <summary>Builds agent model-discovery environment overrides from an agent definition and profile.</summary>
public static class AgentDiscoveryEnvironment
{
    public static Dictionary<string, string> BuildOverrides(AgentDefinition definition, AgentProfile? profile)
    {
        Dictionary<string, string> env = [
            with(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)];
        if (profile is null)
        {
            return env;
        }
        foreach (var feature in definition.Capabilities.Features)
        {
            if (string.IsNullOrEmpty(feature.Env)) continue;
            if (!profile.Features.TryGetValue(feature.Id, out var raw) || string.IsNullOrWhiteSpace(raw)) continue;
            if (feature.Type == "bool")
            {
                if (string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    env[feature.Env] = string.IsNullOrEmpty(feature.EnvValue) ? "true" : feature.EnvValue;
                }
            }
            else if (feature.Type == "list")
            {
                var items = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (items.Length > 0) env[feature.Env] = string.Join(',', items);
            }
            else
            {
                env[feature.Env] = raw;
            }
        }
        foreach (var (k, v) in profile.Env)
        {
            env[k] = v;
        }
        return env;
    }
}
