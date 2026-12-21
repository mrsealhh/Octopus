using AwA.Arc.QrCode;
using AwAUI;
using AwAUI.Headless;
using AwAUI.Platform;
using AwAUI.UI;
using Microsoft.Extensions.DependencyInjection;
using Octopus.App.Account;
using Octopus.App.Composition;
using Octopus.App.Dialogs;
using Octopus.App.Prompts;
using Octopus.App.Remote;
using Octopus.App.Updates;
using Octopus.App.Localization;
using Octopus.Platform;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// Verification suite for W25: Native OS folder picker in New Project dialog, Enter/Esc across all 5 core dialogs,
/// Account menu/sign-in/QR pairing parity (including live <see cref="AwDevicePairingBridge"/>), and Prompt/Update card polish.
/// </summary>
public sealed class DialogsAccountTests
{
    [Fact]
    public async Task NewProjectDialog_folder_picker_callback_populates_path_and_autofills_empty_name()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var firstDir = Path.Combine(session.Paths.Root, "alpha-workspace");
        var secondDir = Path.Combine(session.Paths.Root, "beta-workspace");
        Directory.CreateDirectory(firstDir);
        Directory.CreateDirectory(secondDir);

        var picks = new Queue<string>([firstDir, secondDir]);
        AwNewProjectDialogResult? submitted = null;

        var dialog = new AwNewProjectDialogView
        {
            OnPickFolder = _ => Task.FromResult<string?>(picks.Dequeue()),
            OnSubmit = r => submitted = r,
        };

        using var handle = session.MountNode(dialog, new Size(640, 520));
        Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-dialog-action", "browse-folder"));
        Assert.NotNull(FindByAttr(handle.Root.RootElement, "data-dialog-input", "project-path"));

        // First pick populates both path and empty name from Path.GetFileName(selectedPath).
        var picked1 = await dialog.BrowseFolderAsync(ct);
        session.PumpFrames(2);
        Assert.Equal(firstDir, picked1);
        Assert.Equal(firstDir, dialog.CurrentPath);
        Assert.Equal("alpha-workspace", dialog.CurrentName);
        Assert.Null(dialog.ValidationError);

        // User customizes name; a subsequent folder pick updates path without overwriting the custom name.
        dialog.SetName("Custom Project");
        var picked2 = await dialog.BrowseFolderAsync(ct);
        session.PumpFrames(2);
        Assert.Equal(secondDir, picked2);
        Assert.Equal(secondDir, dialog.CurrentPath);
        Assert.Equal("Custom Project", dialog.CurrentName);

