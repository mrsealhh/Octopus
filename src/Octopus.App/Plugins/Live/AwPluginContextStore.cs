using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Octopus.Plugins.Runtime;

namespace Octopus.App.Plugins.Live;

/// <summary>
/// Reactive context-key store powering <c>octopus.context</c> (Engine &gt;= 2.7.0) and <c>when</c> clause
/// evaluation for menus, panels, keybindings, and slots in AwAUI.
/// </summary>
public sealed class AwPluginContextStore
{
    public const int MaxKeysPerPlugin = 32;

    private readonly ConcurrentDictionary<string, JsonNode?> _values = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _owners = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<PluginHost, byte> _listeners = new();

    public event EventHandler<string>? Changed;

    public void SetHost(string key, JsonNode? value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (_values.TryGetValue(key, out var existing) && JsonNode.DeepEquals(existing, value))
        {
            return;
        }

        _values[key] = value?.DeepClone();
        BroadcastChange(key, value);
    }

    public JsonNode? Get(string key) =>
        !string.IsNullOrWhiteSpace(key) && _values.TryGetValue(key, out var value) ? value?.DeepClone() : null;

    public bool SetPluginKey(PluginHost plugin, string key, JsonNode? value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var trimmed = key.Trim();
        var allowedPrefixA = $"plugin.{plugin.Id}.";
        var allowedPrefixB = $"{plugin.Id}.";
        if (!trimmed.StartsWith(allowedPrefixA, StringComparison.Ordinal)
            && !trimmed.StartsWith(allowedPrefixB, StringComparison.Ordinal))
        {
            plugin.Write(
                PluginLogLevel.Warn,
                $"context.set(\"{trimmed}\") denied: plugin context keys must start with \"{allowedPrefixA}\" or \"{allowedPrefixB}\".");
            return false;
        }

        if (value is null)
        {
            var removed = _values.TryRemove(trimmed, out _);
            _owners.TryRemove(trimmed, out _);
            if (removed)
            {
                BroadcastChange(trimmed, null);
            }

            return removed;
        }

        if (!_owners.ContainsKey(trimmed))
        {
            var owned = _owners.Values.Count(id => string.Equals(id, plugin.Id, StringComparison.Ordinal));
            if (owned >= MaxKeysPerPlugin)
            {
                plugin.Write(
                    PluginLogLevel.Warn,
                    $"context.set(\"{trimmed}\") denied: limit of {MaxKeysPerPlugin} context keys exceeded.");
                return false;
            }
        }

        if (_values.TryGetValue(trimmed, out var existing) && JsonNode.DeepEquals(existing, value))
        {
            return true;
        }

        _owners[trimmed] = plugin.Id;
        _values[trimmed] = value.DeepClone();
        BroadcastChange(trimmed, value);
        return true;
    }

