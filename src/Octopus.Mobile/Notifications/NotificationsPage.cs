using System.Globalization;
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

namespace Octopus.Mobile.Notifications;

/// <summary>
/// Mobile Notification Center page showing current delivery policy (tier &amp; quiet hours),
/// unread inbox items, mark-read / clear-all controls, and tap-to-open navigation into target sessions or bots.
/// </summary>
public sealed class NotificationsPage : Component
{
    public MobileNotificationRouter? Router { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    private MobileNotificationRouter ActiveRouter => Router ?? MobileHost.Notifications;

    protected override void OnMount()
    {
        ActiveRouter.Changed += OnChanged;
        MobilePreferences.Current.Changed += OnChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        ActiveRouter.Changed -= OnChanged;
        MobilePreferences.Current.Changed -= OnChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public bool TapNotification(string notificationId)
    {
        var workspace = Workspace ?? MobileHost.Workspace;
        if (Navigator is null)
        {
            return ActiveRouter.MarkRead(notificationId);
        }
        return ActiveRouter.OpenNotification(notificationId, workspace, Navigator);
    }

    protected override Node Build()
    {
        var router = ActiveRouter;
        var prefs = MobilePreferences.Current;
        var items = router.Items;
        var unreadCount = router.UnreadCount;

        var tierLabel = prefs.NotificationTier switch
        {
            MobileNotificationTier.ActionRequiredOnly => MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierActionOnly),
            MobileNotificationTier.Silent => MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierSilent),
            _ => MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierAll),
        };
        var quietStatus = prefs.QuietHoursEnabled
            ? string.Create(CultureInfo.InvariantCulture, $"{prefs.QuietHoursStartHour:00}:00–{prefs.QuietHoursEndHour:00}:00")
            : "Off";

        var children = new List<Node>();

        // 1. Policy summary & actions card
        var summaryCard = new Div
        {
            Class = "mob-card",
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
                                new Text(MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications)) { Class = "mob-card-title" },
                                new Text($"Tier: {tierLabel} · Quiet Hours: {quietStatus}") { Class = "mob-card-muted" },
                            ],
                        },
                        new Span
                        {
                            Class = unreadCount > 0 ? "mob-pill mob-pill-accent" : "mob-pill",
                            Children = [new Text(unreadCount > 0 ? $"{unreadCount} unread" : "All read")],
                        },
                    ],
                },
                ActivityTabView.BuildTwoColumnActionButtons(
                    leftId: "notifications-mark-all-read",
                    leftLabel: "Mark all read",
                    leftVariant: MobileButtonVariant.Tinted,
                    leftDestructive: false,
                    leftClick: () => router.MarkAllRead(),
                    rightId: "notifications-clear-all",
                    rightLabel: "Clear all",
                    rightVariant: MobileButtonVariant.Tinted,
                    rightDestructive: true,
                    rightClick: () => router.ClearAll()),
            ],
        };
        summaryCard.Attributes["data-testid"] = "notifications-summary";
        children.Add(summaryCard);

        // 2. Notification Inbox list or empty state
        if (items.Count == 0)
        {
            var emptyCard = new Div
            {
                Class = "mob-card",
                Children =
                [
                    new Text(MobileLangResources.Get(MobileLangResourceKind.InboxAllClearTitle)) { Class = "mob-card-title" },
                    new Text(MobileLangResources.Get(MobileLangResourceKind.InboxAllClearHint)) { Class = "mob-card-muted" },
                ],
            };
            emptyCard.Attributes["data-testid"] = "notifications-empty";
            children.Add(emptyCard);
        }
        else
        {
            var itemNodes = new List<Node>(items.Count);
            foreach (var item in items)
            {
                var captured = item;
                var (kindLabel, pillClass) = captured.Kind switch
                {
                    MobileNotificationEventKind.ApprovalRequired => ("Approval", "mob-pill mob-pill-warning"),
                    MobileNotificationEventKind.TurnFailed => ("Failed", "mob-pill mob-pill-danger"),
                    MobileNotificationEventKind.BotMessage => ("Bot", "mob-pill mob-pill-accent"),
                    _ => ("Completed", "mob-pill mob-pill-success"),
                };
                var icon = captured.Kind switch
                {
                    MobileNotificationEventKind.ApprovalRequired => ArcIcons.Bell,
                    MobileNotificationEventKind.TurnFailed => ArcIcons.BellOff,
                    MobileNotificationEventKind.BotMessage => ArcIcons.MessageSquare,
                    _ => ArcIcons.Sparkles,
                };

                var subtitleParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(captured.HostName))
                {
                    subtitleParts.Add(captured.HostName);
                }
                if (!string.IsNullOrWhiteSpace(captured.Body))
                {
                    subtitleParts.Add(captured.Body);
                }
                subtitleParts.Add(captured.Timestamp.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture));

                var trailing = new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        new Span { Class = pillClass, Children = [new Text(kindLabel)] },
                        .. (captured.IsRead
                            ? Array.Empty<Node>()
                            : [new Span { Class = "mob-pill mob-pill-accent", Children = [new Text("New")] }]),
                    ],
                };

                var row = new ListItem
                {
                    Title = captured.Title,
                    Description = string.Join(" · ", subtitleParts),
                    Icon = icon,
                    Trailing = trailing,
                    ShowChevron = true,
                    OnClick = ev => _ = TapNotification(captured.Id),
                };
                var rowWrap = new Div { Style = "width:100%;", Children = [row] };
                rowWrap.Attributes["data-testid"] = $"notification-item-{captured.Id}";
                itemNodes.Add(rowWrap);
            }

            var listWrap = new Div
            {
                Style = "width:100%;",
                Children =
                [
                    new ListGroup
                    {
                        Header = MobileLangResources.Get(MobileLangResourceKind.BotControlInboxHeader),
                        Inset = true,
                        Children = [.. itemNodes],
                    },
                ],
            };
            listWrap.Attributes["data-testid"] = "notifications-list";
            children.Add(listWrap);
        }

        var settingsBtnWrap = new Div
        {
            Children =
            [
                new MobileButton
                {
                    Label = MobileLangResources.Get(MobileLangResourceKind.BotControlInboxSettingsTitle),
                    Icon = ArcIcons.Settings,
                    Variant = MobileButtonVariant.Tinted,
                    FullWidth = true,
                    Class = "mob-btn-stretch",
                    OnClick = _ => Navigator?.ShowSettings(),
                },
            ],
        };
        settingsBtnWrap.Attributes["data-testid"] = "notifications-open-settings";
        children.Add(settingsBtnWrap);

        var body = new Div { Class = "mob-body", Children = [.. children] };
        body.Attributes["data-testid"] = "notifications-page";

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
                Trailing = new IconButton
                {
                    Icon = ArcIcons.Settings,
                    Variant = IconButtonVariant.Tinted,
                    AriaLabel = MobileLangResources.Get(MobileLangResourceKind.SettingsTitle),
                    OnClick = _ => Navigator?.ShowSettings(),
                },
            },
            Children = [body],
        };
    }
}
