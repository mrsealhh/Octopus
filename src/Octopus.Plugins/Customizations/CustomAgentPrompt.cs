using System.Security.Cryptography;
using System.Text;
using Octopus.Plugins.Skills;

namespace Octopus.Plugins.Customizations;

/// <summary>
/// Tracks which custom agent's instructions an ACP session already has, and builds what to put in front of the next
/// prompt when the selection changes. CLI agents have no "custom agent" switch of their own, so the agent file's
/// instructions are handed over in the conversation, once per change, the way plugin launch instructions are.
/// </summary>
public sealed class CustomAgentPromptTracker
{
    private sealed record Applied(string Id, string Name, string Path, string Hash);
    private sealed record State(Applied? Agent);
    private State _state = new(null);

    public sealed record PendingPrompt(string Text, Action ConfirmWritten);

    public void Reset() => Volatile.Write(ref _state, new State(null));

    // Only the transport knows when the prompt reached the session. Late callbacks cannot affect a restarted session.
    public PendingPrompt? Prepare(string? selectedId, string? displayName, string? sourcePath, Func<string, string?> readFile)
    {
        var before = Volatile.Read(ref _state);
        var applied = before.Agent;
        if (selectedId is null || sourcePath is null)
        {
            return applied is null ? null : Pending(BuildDeactivation(applied.Name), null);
        }

        var content = readFile(sourcePath) ?? throw new InvalidDataException();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        if (applied is not null && string.Equals(selectedId, applied.Id, StringComparison.OrdinalIgnoreCase)
            && sourcePath == applied.Path && hash == applied.Hash)
        {
            return null;
        }

        var name = string.IsNullOrWhiteSpace(displayName) ? selectedId : displayName;
        var activation = BuildActivation(name, content) ?? throw new InvalidDataException();
        return Pending(activation, new Applied(selectedId, name, sourcePath, hash));

        PendingPrompt Pending(string text, Applied? agent) =>
            new(text, () => Interlocked.CompareExchange(ref _state, new State(agent), before));
    }

    /// <summary>The agent file's instructions (front matter removed), or null when it has none.</summary>
    public static string? BuildActivation(string displayName, string agentFileContent)
    {
        var body = SkillMarkdownCodec.Parse(agentFileContent, displayName).Body.Trim();
        if (body.Length == 0) return null;
        var name = Attribute(displayName);
        return $"""
            <custom-agent name="{name}">
            From this message on, act as the custom agent "{name}" and follow its instructions below until told otherwise. They replace any custom agent instructions given earlier in this conversation.

            {body}
            </custom-agent>
            """;
    }

    public static string BuildDeactivation(string displayName)
    {
        var name = Attribute(displayName);
        return $"""
            <custom-agent-ended name="{name}">
            Stop following the instructions of the custom agent "{name}" and continue as yourself.
            </custom-agent-ended>
            """;
    }

    private static string Attribute(string value) => value.Replace('"', '\'').Replace('\n', ' ').Replace('\r', ' ');
}