        Assert.True(dialog.TrySubmit());
        Assert.NotNull(submitted);
        Assert.Equal(secondDir, submitted!.Path);
        Assert.Equal("Custom Project", submitted.Name);
    }

    [Fact]
    public async Task NewProjectDialog_falls_back_to_AwAppHost_platform_storage_picker_when_initialized()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        var pickedDir = Path.Combine(session.Paths.Root, "native-picked-repo");
        Directory.CreateDirectory(pickedDir);

        AwAppHost.Reset();
        AwAppHost.PlatformBackend = session.Platform;
        AwAppHost.ConfigureOverrides = services =>
        {
            services.AddSingleton<IAppPaths>(session.Paths);
            services.AddSingleton<ISettingsStore>(session.Settings);
        };

        try
        {
            _ = AwAppHost.Services;
            Assert.True(AwAppHost.IsInitialized);

            session.Platform.HeadlessStorageProvider.EnqueueOpenFolder(new HeadlessStorageFolder(pickedDir));

            var dialog = new AwNewProjectDialogView();
            using var handle = session.MountNode(dialog, new Size(640, 520));

            var selected = await dialog.BrowseFolderAsync(ct);
            session.PumpFrames(2);

            Assert.Equal(pickedDir, selected);
            Assert.Equal(pickedDir, dialog.CurrentPath);
            Assert.Equal("native-picked-repo", dialog.CurrentName);
        }
        finally
        {
            AwAppHost.Reset();
            AwAppHost.ConfigureOverrides = null;
            AwAppHost.PlatformBackend = null;
        }
    }

    [Fact]
    public void NewProjectDialog_validates_empty_and_missing_directories_with_localized_errors()
    {
        using var session = AwTestApp.Fresh();
        AwNewProjectDialogResult? submitted = null;

        var dialog = new AwNewProjectDialogView
        {
            OnSubmit = r => submitted = r,
        };

        using var handle = session.MountNode(dialog, new Size(640, 520));

        // Empty path fails with localized required-folder error.
        Assert.False(dialog.TrySubmit());
        session.PumpFrames(2);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.NewProjectFolderRequired), dialog.ValidationError);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "dialog-error"));
        Assert.Null(submitted);

        // Non-existent path fails with localized missing-folder error.
        var missingPath = Path.Combine(session.Paths.Root, "does-not-exist-" + Guid.NewGuid().ToString("N"));
        dialog.SetPath(missingPath);
        Assert.False(dialog.TrySubmit());
        session.PumpFrames(2);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.NewProjectFolderMissing), dialog.ValidationError);
        Assert.Null(submitted);

        // Existing path succeeds and infers name automatically.
        var validDir = Path.Combine(session.Paths.Root, "valid-repo");
        Directory.CreateDirectory(validDir);
        dialog.SetPath(validDir);
        Assert.True(dialog.TrySubmit());
        Assert.Null(dialog.ValidationError);
        Assert.NotNull(submitted);
        Assert.Equal(validDir, submitted!.Path);
        Assert.Equal("valid-repo", submitted.Name);
    }

    [Fact]
    public async Task All_five_core_dialogs_support_Enter_submit_and_Escape_cancel_consistently()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        // 1. AwModalDialogHost Escape cancels every dialog kind cleanly.
        var dialogs = new AwDialogCoordinator();
        var host = new AwModalDialogHost { Coordinator = dialogs };
        using var hostHandle = session.MountNode(host, new Size(800, 600));

        var confirmTask = dialogs.ConfirmAsync("Delete?", "Confirm deletion", "Delete", isDanger: true, ct);
        session.PumpFrames(2);
        SendKey(hostHandle, "modal-dialog-card", PhysicalKey.Escape);
        Assert.False(await confirmTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        var nameTask = dialogs.PromptNameAsync(new AwNameInputDialogRequest("Rename", "New name", "Initial"), ct);
        session.PumpFrames(2);
        SendKey(hostHandle, "modal-dialog-card", PhysicalKey.Escape);
        Assert.Null(await nameTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        var projectTask = dialogs.ShowNewProjectAsync(ct: ct);
        session.PumpFrames(2);
        SendKey(hostHandle, "modal-dialog-card", PhysicalKey.Escape);
        Assert.Null(await projectTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        var workspaceTask = dialogs.ShowCreateWorkspaceAsync("/repo", ["main"], ct);
        session.PumpFrames(2);
        SendKey(hostHandle, "modal-dialog-card", PhysicalKey.Escape);
        Assert.Null(await workspaceTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        var sshTask = dialogs.ShowSshHostFormAsync(ct: ct);
        session.PumpFrames(2);
        SendKey(hostHandle, "modal-dialog-card", PhysicalKey.Escape);
        Assert.Null(await sshTask.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // 2. Real HeadlessWindow keyboard dispatch (Enter submit & Escape cancel) on all 5 dialog views.
        var confirmed = false;
        var confirmCancelled = false;
        var confirmView = new AwConfirmDialogView
        {
            Request = new AwConfirmDialogRequest("Close", "Close tab?", "Close"),
            OnConfirm = () => confirmed = true,
            OnCancel = () => confirmCancelled = true,
        };
        using (var h = session.MountNode(confirmView, new Size(520, 320)))
        {
            Assert.NotNull(FindByAttr(h.Root.RootElement, "data-dialog-action", "close"));
            SendKey(h, "confirm-dialog-body", PhysicalKey.Enter);
            Assert.True(confirmed);
            SendKey(h, "confirm-dialog-body", PhysicalKey.Escape);
            Assert.True(confirmCancelled);
        }

        string? submittedName = null;
        var nameCancelled = false;
        var nameView = new AwNameInputDialogView
        {
            Request = new AwNameInputDialogRequest("Rename", "Name", "Alpha"),
            OnSubmit = v => submittedName = v,
            OnCancel = () => nameCancelled = true,
        };
        using (var h = session.MountNode(nameView, new Size(520, 320)))
        {
            nameView.SetValue("Beta");
            session.PumpFrames(2);
            SendKey(h, "name-input-dialog-body", PhysicalKey.Enter);
            Assert.Equal("Beta", submittedName);
            SendKey(h, "name-input-dialog-body", PhysicalKey.Escape);
            Assert.True(nameCancelled);
        }

        var existingDir = Path.Combine(session.Paths.Root, "enter-submit-proj");
        Directory.CreateDirectory(existingDir);
        AwNewProjectDialogResult? submittedProj = null;
        var projCancelled = false;
        var projView = new AwNewProjectDialogView
        {
            InitialPath = existingDir,
            OnSubmit = r => submittedProj = r,
            OnCancel = () => projCancelled = true,
        };
        using (var h = session.MountNode(projView, new Size(560, 460)))
        {
            SendKey(h, "new-project-dialog-body", PhysicalKey.Enter);
            Assert.NotNull(submittedProj);
            Assert.Equal("enter-submit-proj", submittedProj!.Name);
            SendKey(h, "new-project-dialog-body", PhysicalKey.Escape);
            Assert.True(projCancelled);
        }

        AwCreateWorkspaceDialogResult? submittedWs = null;
        var wsCancelled = false;
        var wsView = new AwCreateWorkspaceDialogView
        {
            ProjectRootPath = existingDir,
            BaseBranches = ["main", "develop"],
            OnSubmit = r => submittedWs = r,
            OnCancel = () => wsCancelled = true,
        };
        using (var h = session.MountNode(wsView, new Size(560, 480)))
        {
            wsView.SetBranchName("feat/dialogs");
            session.PumpFrames(2);
            SendKey(h, "create-workspace-dialog-body", PhysicalKey.Enter);
            Assert.NotNull(submittedWs);
            Assert.Equal("feat/dialogs", submittedWs!.BranchName);
            SendKey(h, "create-workspace-dialog-body", PhysicalKey.Escape);
            Assert.True(wsCancelled);
        }

        AwSshHostDialogResult? submittedSsh = null;
        var sshCancelled = false;
        var sshView = new AwSshHostFormDialogView
        {
            OnSubmit = r => submittedSsh = r,
            OnCancel = () => sshCancelled = true,
        };
        using (var h = session.MountNode(sshView, new Size(560, 540)))
        {
            sshView.SetFields("prod-box", "10.0.0.10", "ubuntu", "2222");
            session.PumpFrames(2);
            SendKey(h, "ssh-host-dialog-body", PhysicalKey.Enter);
            Assert.NotNull(submittedSsh);
            Assert.Equal("prod-box", submittedSsh!.Alias);
            Assert.Equal(2222, submittedSsh.Port);
            SendKey(h, "ssh-host-dialog-body", PhysicalKey.Escape);
            Assert.True(sshCancelled);
        }
    }

    [Fact]
    public void AccountMenuView_defaults_to_signed_out_without_fake_developer_credentials()
    {
        using var session = AwTestApp.Fresh();

        var defaultMenu = new AwAccountMenuView();
        Assert.False(defaultMenu.IsSignedIn);
        Assert.Equal("Octopus", defaultMenu.DisplayName);
        Assert.Equal(string.Empty, defaultMenu.Email);

        using (var signedOutHandle = session.MountNode(defaultMenu, new Size(340, 320)))
        {
            var root = signedOutHandle.Root.RootElement;
            var menuEl = FindBySlot(root, "account-menu-view");
            Assert.NotNull(menuEl);
            Assert.Equal("false", menuEl!.GetAttribute("data-signed-in"));
            Assert.NotNull(FindBySlot(root, "account-menu-signed-out"));
            Assert.Null(FindBySlot(root, "account-menu-actions"));

            var allText = CollectText(root);
            Assert.DoesNotContain("Octopus Developer", allText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dev@octoterm.si", allText, StringComparison.OrdinalIgnoreCase);
        }

        var signedInMenu = new AwAccountMenuView
        {
            IsSignedIn = true,
            DisplayName = "Ada Lovelace",
            Email = "ada@example.org",
        };
        using (var signedInHandle = session.MountNode(signedInMenu, new Size(340, 360)))
        {
            var root = signedInHandle.Root.RootElement;
            var menuEl = FindBySlot(root, "account-menu-view");
            Assert.NotNull(menuEl);
            Assert.Equal("true", menuEl!.GetAttribute("data-signed-in"));
            Assert.NotNull(FindBySlot(root, "account-menu-actions"));
            Assert.NotNull(FindBySlot(root, "account-menu-upload-avatar"));
            Assert.NotNull(FindBySlot(root, "account-menu-devices"));
            Assert.NotNull(FindBySlot(root, "account-menu-signout"));
            Assert.Contains("Ada Lovelace", CollectText(root), StringComparison.Ordinal);
            Assert.Contains("ada@example.org", CollectText(root), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AccountSignInOverlay_supports_browser_oauth_email_token_errors_and_escape_close()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        string? startedServer = null;
        AwAccountSignInResult? signedInResult = null;
        var closed = false;

        // 1. Browser OAuth flow + Escape close.
        var oauthOverlay = new AwAccountSignInOverlay
        {
            OnSignInStarted = url => startedServer = url,
            OnSignedIn = r => signedInResult = r,
            OnClose = () => closed = true,
        };

        using (var handle = session.MountNode(oauthOverlay, new Size(640, 560)))
        {
            Assert.NotNull(FindBySlot(handle.Root.RootElement, "account-signin-overlay"));
            Assert.NotNull(FindBySlot(handle.Root.RootElement, "signin-mode-bar"));

            await oauthOverlay.SubmitAsync(ct);
            session.PumpFrames(2);

            Assert.Equal("https://octoterm.si", startedServer);
            Assert.True(oauthOverlay.IsAwaitingBrowserConfirmation);
            Assert.Equal(9, oauthOverlay.CurrentDeviceCode.Length);
            Assert.NotNull(FindBySlot(handle.Root.RootElement, "account-device-code"));

            oauthOverlay.CompleteSignIn(new AwAccountSignInResult("Ada", "ada@example.org", "https://octoterm.si"));
            Assert.NotNull(signedInResult);
            Assert.Equal("Ada", signedInResult!.DisplayName);

            SendKey(handle, "account-signin-card", PhysicalKey.Escape);
            Assert.True(closed);
        }

        // 2. Email/Token mode: validation error, async failure, and async success.
        AwAccountSignInResult? tokenSignedIn = null;
        var shouldFail = true;
        var tokenOverlay = new AwAccountSignInOverlay
        {
            OnAuthenticateAsync = (req, _) =>
            {
                if (shouldFail)
                {
                    throw new UnauthorizedAccessException("Invalid token");
                }

                return Task.FromResult<AwAccountSignInResult?>(
                    new AwAccountSignInResult("Grace", req.Email ?? string.Empty, req.ServerUrl, req.AutoEnableRelay));
            },
            OnSignedIn = r => tokenSignedIn = r,
        };

        using (var handle = session.MountNode(tokenOverlay, new Size(640, 560)))
        {
            tokenOverlay.SelectMethod(AwAccountSignInMethod.EmailToken);
            session.PumpFrames(2);
            Assert.NotNull(FindBySlot(handle.Root.RootElement, "signin-email-token-form"));

            // Invalid empty credentials show error alert.
            Assert.Null(await tokenOverlay.SubmitAsync(ct));
            session.PumpFrames(2);
            Assert.False(string.IsNullOrWhiteSpace(tokenOverlay.CurrentError));
            Assert.NotNull(FindBySlot(handle.Root.RootElement, "signin-error-alert"));

            // Async failure surfaces localized error.
            tokenOverlay.SetEmailCredentials("grace@example.org", "bad-token");
            Assert.Null(await tokenOverlay.SubmitAsync(ct));
            session.PumpFrames(2);
            Assert.Contains("Invalid token", tokenOverlay.CurrentError, StringComparison.Ordinal);

            // Async success fires OnSignedIn and clears error.
            shouldFail = false;
            var res = await tokenOverlay.SubmitAsync(ct);
            session.PumpFrames(2);
            Assert.NotNull(res);
            Assert.NotNull(tokenSignedIn);
            Assert.Equal("Grace", tokenSignedIn!.DisplayName);
            Assert.Equal(string.Empty, tokenOverlay.CurrentError);
        }
    }

    [Fact]
    public async Task AccountQrPairingView_supports_countdown_copy_refresh_and_live_bridge()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        // 1. Standalone QR pairing view: countdown, copy link, and refresh.
        string? copiedLink = null;
        var standalone = new AwAccountQrPairingView
        {
            HostName = "Workstation-A",
            OnCopyLink = link => copiedLink = link,
        };
        using (var handle = session.MountNode(standalone, new Size(820, 640)))
        {
            Assert.NotNull(FindBySlot(handle.Root.RootElement, "pairing-qr-card"));
            Assert.NotNull(FindBySlot(handle.Root.RootElement, "pairing-countdown"));
            Assert.StartsWith("octopus://pair?", standalone.CurrentPairingPayload, StringComparison.Ordinal);
            Assert.Matches(@"^\d{2}:\d{2}$", standalone.RemainingCountdownText);

            standalone.CopyPairingLink();
            session.PumpFrames(2);
            Assert.True(standalone.IsLinkCopied);
            Assert.Equal(standalone.CurrentPairingPayload, copiedLink);

            var before = standalone.CurrentAccessPassword;
            standalone.RefreshPairingCode();
            session.PumpFrames(2);
            Assert.False(standalone.IsLinkCopied);
            Assert.Equal(9, standalone.CurrentAccessPassword.Length);
            Assert.NotEqual(before, standalone.CurrentAccessPassword);
        }

        // 2. Live AwDevicePairingBridge integration with real E2E PairingLink URI & token rotation.
        var remoteDir = Path.Combine(session.Paths.DataDirectory, "remote-qr-test");
        Directory.CreateDirectory(remoteDir);
        using var identity = DeviceIdentity.Create();
        var peers = new PairedPeerStore(Path.Combine(remoteDir, "peers.json"));
        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "2.0.0-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace],
        };
        var hostService = new RemoteHostService(
            identity,
            () => new DeviceDescription("Live-Bridge-Mac", DeviceKind.Desktop),
            peers,
            new StubHostWorkspace(),
            hello);

        using var hostBridge = new AwRemoteHostBridge(hostService, "Live-Bridge-Mac", dispatcher: session.PlatformServices.Dispatcher);
        using var pairingBridge = new AwDevicePairingBridge(hostBridge, session.PlatformServices.Dispatcher);

        await pairingBridge.OpenPairingSessionAsync(overrideAddresses: ["ws://127.0.0.1:49300"], cancellationToken: ct);
        var liveView = new AwAccountQrPairingView { Bridge = pairingBridge };

        using (var liveHandle = session.MountNode(liveView, new Size(820, 640)))
        {
            Assert.True(liveView.IsBridgeBound);
            Assert.Equal(pairingBridge.PairingUri, liveView.CurrentPairingPayload);
            Assert.Equal(pairingBridge.FormattedAccessPassword, liveView.CurrentAccessPassword);
            Assert.Equal(QrCodeStatus.Active, liveView.CurrentQrStatus);
            Assert.True(AwDevicePairingBridge.TryParsePairingUri(liveView.CurrentPairingPayload, out var parsed));
            Assert.NotNull(parsed);
            Assert.Equal(identity.Id, parsed!.DeviceId);

            var firstUri = liveView.CurrentPairingPayload;
            await liveView.RefreshFromBridgeAsync(ct);
            session.PumpFrames(2);
            Assert.NotEqual(firstUri, liveView.CurrentPairingPayload);
            Assert.Equal(pairingBridge.PairingUri, liveView.CurrentPairingPayload);
            Assert.NotNull(FindBySlot(liveHandle.Root.RootElement, "pairing-no-devices"));
        }
    }

    [Fact]
    public void Prompts_and_UpdateCards_render_and_handle_actions_and_dismissal_cleanly()
    {
        using var session = AwTestApp.Fresh();

        // 1. CoWork prompt
        var coworkLinked = false;
        var coworkDismissed = false;
        var cowork = new AwCoWorkPromptView
        {
            Settings = session.Settings,
            OnLinkNow = () => coworkLinked = true,
            OnDismissed = () => coworkDismissed = true,
        };
        using (var h = session.MountNode(cowork, new Size(520, 180)))
        {
            Assert.NotNull(FindBySlot(h.Root.RootElement, "cowork-prompt-pill"));
            cowork.TriggerLink();
            session.PumpFrames(2);
            Assert.True(coworkLinked);
            Assert.True(cowork.HasOpenedNotice);
            Assert.NotNull(FindBySlot(h.Root.RootElement, "cowork-prompt-opened-notice"));

            cowork.DismissForever();
            session.PumpFrames(2);
            Assert.True(coworkDismissed);
            Assert.False(cowork.IsVisible);
            Assert.True(session.Settings.Current.CoWorkPrompt.DismissedForever);
        }

        // 2. Star prompt
        var starred = false;
        var starDismissed = false;
        var star = new AwStarPromptView
        {
            Settings = session.Settings,
            OnStarred = () => starred = true,
            OnDismissed = () => starDismissed = true,
        };
        using (var h = session.MountNode(star, new Size(520, 180)))
        {
            Assert.NotNull(FindBySlot(h.Root.RootElement, "star-prompt-pill"));
            star.TriggerStar();
            session.PumpFrames(2);
            Assert.True(starred);
            Assert.True(star.HasShownThanks);
            Assert.True(session.Settings.Current.StarPrompt.Starred);
            Assert.NotNull(FindBySlot(h.Root.RootElement, "star-prompt-thanks-notice"));

            SendKey(h, "star-prompt-view", PhysicalKey.Escape);
            session.PumpFrames(2);
            Assert.True(starDismissed);
            Assert.False(star.IsVisible);
        }

        // 3. Update card across all 4 states
        var downloadStarted = false;
        var downloadCancelled = false;
        var updateCard = new AwUpdateCardView
        {
            Version = "2.2.0",
            InitialState = "available",
            OnDownloadRequested = () => downloadStarted = true,
            OnCancelDownload = () => downloadCancelled = true,
        };
        using (var h = session.MountNode(updateCard, new Size(440, 280)))
        {
            Assert.Equal("available", updateCard.CurrentState);

            updateCard.StartDownload();
            updateCard.SetDownloadProgress(75, "12.5 MB/s");
            session.PumpFrames(2);
            Assert.True(downloadStarted);
            Assert.Equal("downloading", updateCard.CurrentState);
            Assert.Equal(75, updateCard.CurrentProgressPercent);
            Assert.NotNull(FindBySlot(h.Root.RootElement, "update-download-progress"));

            updateCard.CancelDownload();
            session.PumpFrames(2);
            Assert.True(downloadCancelled);
            Assert.Equal("available", updateCard.CurrentState);

            updateCard.SetCardState("ready");
            session.PumpFrames(2);
            Assert.Equal("ready", FindBySlot(h.Root.RootElement, "update-card-view")?.GetAttribute("data-state"));

            updateCard.SetCardState("failed");
            session.PumpFrames(2);
            Assert.Equal("failed", FindBySlot(h.Root.RootElement, "update-card-view")?.GetAttribute("data-state"));
        }

        // 4. Update notes dialog + Escape close
        var notesClosed = false;
        var notesDialog = new AwUpdateNotesDialogView
        {
            Version = "2.2.0",
            NotesMarkdown = "## Release 2.2.0\n- Native OS folder picker.\n- Live QR pairing.",
            OnClose = () => notesClosed = true,
        };
        using (var h = session.MountNode(notesDialog, new Size(640, 520)))
        {
            Assert.NotNull(FindBySlot(h.Root.RootElement, "update-notes-dialog"));
            Assert.NotNull(FindBySlot(h.Root.RootElement, "update-notes-body"));
            SendKey(h, "update-notes-dialog", PhysicalKey.Escape);
            Assert.True(notesClosed);
        }
    }

    [Fact]
    public void FanOutDispatchDialog_renders_validates_and_emits_selected_agents_and_worktree_toggle()
    {
        using var session = AwTestApp.Fresh();
        AwFanOutDispatchResult? submitted = null;
        var cancelled = false;

        var dialog = new AwFanOutDispatchDialogView
        {
            Request = new AwFanOutDispatchRequest(
                Agents:
                [
                    new AwFanOutAgentOption("claude", "Claude Code", "sonnet-4", "fanout/claude", Preselected: true),
                    new AwFanOutAgentOption("codex", "Codex CLI", "o3", "fanout/codex", Preselected: false),
                    new AwFanOutAgentOption("gemini", "Gemini CLI", "2.5-pro", "fanout/gemini", Preselected: false),
                ],
                DefaultCreateWorktrees: true,
                ProjectName: "Octopus"),
            OnSubmit = r => submitted = r,
            OnCancel = () => cancelled = true,
        };

        using var h = session.MountNode(dialog, new Size(580, 620));
        var root = h.Root.RootElement;
        Assert.NotNull(FindBySlot(root, "fanout-dispatch-dialog-body"));
        Assert.NotNull(FindByAttr(root, "data-dialog-input", "fanout-prompt"));
        Assert.NotNull(FindByAttr(root, "data-dialog-agent", "claude"));
        Assert.NotNull(FindByAttr(root, "data-dialog-agent", "codex"));
        Assert.NotNull(FindByAttr(root, "data-dialog-toggle", "create-worktrees"));
        Assert.Contains("Claude Code", CollectText(root), StringComparison.Ordinal);

        // Empty prompt fails validation.
        Assert.False(dialog.TrySubmit());
        session.PumpFrames(2);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.CollabFanOutNeedPrompt), dialog.ValidationError);
        Assert.NotNull(FindBySlot(h.Root.RootElement, "dialog-error"));
        Assert.Null(submitted);

        // Prompt present but zero selected agents fails validation.
        dialog.SetPrompt("Refactor dialog tests");
        dialog.SetAgentSelected("claude", false);
        Assert.False(dialog.TrySubmit());
        session.PumpFrames(2);
        Assert.False(string.IsNullOrWhiteSpace(dialog.ValidationError));
        Assert.Null(submitted);

        // Select two agents, toggle worktree isolation off, and submit.
        dialog.ToggleAgent("claude");
        dialog.ToggleAgent("gemini");
        dialog.SetCreateWorktrees(false);
        session.PumpFrames(2);

        Assert.True(dialog.TrySubmit());
        Assert.NotNull(submitted);
        Assert.Equal("Refactor dialog tests", submitted!.Prompt);
        Assert.Equal<string>(["claude", "gemini"], submitted.AgentIds);
        Assert.False(submitted.CreateWorktrees);

        SendKey(h, "fanout-dispatch-dialog-body", PhysicalKey.Escape);
        Assert.True(cancelled);
    }

    [Fact]
    public void WorktreeConvergenceDialog_renders_badges_validates_and_emits_convergence_result()
    {
        using var session = AwTestApp.Fresh();
        AwWorktreeConvergenceResult? submitted = null;
        var cancelled = false;

        var dialog = new AwWorktreeConvergenceDialogView
        {
            Request = new AwWorktreeConvergenceRequest(
                Worktrees:
                [
                    new AwWorktreeBranchItem("ws-1", "feat/fanout-claude", AheadCount: 3, BehindCount: 1, DirtyFileCount: 2, AgentName: "Claude"),
                    new AwWorktreeBranchItem("ws-2", "feat/fanout-codex", AheadCount: 4, BehindCount: 0, DirtyFileCount: 0, AgentName: "Codex"),
                ],
                TargetBranches: ["main", "develop"],
                DefaultTargetBranch: "main",
                DefaultStrategy: "Merge",
                DefaultDeleteAfterMerge: true,
                ProjectName: "Octopus"),
            OnSubmit = r => submitted = r,
            OnCancel = () => cancelled = true,
        };

        using var h = session.MountNode(dialog, new Size(600, 620));
        var root = h.Root.RootElement;
        Assert.NotNull(FindBySlot(root, "worktree-convergence-dialog-body"));
        Assert.NotNull(FindByAttr(root, "data-dialog-worktree", "ws-1"));
        Assert.NotNull(FindByAttr(root, "data-dialog-worktree", "ws-2"));
        Assert.NotNull(FindByAttr(root, "data-dialog-strategy", "Merge"));
        Assert.NotNull(FindByAttr(root, "data-dialog-strategy", "Squash"));
        Assert.NotNull(FindByAttr(root, "data-dialog-strategy", "Rebase"));
        var text = CollectText(root);
        Assert.Contains("+3 ahead", text, StringComparison.Ordinal);
        Assert.Contains("-1 behind", text, StringComparison.Ordinal);

        // Blank target branch fails validation.
        dialog.SetTargetBranch("   ");
        Assert.False(dialog.TrySubmit());
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(h.Root.RootElement, "dialog-error"));
        Assert.Null(submitted);

        // Select second worktree, target develop, Squash strategy, keep branch after merge.
        dialog.SelectWorkspace("ws-2");
        dialog.SetTargetBranch("develop");
        dialog.SetStrategy("Squash");
        dialog.SetDeleteAfterMerge(false);
        session.PumpFrames(2);

        SendKey(h, "worktree-convergence-dialog-body", PhysicalKey.Enter);
        Assert.NotNull(submitted);
        Assert.Equal("ws-2", submitted!.WorkspaceId);
        Assert.Equal("develop", submitted.TargetBranch);
        Assert.Equal("Squash", submitted.Strategy);
        Assert.False(submitted.DeleteAfterMerge);

        SendKey(h, "worktree-convergence-dialog-body", PhysicalKey.Escape);
        Assert.True(cancelled);
    }

    [Fact]
    public async Task CreatePullRequestDialog_validates_supports_draft_and_submitting_state()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();
        AwCreatePullRequestResult? submitted = null;
        var cancelled = false;
        var gate = new TaskCompletionSource();

        var dialog = new AwCreatePullRequestDialogView
        {
            Request = new AwCreatePullRequestRequest(
                HeadBranch: "feat/workflow-dialogs",
                BaseBranch: "main",
                BaseBranches: ["main", "release/2.0"],
                InitialTitle: "",
                InitialBody: "## Summary\n- Port 7 workflow dialogs"),
            OnSubmitAsync = async (_, token) => await gate.Task.WaitAsync(token),
            OnSubmit = r => submitted = r,
            OnCancel = () => cancelled = true,
        };

        using var h = session.MountNode(dialog, new Size(580, 620));
        var root = h.Root.RootElement;
        Assert.NotNull(FindBySlot(root, "create-pr-dialog-body"));
        Assert.NotNull(FindByAttr(root, "data-dialog-input", "pr-title"));
        Assert.NotNull(FindByAttr(root, "data-dialog-input", "pr-head-branch"));
        Assert.NotNull(FindByAttr(root, "data-dialog-input", "pr-base-branch"));
        Assert.NotNull(FindByAttr(root, "data-dialog-input", "pr-body"));
        Assert.NotNull(FindByAttr(root, "data-dialog-toggle", "pr-draft"));

        // Empty title fails validation.
        Assert.False(await dialog.TrySubmitAsync(ct));
        session.PumpFrames(2);
        Assert.NotNull(FindBySlot(h.Root.RootElement, "dialog-error"));

        // Identical head and base branches fail validation.
        dialog.SetTitle("feat(dialogs): add workflow dialogs");
        dialog.SetBaseBranch("feat/workflow-dialogs");
        Assert.False(await dialog.TrySubmitAsync(ct));
        session.PumpFrames(2);
        Assert.False(string.IsNullOrWhiteSpace(dialog.ValidationError));

        // Valid async submit enters submitting state and blocks concurrent submits until complete.
        dialog.SetBaseBranch("main");
        dialog.SetDraft(true);
        var submitTask = dialog.TrySubmitAsync(ct);
        session.PumpFrames(2);
        Assert.True(dialog.IsBusy);
        Assert.Equal("true", FindBySlot(h.Root.RootElement, "create-pr-dialog-body")?.GetAttribute("data-submitting"));
        Assert.False(dialog.TrySubmit());

        gate.SetResult();
        Assert.True(await submitTask);
        session.PumpFrames(2);
        Assert.False(dialog.IsBusy);
        Assert.NotNull(submitted);
        Assert.Equal("feat(dialogs): add workflow dialogs", submitted!.Title);
        Assert.Equal("## Summary\n- Port 7 workflow dialogs", submitted.Body);
        Assert.Equal("main", submitted.BaseBranch);
        Assert.Equal("feat/workflow-dialogs", submitted.HeadBranch);
        Assert.True(submitted.IsDraft);

        SendKey(h, "create-pr-dialog-body", PhysicalKey.Escape);
        Assert.True(cancelled);
    }

    [Fact]
    public async Task RelocateProjectDialog_validates_live_paths_and_supports_browse_callback()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var currentDir = Path.Combine(session.Paths.Root, "old-repo");
        var duplicateDir = Path.Combine(session.Paths.Root, "existing-other-repo");
        var targetDir = Path.Combine(session.Paths.Root, "relocated-repo");
        var dummyFile = Path.Combine(session.Paths.Root, "not-a-folder.txt");
        Directory.CreateDirectory(currentDir);
        Directory.CreateDirectory(duplicateDir);
        Directory.CreateDirectory(targetDir);
        File.WriteAllText(dummyFile, "hello");

        AwRelocateProjectResult? submitted = null;
        var cancelled = false;

        var dialog = new AwRelocateProjectDialogView
        {
            Request = new AwRelocateProjectRequest(
                ProjectId: "proj-42",
                ProjectName: "Octopus",
                CurrentFolderPath: currentDir,
                ExistingProjectFolders: new Dictionary<string, string>
                {
                    [duplicateDir] = "OtherApp",
                }),
            OnBrowseFolder = () => Task.FromResult<string?>(targetDir),
            OnSubmit = r => submitted = r,
            OnCancel = () => cancelled = true,
        };

        using var h = session.MountNode(dialog, new Size(560, 440));
        var root = h.Root.RootElement;
        Assert.NotNull(FindBySlot(root, "relocate-project-dialog-body"));
        Assert.NotNull(FindBySlot(root, "relocate-current-folder"));
        Assert.NotNull(FindByAttr(root, "data-dialog-input", "relocate-new-folder"));
        Assert.NotNull(FindByAttr(root, "data-dialog-action", "browse-folder"));
        Assert.Contains(currentDir, CollectText(root), StringComparison.Ordinal);

        // Relative path fails live validation.
        dialog.SetNewFolderPath("relative/path");
        session.PumpFrames(2);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorInvalidPath), dialog.ValidationError);
        Assert.False(dialog.TrySubmit());

        // Existing file path fails live validation.
        dialog.SetNewFolderPath(dummyFile);
        session.PumpFrames(2);
        Assert.Equal(AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorNotDirectory), dialog.ValidationError);
        Assert.False(dialog.TrySubmit());

        // Duplicate project folder fails live validation.
        dialog.SetNewFolderPath(duplicateDir);
        session.PumpFrames(2);
        Assert.Equal(
            AppLangResources.Format(AppLangResourceKind.RelocateProjectErrorDuplicate, (object)"OtherApp"),
            dialog.ValidationError);
        Assert.False(dialog.TrySubmit());

        // Native browse callback populates valid folder and clears error.
        var picked = await dialog.BrowseFolderAsync(ct);
        session.PumpFrames(2);
        Assert.Equal(targetDir, picked);
        Assert.Null(dialog.ValidationError);

        SendKey(h, "relocate-project-dialog-body", PhysicalKey.Enter);
        Assert.NotNull(submitted);
        Assert.Equal("proj-42", submitted!.ProjectId);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir)), submitted.NewFolderPath);

        SendKey(h, "relocate-project-dialog-body", PhysicalKey.Escape);
        Assert.True(cancelled);
    }

    [Fact]
    public void ProjectSandboxDialog_toggles_and_emits_sandbox_configuration()
    {
        using var session = AwTestApp.Fresh();
        AwProjectSandboxResult? submitted = null;
        var cancelled = false;

        var dialog = new AwProjectSandboxDialogView
        {
            Request = new AwProjectSandboxRequest(
                ProjectId: "proj-sb",
                ProjectName: "OpenSandbox",
                Enabled: false,
                Backend: "Docker",
                Image: "",
                NetworkPolicy: "Allow",
                ReadOnlyMount: false),
            OnSubmit = r => submitted = r,
            OnCancel = () => cancelled = true,
        };

        using var h = session.MountNode(dialog, new Size(560, 520));
        Assert.Equal("false", FindBySlot(h.Root.RootElement, "project-sandbox-dialog-body")?.GetAttribute("data-sandbox-enabled"));
        Assert.NotNull(FindByAttr(h.Root.RootElement, "data-dialog-toggle", "sandbox-enabled"));

        dialog.SetEnabled(true);
        dialog.SetBackend("OpenSandbox");
        dialog.SetImage("dotnet-11-sdk");
        dialog.SetNetworkPolicy("Internal");
        dialog.SetReadOnlyMount(true);
        session.PumpFrames(2);

        var root = h.Root.RootElement;
        Assert.Equal("true", FindBySlot(root, "project-sandbox-dialog-body")?.GetAttribute("data-sandbox-enabled"));
        Assert.Equal("true", FindByAttr(root, "data-dialog-backend", "OpenSandbox")?.GetAttribute("data-selected"));
        Assert.Equal("true", FindByAttr(root, "data-dialog-network", "Internal")?.GetAttribute("data-selected"));
        Assert.NotNull(FindByAttr(root, "data-dialog-input", "sandbox-image"));
        Assert.NotNull(FindByAttr(root, "data-dialog-toggle", "sandbox-readonly"));

        SendKey(h, "project-sandbox-dialog-body", PhysicalKey.Enter);
        Assert.NotNull(submitted);
        Assert.Equal("proj-sb", submitted!.ProjectId);
        Assert.True(submitted.Enabled);
        Assert.Equal("OpenSandbox", submitted.Backend);
        Assert.Equal("dotnet-11-sdk", submitted.Image);
        Assert.Equal("Internal", submitted.NetworkPolicy);
        Assert.True(submitted.ReadOnlyMount);

        SendKey(h, "project-sandbox-dialog-body", PhysicalKey.Escape);
        Assert.True(cancelled);
    }

    [Fact]
    public void TunnelFormDialog_validates_ports_and_supports_new_and_edit_modes()
    {
        using var session = AwTestApp.Fresh();
        AwTunnelFormResult? submitted = null;
        var cancelled = false;

        // 1. New tunnel mode with port & host validation.
        var newDialog = new AwTunnelFormDialogView
        {
            Request = new AwTunnelFormRequest(IsEdit: false, HostAlias: "prod-web"),
            OnSubmit = r => submitted = r,
            OnCancel = () => cancelled = true,
        };

        using (var h = session.MountNode(newDialog, new Size(520, 540)))
        {
            var root = h.Root.RootElement;
            Assert.Equal("new", FindBySlot(root, "tunnel-form-dialog-body")?.GetAttribute("data-mode"));
            Assert.Equal("127.0.0.1", newDialog.CurrentRemoteHost);

            // Out-of-range local port fails validation.
            newDialog.SetFields("Dev Server", "70000", "127.0.0.1", "5173", autoStart: true);
            Assert.False(newDialog.TrySubmit());
            session.PumpFrames(2);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsSshProblemPort), newDialog.ValidationError);
            Assert.NotNull(FindBySlot(h.Root.RootElement, "dialog-error"));

            // Invalid host with spaces fails validation.
            newDialog.SetFields("Dev Server", "5173", "bad host", "5173", autoStart: true);
            Assert.False(newDialog.TrySubmit());
            session.PumpFrames(2);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.TunnelProblemAddress), newDialog.ValidationError);

            // Zero remote port fails validation.
            newDialog.SetFields("Dev Server", "5173", "127.0.0.1", "0", autoStart: true);
            Assert.False(newDialog.TrySubmit());
            session.PumpFrames(2);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsSshProblemPort), newDialog.ValidationError);

            // Valid fields emit AwTunnelFormResult.
            newDialog.SetFields("Dev Server", "8080", "127.0.0.1", "5173", autoStart: true);
            session.PumpFrames(2);
            SendKey(h, "tunnel-form-dialog-body", PhysicalKey.Enter);
            Assert.NotNull(submitted);
            Assert.Equal("Dev Server", submitted!.Name);
            Assert.Equal(8080, submitted.LocalPort);
            Assert.Equal("127.0.0.1", submitted.RemoteHost);
            Assert.Equal(5173, submitted.RemotePort);
            Assert.True(submitted.AutoStart);

            SendKey(h, "tunnel-form-dialog-body", PhysicalKey.Escape);
            Assert.True(cancelled);
        }

        // 2. Edit tunnel mode prefills fields and renders edit title.
        AwTunnelFormResult? edited = null;
        var editDialog = new AwTunnelFormDialogView
        {
            Request = new AwTunnelFormRequest(
                IsEdit: true,
                HostAlias: "prod-web",
                InitialName: "Postgres",
                InitialLocalPort: 15432,
                InitialRemoteHost: "localhost",
                InitialRemotePort: 5432,
                InitialAutoStart: false),
            OnSubmit = r => edited = r,
        };

        using (var h = session.MountNode(editDialog, new Size(520, 540)))
        {
            var root = h.Root.RootElement;
            Assert.Equal("edit", FindBySlot(root, "tunnel-form-dialog-body")?.GetAttribute("data-mode"));
            Assert.Contains(AppLangResources.Get(AppLangResourceKind.TunnelFormTitleEdit), CollectText(root), StringComparison.Ordinal);
            Assert.True(editDialog.TrySubmit());
            Assert.NotNull(edited);
            Assert.Equal("Postgres", edited!.Name);
            Assert.Equal(15432, edited.LocalPort);
            Assert.Equal("localhost", edited.RemoteHost);
            Assert.Equal(5432, edited.RemotePort);
            Assert.False(edited.AutoStart);
        }
    }

    [Fact]
    public async Task InspectWorkspacesDialog_lists_filters_refreshes_and_invokes_row_actions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = AwTestApp.Fresh();

        var initialItems = new List<AwInspectWorkspaceItem>
        {
            new("ws-clean", "Octopus", "feat/clean", "/repo/.worktrees/clean", AwWorkspaceInspectStatus.Clean, "42 MB", "2h ago"),
            new("ws-dirty", "Octopus", "feat/dirty", "/repo/.worktrees/dirty", AwWorkspaceInspectStatus.Dirty, "68 MB", "1d ago", IsPinned: true),
            new("ws-orphan", "Server", "exp/old", "/repo/.worktrees/orphan", AwWorkspaceInspectStatus.Orphaned, "12 MB", "9d ago"),
            new("ws-missing", "Server", "exp/gone", "/repo/.worktrees/gone", AwWorkspaceInspectStatus.Missing, null, "14d ago"),
        };

        AwInspectWorkspaceItem? opened = null;
        AwInspectWorkspaceItem? removed = null;
        var closed = false;

        var dialog = new AwInspectWorkspacesDialogView
        {
            Request = new AwInspectWorkspacesRequest(initialItems),
            OnOpenFolder = item => opened = item,
            OnRemoveWorkspace = item => removed = item,
            OnRefreshAsync = _ => Task.FromResult<IReadOnlyList<AwInspectWorkspaceItem>>([initialItems[0]]),
            OnClose = () => closed = true,
        };

        using var h = session.MountNode(dialog, new Size(640, 580));
        var root = h.Root.RootElement;
        Assert.NotNull(FindBySlot(root, "inspect-workspaces-dialog-body"));
        Assert.NotNull(FindBySlot(root, "inspect-workspaces-list"));
        Assert.NotNull(FindByAttr(root, "data-dialog-workspace", "ws-clean"));
        Assert.NotNull(FindByAttr(root, "data-dialog-workspace", "ws-dirty"));
        Assert.NotNull(FindByAttr(root, "data-dialog-workspace", "ws-orphan"));
        Assert.NotNull(FindByAttr(root, "data-dialog-workspace", "ws-missing"));

        // Filter to dirty only.
        dialog.SetFilter("dirty");
        session.PumpFrames(2);
        Assert.Null(FindByAttr(h.Root.RootElement, "data-dialog-workspace", "ws-clean"));
        Assert.NotNull(FindByAttr(h.Root.RootElement, "data-dialog-workspace", "ws-dirty"));

        // Open folder works for existing worktree, blocked for Missing worktree.
        Assert.True(dialog.OpenFolder("ws-clean"));
        Assert.Equal("ws-clean", opened?.WorkspaceId);
        Assert.False(dialog.OpenFolder("ws-missing"));

        // Remove action invokes callback.
        Assert.True(dialog.RemoveWorkspace("ws-orphan"));
        Assert.Equal("ws-orphan", removed?.WorkspaceId);

        // Refresh replaces workspace list.
        dialog.SetFilter("all");
        await dialog.RefreshAsync(ct);
        session.PumpFrames(2);
        var only = Assert.Single(dialog.CurrentWorkspaces);
        Assert.Equal("ws-clean", only.WorkspaceId);

        // Escape closes dialog.
        SendKey(h, "inspect-workspaces-dialog-body", PhysicalKey.Escape);
        Assert.True(closed);
    }

    [Fact]
    public async Task DialogCoordinator_enqueues_and_completes_all_seven_workflow_dialog_kinds()
    {
        var ct = TestContext.Current.CancellationToken;
        var coordinator = new AwDialogCoordinator();

        var fanOutTask = coordinator.ShowFanOutDispatchAsync(new AwFanOutDispatchRequest([]), ct);
        Assert.Equal(AwDialogKind.FanOutDispatch, coordinator.ActiveKind);
        var fanOutExpected = new AwFanOutDispatchResult("hello", ["claude"], true);
        coordinator.Complete(fanOutExpected);
        Assert.Equal(fanOutExpected, await fanOutTask);

        var convTask = coordinator.ShowWorktreeConvergenceAsync(new AwWorktreeConvergenceRequest([]), ct);
        Assert.Equal(AwDialogKind.WorktreeConvergence, coordinator.ActiveKind);
        coordinator.Cancel();
        Assert.Null(await convTask);

        var prTask = coordinator.ShowCreatePullRequestAsync(new AwCreatePullRequestRequest("feat/x"), ct);
        Assert.Equal(AwDialogKind.CreatePullRequest, coordinator.ActiveKind);
        var prExpected = new AwCreatePullRequestResult("Title", "Body", "main", "feat/x", false);
        coordinator.Complete(prExpected);
        Assert.Equal(prExpected, await prTask);

        var relocateTask = coordinator.ShowRelocateProjectAsync(new AwRelocateProjectRequest("p1", "App", "/a"), ct);
        Assert.Equal(AwDialogKind.RelocateProject, coordinator.ActiveKind);
        var relocateExpected = new AwRelocateProjectResult("p1", "/b");
        coordinator.Complete(relocateExpected);
        Assert.Equal(relocateExpected, await relocateTask);

        var sandboxTask = coordinator.ShowProjectSandboxAsync(new AwProjectSandboxRequest("p1", "App"), ct);
        Assert.Equal(AwDialogKind.ProjectSandbox, coordinator.ActiveKind);
        var sandboxExpected = new AwProjectSandboxResult("p1", true, "Docker", "node:22", "Deny", true);
        coordinator.Complete(sandboxExpected);
        Assert.Equal(sandboxExpected, await sandboxTask);

        var tunnelTask = coordinator.ShowTunnelFormAsync(new AwTunnelFormRequest(), ct);
        Assert.Equal(AwDialogKind.TunnelForm, coordinator.ActiveKind);
        var tunnelExpected = new AwTunnelFormResult("web", 5173, "127.0.0.1", 5173, true);
        coordinator.Complete(tunnelExpected);
        Assert.Equal(tunnelExpected, await tunnelTask);

        var inspectTask = coordinator.ShowInspectWorkspacesAsync(new AwInspectWorkspacesRequest([]), ct);
        Assert.Equal(AwDialogKind.InspectWorkspaces, coordinator.ActiveKind);
        coordinator.Complete(true);
        await inspectTask;
        Assert.False(coordinator.IsOpen);
    }

    private static void SendKey(AwMountedNodeHandle handle, string slot, PhysicalKey key)
    {
        var target = FindBySlot(handle.Root.RootElement, slot);
        Assert.NotNull(target);
        Assert.True(target!.Focus());
        handle.Window.TypeKey(key, KeyModifiers.None);
        handle.Session.PumpFrames(2);
    }

    private static Element? FindBySlot(Element root, string slot) =>
        FindByAttr(root, "data-slot", slot);

    private static Element? FindByAttr(Element root, string attr, string value)
    {
        if (string.Equals(root.GetAttribute(attr), value, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindByAttr(child, attr, value) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new System.Text.StringBuilder();
        AppendText(root, sb);
        return sb.ToString();
    }

    private static void AppendText(Element element, System.Text.StringBuilder sb)
    {
        if (!string.IsNullOrEmpty(element.TextContent))
        {
            sb.AppendLine(element.TextContent);
        }

        foreach (var child in element.Children)
        {
            AppendText(child, sb);
        }
    }

    private sealed class StubHostWorkspace : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new()
        {
            Name = "Live-Bridge-Mac",
            Os = "macos",
            AppVersion = "2.0.0-test",
            Home = "/tmp/live-bridge",
        };

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public event Action<ItemMessage>? ItemChanged
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(string itemId, int columns, int rows, bool nativeSnapshot, bool claimSize, ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => Task.FromResult((Array.Empty<byte>(), 0L));
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new NoopDisposable());
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/tmp/live-bridge");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
