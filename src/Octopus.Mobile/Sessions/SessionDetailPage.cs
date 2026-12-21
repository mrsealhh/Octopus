using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileDialog = AwA.Arc.Mobile.Dialog;

namespace Octopus.Mobile.Sessions;

/// <summary>
/// Full session detail &amp; management page: switch between Conversation and Terminal, rename, restart, or close.
/// </summary>
public sealed class SessionDetailPage : Component
{
    private string _renameDraft = string.Empty;
    private bool _confirmCloseOpen;

    public required RemoteSession Session { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        _renameDraft = Session.Title;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        var confirmDialog = new MobileDialog
        {
            Open = _confirmCloseOpen,
            OpenChanged = open =>
            {
                _confirmCloseOpen = open;
                if (IsMounted) Invalidate();
            },
            Title = Session.Title,
            Message = "Close this remote session on the host?",
            Actions =
            [
                new DialogAction(MobileLangResources.Get(MobileLangResourceKind.Cancel), MobileButtonVariant.Plain),
                new DialogAction("Close", MobileButtonVariant.Filled, Destructive: true, OnClick: () =>
                {
                    _ = workspace.CloseSessionAsync(Session);
                    _confirmCloseOpen = false;
                    Navigator?.Back();
                }),
            ],
        };

        return new Page
        {
            Title = Session.Title,
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = Session.Title,
                Subtitle = $"{Session.Project.Host.Name} · {Session.Project.Name}",
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Overlay = confirmDialog,
            Children =
            [
                new Div
                {
                    Class = "mob-body",
                    Children =
                    [
                        new Div
                        {
                            Class = "mob-card",
                            Children =
                            [
                                new Div
                                {
                                    Class = "mob-row",
                                    Children =
                                    [
                                        MobileAssets.BuildAgentBadge(Session.AgentId, Session.Title, Session.Project.Color, 36),
                                        new Div
                                        {
                                            Class = "mob-col",
                                            Children =
                                            [
                                                new Text(Session.Title) { Class = "mob-card-title" },
                                                new Text(Session.Subtitle ?? Session.Kind.ToString()) { Class = "mob-card-muted" },
                                            ],
                                        },
                                        ActivityTabView.BuildActivityPill(Session.Activity),
                                    ],
                                },
                                ActivityTabView.BuildTwoColumnActionButtons(
                                    leftId: "session-open-conv",
                                    leftLabel: MobileLangResources.Get(MobileLangResourceKind.ConversationOpen),
                                    leftVariant: MobileButtonVariant.Filled,
                                    leftDestructive: false,
                                    leftClick: () => Navigator?.ShowConversation(Session),
                                    rightId: "session-open-term",
                                    rightLabel: MobileLangResources.Get(MobileLangResourceKind.Terminal),
                                    rightVariant: MobileButtonVariant.Tinted,
                                    rightDestructive: false,
                                    rightClick: () => Navigator?.ShowTerminal(Session)),
                            ],
                        },
                        new ListGroup
                        {
                            Inset = true,
                            Children =
                            [
                                new ListCell
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.Save),
                                    Children =
                                    [
                                        new TextField
                                        {
                                            Value = _renameDraft,
                                            ValueChanged = v =>
                                            {
                                                _renameDraft = v;
                                                if (IsMounted) Invalidate();
                                            },
                                            Trailing = new MobileButton
                                            {
                                                Label = MobileLangResources.Get(MobileLangResourceKind.Save),
                                                Variant = MobileButtonVariant.Tinted,
                                                OnClick = ev => { _ = workspace.RenameSessionAsync(Session, _renameDraft); },
                                            },
                                        },
                                    ],
                                },
                                new ListItem
                                {
                                    Title = MobileLangResources.Get(MobileLangResourceKind.Refresh),
                                    Icon = ArcIcons.RotateCw,
                                    OnClick = ev => { _ = workspace.RestartSessionAsync(Session); },
                                },
                                new ListItem
                                {
                                    Title = "Close Session",
                                    Icon = ArcIcons.Trash2,
                                    OnClick = ev =>
                                    {
                                        _confirmCloseOpen = true;
                                        if (IsMounted) Invalidate();
                                    },
                                },
                            ],
                        },
                    ],
                },
            ],
        };
    }
}
