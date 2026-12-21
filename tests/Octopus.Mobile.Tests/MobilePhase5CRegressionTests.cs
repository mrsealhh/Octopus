using Octopus.Mobile.Bots;
using Octopus.Mobile.Conversations;
using Octopus.Mobile.Demo;
using Octopus.Mobile.Files;
using Octopus.Mobile.Hosts;
using Octopus.Mobile.Remote;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

public sealed class MobilePhase5CRegressionTests
{
    [Fact]
    public void MobileUiPages_HaveZeroGetAwaiterGetResultCalls()
    {
        var mobileSrcDir = LocateMobileSourceDirectory();
        Assert.True(Directory.Exists(mobileSrcDir), $"Could not locate src/Octopus.Mobile at '{mobileSrcDir}'.");

        var offending = new List<string>();
        foreach (var file in Directory.EnumerateFiles(mobileSrcDir, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(mobileSrcDir, file).Replace('\\', '/');
            if (relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                || relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                || string.Equals(relative, "Remote/MobileRemoteClientBridge.cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var content = File.ReadAllText(file);
            if (content.Contains(".GetAwaiter().GetResult()", StringComparison.Ordinal))
            {
                offending.Add(relative);
            }
        }

        Assert.Empty(offending);
    }

    [Fact]
    public void TerminalPage_StickyCtrlAndAlt_TranslateControlCharactersAndClearState()
    {
        Assert.True(TerminalPage.TryTranslateStickyChar('a', ctrl: true, alt: false, out var ctrlA));
        Assert.Equal("\x01", ctrlA);

        Assert.True(TerminalPage.TryTranslateStickyChar('c', ctrl: true, alt: false, out var ctrlC));
        Assert.Equal("\x03", ctrlC);

        Assert.True(TerminalPage.TryTranslateStickyChar('Z', ctrl: true, alt: false, out var ctrlZ));
        Assert.Equal("\x1A", ctrlZ);

        Assert.True(TerminalPage.TryTranslateStickyChar('[', ctrl: true, alt: false, out var ctrlEsc));
        Assert.Equal("\x1B", ctrlEsc);

        Assert.True(TerminalPage.TryTranslateStickyChar('f', ctrl: false, alt: true, out var altF));
        Assert.Equal("\u001Bf", altF);

        Assert.True(TerminalPage.TryTranslateStickyChar('c', ctrl: true, alt: true, out var ctrlAltC));
        Assert.Equal("\x1B\x03", ctrlAltC);

        Assert.False(TerminalPage.TryTranslateStickyChar('x', ctrl: false, alt: false, out var plain));
        Assert.Equal("x", plain);

        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        var termSession = session.Workspace.Hosts[0].Projects[0].Sessions
            .First(static s => s.Kind == SessionKind.Terminal);
        phone.Shell.ShowTerminal(termSession);
        session.PumpFrames(3);
        phone.Host.RunFrame();

        var page = Assert.IsType<TerminalPage>(phone.Shell.TopPage);
        page.SendShortcut("CTRL");
        Assert.True(page.IsCtrlSticky);

        page.SendCharacterInput("c");
        Assert.False(page.IsCtrlSticky);

        page.SendShortcut("ALT");
        Assert.True(page.IsAltSticky);
        page.SendCharacterInput("b");
        Assert.False(page.IsAltSticky);

        var initialFont = page.FontSize;
        page.SendShortcut("FONT+");
        Assert.True(page.FontSize > initialFont);
        page.SendShortcut("FONT-");
        Assert.Equal(initialFont, page.FontSize);
    }

    [Fact]
    public void PairingPage_UpdatesLiveSasCode_NavigatesOnSuccess_ShowsErrorOnFailure_AndCancelsOnBack()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();
        var host = session.Workspace.Hosts[0];

        // 1. Live SAS code arrival + successful completion navigates to HostPage.
        var codeTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var doneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = new PairingAttempt(
            host.Name,
            "------",
            $"octopus://pair?host={host.Id}",
            doneTcs.Task,
            HostId: host.Id,
            CodeTask: codeTcs.Task);

        phone.Shell.ShowPairing(host.Name, attempt);
        session.PumpFrames(2);
        phone.Host.RunFrame();

        var page = Assert.IsType<PairingPage>(phone.Shell.TopPage);
        Assert.Equal("------", page.DisplayedCode);

        codeTcs.SetResult("739204");
        Assert.True(session.PumpUntil(() => string.Equals(page.DisplayedCode, "739204", StringComparison.Ordinal), host: phone.Host));

        doneTcs.SetResult(true);
        Assert.True(session.PumpUntil(() => phone.Shell.TopPage is HostPage, host: phone.Host));

        // 2. Failed completion shows error message on PairingPage.
        var failTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failAttempt = new PairingAttempt(
            host.Name,
            "111222",
            "octopus://pair?addr=10.0.0.2:7420",
            failTcs.Task,
            ErrorProvider: static () => "Host rejected pairing");

        phone.Shell.ShowPairing(host.Name, failAttempt);
        session.PumpFrames(2);
        phone.Host.RunFrame();

        var failPage = Assert.IsType<PairingPage>(phone.Shell.TopPage);
        failTcs.SetResult(false);
        Assert.True(session.PumpUntil(() => string.Equals(failPage.ErrorMessage, "Host rejected pairing", StringComparison.Ordinal), host: phone.Host));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "pairing-error-text"));

        // 3. Navigating back before completion cancels the in-flight PairingAttempt.
        var cancelCalled = false;
        var cancelTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelAttempt = new PairingAttempt(
            host.Name,
            "333444",
            "octopus://pair?addr=10.0.0.3:7420",
            cancelTcs.Task,
            CancelAction: () => cancelCalled = true);

        phone.Shell.ShowPairing(host.Name, cancelAttempt);
        session.PumpFrames(2);
        Assert.True(phone.Shell.Back());
        session.PumpFrames(2);
        Assert.True(cancelCalled);
    }

