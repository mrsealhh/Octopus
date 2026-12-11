using System.Security.Cryptography;
using System.Text;
using Octopus.Agents;
using Octopus.Core.Agents;

namespace Octopus.App.Remote;

/// <summary>Keeps CLI/API discovery off the agent-list RPC and isolates slow or failing agents.</summary>
internal sealed class HostAgentModels(IModelDiscovery? discovery, Action changed) : IDisposable
{
    private sealed class State
    {
        public IReadOnlyList<AgentOption> Models { get; set; } = [];
        public DateTimeOffset AttemptedAt { get; set; }
        public bool Running { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, State> _states = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    public IReadOnlyList<AgentOption> GetModels(AgentDefinition definition, string executable, AgentProfile profile)
    {
        var builtIn = definition.Capabilities.Model?.Options ?? [];
        if (discovery is null || definition.Capabilities.Model?.Discover is null || string.IsNullOrWhiteSpace(executable)) return builtIn;
        var environment = AgentDiscoveryEnvironment.BuildOverrides(definition, profile);
        var fingerprint = string.Join('\n', environment.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));
        var key = definition.Id + "\0" + executable + "\0" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint)));
        lock (_gate)
        {
            if (_disposed) return builtIn;
            if (!_states.TryGetValue(key, out var state)) _states[key] = state = new State();
            if (!state.Running && DateTimeOffset.UtcNow - state.AttemptedAt >= TimeSpan.FromSeconds(30))
            {
                state.Running = true;
                state.AttemptedAt = DateTimeOffset.UtcNow;
                var cancellationToken = _lifetime.Token;
                _ = Task.Run(() => DiscoverAsync(key, state, definition, executable, environment, cancellationToken));
            }
            return [.. state.Models.Concat(builtIn).DistinctBy(option => option.Id, StringComparer.Ordinal)];
        }
    }

    private async Task DiscoverAsync(string key, State state, AgentDefinition definition, string executable,
        IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
    {
        try
        {
            var models = await discovery!.DiscoverAsync(definition, executable, cancellationToken: cancellationToken, environmentOverrides: environment).ConfigureAwait(false);
            bool updated;
            lock (_gate)
            {
                if (_disposed || !_states.TryGetValue(key, out var current) || !ReferenceEquals(current, state)) return;
                updated = !state.Models.Select(model => (model.Id, model.DisplayLabel)).SequenceEqual(models.Select(model => (model.Id, model.DisplayLabel)));
                state.Models = models;
            }
            if (updated) changed();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Keep the last successful options; failure of one CLI must not affect the others.
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            lock (_gate) state.Running = false;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            _lifetime.Dispose();
            _states.Clear();
        }
    }
}