    public void Subscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "context.changed")
        {
            _listeners[plugin] = 0;
        }
    }

    public void Unsubscribed(PluginHost plugin, PluginSubscription subscription)
    {
        if (subscription.Event == "context.changed")
        {
            _listeners.TryRemove(plugin, out _);
        }
    }

    public void RemoveAll(PluginHost plugin)
    {
        _listeners.TryRemove(plugin, out _);
        foreach (var (key, owner) in _owners)
        {
            if (!string.Equals(owner, plugin.Id, StringComparison.Ordinal))
            {
                continue;
            }

            if (_owners.TryRemove(key, out _) && _values.TryRemove(key, out _))
            {
                BroadcastChange(key, null);
            }
        }
    }

    public bool EvaluateWhen(string? expr)
    {
        if (string.IsNullOrWhiteSpace(expr) || expr.Equals("any", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var orPart in expr.Split("||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var allTrue = true;
            foreach (var andPart in orPart.Split("&&", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var clause = andPart.Trim();
                var negate = clause.StartsWith('!');
                if (negate)
                {
                    clause = clause[1..].Trim();
                }

                var matched = EvaluateAtom(clause);
                if (negate)
                {
                    matched = !matched;
                }

                if (!matched)
                {
                    allTrue = false;
                    break;
                }
            }

            if (allTrue)
            {
                return true;
            }
        }

        return false;
    }

    private bool EvaluateAtom(string atom)
    {
        if (atom.Contains("!=", StringComparison.Ordinal))
        {
            var parts = atom.Split("!=", 2, StringSplitOptions.TrimEntries);
            return !ValuesEqual(ResolveKeyValue(parts[0]), parts[1].Trim('\'', '"'));
        }

        if (atom.Contains("==", StringComparison.Ordinal))
        {
            var parts = atom.Split("==", 2, StringSplitOptions.TrimEntries);
            return ValuesEqual(ResolveKeyValue(parts[0]), parts[1].Trim('\'', '"'));
        }

        return atom.ToLowerInvariant() switch
        {
            "true" or "any" => true,
            "false" => false,
            "hasproject" => IsTruthy(ResolveKeyValue("project.hasOpen")),
            "isgitrepo" => IsTruthy(ResolveKeyValue("project.isGitRepo")),
            "islocal" => ValuesEqual(ResolveKeyValue("device.kind"), "local"),
            "isssh" => ValuesEqual(ResolveKeyValue("device.kind"), "ssh"),
            "isremote" => ValuesEqual(ResolveKeyValue("device.kind"), "remote"),
            "editortextfocus" => IsTruthy(ResolveKeyValue("editor.active")),
            "terminalfocus" => IsTruthy(ResolveKeyValue("terminal.active")),
            _ => IsTruthy(ResolveKeyValue(atom)),
        };
    }

    private JsonNode? ResolveKeyValue(string rawKey)
    {
        var key = rawKey.Trim();
        if (key.Equals("deviceKind", StringComparison.OrdinalIgnoreCase))
        {
            key = "device.kind";
        }

        return _values.TryGetValue(key, out var val) ? val : null;
    }

    private static bool IsTruthy(JsonNode? node) => node switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => !string.IsNullOrEmpty(s) && !s.Equals("false", StringComparison.OrdinalIgnoreCase),
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0 && double.IsFinite(d),
        JsonValue v when v.TryGetValue<long>(out var l) => l != 0,
        JsonValue v when v.TryGetValue<int>(out var i) => i != 0,
        _ => true,
    };

    private static bool ValuesEqual(JsonNode? node, string expected)
    {
        if (node is null)
        {
            return string.Equals(expected, "null", StringComparison.OrdinalIgnoreCase);
        }

        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s))
            {
                return string.Equals(s, expected, StringComparison.OrdinalIgnoreCase);
            }

            if (v.TryGetValue<bool>(out var b))
            {
                return string.Equals(b ? "true" : "false", expected, StringComparison.OrdinalIgnoreCase);
            }

            if (v.TryGetValue<long>(out var l))
            {
                return string.Equals(l.ToString(CultureInfo.InvariantCulture), expected, StringComparison.OrdinalIgnoreCase);
            }

            if (v.TryGetValue<int>(out var i))
            {
                return string.Equals(i.ToString(CultureInfo.InvariantCulture), expected, StringComparison.OrdinalIgnoreCase);
            }

            if (v.TryGetValue<double>(out var d))
            {
                return string.Equals(d.ToString(CultureInfo.InvariantCulture), expected, StringComparison.OrdinalIgnoreCase);
            }
        }

        return string.Equals(node.ToJsonString(), expected, StringComparison.OrdinalIgnoreCase);
    }

    private void BroadcastChange(string key, JsonNode? value)
    {
        Changed?.Invoke(this, key);
        if (_listeners.IsEmpty)
        {
            return;
        }

        foreach (var plugin in _listeners.Keys)
        {
            if (plugin.State != PluginHostState.Running)
            {
                continue;
            }

            var payload = new JsonObject
            {
                ["key"] = key,
                ["value"] = value?.DeepClone(),
            };
            plugin.EmitCoalesced("context.changed", payload, coalesceScope: key);
        }
    }
}
