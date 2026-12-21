using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Hosts;

/// <summary>
/// Tab 0 (Activity): pending approvals with one-tap Approve/Deny, active/waiting sessions,
/// all-clear quick action card (with #410 narrow-measure non-truncation protection), and no-devices state.
/// </summary>
public sealed class ActivityTabView : Component
{
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public Action? OnOpenQuickDispatch { get; set; }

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

    private void OnWorkspaceChanged() { if (IsMounted) Invalidate(); }

    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var children = new List<Node>();

        if (workspace.Hosts.Count == 0)
        {
            children.Add(BuildNoDevicesCard());
            return new Div { Class = "mob-body", Children = [.. children] };
        }

        // 1. Pending approvals requiring immediate decision.
        if (workspace.PendingApprovals.Count > 0)
        {
            children.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.ActivityWaitingHeader))
            {
                Class = "mob-section-title",
            });
            foreach (var approval in workspace.PendingApprovals.ToArray())
            {
                children.Add(BuildApprovalCard(workspace, approval));
            }
        }

        // 2. Active working / waiting / errored sessions across all paired hosts.
        var activeSessions = workspace.Hosts
            .Where(static h => h.IsPaired)
            .SelectMany(static h => h.Projects)
            .SelectMany(static p => p.Sessions)
            .Where(static s => s.Activity is SessionActivity.Waiting or SessionActivity.Working or SessionActivity.Error)
            .OrderByDescending(static s => s.LastActivityAt)
            .ToList();

        if (activeSessions.Count > 0)
        {
            children.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.ActivityWorkingHeader))
            {
                Class = "mob-section-title",
            });

            var groupChildren = new List<Node>();
            foreach (var session in activeSessions)
            {
                var captured = session;
                groupChildren.Add(new ListItem
                {
                    Title = captured.Title,
                    Description = $"{captured.Project.Host.Name} · {captured.Project.Name} · {captured.Summary ?? captured.Subtitle}",
                    Leading = MobileAssets.BuildAgentBadge(captured.AgentId, captured.Title, captured.Project.Color, 30),
                    Trailing = BuildActivityPill(captured.Activity),
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowSession(captured),
                });
            }

            children.Add(new ListGroup
            {
                Inset = true,
                Children = [.. groupChildren],
            });
        }
        else if (workspace.PendingApprovals.Count == 0)
        {
            // All-clear state with 2-column full-width action buttons (issue #410 regression surface).
            children.Add(BuildAllClearCard());
        }

        // 3. Quick hosts strip.
        var onlineHosts = workspace.Hosts.Where(static h => h.IsPaired && h.IsOnline).ToList();
        if (onlineHosts.Count > 0)
        {
            children.Add(new Text(MobileLangResources.Get(MobileLangResourceKind.ActivityQuickHostsHeader))
            {
                Class = "mob-section-title",
            });
            var hostItems = new List<Node>();
            foreach (var host in onlineHosts)
            {
                var captured = host;
                hostItems.Add(new ListItem
                {
                    Title = captured.Name,
                    Description = $"{captured.Projects.Count} projects · {(captured.Link == HostLink.Lan ? MobileLangResources.Get(MobileLangResourceKind.LinkLan) : MobileLangResources.Get(MobileLangResourceKind.LinkRelay))}",
                    Icon = ArcIcons.Monitor,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowHost(captured),
                });
            }
            children.Add(new ListGroup { Inset = true, Children = [.. hostItems] });
        }

        var root = new Div { Class = "mob-body", Children = [.. children] };
        root.Attributes["data-testid"] = "activity-tab-view";
        return root;
    }

    private Node BuildApprovalCard(IRemoteWorkspace workspace, PendingApproval approval)
    {
        var card = new Div
        {
            Class = "mob-perm-strip",
            Children =
            [
                new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-col",
                            Children =
                            [
                                new Text(approval.Title) { Class = "mob-card-title" },
                                new Text($"{approval.Host.Name} · {approval.Project.Name} · {approval.Session.Title}") { Class = "mob-card-muted" },
                            ],
                        },
                        new Span { Class = "mob-pill mob-pill-warning", Children = [new Text(approval.RiskLevel)] },
                    ],
                },
                new Div { Class = "mob-code-view", Children = [new Text(approval.CommandSummary)] },
                BuildTwoColumnActionButtons(
                    leftId: $"approval-deny-{approval.Id}",
                    leftLabel: MobileLangResources.Get(MobileLangResourceKind.Cancel),
                    leftVariant: MobileButtonVariant.Tinted,
                    leftDestructive: true,
                    leftClick: () => _ = workspace.ResolveApprovalAsync(approval, allow: false),
                    rightId: $"approval-allow-{approval.Id}",
                    rightLabel: MobileLangResources.Get(MobileLangResourceKind.ConversationSubmit),
                    rightVariant: MobileButtonVariant.Filled,
                    rightDestructive: false,
                    rightClick: () => _ = workspace.ResolveApprovalAsync(approval, allow: true)),
            ],
        };
        card.Attributes["data-testid"] = $"approval-card-{approval.Id}";
        return card;
    }

    private Node BuildAllClearCard()
    {
        var card = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(MobileLangResources.Get(MobileLangResourceKind.ActivityAllClearTitle)) { Class = "mob-card-title" },
                new Text(MobileLangResources.Get(MobileLangResourceKind.ActivityAllClearHint)) { Class = "mob-card-muted" },
                BuildTwoColumnActionButtons(
                    leftId: "activity-dispatch-btn",
                    leftLabel: MobileLangResources.Get(MobileLangResourceKind.QuickDispatchFabLabel),
                    leftVariant: MobileButtonVariant.Filled,
                    leftDestructive: false,
                    leftClick: () => OnOpenQuickDispatch?.Invoke(),
                    rightId: "activity-devices-btn",
                    rightLabel: MobileLangResources.Get(MobileLangResourceKind.TabHosts),
                    rightVariant: MobileButtonVariant.Tinted,
                    rightDestructive: false,
                    rightClick: () => Navigator?.ShowTab(MainTabsPage.TabHostsId)),
            ],
        };
        card.Attributes["data-testid"] = "activity-all-clear-card";
        return card;
    }

    private Node BuildNoDevicesCard()
    {
        var card = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Text(MobileLangResources.Get(MobileLangResourceKind.HostsEmpty)) { Class = "mob-card-title" },
                new Text(MobileLangResources.Get(MobileLangResourceKind.AddHostHint)) { Class = "mob-card-muted" },
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.AddHost),
                    Variant = MobileButtonVariant.Filled,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => Navigator?.ShowAddHost(),
                },
            ],
        };
        card.Attributes["data-testid"] = "activity-no-devices-card";
        return card;
    }

    /// <summary>
    /// Builds a 2-column equal-width button row with #410 non-truncation layout guarantees:
    /// each column gets <c>flex: 1 1 0; min-width: 0</c> and each <see cref="MobileButton"/> uses <c>FullWidth = true</c>
    /// plus <c>.mob-btn-stretch</c> so labels always span full inner width even after narrow/0-width measure.
    /// </summary>
    internal static Node BuildTwoColumnActionButtons(
        string leftId,
        string leftLabel,
        MobileButtonVariant leftVariant,
        bool leftDestructive,
        Action leftClick,
        string rightId,
        string rightLabel,
        MobileButtonVariant rightVariant,
        bool rightDestructive,
        Action rightClick)
    {
        var leftBtn = new MobileButton
        {
            Label = leftLabel,
            Variant = leftVariant,
            Destructive = leftDestructive,
            FullWidth = true,
            Class = "mob-btn-stretch",
            OnClick = _ => leftClick(),
        };
        var leftCol = new Div { Class = "mob-btn-col", Children = [leftBtn] };
        leftCol.Attributes["data-testid"] = leftId;

        var rightBtn = new MobileButton
        {
            Label = rightLabel,
            Variant = rightVariant,
            Destructive = rightDestructive,
            FullWidth = true,
            Class = "mob-btn-stretch",
            OnClick = _ => rightClick(),
        };
        var rightCol = new Div { Class = "mob-btn-col", Children = [rightBtn] };
        rightCol.Attributes["data-testid"] = rightId;

        return new Div
        {
            Class = "mob-btn-row-2col",
            Children = [leftCol, rightCol],
        };
    }

    internal static Node BuildActivityPill(SessionActivity activity)
    {
        var (cls, text) = activity switch
        {
            SessionActivity.Waiting => ("mob-pill mob-pill-warning", MobileLangResources.Get(MobileLangResourceKind.StatusWaiting)),
            SessionActivity.Working => ("mob-pill mob-pill-accent", MobileLangResources.Get(MobileLangResourceKind.StatusWorking)),
            SessionActivity.Error => ("mob-pill mob-pill-danger", MobileLangResources.Get(MobileLangResourceKind.StatusError)),
            _ => ("mob-pill", MobileLangResources.Get(MobileLangResourceKind.Idle)),
        };
        return new Span { Class = cls, Children = [new Text(text)] };
    }
}
