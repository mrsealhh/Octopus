using AwA.Arc;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Core.Updates;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;
using MobileSwitch = AwA.Arc.Mobile.Switch;

namespace Octopus.Mobile.Settings;

/// <summary>
/// Unified mobile Settings Center built on <see cref="ListGroup"/>, <see cref="Segmented"/>,
/// <see cref="AwA.Arc.Mobile.Switch"/>, and <see cref="TouchSlider"/>: Appearance, Language,
/// Background anti-freeze recovery, Prefer-LAN, Terminal, Notifications (tier, categories, Quiet Hours),
/// Storage cache clear, and Update Defer cadence.
/// </summary>
public sealed class SettingsPage : Component
{
    private string? _statusToast;

    public IRemoteWorkspace? Workspace { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    public string? StatusToast => _statusToast;

    protected override void OnMount()
    {
        MobilePreferences.Current.Changed += OnChanged;
        MobileLangResources.LanguageChanged += OnLanguageChanged;
        Workspace?.Changed += OnChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        MobilePreferences.Current.Changed -= OnChanged;
        MobileLangResources.LanguageChanged -= OnLanguageChanged;
        Workspace?.Changed -= OnChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnChanged() => MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });
    private void OnLanguageChanged(object? sender, string language) { if (IsMounted) Invalidate(); }
    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    public void ClearCache()
    {
        var dataDir = MobilePreferences.Current.DataDirectory;
        if (!string.IsNullOrWhiteSpace(dataDir))
        {
            var cacheDir = Path.Combine(dataDir, "cache");
            try
            {
                if (Directory.Exists(cacheDir))
                {
                    Directory.Delete(cacheDir, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        _statusToast = MobileLangResources.Get(MobileLangResourceKind.SettingsCacheCleared);
        if (IsMounted) Invalidate();
    }

    protected override Node Build()
    {
        var prefs = MobilePreferences.Current;
        var workspace = Workspace ?? MobileHost.Workspace;

        var themeValue = prefs.ThemeMode switch
        {
            MobileThemeMode.Dark => "dark",
            MobileThemeMode.Light => "light",
            _ => "system",
        };

        var langValue = prefs.LanguageMode switch
        {
            MobileLanguageMode.ZhCN => "zh-CN",
            MobileLanguageMode.EnUS => "en-US",
            _ => "system",
        };

        var tierValue = prefs.NotificationTier switch
        {
            MobileNotificationTier.ActionRequiredOnly => "action",
            MobileNotificationTier.Silent => "silent",
            _ => "all",
        };

        var deferValue = UpdateSettingValues.NormalizeDeferDays(prefs.UpdateDeferDays) switch
        {
            UpdateSettingValues.Defer3Days => "3",
            UpdateSettingValues.Defer7Days => "7",
            UpdateSettingValues.Defer14Days => "14",
            UpdateSettingValues.Defer30Days => "30",
            _ => "0",
        };

        var children = new List<Node>();

        if (!string.IsNullOrWhiteSpace(_statusToast))
        {
            var banner = new Div
            {
                Class = "mob-card",
                Children = [new Text(_statusToast) { Class = "mob-pill mob-pill-success" }],
            };
            banner.Attributes["data-testid"] = "settings-status-toast";
            children.Add(banner);
        }

        // 1. Appearance & Language
        children.Add(new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionAppearance),
            Inset = true,
            Children =
            [
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTheme),
                    Children =
                    [
                        new Segmented
                        {
                            Value = themeValue,
                            FullWidth = true,
                            ValueChanged = v =>
                            {
                                prefs.ThemeMode = v switch
                                {
                                    "dark" => MobileThemeMode.Dark,
                                    "light" => MobileThemeMode.Light,
                                    _ => MobileThemeMode.System,
                                };
                            },
                            Items =
                            [
                                new SegmentedItem("system", MobileLangResources.Get(MobileLangResourceKind.SettingsThemeSystem)),
                                new SegmentedItem("light", MobileLangResources.Get(MobileLangResourceKind.SettingsThemeLight)),
                                new SegmentedItem("dark", MobileLangResources.Get(MobileLangResourceKind.SettingsThemeDark)),
                            ],
                        },
                    ],
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsLanguage),
                    Children =
                    [
                        new Segmented
                        {
                            Value = langValue,
                            FullWidth = true,
                            ValueChanged = v =>
                            {
                                prefs.LanguageMode = v switch
                                {
                                    "zh-CN" => MobileLanguageMode.ZhCN,
                                    "en-US" => MobileLanguageMode.EnUS,
                                    _ => MobileLanguageMode.System,
                                };
                            },
                            Items =
                            [
                                new SegmentedItem("system", MobileLangResources.Get(MobileLangResourceKind.SettingsLanguageSystem)),
                                new SegmentedItem("zh-CN", "简体中文"),
                                new SegmentedItem("en-US", "English"),
                            ],
                        },
                    ],
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsCompactDensity),
                    Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsCompactDensityHint),
                    Trailing = new MobileSwitch
                    {
                        Checked = prefs.CompactDensity,
                        CheckedChanged = v => prefs.CompactDensity = v,
                    },
                },
            ],
        });

        // 2. Performance, Anti-Freeze & Prefer-LAN
        var perfRows = new List<Node>
        {
            new ListCell
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsSuspendStream),
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsSuspendStreamHint),
                Trailing = new MobileSwitch
                {
                    Checked = prefs.SuspendStreamInBackground,
                    CheckedChanged = v => prefs.SuspendStreamInBackground = v,
                },
            },
            new ListCell
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsSnapshotResync),
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsSnapshotResyncHint),
                Trailing = new MobileSwitch
                {
                    Checked = prefs.SnapshotResyncOnResume,
                    CheckedChanged = v => prefs.SnapshotResyncOnResume = v,
                },
            },
        };

        foreach (var host in workspace.Hosts.Where(static h => h.IsPaired && !h.IsCloud))
        {
            var lanPref = workspace.GetLanPreference(host.Id);
            if (!lanPref.HasValue) continue;
            var capturedHostId = host.Id;
            var lanCell = new ListCell
            {
                Title = $"{MobileLangResources.Get(MobileLangResourceKind.SettingsPreferLan)} · {host.Name}",
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsPreferLanHint),
                Trailing = new MobileSwitch
                {
                    Checked = lanPref.Value,
                    CheckedChanged = v => { _ = workspace.SetLanPreferenceAsync(capturedHostId, v); },
                },
            };
            var lanWrap = new Div { Style = "width:100%;", Children = [lanCell] };
            lanWrap.Attributes["data-testid"] = $"settings-prefer-lan-{capturedHostId}";
            perfRows.Add(lanWrap);
        }

        var perfGroup = new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionPerformance),
            Inset = true,
            Children = [.. perfRows],
        };
        var perfWrap = new Div { Style = "width:100%;", Children = [perfGroup] };
        perfWrap.Attributes["data-testid"] = "settings-performance-group";
        children.Add(perfWrap);

        // 3. Terminal & Voice
        children.Add(new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionTerminal),
            Inset = true,
            Children =
            [
                new ListItem
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.MeVoiceInput),
                    Description = MobileHost.Voice.Engine.ToString(),
                    Icon = ArcIcons.Mic,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowVoiceSettings(),
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTerminalFontSize),
                    Children =
                    [
                        new TouchSlider
                        {
                            Label = MobileLangResources.Get(MobileLangResourceKind.SettingsTerminalFontSize),
                            Min = 8,
                            Max = 20,
                            Step = 1,
                            Value = prefs.TerminalFontSize,
                            ShowValue = true,
                            ValueChanged = v => prefs.TerminalFontSize = v,
                        },
                    ],
                },
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTerminalPasteConfirm),
                    Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsTerminalPasteConfirmHint),
                    Trailing = new MobileSwitch
                    {
                        Checked = prefs.TerminalPasteConfirm,
                        CheckedChanged = v => prefs.TerminalPasteConfirm = v,
                    },
                },
            ],
        });

        // 4. Notifications (master, tier, categories, Quiet Hours)
        var inboxRow = new Div
        {
            Style = "width:100%;",
            Children =
            [
                new ListItem
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.BotControlInboxHeader),
                    Description = MobileHost.Notifications.UnreadCount > 0
                        ? $"{MobileHost.Notifications.UnreadCount} unread"
                        : MobileLangResources.Get(MobileLangResourceKind.SettingsBackgroundNotificationsHint),
                    Icon = ArcIcons.Bell,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowNotifications(),
                },
            ],
        };
        inboxRow.Attributes["data-testid"] = "settings-notifications-inbox-row";

        var notifRows = new List<Node>
        {
            inboxRow,
            new ListCell
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsBackgroundNotifications),
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsBackgroundNotificationsHint),
                Trailing = new MobileSwitch
                {
                    Checked = prefs.BackgroundNotificationsEnabled,
                    CheckedChanged = v => prefs.BackgroundNotificationsEnabled = v,
                },
            },
            new ListCell
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTier),
                Children =
                [
                    new Segmented
                    {
                        Value = tierValue,
                        FullWidth = true,
                        ValueChanged = v =>
                        {
                            prefs.NotificationTier = v switch
                            {
                                "action" => MobileNotificationTier.ActionRequiredOnly,
                                "silent" => MobileNotificationTier.Silent,
                                _ => MobileNotificationTier.All,
                            };
                        },
                        Items =
                        [
                            new SegmentedItem("all", MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierAll)),
                            new SegmentedItem("action", MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierActionOnly)),
                            new SegmentedItem("silent", MobileLangResources.Get(MobileLangResourceKind.SettingsNotificationTierSilent)),
                        ],
                    },
                ],
            },
            new ListCell
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsNotifyApprovals),
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsNotifyApprovalsHint),
                Trailing = new MobileSwitch
                {
                    Checked = prefs.NotifyApprovals,
                    CheckedChanged = v => prefs.NotifyApprovals = v,
                },
            },
            new ListCell
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsNotifyCompleted),
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsNotifyCompletedHint),
                Trailing = new MobileSwitch
                {
                    Checked = prefs.NotifyCompleted,
                    CheckedChanged = v => prefs.NotifyCompleted = v,
                },
            },
            new ListCell
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsNotifyFailed),
                Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsNotifyFailedHint),
                Trailing = new MobileSwitch
                {
                    Checked = prefs.NotifyFailed,
                    CheckedChanged = v => prefs.NotifyFailed = v,
                },
            },
            new ListCell
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsQuietHours),
                Subtitle = MobileLangResources.Format(MobileLangResourceKind.SettingsQuietHoursHint, prefs.QuietHoursStartHour, prefs.QuietHoursEndHour),
                Trailing = new MobileSwitch
                {
                    Checked = prefs.QuietHoursEnabled,
                    CheckedChanged = v => prefs.QuietHoursEnabled = v,
                },
            },
        };

        if (prefs.QuietHoursEnabled)
        {
            var quietHoursCell = new ListCell
            {
                Title = $"{MobileLangResources.Get(MobileLangResourceKind.SettingsQuietHoursStart)} / {MobileLangResources.Get(MobileLangResourceKind.SettingsQuietHoursEnd)}",
                Children =
                [
                    new Div
                    {
                        Class = "mob-chip-wrap",
                        Children =
                        [
                            new MobileButton
                            {
                                Label = $"{MobileLangResources.Get(MobileLangResourceKind.SettingsQuietHoursStart)} {prefs.QuietHoursStartHour:00}:00 (-)",
                                Variant = MobileButtonVariant.Tinted,
                                OnClick = _ => prefs.QuietHoursStartHour = (prefs.QuietHoursStartHour + 23) % 24,
                            },
                            new MobileButton
                            {
                                Label = $"{MobileLangResources.Get(MobileLangResourceKind.SettingsQuietHoursStart)} {prefs.QuietHoursStartHour:00}:00 (+)",
                                Variant = MobileButtonVariant.Tinted,
                                OnClick = _ => prefs.QuietHoursStartHour = (prefs.QuietHoursStartHour + 1) % 24,
                            },
                            new MobileButton
                            {
                                Label = $"{MobileLangResources.Get(MobileLangResourceKind.SettingsQuietHoursEnd)} {prefs.QuietHoursEndHour:00}:00 (-)",
                                Variant = MobileButtonVariant.Tinted,
                                OnClick = _ => prefs.QuietHoursEndHour = (prefs.QuietHoursEndHour + 23) % 24,
                            },
                            new MobileButton
                            {
                                Label = $"{MobileLangResources.Get(MobileLangResourceKind.SettingsQuietHoursEnd)} {prefs.QuietHoursEndHour:00}:00 (+)",
                                Variant = MobileButtonVariant.Tinted,
                                OnClick = _ => prefs.QuietHoursEndHour = (prefs.QuietHoursEndHour + 1) % 24,
                            },
                        ],
                    },
                ],
            };
            var quietWrap = new Div { Style = "width:100%;", Children = [quietHoursCell] };
            quietWrap.Attributes["data-testid"] = "settings-quiet-hours-controls";
            notifRows.Add(quietWrap);
        }

        children.Add(new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionNotifications),
            Inset = true,
            Children = [.. notifRows],
        });

        // 5. Storage & Cache
        var clearCacheBtn = new MobileButton
        {
            Label = MobileLangResources.Get(MobileLangResourceKind.SettingsCacheClear),
            Variant = MobileButtonVariant.Tinted,
            Destructive = true,
            OnClick = _ => ClearCache(),
        };
        var clearCacheWrap = new Div { Children = [clearCacheBtn] };
        clearCacheWrap.Attributes["data-testid"] = "settings-clear-cache-btn";

        children.Add(new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionStorage),
            Inset = true,
            Children =
            [
                new ListCell
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.SettingsCacheClear),
                    Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsCacheClearHint),
                    Trailing = clearCacheWrap,
                },
                BuildDiagnosticsRow(),
            ],
        });

        // 6. Updates & Defer Cadence
        var deferCell = new ListCell
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer),
            Subtitle = MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDeferHint),
            Children =
            [
                new Segmented
                {
                    Value = deferValue,
                    FullWidth = true,
                    ValueChanged = v =>
                    {
                        prefs.UpdateDeferDays = v switch
                        {
                            "3" => UpdateSettingValues.Defer3Days,
                            "7" => UpdateSettingValues.Defer7Days,
                            "14" => UpdateSettingValues.Defer14Days,
                            "30" => UpdateSettingValues.Defer30Days,
                            _ => UpdateSettingValues.DeferImmediate,
                        };
                    },
                    Items =
                    [
                        new SegmentedItem("0", MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDeferImmediate)),
                        new SegmentedItem("3", MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer3Days)),
                        new SegmentedItem("7", MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer7Days)),
                        new SegmentedItem("14", MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer14Days)),
                        new SegmentedItem("30", MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer30Days)),
                    ],
                },
            ],
        };
        var deferWrap = new Div { Style = "width:100%;", Children = [deferCell] };
        deferWrap.Attributes["data-testid"] = "settings-update-defer";

        children.Add(new ListGroup
        {
            Header = MobileLangResources.Get(MobileLangResourceKind.SettingsSectionUpdates),
            Inset = true,
            Children =
            [
                new ListItem
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.UpdateRowTitle),
                    Description = $"v{MobileHost.Updater.InstalledVersion}",
                    Icon = ArcIcons.Download,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowUpdates(),
                },
                deferWrap,
            ],
        });

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.SettingsTitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.TabMe),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [.. children] }],
        };
    }

    private Node BuildDiagnosticsRow()
    {
        var wrap = new Div
        {
            Style = "width:100%;",
            Children =
            [
                new ListItem
                {
                    Title = MobileLangResources.Get(MobileLangResourceKind.DiagnosticsTitle),
                    Description = MobileLangResources.Get(MobileLangResourceKind.DiagnosticsEntrySubtitle),
                    Icon = ArcIcons.FileCode,
                    ShowChevron = true,
                    OnClick = _ => Navigator?.ShowDiagnostics(),
                },
            ],
        };
        wrap.Attributes["data-testid"] = "settings-diagnostics-row";
        return wrap;
    }
}
