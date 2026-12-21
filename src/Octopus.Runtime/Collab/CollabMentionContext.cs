using System.Text;
using Octopus.Core.Agents;

namespace Octopus.App.Collab;

/// <summary>
/// One resolved <c>@</c> mention as it appears in the prompt's <c>&lt;octopus-mentions&gt;</c> block. Callers resolve
/// the target (status, branch, surface, device name) first; the formatter only writes the block so the desktop host
/// and headless hosts tell the model the same thing.
/// </summary>
public sealed record CollabMentionContextEntry(
    string Kind,
    string TargetId,
    string DisplayLabel,
    string? AgentId = null,
    string? Surface = null,
    string? Status = null,
    string? Branch = null,
    string? DeviceName = null);

/// <summary>
/// Builds the <c>&lt;octopus-mentions&gt;</c> block appended to a prompt that mentioned sessions or agents inline.
/// The block is context only: the model still uses the <c>octopus-collab</c> MCP tools (<c>send_message</c>,
/// <c>read_session</c>, <c>delegate_task</c>) to actually reach the target.
/// </summary>
public static class CollabMentionContext
{
    public static string Build(IReadOnlyList<CollabMentionContextEntry> mentions)
    {
        if (mentions.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("<octopus-mentions>");
        var order = 0;
        var hasDeviceAgent = false;
        foreach (var m in mentions)
        {
            if (m.Kind == CollabMentionKinds.Session)
            {
                sb.Append("  <session order=\"").Append(++order)
                  .Append("\" id=\"").Append(EscapeXml(m.TargetId))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .Append("\" agent=\"").Append(EscapeXml(m.AgentId ?? "terminal"))
                  .Append("\" surface=\"").Append(m.Surface ?? "terminal")
                  .Append("\" status=\"").Append(m.Status ?? "idle").Append('"');
                if (m.Branch is { } branch && !string.IsNullOrWhiteSpace(branch))
                {
                    sb.Append(" branch=\"").Append(EscapeXml(branch)).Append('"');
                }
                sb.AppendLine(" />");
            }
            else if (m.Kind == CollabMentionKinds.DeviceAgent
                     && CollabMentionKinds.TryParseDeviceAgent(m.TargetId, out var deviceHost, out var deviceAgent))
            {
                hasDeviceAgent = true;
                var deviceName = string.IsNullOrWhiteSpace(m.DeviceName) ? deviceHost : m.DeviceName;
                sb.Append("  <device-agent order=\"").Append(++order)
                  .Append("\" device_id=\"").Append(EscapeXml(deviceHost))
                  .Append("\" device=\"").Append(EscapeXml(deviceName))
                  .Append("\" agent=\"").Append(EscapeXml(deviceAgent))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .AppendLine("\" action=\"delegate\" />");
            }
            else if (m.Kind == CollabMentionKinds.Agent)
            {
                sb.Append("  <agent order=\"").Append(++order)
                  .Append("\" id=\"").Append(EscapeXml(m.TargetId))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .AppendLine("\" action=\"delegate_or_spawn\" />");
            }
        }
        if (order > 1)
        {
            sb.AppendLine("  <!-- The user addressed these participants inline (each label appears verbatim in the message). Give each the part the sentence assigns to it, dispatch them in parallel, then await_events for their results. -->");
        }
        // Tool names only, no parameter names: the desktop and headless hosts name their arguments differently
        // (target_session_id/goal vs item_id/prompt), and each host's tool schema already tells the model which to use.
        sb.AppendLine("  <!-- Use the octopus-collab MCP tools: send_message or read_session with a <session>'s id, and delegate_task with an <agent>'s id (omit model/effort unless the user explicitly asked for an override so the target agent uses its configured default model). -->");
        if (hasDeviceAgent)
        {
            sb.AppendLine("  <!-- For <device-agent>, call delegate_task(target=<agent>, device=<device_id>, goal): it runs on that computer in a new git worktree of this project. -->");
        }
        sb.Append("</octopus-mentions>");
        return sb.ToString();
    }

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
             .Replace("\"", "&quot;", StringComparison.Ordinal)
             .Replace("<", "&lt;", StringComparison.Ordinal)
             .Replace(">", "&gt;", StringComparison.Ordinal);
}
