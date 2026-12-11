using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using Octopus.Mobile.Account;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Platform;
using Octopus.Mobile.Projects;
using Octopus.Mobile.Settings;
using Octopus.Mobile.Workspace;
using StreamMark.Avalonia.Rendering;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Mobile;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>
/// Regression tests locking in the Mobile UI/UX anti-pattern fixes across Batch 1–4:
/// icon hygiene, NativeAOT Lucide registration, destructive confirmations, localization,
/// empty/search-empty states, swipe-back overlay gating, and full-screen ImageViewer back handling.
/// </summary>
public class MobileUiAntiPatternsTests
{
    private static readonly string[] ForbiddenPseudoIcons =
        [">", "›", "▸", "▾", "↳", "→", "←", "↑", "↓", "⚡", "☁", "🖥", "🗑", "■", "⇄"];

    private static string FindMobileSourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.Mobile");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate src/Octopus.Mobile from AppContext.BaseDirectory.");
    }

    [Fact]
    public void All_mobile_axaml_has_no_inline_StreamGeometry_raw_StatusMark_or_unlabeled_IconButtons()
    {
        var root = FindMobileSourceRoot();
        var files = Directory.GetFiles(root, "*.axaml", SearchOption.AllDirectories);
        Assert.NotEmpty(files);

        var inlineGeometries = new List<string>();
        var rawStatusMarks = new List<string>();
        var unlabeledIconButtons = new List<string>();
        var pseudoIcons = new List<string>();
        var bareTextBoxes = new List<string>();

        foreach (var file in files)
        {
            var rel = Path.GetRelativePath(root, file);
            var text = File.ReadAllText(file);
            if (text.Contains("<StreamGeometry", StringComparison.Ordinal))
            {
                inlineGeometries.Add(rel);
            }
            if (text.Contains("StatusMark", StringComparison.Ordinal))
            {
                rawStatusMarks.Add(rel);
            }

            var doc = XDocument.Parse(text);
            foreach (var elem in doc.Descendants())
            {
                foreach (var attr in elem.Attributes())
                {
                    if (attr.Name.LocalName is "Text" or "Content"
                        && !attr.Value.StartsWith('{')
                        && ForbiddenPseudoIcons.Any(p => attr.Value.Contains(p, StringComparison.Ordinal)))
                    {
                        pseudoIcons.Add($"{rel}:{elem.Name.LocalName}[{attr.Name.LocalName}=\"{attr.Value}\"]");
                    }
                }

                if (elem.Name.LocalName == "TextBox"
                    && elem.Name.NamespaceName.Contains("avaloniaui", StringComparison.OrdinalIgnoreCase))
                {
                    bareTextBoxes.Add($"{rel}:{elem.Attribute("Name")?.Value ?? "(unnamed)"}");
                }

                if (elem.Name.LocalName != "IconButton") continue;
                var hasAutoName = elem.Attributes().Any(a =>
                    a.Name.LocalName == "AutomationProperties.Name"
                    || (a.Name.LocalName == "Name" && a.Name.NamespaceName.Contains("avaloniaui", StringComparison.OrdinalIgnoreCase)));
                if (!hasAutoName)
                {
                    unlabeledIconButtons.Add($"{rel}:{elem.Attribute("Name")?.Value ?? "(unnamed)"}");
                }
            }
        }

        Assert.Empty(inlineGeometries);
        Assert.Empty(rawStatusMarks);
        Assert.Empty(unlabeledIconButtons);
        Assert.Empty(pseudoIcons);
        Assert.Empty(bareTextBoxes);
    }

    [Fact]
    public void Mobile_viewmodels_do_not_embed_pseudo_icon_glyphs_in_labels()
    {
        var host = new RemoteHost("cloud-1", "Octopus Cloud", HostLink.Lan, isPaired: true) { IsCloud = true };
        var project = new RemoteProject(host, "p1", "Octopus", "/workspace/Octopus");
        var session = new RemoteSession(project, "s1", SessionKind.Agent, "Main agent")
        {
            AgentId = "claude",
            Detail = "Claude",
            WorkspaceBranch = "collab/fix-1",
        };

        using var row = new SessionRowViewModel(session, open: _ => { }, childCount: 2, isChildrenExpanded: true);
        Assert.Equal("2", row.ChildrenBadgeText);
        Assert.Same(ArcIcons.ChevronDown, row.ChildrenBadgeIcon);
        Assert.DoesNotContain('▾', row.ChildrenBadgeText);
        Assert.DoesNotContain('↳', row.ChildrenBadgeText);

        using var collapsed = new SessionRowViewModel(session, open: _ => { }, childCount: 2, isChildrenExpanded: false);
        Assert.Same(ArcIcons.ChevronRight, collapsed.ChildrenBadgeIcon);

        var tab = new WorkspaceTabViewModel(
            key: "delegated",
            label: "Delegated (2)",
            isAll: false,
            isDefault: false,
            isWorktree: false,
            isSelected: false,
            select: _ => { },
            isDelegated: true);
        Assert.True(tab.IsDelegated);
        Assert.DoesNotContain('⚡', tab.Label);
    }

    [Fact]
    public void MobileProjectIcons_ParseLucide_only_returns_registered_aot_icons()
    {
        var registered = MobileProjectIcons.ParseLucide("Rocket");
        Assert.Equal(LucideIconKind.Rocket, registered);

        // Valid LucideIconKind enum name that is intentionally NOT in Mobile's AOT manifest must return null
        // so ProjectBadgeView falls back to the initial letter instead of rendering a blank badge.
        var unregistered = Enum.Parse<LucideIconKind>("AArrowDown");
        Assert.False(LucideIconData.IsRegistered(unregistered));
        Assert.Null(MobileProjectIcons.ParseLucide("AArrowDown"));
    }

    [AvaloniaFact]
    public void Destructive_ui_triggers_open_confirmations_before_executing()
    {
        using var phone = new Phone();
        var hostsPage = phone.Top<HostsPage>();
        var hosts = (HostsViewModel)hostsPage.DataContext!;

        // 1. AccountPage SignOut button opens AccountSheet confirmation instead of signing out immediately.
        phone.Shell.ShowAccount();
        Phone.Settle();
        var accountPage = phone.Top<AccountPage>();
        var accountVm = (AccountPageViewModel)accountPage.DataContext!;
        var signOutBtn = accountPage.GetVisualDescendants().OfType<AccountTabView>().Single().FindControl<TKCode.Arc.Mobile.Button>("MeSignOutButton")!;
        Assert.Same(accountVm.OpenAccountCommand, signOutBtn.Command);
        signOutBtn.Command!.Execute(null);
        Assert.True(accountVm.IsAccountOpen);
        Assert.True(phone.Account.IsSignedIn);

        // 2. SettingsPage ResetDefaults & ClearImageCache open confirmation dialogs first.
        accountVm.OpenSettingsCommand.Execute(null);
        Phone.Settle();
        var settingsPage = phone.Top<SettingsPage>();
        var settings = (SettingsViewModel)settingsPage.DataContext!;
        var originalFontSize = MobilePreferences.Current.TerminalFontSize;
        try
        {
            settings.TerminalFontSize = 16;
            var resetBtn = settingsPage.FindControl<TKCode.Arc.Mobile.Button>("ResetDefaultsButton")!;
            resetBtn.Command!.Execute(null);
            Assert.True(settings.IsResetConfirmOpen);
            Assert.Equal(16, settings.TerminalFontSize);
        }
        finally
        {
            MobilePreferences.Current.TerminalFontSize = originalFontSize;
        }
        settings.BackCommand.Execute(null);
        Phone.Settle();

        // 3. DesktopSettingsPage RunCleanupRow requests confirmation instead of executing cleanup immediately.
        hosts.OpenDesktopSettingsCommand.Execute(null);
        Phone.Settle();
        var desktopPage = phone.Top<DesktopSettingsPage>();
        var desktop = (DesktopSettingsViewModel)desktopPage.DataContext!;
        Assert.True(Phone.Until(() => desktop.IsLoaded && !desktop.IsLoading));
        var beforeCandidates = desktop.CleanupCandidateCount;
        Assert.True(beforeCandidates > 0);
        Assert.Contains(beforeCandidates.ToString(), desktop.CleanupConfirmBody, StringComparison.Ordinal);
        var cleanupRow = desktopPage.FindControl<ListItem>("RunCleanupRow")!;
        cleanupRow.Command!.Execute(null);
        Assert.True(desktop.IsCleanupConfirmOpen);
        Assert.Equal(beforeCandidates, desktop.CleanupCandidateCount);
        desktop.BackCommand.Execute(null);
        Phone.Settle();

        // 4. TunnelsPage RequestDelete opens confirmation dialog and only ConfirmDeleteTunnel removes the row.
        hosts.OpenTunnelsCommand.Execute(null);
        Phone.Settle();
        var tunnels = (TunnelsViewModel)phone.Top<TunnelsPage>().DataContext!;
        Assert.True(Phone.Until(() => tunnels.HasTunnels && !tunnels.IsLoading));
        var countBefore = tunnels.Tunnels.Count;
        tunnels.Tunnels[0].RequestDeleteCommand.Execute(null);
        Assert.True(tunnels.IsDeleteConfirmOpen);
        Assert.Equal(countBefore, tunnels.Tunnels.Count);
        tunnels.ConfirmDeleteTunnelCommand.Execute(null);
        Assert.True(Phone.Until(() => !tunnels.IsDeleteConfirmOpen && tunnels.Tunnels.Count == countBefore - 1));
        tunnels.BackCommand.Execute(null);
        Phone.Settle();

        // 5. SessionActionsViewModel restart menu entry opens RestartDialog confirmation; blank rename disables save.
        var session = phone.Workspace.Hosts[0].Projects[0].Sessions[0];
        var actions = new SessionActionsViewModel(phone.Workspace, phone.Shell, session);
        actions.BeginRenameCommand.Execute(null);
        actions.RenameText = "   ";
        Assert.False(actions.CanSaveRename);
        actions.RenameText = "Valid name";
        Assert.True(actions.CanSaveRename);

        IReadOnlyList<SessionMenuEntry>? capturedMenu = null;
        actions.MenuRequested += (_, _, entries) => capturedMenu = entries;
        actions.ShowMenu(session);
        Assert.NotNull(capturedMenu);
        var restartEntry = capturedMenu!.Single(e => e.Label == MobileLangResources.Get(MobileLangResourceKind.SessionRestart));
        restartEntry.Command.Execute(null);
        Assert.True(actions.IsRestartOpen);
        Assert.Contains(session.Title, actions.RestartTitle, StringComparison.Ordinal);
        Assert.DoesNotContain(session.Id, phone.Workspace.Restarted);

        // 6. Non-editable BotConnectorRowViewModel keeps EditCommand executable so ListItem doesn't disable its trailing Switch.
        var bot = phone.Workspace.Hosts[0].Bots[0];
        var connector = new RemoteBotConnector(bot, "conn-oauth", "custom", "Custom OAuth");
        var connectorRow = new BotConnectorRowViewModel(connector, (_, _) => Task.CompletedTask, edit: null);
        Assert.False(connectorRow.CanEdit);
        Assert.True(connectorRow.EditCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void Swipe_back_is_blocked_while_overlays_are_open_and_back_dismisses_OverlayLayer_ImageViewer()
    {
        using var phone = new Phone();
        var host = phone.Workspace.Hosts[0];
        phone.Shell.ShowHost(host);
        Phone.Settle();
        var hostVm = (HostViewModel)phone.Top<HostPage>().DataContext!;

        // With no overlay open on a pushed page, left-edge swipe-back is permitted (outside Android).
        Assert.False(phone.Shell.HasOpenOverlay());
        Assert.True(phone.Shell.Stack!.CanStartSwipeAt(10));

        // Opening a Sheet blocks swipe-back from penetrating the modal.
        hostVm.OpenNewSessionCommand.Execute(null);
        Phone.Settle();
        Assert.True(phone.Shell.HasOpenOverlay());
        Assert.False(phone.Shell.Stack.CanStartSwipeAt(10));

        // Closing the Sheet restores swipe-back.
        hostVm.NewSession.IsOpen = false;
        Phone.Settle();
        Assert.False(phone.Shell.HasOpenOverlay());
        Assert.True(phone.Shell.Stack.CanStartSwipeAt(10));

        // Opening a fullscreen StreamMark ImageViewer in OverlayLayer blocks swipe-back and is dismissed by Back without popping HostPage.
        MobileMarkdownView.EnsureOverlayLayer(phone.Shell.Top!);
        using var pixel = new WriteableBitmap(new PixelSize(1, 1), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        ImageViewer.Show(phone.Shell.Top!, pixel, "preview.png");
        Phone.Pump();

        Assert.True(phone.Shell.HasOpenOverlay());
        Assert.False(phone.Shell.Stack.CanStartSwipeAt(10));

        Assert.True(phone.Shell.HandleBackRequest());
        Phone.Settle();
        Assert.False(phone.Shell.HasOpenOverlay());
        phone.Top<HostPage>();
    }

    [AvaloniaFact]
    public void Localization_search_empty_and_background_suppression_work()
    {
        // 1. Relative time formatting uses localized resources (not hardcoded Chinese).
        Assert.Equal(
            MobileLangResources.Get(MobileLangResourceKind.TimeRelativeJustNow),
            BotUiHelpers.FormatRelativeTime(DateTimeOffset.Now));

        // 2. ProjectHub change kind uses localized labels instead of raw enum names.
        var change = new RemoteChange("src/App.cs", "/repo/src/App.cs", RemoteChangeKind.Modified, IsStaged: false, IsDirectory: false);
        var row = new ProjectHubChangeRowViewModel(change, _ => { });
        Assert.Equal(MobileLangResources.Get(MobileLangResourceKind.ChangeKindModified), row.KindLabel);

        // 3. FilesViewModel distinguishes empty directory from search with no matches.
        using var phone = new Phone();
        var project = phone.Workspace.Hosts[0].Projects[0];
        phone.Shell.ShowFiles(project, project.Path);
        Phone.Settle();
        var files = (FilesViewModel)phone.Top<FilesPage>().DataContext!;
        Assert.True(Phone.Until(() => !files.IsLoading && files.HasEntries));
        files.SearchQuery = "__no_file_matches_this_query__";
        Assert.False(files.IsEmpty);
        Assert.True(files.IsSearchEmpty);

        // 4. MobileHost.SuppressBackgroundTransition prevents false backgrounding (e.g. Android QR scanner),
        // while force: true still allows real OS background transitions to propagate.
        var previousSuppress = MobileHost.SuppressBackgroundTransition;
        try
        {
            MobileHost.NotifyForegrounded();
            MobileHost.SuppressBackgroundTransition = static () => true;
            MobileHost.NotifyBackgrounded();
            Assert.False(MobileHost.IsBackgrounded);
            MobileHost.NotifyBackgrounded(force: true);
            Assert.True(MobileHost.IsBackgrounded);
        }
        finally
        {
            MobileHost.SuppressBackgroundTransition = previousSuppress;
            MobileHost.NotifyForegrounded();
        }
    }
}
