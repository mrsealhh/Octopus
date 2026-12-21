using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Tab 2 (Devices): Octopus Cloud Machine status/actions card, paired online/offline computers,
/// unpaired account hosts (pairing / access password), swipeable row quick actions, and Add Host entry.
/// </summary>
public sealed class DevicesTabView : Component
{
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }

    protected override void OnMount()
    {
        Workspace?.Changed += OnWorkspaceChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        Workspace?.Changed -= OnWorkspaceChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnWorkspaceChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });

    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var children = new List<Node>();

        if (workspace.IsCloudEnabled || workspace.CloudMachine is not null)
        {
            children.Add(BuildCloudMachineCard(workspace, Navigator, testId: "devices-cloud-card"));
        }

        if (MobileHost.Account.IsSignedIn)
        {
            var activeTeam = workspace.Teams.FirstOrDefault(t => string.Equals(t.Id, workspace.ActiveTeamId, StringComparison.Ordinal));
            var teamsRow = new ListGroup
            {
                Header = "Teams",
                Inset = true,
                Children =
                [
                    new ListItem
                    {
                        Title = activeTeam?.Name ?? "Team Spaces",
                        Description = activeTeam is not null
                            ? $"{activeTeam.Role} · {activeTeam.MachineCount} machines"
                            : "Switch team spaces & open team machines",
                        Icon = ArcIcons.Users,
                        ShowChevron = true,
                        OnClick = _ => Navigator?.ShowTeams(),
                    },
                ],
            };
            var teamsWrap = new Div { Style = "width:100%;", Children = [teamsRow] };
            teamsWrap.Attributes["data-testid"] = "devices-teams-entry";
            children.Add(teamsWrap);
        }

        var online = workspace.Hosts.Where(static h => h.IsPaired && h.IsOnline).ToList();
        var offline = workspace.Hosts.Where(static h => h.IsPaired && !h.IsOnline).ToList();
        var unpaired = workspace.Hosts.Where(static h => !h.IsPaired).ToList();

        if (online.Count > 0)
        {
            var rows = new List<Node>();
            foreach (var host in online)
            {
                rows.Add(BuildPairedHostRow(workspace, host));
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.HostsOnline),
                Inset = true,
                Children = [.. rows],
            });
        }

        if (offline.Count > 0)
        {
            var rows = new List<Node>();
            foreach (var host in offline)
            {
                rows.Add(BuildPairedHostRow(workspace, host));
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.HostsOffline),
                Inset = true,
                Children = [.. rows],
            });
        }

        if (unpaired.Count > 0)
        {
            var rows = new List<Node>();
            foreach (var host in unpaired)
            {
                var captured = host;
                var actionText = captured.AcceptsPassword
                    ? MobileLangResources.Get(MobileLangResourceKind.AccessPasswordAction)
                    : MobileLangResources.Get(MobileLangResourceKind.Pair);
                rows.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = captured.Platform ?? MobileLangResources.Get(MobileLangResourceKind.HostsNotPaired),
                    Icon = ArcIcons.Laptop,
                    Trailing = new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(actionText)] },
                    ShowChevron = true,
                    OnClick = ev =>
                    {
                        if (captured.AcceptsPassword)
                        {
                            Navigator?.ShowAccessPassword(captured);
                        }
                        else
                        {
                            Navigator?.ShowPairing(captured);
                        }
                    },
                });
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.HostsNotPaired),
                Inset = true,
                Children = [.. rows],
            });
        }

        children.Add(new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.AddHost),
            Icon = ArcIcons.Plus,
            Variant = MobileButtonVariant.Tinted,
            FullWidth = true,
            Class = "mob-btn-stretch",
            OnClick = _ => Navigator?.ShowAddHost(),
        });

        var root = new Div { Class = "mob-body", Children = [.. children] };
        root.Attributes["data-testid"] = "devices-tab-view";
        return root;
    }

    internal static Node BuildCloudMachineCard(IRemoteWorkspace workspace, INavigator? navigator, string testId)
    {
        var machine = workspace.CloudMachine;
        var cardChildren = new List<Node>();

        if (machine is null)
        {
            cardChildren.Add(new Div
            {
                Class = "mob-row",
                Children =
                [
                    new Div
                    {
                        Class = "mob-col",
                        Children =
                        [
                            new Text(MobileLangResources.Get(MobileLangResourceKind.CloudFreeTitle)) { Class = "mob-card-title" },
                            new Text(MobileLangResources.Get(MobileLangResourceKind.CloudFreeSpec)) { Class = "mob-card-muted" },
                        ],
                    },
                    new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.CloudBadge))] },
                ],
            });
            cardChildren.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.CloudFreeHint)) { Class = "mob-card-muted" });
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.CloudProvisionButton),
                Icon = ArcIcons.Cloud,
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = ev => { _ = workspace.ProvisionCloudAsync(); },
            });
        }
        else
        {
            var (stateText, pillClass) = machine.State.ToLowerInvariant() switch
            {
                "running" => (MobileLangResources.Get(MobileLangResourceKind.CloudStateRunning), "mob-pill mob-pill-success"),
                "starting" => (MobileLangResources.Get(MobileLangResourceKind.CloudStateStarting), "mob-pill mob-pill-accent"),
                "provisioning" => (MobileLangResources.Get(MobileLangResourceKind.CloudStateProvisioning), "mob-pill mob-pill-accent"),
                "stopping" => (MobileLangResources.Get(MobileLangResourceKind.CloudStateStopping), "mob-pill mob-pill-warning"),
                "failed" => (MobileLangResources.Get(MobileLangResourceKind.CloudStateFailed), "mob-pill mob-pill-danger"),
                "suspended" => (MobileLangResources.Get(MobileLangResourceKind.CloudStateSuspended), "mob-pill mob-pill-danger"),
                _ => (MobileLangResources.Get(MobileLangResourceKind.CloudStateHibernated), "mob-pill"),
            };

            var specText = $"{machine.CpuMilli / 1000.0:0.#} vCPU · {machine.MemoryMb / 1024.0:0.#} GB · {machine.DiskGb} GB";
            cardChildren.Add(new Div
            {
                Class = "mob-row",
                Children =
                [
                    new Div
                    {
                        Class = "mob-col",
                        Children =
                        [
                            new Text(machine.Name) { Class = "mob-card-title" },
                            new Text(specText) { Class = "mob-card-muted" },
                        ],
                    },
                    new Span { Class = pillClass, Children = [new Text(stateText)] },
                ],
            });

            var cloudHost = workspace.Hosts.FirstOrDefault(h =>
                h.IsCloud && (string.Equals(h.CloudMachineId, machine.Id, StringComparison.Ordinal)
                              || (!string.IsNullOrWhiteSpace(machine.DeviceId) && string.Equals(h.Id, machine.DeviceId, StringComparison.Ordinal))));

            if (machine.IsRunning)
            {
                cardChildren.Add(ActivityTabView.BuildTwoColumnActionButtons(
                    leftId: $"{testId}-open",
                    leftLabel: MobileLangResources.Get(MobileLangResourceKind.CloudOpenWorkspaceButton),
                    leftVariant: MobileButtonVariant.Filled,
                    leftDestructive: false,
                    leftClick: () =>
                    {
                        if (cloudHost is not null)
                        {
                            _ = ConnectAndOpenCloudAsync(workspace, cloudHost, navigator);
                        }
                        else
                        {
                            _ = WakeAndOpenCloudAsync(workspace, null, navigator);
                        }
                    },
                    rightId: $"{testId}-stop",
                    rightLabel: MobileLangResources.Get(MobileLangResourceKind.CloudStopButton),
                    rightVariant: MobileButtonVariant.Tinted,
                    rightDestructive: true,
                    rightClick: () => { _ = workspace.StopCloudAsync(machine.Id); }));
            }
            else
            {
                cardChildren.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.CloudHibernatedHint)) { Class = "mob-card-muted" });
                cardChildren.Add(new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.CloudWakeAction),
                    Icon = ArcIcons.Cloud,
                    Variant = MobileButtonVariant.Filled,
                    FullWidth = true,
                    Disabled = machine.IsTransitioning,
                    IsLoading = machine.IsTransitioning,
                    Class = "mob-btn-stretch",
                    OnClick = ev => { _ = WakeAndOpenCloudAsync(workspace, cloudHost, navigator); },
                });
            }
        }

        var card = new Div { Class = "mob-card", Children = [.. cardChildren] };
        card.Attributes["data-testid"] = testId;
        return card;
    }

    private static async Task WakeAndOpenCloudAsync(IRemoteWorkspace workspace, RemoteHost? host, INavigator? navigator)
    {
        try
        {
            var woken = await workspace.WakeCloudAsync(host).ConfigureAwait(false);
            if (woken is not null)
            {
                MobileUiDispatcher.Post(() => navigator?.ShowHost(woken));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
        }
    }

    private static async Task ConnectAndOpenCloudAsync(IRemoteWorkspace workspace, RemoteHost host, INavigator? navigator)
    {
        try
        {
            var connected = await workspace.ConnectCloudHostAsync(host).ConfigureAwait(false) ?? host;
            MobileUiDispatcher.Post(() => navigator?.ShowHost(connected));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
        }
    }

    private Node BuildPairedHostRow(IRemoteWorkspace workspace, RemoteHost host)
    {
        var linkText = host.Link switch
        {
            HostLink.Lan => MobileLangResources.Get(MobileLangResourceKind.LinkLan),
            HostLink.Relay => MobileLangResources.Get(MobileLangResourceKind.LinkRelay),
            _ => MobileLangResources.Get(MobileLangResourceKind.LinkOffline),
        };
        var pillClass = host.IsOnline ? "mob-pill mob-pill-success" : "mob-pill";
        var muted = MobilePreferences.Current.IsHostNotificationMuted(host.Id);

        return new SwipeableRow
        {
            TrailingActions =
            [
                new SwipeRowAction(
                    Label: muted ? "Unmute" : "Mute",
                    Icon: muted ? ArcIcons.Bell : ArcIcons.BellOff,
                    OnInvoke: () =>
                    {
                        MobilePreferences.Current.SetHostNotificationMuted(host.Id, !muted);
                        if (IsMounted) Invalidate();
                    }),
                new SwipeRowAction(
                    Label: MobileLangResources.Get(MobileLangResourceKind.Refresh),
                    Icon: ArcIcons.RefreshCw,
                    Primary: true,
                    OnInvoke: () => _ = workspace.RefreshAsync()),
            ],
            Children =
            [
                new ListItem
                {
                    Title = host.Name,
                    Description = $"{host.Projects.Count} projects · {host.Platform ?? "Desktop"}",
                    Icon = host.IsCloud ? ArcIcons.Cloud : ArcIcons.Monitor,
                    Trailing = new Span { Class = pillClass, Children = [new Text(linkText)] },
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowHost(host),
                },
            ],
        };
    }
}
