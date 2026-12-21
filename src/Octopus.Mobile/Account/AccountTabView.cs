using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Account;

/// <summary>
/// Tab 3 (Me / Account): account card, Octopus Cloud Machine card, sign-in/out actions, Wallet, Voice Input,
/// Settings Center, App Updates row with availability badge, and paired mobile devices list.
/// </summary>
public sealed class AccountTabView : Component
{
    public IAccountSession? Account { get; set; }
    public IRemoteWorkspace? Workspace { get; set; }
    public MobileUpdater? Updater { get; set; }
    public INavigator? Navigator { get; set; }

    protected override void OnMount()
    {
        Account?.Changed += OnChanged;
        Workspace?.Changed += OnChanged;
        MobileHost.Notifications.Changed += OnChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
    }

    protected override void OnUnmount()
    {
        Account?.Changed -= OnChanged;
        Workspace?.Changed -= OnChanged;
        MobileHost.Notifications.Changed -= OnChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var account = Account ?? MobileHost.Account;
        var workspace = Workspace ?? MobileHost.Workspace;
        var updater = Updater ?? MobileHost.Updater;

        var statusPill = account.IsSignedIn
            ? new Span { Class = "mob-pill mob-pill-success", Children = [new Text(account.Server ?? "octoterm.si")] }
            : new Span { Class = "mob-pill", Children = [new Text(MobileLangResources.Get(MobileLangResourceKind.UseLocal))] };

        var accountCard = new Div
        {
            Class = "mob-card",
            Children =
            [
                new Div
                {
                    Class = "mob-row",
                    Children =
                    [
                        MobileAssets.BuildAgentBadge(null, account.DisplayName, "#2563EB", 42),
                        new Div
                        {
                            Class = "mob-col",
                            Children =
                            [
                                new Text(account.DisplayName) { Class = "mob-card-title" },
                                new Text(account.Email ?? MobileLangResources.Get(MobileLangResourceKind.UseLocalHint)) { Class = "mob-card-muted" },
                            ],
                        },
                        statusPill,
                    ],
                },
                account.IsSignedIn
                    ? new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.SignOut),
                        Variant = MobileButtonVariant.Tinted,
                        Destructive = true,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = ev => { _ = account.SignOutAsync(); },
                    }
                    : new MobileButton
                    {
                        Label = MobileLangResources.Get(MobileLangResourceKind.SignInTitle),
                        Variant = MobileButtonVariant.Filled,
                        FullWidth = true,
                        Class = "mob-btn-stretch",
                        OnClick = _ => Navigator?.ShowSignIn(),
                    },
            ],
        };

        var updateBadge = updater.State == MobileUpdateState.Available
            ? new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(updater.AvailableVersion ?? "NEW")] }
            : null;
        var unreadNotifs = MobileHost.Notifications.UnreadCount;
        var notifBadge = unreadNotifs > 0
            ? new Span { Class = "mob-pill mob-pill-accent", Children = [new Text(unreadNotifs.ToString())] }
            : null;
        var activeTeamName = workspace.Teams.FirstOrDefault(t => string.Equals(t.Id, workspace.ActiveTeamId, StringComparison.Ordinal))?.Name;

        var serviceRows = new List<Node>
        {
            new ListItem
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.WalletTitle),
                Description = account.WalletBalanceText,
                Icon = ArcIcons.CreditCard,
                ShowChevron = true,
                OnClick = _ => Navigator?.ShowWallet(),
            },
        };

        if (account.IsSignedIn)
        {
            var teamsWrap = new Div
            {
                Style = "width:100%;",
                Children =
                [
                    new ListItem
                    {
                        Title = "Teams",
                        Description = activeTeamName ?? (workspace.Teams.Count > 0 ? $"{workspace.Teams.Count} teams" : "Team spaces & shared machines"),
                        Icon = ArcIcons.Users,
                        ShowChevron = true,
                        OnClick = _ => Navigator?.ShowTeams(),
                    },
                ],
            };
            teamsWrap.Attributes["data-testid"] = "account-teams-row";
            serviceRows.Add(teamsWrap);
        }

        var notificationsWrap = new Div
        {
            Style = "width:100%;",
            Children =
            [
                new ListItem
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications),
                    Description = unreadNotifs > 0 ? $"{unreadNotifs} unread" : MobileLangResources.Get(MobileLangResourceKind.SettingsBackgroundNotificationsHint),
                    Icon = ArcIcons.Bell,
                    Trailing = notifBadge,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowNotifications(),
                },
            ],
        };
        notificationsWrap.Attributes["data-testid"] = "account-notifications-row";
        serviceRows.Add(notificationsWrap);

        serviceRows.Add(new ListItem
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.MeVoiceInput),
            Description = MobileHost.Voice.Engine.ToString(),
            Icon = ArcIcons.Mic,
            ShowChevron = true,
            OnClick = _ => Navigator?.ShowVoiceSettings(),
        });
        serviceRows.Add(new ListItem
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTitle),
            Description = $"{MobilePreferences.Current.ThemeMode} · {MobileLangResources.CurrentLanguage}",
            Icon = ArcIcons.Settings,
            ShowChevron = true,
            OnClick = _ => Navigator?.ShowSettings(),
        });
        serviceRows.Add(new ListItem
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.UpdateRowTitle),
            Description = $"v{updater.InstalledVersion}",
            Icon = ArcIcons.Download,
            Trailing = updateBadge,
            ShowChevron = true,
            OnClick = _ => Navigator?.ShowUpdates(),
        });
        serviceRows.Add(new ListItem
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.SignInServer),
            Description = account.Server ?? "https://octoterm.si",
            Icon = ArcIcons.Server,
            ShowChevron = true,
            OnClick = _ => Navigator?.ShowCustomServer(),
        });

        var servicesGroup = new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.Account),
            Inset = true,
            Children = [.. serviceRows],
        };

        var children = new List<Node> { accountCard };

        if (account.IsSignedIn && (workspace.IsCloudEnabled || workspace.CloudMachine is not null))
        {
            children.Add(DevicesTabView.BuildCloudMachineCard(workspace, Navigator, testId: "account-cloud-card"));
        }

        children.Add(servicesGroup);

        if (workspace.OtherDevices.Count > 0)
        {
            var deviceRows = new List<Node>();
            foreach (var device in workspace.OtherDevices)
            {
                deviceRows.Add(new ListCell
                {
                    Title = device.Name,
                    Subtitle = device.Platform ?? "Mobile",
                    Value = device.IsCurrent ? "This device" : (device.IsOnline ? "Online" : "Offline"),
                    Icon = ArcIcons.Smartphone,
                });
            }
            children.Add(new ListGroup
            {
                Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionDevices),
                Inset = true,
                Children = [.. deviceRows],
            });
        }

        var root = new Div { Class = "mob-body", Children = [.. children] };
        root.Attributes["data-testid"] = "account-tab-view";
        return root;
    }
}
