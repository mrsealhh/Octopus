using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Shell;

namespace Octopus.App.Sidebar;

/// <summary>
/// Collapsible subagent list rendered underneath a parent agent session row:
/// shows running subagent cards with calm PulseDot indicator plus a single collapsible fold row for finished subagents.
/// 1:1 AwAUI counterpart of <c>SubagentListView</c>.
/// </summary>
public sealed class AwSubagentListView : Component
{
    public IReadOnlyList<AwSubagentItem> Subagents { get; set; } = [];

    public bool IsFinishedExpanded { get; set; }

    public Action? OnToggleFinished { get; set; }

    public Action<AwSubagentItem>? OnActivateSubagent { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        AwSidebarStyles.EnsureRegistered();
    }

    protected override Node Build()
    {
        AwSidebarStyles.EnsureRegistered();
        if (Subagents.Count == 0)
        {
            return new Fragment([]);
        }

        var active = Subagents.Where(static s => s.Status == AwSubagentStatus.Running).ToList();
        var finished = Subagents.Where(static s => s.Status != AwSubagentStatus.Running).ToList();
        var children = new NodeList();

        foreach (var item in active)
        {
            children.Add(BuildCard(item, dimmed: false));
        }

        if (finished.Count > 0)
        {
            var foldRow = new Div
            {
                Class = "octopus-row",
                Style = "padding:3px 6px;gap:6px;font-size:11px;color:var(--arc-text-muted);",
                OnClick = _ => OnToggleFinished?.Invoke(),
                Children =
                [
                    new Svg(ArcIcons.Check) { Style = "width:11px;height:11px;color:var(--arc-success);" },
                    new Text($"{finished.Count} completed") { Style = "flex:1;" },
                    new Div
                    {
                        Class = IsFinishedExpanded ? "octopus-disclosure-chevron expanded" : "octopus-disclosure-chevron",
                        Children = [new Svg(ArcIcons.ChevronDown) { Style = "width:11px;height:11px;" }],
                    },
                ],
            };
            foldRow.Attributes["data-slot"] = "subagents-fold";
            children.Add(foldRow);

            if (IsFinishedExpanded)
            {
                foreach (var item in finished)
                {
                    children.Add(BuildCard(item, dimmed: true));
                }
            }
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;gap:3px;margin:2px 0 4px 18px;padding-left:6px;border-left:1px solid var(--arc-border-subtle);",
            Children = children,
        };
        root.Attributes["data-slot"] = "subagent-list";
        return root;
    }

    private Div BuildCard(AwSubagentItem item, bool dimmed)
    {
        var statusNode = item.Status switch
        {
            AwSubagentStatus.Running => (Node)AwSidebarStyles.BuildCalmPulseDot(isWaiting: false),
            AwSubagentStatus.Done => new Svg(ArcIcons.Check) { Style = "width:11px;height:11px;color:var(--arc-success);" },
            AwSubagentStatus.Failed => new Svg(ArcIcons.X) { Style = "width:11px;height:11px;color:var(--arc-danger);" },
            _ => new Svg(ArcIcons.Minus) { Style = "width:11px;height:11px;color:var(--arc-text-muted);" },
        };

        var card = new Div
        {
            Class = "octopus-row",
            Style = $"flex-direction:column;align-items:stretch;gap:2px;padding:5px 7px;background-color:var(--arc-background);border:1px solid var(--arc-border-subtle);opacity:{(dimmed ? "0.65" : "1")};",
            OnClick = _ => OnActivateSubagent?.Invoke(item),
            Children =
            [
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:6px;",
                    Children =
                    [
                        statusNode,
                        new Badge { Variant = BadgeVariant.Secondary, Children = [new Text(item.Type)] },
                        new Text(item.Title) { Style = "font-size:11.5px;color:var(--arc-foreground);flex:1;" },
                    ],
                },
                new Div
                {
                    Style = "display:flex;flex-direction:row;align-items:center;gap:6px;padding-left:14px;font-size:10.5px;color:var(--arc-text-muted);",
                    Children =
                    [
                        new Text(item.Detail) { Style = "font-family:var(--arc-font-mono);flex:1;" },
                        new Text($"{item.ToolCalls} tools"),
                        new Text(item.Elapsed),
                    ],
                },
            ],
        };
        card.Attributes["data-subagent"] = item.Id;
        return card;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwSubagentListView o
        && ReferenceEquals(o.Subagents, Subagents)
        && o.IsFinishedExpanded == IsFinishedExpanded;

    protected override void AdoptProps(Component other)
    {
        var o = (AwSubagentListView)other;
        Subagents = o.Subagents;
        IsFinishedExpanded = o.IsFinishedExpanded;
        OnToggleFinished = o.OnToggleFinished;
        OnActivateSubagent = o.OnActivateSubagent;
    }
}
