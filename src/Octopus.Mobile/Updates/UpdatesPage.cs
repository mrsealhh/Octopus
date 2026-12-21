using System.ComponentModel;
using AwA.Arc.Mobile;
using AwAUI.UI;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Shell;
using MobileButton = AwA.Arc.Mobile.Button;
using MobileButtonVariant = AwA.Arc.Mobile.ButtonVariant;

namespace Octopus.Mobile.Updates;

/// <summary>In-app update check, release notes viewer, download progress, and defer page.</summary>
public sealed class UpdatesPage : AwAUI.UI.Component
{
    public MobileUpdater? Updater { get; set; }
    public INavigator? Navigator { get; set; }
    public MobileSafeAreaState? SafeArea { get; set; }

    protected override void OnMount()
    {
        var updater = Updater ?? MobileHost.Updater;
        updater.PropertyChanged += OnUpdaterChanged;
        SafeArea?.SafeAreaChanged += OnSafeAreaChanged;
    }

    protected override void OnUnmount()
    {
        var updater = Updater ?? MobileHost.Updater;
        updater.PropertyChanged -= OnUpdaterChanged;
        SafeArea?.SafeAreaChanged -= OnSafeAreaChanged;
    }

    private void OnUpdaterChanged(object? sender, PropertyChangedEventArgs e) =>
        MobileUiDispatcher.Post(() => { if (IsMounted) Invalidate(); });

    private void OnSafeAreaChanged(AwAUI.Platform.Thickness _) { if (IsMounted) Invalidate(); }

    protected override Node Build()
    {
        var updater = Updater ?? MobileHost.Updater;
        var percent = (int)Math.Round(Math.Clamp(updater.DownloadProgress * 100.0, 0, 100));
        var stateLabel = updater.State switch
        {
            MobileUpdateState.Checking => MobileLangResources.Get(MobileLangResourceKind.UpdateChecking),
            MobileUpdateState.UpToDate => MobileLangResources.Get(MobileLangResourceKind.UpdateUpToDate),
            MobileUpdateState.Available => $"{MobileLangResources.Get(MobileLangResourceKind.UpdateAvailable)} {updater.AvailableVersion}",
            MobileUpdateState.Downloading => $"{MobileLangResources.Get(MobileLangResourceKind.UpdateDownloading)} ({percent}%)",
            MobileUpdateState.Ready => MobileLangResources.Get(MobileLangResourceKind.UpdateReady),
            MobileUpdateState.Failed => updater.ErrorMessage ?? MobileLangResources.Get(MobileLangResourceKind.UpdateFailedNetwork),
            _ => $"v{updater.InstalledVersion}",
        };

        var cardChildren = new List<Node>
        {
            new Text($"{MobileLangResources.Get(MobileLangResourceKind.UpdateCurrent)}: v{updater.InstalledVersion}") { Class = "mob-card-title" },
            new Text(stateLabel) { Class = "mob-card-muted" },
        };

        if (!string.IsNullOrWhiteSpace(updater.ReleaseNotes))
        {
            cardChildren.Add(MobileMarkdownRenderer.Build(updater.ReleaseNotes));
        }

        if (updater.State is MobileUpdateState.Available or MobileUpdateState.Ready)
        {
            cardChildren.Add(new MobileButton
            {
                Label = updater.State == MobileUpdateState.Ready
                    ? MobileLangResources.Get(MobileLangResourceKind.UpdateActionInstall)
                    : MobileLangResources.Get(MobileLangResourceKind.UpdateActionDownload),
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = ev => _ = updater.DownloadAndInstallAsync(),
            });
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.SettingsUpdateDefer3Days),
                Variant = MobileButtonVariant.Tinted,
                FullWidth = true,
                Class = "mob-btn-stretch",
                OnClick = _ =>
                {
                    updater.Defer(3);
                    if (IsMounted) Invalidate();
                },
            });
        }
        else
        {
            var isBusy = updater.State is MobileUpdateState.Checking or MobileUpdateState.Downloading;
            cardChildren.Add(new MobileButton
            {
                Label = MobileLangResources.Get(MobileLangResourceKind.Refresh),
                Variant = MobileButtonVariant.Filled,
                FullWidth = true,
                Disabled = isBusy,
                IsLoading = isBusy,
                Class = "mob-btn-stretch",
                OnClick = ev => _ = updater.CheckNowAsync(),
            });
        }

        return new Page
        {
            Title = MobileLangResources.Get(MobileLangResourceKind.UpdateRowTitle),
            SafeAreaTop = SafeArea?.Top ?? 0,
            SafeAreaBottom = SafeArea?.Bottom ?? 0,
            Scrollable = true,
            Header = new Navbar
            {
                Title = MobileLangResources.Get(MobileLangResourceKind.UpdateRowTitle),
                ShowBackButton = true,
                BackLabel = MobileLangResources.Get(MobileLangResourceKind.Back),
                OnBack = () => Navigator?.Back(),
            },
            Children = [new Div { Class = "mob-body", Children = [new Div { Class = "mob-card", Children = [.. cardChildren] }] }],
        };
    }
}