    [Fact]
    public async Task CustomServerPage_RoutesAccessKeyToSignInWithKeyAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        using var session = MobileAwTestApp.Fresh(signedIn: false, localOnly: false);

        var pageWithKey = new CustomServerPage
        {
            Account = session.Account,
            ServerUrl = "https://relay.custom.test",
            AccessKey = "octo_key_12345",
        };
        using (session.MountNode(pageWithKey))
        {
            await pageWithKey.SubmitAsync(ct);
            Assert.True(session.Account.IsSignedIn);
            Assert.Equal("https://relay.custom.test", session.Account.Server);
            Assert.Equal("octo_key_12345", session.Account.LastAccessKey);
        }

        var browserAccount = new DemoAccount(signedIn: false, localOnly: false);
        var pageWithoutKey = new CustomServerPage
        {
            Account = browserAccount,
            ServerUrl = "https://relay.browser.test",
            AccessKey = string.Empty,
        };
        using (session.MountNode(pageWithoutKey))
        {
            await pageWithoutKey.SubmitAsync(ct);
            Assert.True(browserAccount.IsSignedIn);
            Assert.Equal("https://relay.browser.test", browserAccount.Server);
            Assert.Null(browserAccount.LastAccessKey);
        }
    }

    [Fact]
    public async Task FileMobileRemoteStore_RoundTripsSecretsOverwriteAndDelete()
    {
        var ct = TestContext.Current.CancellationToken;
        var tempDir = Path.Combine(Path.GetTempPath(), "octopus-mobile-store-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            IMobileRemoteStore store = new FileMobileRemoteStore(tempDir);
            Assert.Equal(tempDir, store.DataDirectory);

            Assert.Null(await store.GetSecretAsync("relay-session", ct));

            await store.SetSecretAsync("relay-session", "token-v1", ct);
            Assert.Equal("token-v1", await store.GetSecretAsync("relay-session", ct));

            await store.SetSecretAsync("relay-session", "token-v2", ct);
            Assert.Equal("token-v2", await store.GetSecretAsync("relay-session", ct));

            await store.SetSecretAsync("relay-session", null, ct);
            Assert.Null(await store.GetSecretAsync("relay-session", ct));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void DiffPage_BotGroupPage_ImageRender_AndDeepLinks_RouteCorrectly()
    {
        using var session = MobileAwTestApp.Fresh(signedIn: true);
        using var phone = session.LaunchPhone();

        // Colored diff classification + DiffPage mount.
        Assert.Equal("mob-diff-line mob-diff-hunk", DiffPage.ClassifyDiffLine("@@ -1,3 +1,4 @@"));
        Assert.Equal("mob-diff-line mob-diff-added", DiffPage.ClassifyDiffLine("+added line"));
        Assert.Equal("mob-diff-line mob-diff-removed", DiffPage.ClassifyDiffLine("-removed line"));
        Assert.Equal("mob-diff-line mob-diff-context", DiffPage.ClassifyDiffLine(" context line"));

        var host = session.Workspace.Hosts[0];
        var project = host.Projects[0];
        var change = new RemoteChange("src/Test.cs", "Modified", 1, 1, "@@ -1 +1 @@\n-old\n+new");
        phone.Shell.ShowDiff(project, change);
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.IsType<DiffPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "diff-lines-container"));

        // BotGroupPage renders dedicated group room instead of falling back to Bots.FirstOrDefault().
        var group = host.BotGroups[0];
        phone.Shell.ShowBotGroup(group);
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.IsType<BotGroupPage>(phone.Shell.TopPage);
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "bot-group-members"));
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "bot-group-composer"));

        // FileViewerPage renders an Image node alongside metadata.
        phone.Shell.ShowFile(project, "Assets/logo.png");
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "file-image-render"));

        // Deep link query prefill for dispatch, session, and scan.
        MobileHost.HandleDeepLink(new Uri("octopus://dispatch?title=Build&text=Run+tests"));
        session.PumpFrames(2);
        Assert.True(phone.Shell.MainTabs!.IsQuickDispatchOpen);
        Assert.Equal("Build\nRun tests", phone.Shell.MainTabs.QuickDispatchDraft);

        var targetSession = project.Sessions[1];
        MobileHost.HandleDeepLink(new Uri($"octopus://session?id={Uri.EscapeDataString(targetSession.Id)}"));
        session.PumpFrames(2);
        Assert.IsType<ConversationPage>(phone.Shell.TopPage);

        // Active working turn displays Stop/Cancel button.
        targetSession.Activity = SessionActivity.Working;
        session.PumpFrames(2);
        phone.Host.RunFrame();
        Assert.NotNull(MobileAwTestSession.FindByTestId(phone.Root.RootElement, "conversation-cancel-btn"));

        MobileHost.HandleDeepLink(new Uri("octopus://scan"));
        session.PumpFrames(2);
        var addHost = Assert.IsType<AddHostPage>(phone.Shell.TopPage);
        Assert.True(addHost.AutoScan);
    }

    private static string LocateMobileSourceDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.Mobile");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        return Path.Combine(Directory.GetCurrentDirectory(), "src", "Octopus.Mobile");
    }
}
