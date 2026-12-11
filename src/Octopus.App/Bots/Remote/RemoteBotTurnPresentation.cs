using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.Remote.Protocol;

namespace Octopus.App.Bots.Remote;

/// <summary>Adapts host snapshots to the desktop's presentation-only timeline models; never owns an agent.</summary>
internal sealed class RemoteBotTurnPresentation(Action<string> reuse, Action<ToolCallItemViewModel> openScript) : IDisposable
{
    private AcpEntryMessage? _previous;
    public AgentTimelineItem? Item { get; private set; }

    public void Update(AcpEntryMessage message)
    {
        if (ReferenceEquals(message, _previous)) return;
        var previous = _previous;
        _previous = message;
        if (message.Kind == AcpEntryKinds.User)
        {
            if (Item is UserTurnItem user && previous is not null
                && (message.Attachments ?? []).SequenceEqual(previous.Attachments ?? [])
                && (message.Text ?? "").StartsWith(user.Text, StringComparison.Ordinal))
            {
                user.Append((message.Text ?? "")[user.Text.Length..]);
                return;
            }
            Replace(new UserTurnItem(message.Text ?? "", message.Attachments?.Select(name =>
                new AcpPromptAttachment { Path = name, DisplayName = name }).ToList(), reuse));
            return;
        }
        if (message.Kind != AcpEntryKinds.Assistant)
        {
            Replace(null);
            return;
        }

        if (message.Blocks is { Count: > 0 })
        {
            if (Item is not AssistantTurnItem turn || previous?.Blocks is not { Count: > 0 })
            {
                turn = new AssistantTurnItem("remote", "Bot", openScript: openScript, isReplay: true);
                Replace(turn);
            }
            turn.SyncFromRemote(message);
            return;
        }

        // Keep the Markdown renderer and its frozen paragraphs while the response grows. Whole-entry
        // snapshots are not text deltas: reapplying them must never duplicate text or tool output.
        if (Item is AssistantTurnItem current && previous is not null && SameWork(previous, message)
            && current.MarkdownText == (previous.Text ?? "")
            && previous.ErrorText == message.ErrorText
            && (message.Text ?? "").StartsWith(previous.Text ?? "", StringComparison.Ordinal)
            && (previous.IsStreaming || !message.IsStreaming))
        {
            current.AppendMessage((message.Text ?? "")[(previous.Text?.Length ?? 0)..]);
            current.ErrorText = message.ErrorText;
            current.DurationText = message.Duration ?? "";
            if (!message.IsStreaming)
            {
                var expanded = current.IsWorkExpanded;
                current.Complete(message.ErrorText, showDuration: false);
                current.IsWorkExpanded = expanded;
            }
            return;
        }

        var old = Item as AssistantTurnItem;
        var expandedSteps = old?.WorkSteps.Where(s => s.IsExpanded).Select(StepKey).ToHashSet(StringComparer.Ordinal);
        var assistant = new AssistantTurnItem("remote", "Bot", openScript: openScript, isReplay: true)
        {
            IsStreaming = message.IsStreaming,
            DurationText = message.Duration ?? "",
        };
        assistant.AppendThought(message.Thought ?? "");
        var tools = message.Tools ?? [];
        var notes = message.Notes ?? [];
        for (var i = 0; i <= tools.Count; i++)
        {
            foreach (var note in notes.Where(n => Math.Clamp(n.BeforeToolIndex, 0, tools.Count) == i))
            {
                assistant.AppendWorkNote(note.Text);
            }
            if (i == tools.Count) break;
            var tool = tools[i];
            var id = string.IsNullOrEmpty(tool.Id) ? $"remote-tool-{i}" : tool.Id;
            assistant.UpsertToolCall(new AcpToolCallUpdate
            {
                ToolCallId = id,
                Title = tool.Title,
                Kind = tool.Kind,
                Status = tool.Status,
                Command = tool.Command,
                ExitCode = tool.ExitCode,
                TextOutputs = string.IsNullOrEmpty(tool.Output) ? [] : [tool.Output],
                Locations = string.IsNullOrEmpty(tool.Path) ? [] : [new AcpToolLocation { Path = tool.Path }],
            });
            var display = assistant.ToolCalls[^1];
            display.SyncFromRemote(tool);
            assistant.UpsertToolCall(new AcpToolCallUpdate { ToolCallId = id });
        }
        if (message.Plan is { Count: > 0 })
        {
            assistant.SetPlan(message.Plan.Select(p => new AcpPlanEntry { Content = p.Content, Status = p.Status }).ToList(), null);
        }
        assistant.AppendMessage(message.Text ?? "");
        if (!message.IsStreaming) assistant.Complete(message.ErrorText, showDuration: false);
        else assistant.ErrorText = message.ErrorText;
        assistant.IsWorkExpanded = old?.IsWorkExpanded == true;
        foreach (var step in assistant.WorkSteps)
        {
            step.IsExpanded = expandedSteps?.Contains(StepKey(step)) == true;
        }
        Replace(assistant);
    }

    private static string StepKey(WorkStepViewModel step) => step.Tool?.ToolCallId ?? step.StepKind.ToString();

    private static bool SameWork(AcpEntryMessage a, AcpEntryMessage b) => a.Thought == b.Thought
        && (a.Tools ?? []).Select(t => (t.Id, t.Title, t.Kind, t.Status, t.Command, t.Path, t.Added, t.Removed, t.ExitCode, t.Output, Diff: string.Join('\n', t.Diff ?? [])))
            .SequenceEqual((b.Tools ?? []).Select(t => (t.Id, t.Title, t.Kind, t.Status, t.Command, t.Path, t.Added, t.Removed, t.ExitCode, t.Output, Diff: string.Join('\n', t.Diff ?? []))))
        && (a.Notes ?? []).Select(n => (n.Text, n.BeforeToolIndex)).SequenceEqual((b.Notes ?? []).Select(n => (n.Text, n.BeforeToolIndex)))
        && (a.Plan ?? []).Select(p => (p.Content, p.Status)).SequenceEqual((b.Plan ?? []).Select(p => (p.Content, p.Status)));

    private void Replace(AgentTimelineItem? item)
    {
        (Item as IDisposable)?.Dispose();
        Item = item;
    }

    public void Dispose() => Replace(null);
}
