using AwA.Arc;
using AwAUI.UI;
using Octopus.App.Shell;

namespace Octopus.App.Sidebar;

/// <summary>
/// Personal / Team Space context switcher pill and collapsible shared Team Cloud Machines list.
/// 1:1 AwAUI counterpart of <c>TeamSpaceBarView</c>.
/// </summary>
public sealed class AwTeamSpaceBarView : Component
{
    private bool _pickerOpen;

    public AwSidebarState? State { get; set; }

    public Action<AwTeamCloudMachine>? OnActivateMachine { get; set; }

    protected override void OnMount()
    {
        AwShellStyles.EnsureRegistered();
        State?.Changed += OnStateChanged;
    }

    protected override void OnUnmount()
    {
        State?.Changed -= OnStateChanged;
    }

    private void OnStateChanged(object? sender, EventArgs e) => Invalidate();

    protected override Node Build()
    {
        var state = State;
        if (state is null || !state.IsTeamSpaceBarVisible)
        {
            return new Fragment([]);
        }

        var selected = state.TeamSpaces.FirstOrDefault(t => string.Equals(t.TeamId, state.SelectedTeamId, StringComparison.Ordinal));
        var isTeam = !string.IsNullOrEmpty(selected?.TeamId);
        var label = selected?.Name ?? "Personal";

        var children = new NodeList
        {
            new Div
            {
                Class = "octopus-row",
                Style = "padding:4px 6px;gap:6px;",
                OnClick = _ =>
                {
                    _pickerOpen = !_pickerOpen;
                    Invalidate();
                },
                Children =
                [
                    new Svg(isTeam ? ArcIcons.Users : ArcIcons.User)
                    {
                        Style = isTeam
                            ? "width:13px;height:13px;color:var(--arc-accent-strong);"
                            : "width:13px;height:13px;color:var(--arc-text-secondary);",
                    },
                    new Text(label) { Style = "font-size:12px;font-weight:600;color:var(--arc-foreground);flex:1;" },
                    new Svg(_pickerOpen ? ArcIcons.ChevronUp : ArcIcons.ChevronDown) { Style = "width:11px;height:11px;color:var(--arc-text-muted);" },
                ],
            },
        };

        if (_pickerOpen)
        {
            var options = new NodeList();
            foreach (var opt in state.TeamSpaces)
            {
                var isSelected = string.Equals(opt.TeamId, state.SelectedTeamId, StringComparison.Ordinal);
                var row = new Div
                {
                    Class = isSelected ? "octopus-row selected" : "octopus-row",
                    Style = "padding:5px 6px;gap:6px;",
                    OnClick = _ =>
                    {
                        state.SelectTeamSpace(opt.TeamId);
                        _pickerOpen = false;
                        Invalidate();
                    },
                    Children =
                    [
                        new Svg(string.IsNullOrEmpty(opt.TeamId) ? ArcIcons.User : ArcIcons.Users) { Style = "width:12px;height:12px;" },
                        new Text(opt.Name) { Style = "font-size:12px;flex:1;" },
                        isSelected ? new Svg(ArcIcons.Check) { Style = "width:12px;height:12px;color:var(--arc-accent-strong);" } : new Fragment([]),
                    ],
                };
                row.Attributes["data-team-option"] = opt.TeamId ?? "personal";
                options.Add(row);
            }

            children.Add(new Div
            {
                Style = "display:flex;flex-direction:column;gap:2px;padding:4px;border-radius:6px;background-color:var(--arc-surface);border:1px solid var(--arc-border-subtle);",
                Children = options,
            });
        }

        if (isTeam && state.TeamMachines.Count > 0)
        {
            children.Add(new Div
            {
                Class = "octopus-row",
                Style = "padding:3px 6px;gap:5px;",
                OnClick = _ => state.ToggleTeamMachinesExpanded(),
                Children =
                [
                    new Svg(ArcIcons.Cloud) { Style = "width:12px;height:12px;color:var(--arc-accent-strong);" },
                    new Text($"Cloud Machines ({state.TeamMachines.Count})") { Style = "font-size:11px;font-weight:600;flex:1;" },
                    new Svg(state.IsTeamMachinesExpanded ? ArcIcons.ChevronDown : ArcIcons.ChevronRight) { Style = "width:11px;height:11px;" },
                ],
            });

            if (state.IsTeamMachinesExpanded)
            {
                foreach (var machine in state.TeamMachines)
                {
                    var dotClass = machine.Status switch
                    {
                        AwDeviceConnectionStatus.Online => "octopus-status-dot online",
                        AwDeviceConnectionStatus.Connecting => "octopus-status-dot waiting",
                        _ => "octopus-status-dot offline",
                    };
                    var machineRow = new Div
                    {
                        Class = "octopus-row",
                        Style = "padding:4px 6px;gap:6px;",
                        OnClick = _ => OnActivateMachine?.Invoke(machine),
                        Children =
                        [
                            new Div { Class = dotClass },
                            new Text(machine.Name) { Style = "font-size:11.5px;flex:1;" },
                            new Badge { Variant = BadgeVariant.Secondary, Children = [new Text(machine.AccessLevelBadge)] },
                        ],
                    };
                    machineRow.Attributes["data-team-machine"] = machine.Id;
                    children.Add(machineRow);
                }
            }
        }

        var root = new Div
        {
            Style = "display:flex;flex-direction:column;gap:4px;margin:4px 6px;padding:6px;border-radius:8px;background-color:var(--arc-surface-muted);border:1px solid var(--arc-border-subtle);",
            Children = children,
        };
        root.Attributes["data-slot"] = "team-space-bar";
        return root;
    }

    protected override bool PropsEqual(Component other) =>
        other is AwTeamSpaceBarView o && ReferenceEquals(o.State, State);

    protected override void AdoptProps(Component other)
    {
        var o = (AwTeamSpaceBarView)other;
        if (!ReferenceEquals(State, o.State))
        {
            if (IsMounted && State is not null)
            {
                State.Changed -= OnStateChanged;
            }

            State = o.State;
            if (IsMounted && State is not null)
            {
                State.Changed += OnStateChanged;
            }
        }

        OnActivateMachine = o.OnActivateMachine;
    }
}
