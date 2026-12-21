using AwA.Arc.Mobile;
using AwAUI.Media;
using AwAUI.Platform;
using Octopus.Core.Updates;
using Octopus.Mobile.Common;
using Octopus.Mobile.Files;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using Octopus.Updates;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobilePlatformSafeAreaAndFilesTests
{
    [Fact]
    public void SafeAreaInsets_PropagateLiveFromHostWindowToMobileBridge()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone(safeArea: new Thickness(0, 47, 0, 34));

        Assert.Equal(47, session.Bridge.SafeArea.Top);
        Assert.Equal(34, session.Bridge.SafeArea.Bottom);

        phone.UpdateSafeArea(new Thickness(0, 59, 0, 21));
        Assert.Equal(59, session.Bridge.SafeArea.Top);
        Assert.Equal(21, session.Bridge.SafeArea.Bottom);

        session.Bridge.SafeArea.UpdateKeyboardInset(312);
        Assert.Equal(312, session.Bridge.SafeArea.KeyboardInset);
        Assert.Equal(312, session.Bridge.SafeArea.KeyboardSource.InsetHeight);
    }

    [Fact]
    public void BackButtonDispatch_ClosesOverlayBeforePoppingNavigationStack()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var mainTabs = Assert.IsType<MainTabsPage>(phone.Shell.MainTabs);

        // Open Global Search Sheet (Overlay priority) on MainTabsPage.
        mainTabs.OpenQuickSearch();
        session.PumpFrames(2);
        Assert.True(mainTabs.IsSearchOpen);

        // First OS back press must dismiss the overlay sheet and stay on root.
        session.BackButton.PressBack();
        session.PumpFrames(2);
        Assert.True(session.Bridge.LastBackHandled);
        Assert.False(mainTabs.IsSearchOpen);
        Assert.Equal(1, phone.Shell.StackDepth);

        // Push SettingsPage, then press back -> pops back to MainTabsPage.
        phone.Shell.ShowSettings();
        session.PumpFrames(2);
        Assert.IsType<SettingsPage>(phone.Shell.TopPage);
        Assert.Equal(2, phone.Shell.StackDepth);

        session.BackButton.PressBack();
        session.PumpFrames(2);
        Assert.True(session.Bridge.LastBackHandled);
        Assert.Equal(1, phone.Shell.StackDepth);
        Assert.IsType<MainTabsPage>(phone.Shell.TopPage);

        // Pressing back at root with no overlay returns false so OS can minimize/exit.
        session.BackButton.PressBack();
        Assert.False(session.Bridge.LastBackHandled);
    }

    [Fact]
    public async Task PlatformBridge_WiresHapticsShareSystemBarsAndActivation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        // Haptics bridged from AwA.Arc.Mobile.Haptics -> IHapticsService.
        Haptics.Trigger(HapticKind.Success);
        Assert.Equal(1, session.Bridge.HapticCount);
        Assert.Contains(HapticFeedbackKind.Success, session.Haptics.Performed);

        // Share sheet bridged via IShareService.
        var shared = await session.Bridge.ShareTextAsync("Octopus", "Check this session", new Uri("https://octoterm.si"));
        Assert.True(shared);
        Assert.Single(session.Share.Requests);

        // SystemBars contrast synced with Light/Dark theme changes.
        MobilePreferences.Current.ThemeMode = MobileThemeMode.Dark;
        Assert.Equal(SystemBarStyle.LightContent, session.SystemBars.StatusBarStyle);
        MobilePreferences.Current.ThemeMode = MobileThemeMode.Light;
        Assert.Equal(SystemBarStyle.DarkContent, session.SystemBars.StatusBarStyle);

        // IAppActivationService URI activation triggers MobileHost deep-link routing.
        session.Activation.NotifyUri(new Uri("octopus://bots"));
        session.PumpFrames(2);
        Assert.Equal(MainTabsPage.TabBotsId, phone.Shell.MainTabs!.ActiveTabId);
        Assert.False(ct.IsCancellationRequested);
    }

    [Fact]
    public void FileViewerPage_PreviewsMarkdownCodeImageAndVideo()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        var project = session.Workspace.Hosts[0].Projects[0];

        // 1. Markdown preview
        var mdPage = new FileViewerPage { Project = project, FilePath = "README.md", Workspace = session.Workspace };
        using (var mdHandle = session.MountNode(mdPage))
        {
            Assert.Equal(Workspace.RemoteFileKind.Markdown, mdPage.LoadedContent?.Kind);
            Assert.NotNull(mdHandle.Root.RootElement);
        }

        // 2. Image preview with ImageProbe header inspection (128x128 PNG)
        var imgPage = new FileViewerPage { Project = project, FilePath = "Assets/logo.png", Workspace = session.Workspace };
        using (var imgHandle = session.MountNode(imgPage))
        {
            Assert.Equal(Workspace.RemoteFileKind.Image, imgPage.LoadedContent?.Kind);
            Assert.NotNull(MobileAwTestSession.FindByTestId(imgHandle.Root.RootElement, "file-image-preview"));
        }

        // 3. Video preview via AwAUI.Media.Video + HeadlessMediaBackend
        var headlessMedia = new HeadlessMediaBackend();
        var vidPage = new FileViewerPage
        {
            Project = project,
            FilePath = "Assets/demo-preview.mp4",
            Workspace = session.Workspace,
            MediaBackendOverride = headlessMedia,
        };
        using (var vidHandle = session.MountNode(vidPage))
        {
            Assert.Equal(Workspace.RemoteFileKind.Video, vidPage.LoadedContent?.Kind);
            Assert.NotNull(MobileAwTestSession.FindByTestId(vidHandle.Root.RootElement, "file-video-preview"));
        }
    }

    [Fact]
    public async Task MobileUpdater_ChecksAvailableDownloadAndDeferStates()
    {
        var ct = TestContext.Current.CancellationToken;
        var manifest = new UpdateManifest
        {
            Version = "2.0.0",
            PublishedAt = DateTimeOffset.UtcNow,
            NotesUrl = "https://octoterm.si/releases/2.0.0",
        };
        var asset = new UpdateAsset
        {
            Name = "octopus-2.0.0.apk",
            Url = "https://octoterm.si/dl/octopus-2.0.0.apk",
            Sha256 = "0123456789abcdef",
            Size = 1024,
        };
        var offer = new UpdateOffer(AppVersion.Parse("2.0.0"), manifest, asset)
        {
            Notes = "### Release 2.0\n- Full AwAUI mobile support",
        };

        var updater = new MobileUpdater(
            platform: null,
            preferences: MobilePreferences.Current,
            checkOverride: _ => Task.FromResult<UpdateOffer?>(offer));

        Assert.True(updater.IsSupported);
        await updater.CheckNowAsync(ct);
        Assert.Equal(MobileUpdateState.Available, updater.State);
        Assert.Equal("2.0.0", updater.AvailableVersion);

        await updater.DownloadAndInstallAsync(ct);
        Assert.Equal(MobileUpdateState.Ready, updater.State);

        updater.Defer(3);
        Assert.Equal(MobileUpdateState.Idle, updater.State);
        Assert.NotNull(MobilePreferences.Current.UpdateDeferredUntil);
    }
}
