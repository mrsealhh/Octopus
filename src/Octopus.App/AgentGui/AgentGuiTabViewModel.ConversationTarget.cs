using Octopus.App.Bots.Groups;
using Octopus.App.Plugins;
using Octopus.Core.Bots;
using Octopus.Runtime;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel : IAgentConversationTarget
{
    string Octopus.App.Bots.Channels.IChannelTurnTarget.ItemId => Item.Id;

    void Octopus.App.Bots.Channels.IChannelTurnTarget.CancelActiveTurn()
    {
        if (CancelTurnCommand.CanExecute(null))
        {
            CancelTurnCommand.Execute(null);
        }
    }

    void IAgentConversationTarget.SetPermissionMode(string permissionMode)
    {
        if (!string.Equals(Composer.SelectedPermissionId, permissionMode, StringComparison.OrdinalIgnoreCase))
        {
            Composer.SelectedPermissionId = permissionMode;
        }
    }

    List<BotGroupFileChange> IAgentConversationTarget.ExtractLiveFileChanges(bool latestTurnOnly)
    {
        var result = new List<BotGroupFileChange>();
        try
        {
            var timelineSnapshot = Timeline.ToArray();
            var turns = timelineSnapshot.OfType<AssistantTurnItem>();
            if (latestTurnOnly)
            {
                var last = turns.LastOrDefault();
                turns = last is null ? [] : [last];
            }

            var byPath = new Dictionary<string, BotGroupFileChange>(StringComparer.OrdinalIgnoreCase);
            foreach (var turn in turns)
            {
                var toolSnapshot = turn.ToolCalls.ToArray();
                foreach (var tc in toolSnapshot)
                {
                    if (string.IsNullOrWhiteSpace(tc.PrimaryPath))
                    {
                        continue;
                    }
                    if (!tc.HasDiff && !IsFileMutatingToolKind(tc.Kind))
                    {
                        continue;
                    }
                    var path = tc.PrimaryPath.Trim();
                    var kind = ClassifyFileChangeKind(tc);
                    if (byPath.TryGetValue(path, out var existing))
                    {
                        existing.Kind = kind;
                        existing.AddedLines += tc.AddedLines;
                        existing.RemovedLines += tc.RemovedLines;
                    }
                    else
                    {
                        var item = new BotGroupFileChange
                        {
                            Path = path,
                            Kind = kind,
                            AddedLines = tc.AddedLines,
                            RemovedLines = tc.RemovedLines,
                        };
                        byPath[path] = item;
                        result.Add(item);
                    }
                }
            }
        }
        catch (Exception)
        {
            // Defensive: live timeline may mutate concurrently.
        }
        return result;
    }

    (bool IsStreaming, string? CurrentToolTitle, int ToolCallCount) IAgentConversationTarget.GetLiveTurnSummary(bool includeToolTitle)
    {
        AssistantTurnItem? lastTurn = null;
        for (var i = Timeline.Count - 1; i >= 0; i--)
        {
            if (Timeline[i] is AssistantTurnItem turn)
            {
                lastTurn = turn;
                break;
            }
        }
        if (lastTurn is null)
        {
            return (false, null, 0);
        }

        var tools = lastTurn.ToolCalls.ToArray();
        string? currentTool = null;
        if (includeToolTitle || lastTurn.IsStreaming)
        {
            var activeTool = tools.LastOrDefault(t => t.IsRunning) ?? tools.LastOrDefault();
            if (activeTool is not null)
            {
                currentTool = !string.IsNullOrWhiteSpace(activeTool.DisplayTitle)
                    ? activeTool.DisplayTitle
                    : activeTool.PrimaryPath;
            }
        }

        return (lastTurn.IsStreaming, currentTool, tools.Length);
    }

    IReadOnlyList<BotGroupTraceStep> IAgentConversationTarget.GetGroupTraceSteps()
    {
        var steps = new List<BotGroupTraceStep>();
        var turns = Timeline.ToArray().OfType<AssistantTurnItem>().TakeLast(2).ToList();
        var seq = 0;
        foreach (var turn in turns)
        {
            var workSteps = turn.WorkSteps.ToArray();
            foreach (var ws in workSteps)
            {
                seq++;
                if (ws.IsThought && !string.IsNullOrWhiteSpace(ws.ThoughtText))
                {
                    var text = ws.ThoughtText.Trim();
                    if (text.Length > 1200)
                    {
                        text = text[..1200] + "…";
                    }
                    steps.Add(new BotGroupTraceStep(
                        $"thought-{seq}",
                        IsThought: true,
                        Title: PluginText.Get("思考过程", "Thinking"),
                        StatusLabel: ws.IsRunning
                            ? PluginText.Get("进行中", "Running")
                            : PluginText.Get("已完成", "Done"),
                        Body: text,
                        IsRunning: ws.IsRunning,
                        IsFailed: false));
                }
                else if (ws.IsTool && ws.Tool is { } tool)
                {
                    var body = FormatTraceToolBody(tool);
                    var statusLabel = tool.IsRunning
                        ? PluginText.Get("进行中", "Running")
                        : tool.IsFailed
                            ? PluginText.Get("失败", "Failed")
                            : PluginText.Get("已完成", "Done");
                    steps.Add(new BotGroupTraceStep(
                        $"tool-{seq}",
                        IsThought: false,
                        Title: string.IsNullOrWhiteSpace(tool.DisplayTitle) ? tool.Kind : tool.DisplayTitle,
                        StatusLabel: statusLabel,
                        Body: body,
                        IsRunning: tool.IsRunning,
                        IsFailed: tool.IsFailed));
                }
            }
        }
        return steps;
    }

    private static bool IsFileMutatingToolKind(string? kind) =>
        kind is "edit" or "write" or "create" or "delete" or "move";

    private static string ClassifyFileChangeKind(ToolCallItemViewModel tc)
    {
        if (tc.Kind is "delete" or "move" or "create")
        {
            return tc.Kind;
        }
        if (tc.Kind == "write"
            || (tc.RemovedLines == 0 && tc.AddedLines > 0
                && !string.IsNullOrWhiteSpace(tc.Title)
                && (tc.Title.Contains("create", StringComparison.OrdinalIgnoreCase)
                    || tc.Title.Contains("write", StringComparison.OrdinalIgnoreCase))))
        {
            return "create";
        }
        return "edit";
    }

    private static string FormatTraceToolBody(ToolCallItemViewModel tool)
    {
        List<string> parts = [with(capacity: 3)];
        if (!string.IsNullOrWhiteSpace(tool.CommandText))
        {
            parts.Add(tool.CommandText!.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(tool.InputSummary))
        {
            parts.Add(tool.InputSummary!.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(tool.PrimaryPath))
        {
            parts.Add(tool.PrimaryPath!.Trim());
        }

        if (tool.HasDiff && (tool.AddedLines > 0 || tool.RemovedLines > 0))
        {
            parts.Add($"+{tool.AddedLines} / -{tool.RemovedLines}");
        }

        var output = !string.IsNullOrWhiteSpace(tool.Stderr)
            ? tool.Stderr!
            : !string.IsNullOrWhiteSpace(tool.Stdout)
                ? tool.Stdout!
                : tool.OutputText;
        if (!string.IsNullOrWhiteSpace(output))
        {
            var trimmed = output.Trim();
            if (trimmed.Length > 600)
            {
                trimmed = trimmed[..600] + "…";
            }
            parts.Add(trimmed);
        }
        return parts.Count > 0 ? string.Join("\n", parts) : "";
    }
}
