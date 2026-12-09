using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.App.Common;
using Octopus.App.Files;
using Octopus.App.Files.Code;
using Octopus.App.Preview;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class WebPreviewTests
{
    // ── 1. PreviewUrlPolicy ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("http://localhost:3000")]
    [InlineData("http://localhost:5173/dashboard?tab=1")]
    [InlineData("https://localhost:8443/app")]
    [InlineData("http://127.0.0.1:8000")]
    [InlineData("https://127.0.0.1:4443/api")]
    [InlineData("http://[::1]:3000/")]
    [InlineData("https://[::1]:8443/health")]
    [InlineData("https://demo.preview.octoterm.si")]
    [InlineData("https://sub.demo.preview.octoterm.si/path")]
    public void PreviewUrlPolicy_allows_loopback_and_hosted_https_preview_origins(string url)
    {
        var decision = PreviewUrlPolicy.Evaluate(url);

        Assert.Equal(PreviewUrlDecisionKind.Allow, decision.Kind);
        Assert.NotNull(decision.NormalizedUri);
        Assert.True(PreviewUrlPolicy.IsAllowed(url));
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("file:///Users/demo/index.html")]
    [InlineData("javascript:alert(1)")]
    [InlineData("JAVASCRIPT:void(0)")]
    [InlineData("data:text/html,<h1>hi</h1>")]
    [InlineData("blob:http://localhost:3000/550e8400-e29b-41d4-a716-446655440000")]
    [InlineData("vbscript:msgbox(1)")]
    [InlineData("ftp://localhost:21/file")]
    [InlineData("about:blank")]
    [InlineData("")]
    [InlineData("   ")]
    public void PreviewUrlPolicy_hard_denies_dangerous_and_non_http_schemes(string url)
    {
        var decision = PreviewUrlPolicy.Evaluate(url);

        Assert.Equal(PreviewUrlDecisionKind.Deny, decision.Kind);
        Assert.False(PreviewUrlPolicy.IsAllowed(url));
        Assert.False(PreviewUrlPolicy.IsLoopback(url));
    }

    [Theory]
    [InlineData("https://github.com/octoterm/octopus")]
    [InlineData("https://accounts.google.com/o/oauth2/auth")]
    [InlineData("http://example.com")]
    [InlineData("http://demo.preview.octoterm.si")]
    [InlineData("https://preview.octoterm.si")]
    [InlineData("https://evil-preview.octoterm.si")]
    [InlineData("https://localhost.evil.com")]
    [InlineData("http://127.0.0.2:3000")]
    public void PreviewUrlPolicy_classifies_external_http_origins_as_external(string url)
    {
        var decision = PreviewUrlPolicy.Evaluate(url);

        Assert.Equal(PreviewUrlDecisionKind.External, decision.Kind);
        Assert.NotNull(decision.NormalizedUri);
        Assert.False(PreviewUrlPolicy.IsAllowed(url));
    }

    [Fact]
    public void PreviewUrlPolicy_distinguishes_loopback_and_normalizes_shorthand_inputs()
    {
        Assert.True(PreviewUrlPolicy.IsLoopback("http://localhost:5173"));
        Assert.True(PreviewUrlPolicy.IsLoopback("http://127.0.0.1:3000"));
        Assert.True(PreviewUrlPolicy.IsLoopback("https://[::1]:8443"));
        Assert.False(PreviewUrlPolicy.IsLoopback("https://demo.preview.octoterm.si"));
        Assert.False(PreviewUrlPolicy.IsLoopback("https://github.com"));

        Assert.Equal("http://localhost:3000", PreviewUrlPolicy.NormalizeUserInput("localhost:3000"));
        Assert.Equal("http://127.0.0.1:5173/app", PreviewUrlPolicy.NormalizeUserInput("127.0.0.1:5173/app"));
        Assert.Equal("http://[::1]:8080", PreviewUrlPolicy.NormalizeUserInput("[::1]:8080"));
        Assert.Equal("https://app.preview.octoterm.si", PreviewUrlPolicy.NormalizeUserInput("app.preview.octoterm.si"));
        Assert.Equal("javascript:alert(1)", PreviewUrlPolicy.NormalizeUserInput("javascript:alert(1)"));
        Assert.Equal("file:///tmp/index.html", PreviewUrlPolicy.NormalizeUserInput("file:///tmp/index.html"));

        var normA = PreviewUrlPolicy.NormalizeForDeduplication("http://localhost:3000");
        var normB = PreviewUrlPolicy.NormalizeForDeduplication("http://LOCALHOST:3000/#section");
        var normC = PreviewUrlPolicy.NormalizeForDeduplication("localhost:3000/");
        Assert.Equal(normA, normB);
        Assert.Equal(normA, normC);
    }

    // ── 2. LocalHtmlPreviewServer ────────────────────────────────────────────────

    [Fact]
    public async Task LocalHtmlPreviewServer_serves_contained_assets_enforces_token_and_rejects_traversal_and_symlinks()
    {
        var ct = TestContext.Current.CancellationToken;
        var baseDir = Path.Combine(Path.GetTempPath(), "octopus-preview-test-" + Guid.NewGuid().ToString("N"));
        var rootDir = Path.Combine(baseDir, "workspace");
        var outsideFile = Path.Combine(baseDir, "secret.txt");
        Directory.CreateDirectory(Path.Combine(rootDir, "assets"));
        await File.WriteAllTextAsync(outsideFile, "TOP-SECRET", ct);
        var htmlPath = Path.Combine(rootDir, "index.html");
        await File.WriteAllTextAsync(htmlPath, "<!doctype html><html><body><h1>Hello Preview</h1></body></html>", ct);
        await File.WriteAllTextAsync(Path.Combine(rootDir, "assets", "app.js"), "console.log('ok');", ct);
        await File.WriteAllTextAsync(Path.Combine(rootDir, "assets", "site.css"), "body { color: #111; }", ct);

        var symlinkPath = Path.Combine(rootDir, "escape-link.txt");
        var symlinkCreated = false;
        try
        {
            File.CreateSymbolicLink(symlinkPath, outsideFile);
            symlinkCreated = true;
        }
        catch (Exception)
        {
            // Some restricted environments disallow creating symlinks.
        }

        try
        {
            using var server = new LocalHtmlPreviewServer(rootDir, htmlPath, enableAutoReload: false);
            Assert.True(server.Port > 0);
            Assert.Equal("127.0.0.1", server.BaseUri.Host);
            Assert.True(server.Token.Length >= 32);
            Assert.True(PreviewUrlPolicy.IsAllowed(server.EntryUri));
            Assert.True(PreviewUrlPolicy.IsLoopback(server.EntryUri));

            using var http = new HttpClient();

            // 1) Valid tokenized HTML request succeeds with safe headers and no injected bridge.
            var htmlResp = await http.GetAsync(server.EntryUri, ct);
            Assert.Equal(HttpStatusCode.OK, htmlResp.StatusCode);
            Assert.Equal("text/html", htmlResp.Content.Headers.ContentType?.MediaType);
            Assert.True(htmlResp.Headers.TryGetValues("X-Content-Type-Options", out var nosniff));
            Assert.Contains("nosniff", nosniff);
            var body = await htmlResp.Content.ReadAsStringAsync(ct);
            Assert.Contains("Hello Preview", body);
            Assert.DoesNotContain("window.octopus", body);

            // 2) Contained JS & CSS assets serve with proper MIME types.
            var jsResp = await http.GetAsync(server.BuildUri("assets/app.js"), ct);
            Assert.Equal(HttpStatusCode.OK, jsResp.StatusCode);
            Assert.Equal("text/javascript", jsResp.Content.Headers.ContentType?.MediaType);

            var cssResp = await http.GetAsync(server.BuildUri("assets/site.css"), ct);
            Assert.Equal(HttpStatusCode.OK, cssResp.StatusCode);
            Assert.Equal("text/css", cssResp.Content.Headers.ContentType?.MediaType);

            // 3) Missing or wrong token is rejected with 403 Forbidden.
            var wrongTokenResp = await http.GetAsync($"http://127.0.0.1:{server.Port}/wrong-token/index.html", ct);
            Assert.Equal(HttpStatusCode.Forbidden, wrongTokenResp.StatusCode);

            var noTokenResp = await http.GetAsync($"http://127.0.0.1:{server.Port}/index.html", ct);
            Assert.Equal(HttpStatusCode.Forbidden, noTokenResp.StatusCode);

            // 4) Non-GET/HEAD methods are rejected with 405 Method Not Allowed.
            using var postContent = new StringContent("x");
            var postResp = await http.PostAsync(server.EntryUri, postContent, ct);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, postResp.StatusCode);

            // 5) Raw path traversal & percent-encoded traversal are rejected with 403 Forbidden.
            Assert.Equal(403, await SendRawHttpStatusAsync(server.Port, $"/{server.Token}/../secret.txt", ct));
            Assert.Equal(403, await SendRawHttpStatusAsync(server.Port, $"/{server.Token}/%2e%2e/secret.txt", ct));
            Assert.Equal(403, await SendRawHttpStatusAsync(server.Port, $"/{server.Token}/%2e%2e%2fsecret.txt", ct));
            Assert.Equal(403, await SendRawHttpStatusAsync(server.Port, $"/{server.Token}/assets/../../secret.txt", ct));

            // 6) Symlink escaping root is rejected with 403 Forbidden.
            if (symlinkCreated)
            {
                var symlinkResp = await http.GetAsync(server.BuildUri("escape-link.txt"), ct);
                Assert.Equal(HttpStatusCode.Forbidden, symlinkResp.StatusCode);
            }

            // 7) Missing file inside root returns 404 Not Found.
            var missingResp = await http.GetAsync(server.BuildUri("does-not-exist.html"), ct);
            Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);

            var port = server.Port;
            server.Dispose();

            // 8) After Dispose(), listener is stopped cleanly.
            await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync($"http://127.0.0.1:{port}/{server.Token}/index.html", ct));
        }
        finally
        {
            try { Directory.Delete(baseDir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task LocalHtmlPreviewServer_notifies_debounced_file_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        var rootDir = Path.Combine(Path.GetTempPath(), "octopus-preview-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootDir);
        var htmlPath = Path.Combine(rootDir, "index.html");
        await File.WriteAllTextAsync(htmlPath, "<h1>v1</h1>", ct);

        try
        {
            using var server = new LocalHtmlPreviewServer(rootDir, htmlPath, enableAutoReload: true);
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            server.FilesChanged += (_, _) => changed.TrySetResult();

            await File.WriteAllTextAsync(htmlPath, "<h1>v2</h1>", ct);

            var winner = await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(3), ct));
            Assert.Same(changed.Task, winner);
        }
        finally
        {
            try { Directory.Delete(rootDir, recursive: true); } catch (IOException) { }
        }
    }

    // ── 3. WebPreviewTabViewModel & WebPreviewTabView ────────────────────────────

    [Fact]
    public void WebPreviewTabViewModel_enforces_policy_handles_redirects_fallback_and_viewport_presets()
    {
        var project = new Project { Id = "p1", Name = "Demo", Path = "/tmp/demo" };
        var item = new ProjectItem { Id = "w1", Kind = ProjectItemKind.WebPreview, Title = "localhost:3000", PreviewUrl = "http://localhost:3000/" };
        var factory = new FakeWebViewFactory(isSupported: true);
        var opener = new RecordingFileOpener();

        using var vm = new WebPreviewTabViewModel(project, item, factory, opener, isRestored: true);

        // Restored tab must lazy-load: constructor never navigates in background.
        Assert.False(vm.HasLoaded);
        Assert.True(vm.IsDeferredRestore);
        Assert.False(vm.ShowWebViewSurface);

        Uri? navigated = null;
        vm.NavigateRequested += u => navigated = u;

        // First focus triggers lazy load.
        vm.EnsureLoaded();
        Assert.True(vm.HasLoaded);
        Assert.False(vm.IsDeferredRestore);
        Assert.Equal("http://localhost:3000/", navigated?.AbsoluteUri);

        // Denied scheme in address bar is blocked and never navigates or opens externally.
        navigated = null;
        vm.AddressText = "javascript:alert(1)";
        vm.NavigateAddressCommand.Execute(null);
        Assert.Null(navigated);
        Assert.True(vm.HasPolicyError);
        Assert.Empty(opener.OpenedUrls);

        // External HTTP(S) URL in address bar routes to IFileOpener.OpenUrl.
        vm.AddressText = "https://github.com/octoterm/octopus";
        vm.NavigateAddressCommand.Execute(null);
        Assert.Null(navigated);
        Assert.False(vm.HasPolicyError);
        Assert.Equal(["https://github.com/octoterm/octopus"], opener.OpenedUrls);

        // NavigationStarting redirect to external origin cancels WebView navigation and opens externally.
        var externalRedirect = new WebViewNavigationStartingEventArgs(new Uri("https://accounts.google.com/login"), isMainFrame: true);
        vm.HandleNavigationStarting(externalRedirect);
        Assert.True(externalRedirect.Cancel);
        Assert.Contains("https://accounts.google.com/login", opener.OpenedUrls);

        // NavigationStarting redirect to file:// cancels and raises policy error.
        var fileRedirect = new WebViewNavigationStartingEventArgs(new Uri("file:///etc/hosts"), isMainFrame: true);
        vm.HandleNavigationStarting(fileRedirect);
        Assert.True(fileRedirect.Cancel);
        Assert.True(vm.HasPolicyError);

        // NavigationStarting to loopback origin is allowed.
        var loopbackNav = new WebViewNavigationStartingEventArgs(new Uri("http://127.0.0.1:5173/app"), isMainFrame: true);
        vm.HandleNavigationStarting(loopbackNav);
        Assert.False(loopbackNav.Cancel);

        // ExternalLinkRequested (target="_blank") opens http(s) externally, ignores javascript:.
        vm.HandleExternalLinkRequested(new WebViewExternalLinkEventArgs(new Uri("https://docs.example.com")));
        vm.HandleExternalLinkRequested(new WebViewExternalLinkEventArgs(new Uri("javascript:alert(1)")));
        Assert.Contains("https://docs.example.com/", opener.OpenedUrls);
        Assert.DoesNotContain(opener.OpenedUrls, u => u.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase));

        // Load error shows fallback card; Reload clears error and re-navigates.
        vm.HandleNavigationCompleted(new WebViewNavigationCompletedEventArgs(
            new Uri("http://localhost:3000/"),
            isSuccess: false,
            errorMessage: "Connection refused"));
        Assert.True(vm.HasLoadError);
        Assert.Equal("Connection refused", vm.LoadErrorMessage);
        Assert.False(vm.ShowWebViewSurface);

        navigated = null;
        vm.ReloadCommand.Execute(null);
        Assert.False(vm.HasLoadError);
        Assert.Equal("http://localhost:3000/", navigated?.AbsoluteUri);

        // Viewport presets: Desktop -> Tablet (768x1024) -> Mobile (390x844).
        Assert.Equal(PreviewViewportPreset.Desktop, vm.ViewportPreset);
        Assert.True(double.IsNaN(vm.ViewportWidth));

        vm.SetViewportTabletCommand.Execute(null);
        Assert.Equal(PreviewViewportPreset.Tablet, vm.ViewportPreset);
        Assert.Equal(768, vm.ViewportWidth);
        Assert.Equal(1024, vm.ViewportHeight);

        vm.SetViewportMobileCommand.Execute(null);
        Assert.Equal(PreviewViewportPreset.Mobile, vm.ViewportPreset);
        Assert.Equal(390, vm.ViewportWidth);
        Assert.Equal(844, vm.ViewportHeight);
    }

    [Fact]
    public void WebPreviewTabViewModel_shows_unavailable_fallback_when_platform_backend_is_unsupported()
    {
        var project = new Project { Id = "p1", Name = "Demo", Path = "/tmp/demo" };
        var item = new ProjectItem { Id = "w1", Kind = ProjectItemKind.WebPreview, Title = "localhost:5173", PreviewUrl = "http://localhost:5173/" };
        var unsupported = new UnsupportedWebViewFactory("Linux Phase 1 fallback");
        var opener = new RecordingFileOpener();

        using var vm = new WebPreviewTabViewModel(project, item, unsupported, opener);
        Assert.False(vm.IsBackendSupported);
        Assert.True(vm.IsBackendUnavailable);
        Assert.Equal("Linux Phase 1 fallback", vm.UnavailableReason);
        Assert.False(vm.ShowWebViewSurface);
        Assert.True(vm.CanOpenExternal);

        vm.OpenExternalCommand.Execute(null);
        Assert.Equal(["http://localhost:5173/"], opener.OpenedUrls);
    }

    [AvaloniaFact]
    public async Task WebPreviewTabView_forwards_airspace_guard_visibility_and_stops_local_server_on_close()
    {
        var ct = TestContext.Current.CancellationToken;
        var rootDir = Path.Combine(Path.GetTempPath(), "octopus-preview-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootDir);
        var htmlPath = Path.Combine(rootDir, "index.html");
        await File.WriteAllTextAsync(htmlPath, "<h1>UI Test</h1>", ct);

        try
        {
            var project = new Project { Id = "p1", Name = "Demo", Path = rootDir };
            var item = new ProjectItem { Id = "w-html", Kind = ProjectItemKind.WebPreview, Title = "index.html", PreviewFilePath = htmlPath };
            var factory = new FakeWebViewFactory(isSupported: true);
            var airspace = new WebViewAirspaceCoordinator();
            var vm = new WebPreviewTabViewModel(project, item, factory);
            var view = new WebPreviewTabView { DataContext = vm };
            view.WebViewHostControl.AirspaceCoordinator = airspace;

            Assert.False(await view.HasRunningChildAsync());
            Assert.False(await view.HasUnsavedChangesAsync());

            // Airspace guard toggles cleanly on named overlays and scoped leases.
            Assert.False(view.WebViewHostControl.IsAirspaceSuppressed);
            airspace.SetActive("quickjump", true);
            Assert.True(view.WebViewHostControl.IsAirspaceSuppressed);
            using (airspace.Suppress("dialog"))
            {
                airspace.SetActive("quickjump", false);
                Assert.True(view.WebViewHostControl.IsAirspaceSuppressed);
            }
            Assert.False(view.WebViewHostControl.IsAirspaceSuppressed);

            // Desktop preset disables outer ScrollViewer bars so WebViewHost gets exact bounds;
            // fixed Tablet/Mobile presets switch ScrollViewer bars to Auto.
            var scroller = view.FindControl<Avalonia.Controls.ScrollViewer>("ViewportScroller");
            Assert.NotNull(scroller);
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, scroller!.HorizontalScrollBarVisibility);
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, scroller.VerticalScrollBarVisibility);
            vm.SetViewportMobileCommand.Execute(null);
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, scroller.HorizontalScrollBarVisibility);
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, scroller.VerticalScrollBarVisibility);
            vm.SetViewportDesktopCommand.Execute(null);
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, scroller.HorizontalScrollBarVisibility);
            Assert.Equal(Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, scroller.VerticalScrollBarVisibility);

            // FocusContent triggers lazy load and starts LocalHtmlPreviewServer.
            view.FocusContent();
            Assert.NotNull(vm.LocalServer);
            var entryUri = vm.LocalServer!.EntryUri;

            using var http = new HttpClient();
            var resp = await http.GetAsync(entryUri, ct);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            // CloseAsync disposes WebView and stops the owned LocalHtmlPreviewServer.
            await view.CloseAsync();
            Assert.Null(vm.LocalServer);
            await Assert.ThrowsAnyAsync<Exception>(() => http.GetAsync(entryUri, ct));
        }
        finally
        {
            try { Directory.Delete(rootDir, recursive: true); } catch (IOException) { }
        }
    }

    // ── 4. ItemOpener.OpenWebPreview deduplication & split-right ─────────────────

    [Fact]
    public async Task ItemOpener_OpenWebPreview_deduplicates_normalized_urls_rejects_denied_and_delegates_external()
    {
        var store = new InMemoryProjectStore();
        var projects = new ProjectService(store, new PathComparer(ignoreCase: false));
        await projects.LoadAsync();
        var project = projects.AddProject("/tmp/demo-web");

        var fileOpener = new RecordingFileOpener();
        var commands = new RecordingWorkspaceCommands();
        var opener = CreateItemOpener(projects, fileOpener, commands);

        // Deduplicates normalized URLs across trailing slash / casing / fragment.
        var first = opener.OpenWebPreview("http://localhost:5173");
        Assert.NotNull(first);
        Assert.Equal(ProjectItemKind.WebPreview, first.Kind);
        Assert.Equal("http://localhost:5173/", first.PreviewUrl);

        var second = opener.OpenWebPreview("http://LOCALHOST:5173/#route");
        Assert.Same(first, second);
        Assert.Single(project.Items);

        var third = opener.OpenWebPreview("localhost:5173/");
        Assert.Same(first, third);
        Assert.Single(project.Items);

        // External URL delegates to system browser and creates no tab.
        var ext = opener.OpenWebPreview("https://github.com/octoterm/octopus");
        Assert.Null(ext);
        Assert.Equal(["https://github.com/octoterm/octopus"], fileOpener.OpenedUrls);
        Assert.Single(project.Items);

        // Denied scheme returns null and never opens externally.
        var denied = opener.OpenWebPreview("javascript:alert(1)");
        Assert.Null(denied);
        Assert.Single(fileOpener.OpenedUrls);

        // HTML file path opens with PreviewFilePath and splitRight triggers workspace split.
        var html = opener.OpenWebPreview("/tmp/demo-web/dist/index.html", splitRight: true);
        Assert.NotNull(html);
        Assert.Equal(ProjectItemKind.WebPreview, html.Kind);
        Assert.Equal(Path.GetFullPath("/tmp/demo-web/dist/index.html"), html.PreviewFilePath);
        Assert.Equal([html.Id], commands.SplitRightItemIds);

        // Re-opening same HTML file deduplicates.
        var htmlAgain = opener.OpenWebPreview("/tmp/demo-web/dist/index.html");
        Assert.Same(html, htmlAgain);

        // Blank input opens an empty preview tab.
        var blank = opener.OpenWebPreview("");
        Assert.NotNull(blank);
        Assert.Equal(ProjectItemKind.WebPreview, blank.Kind);
        Assert.Null(blank.PreviewUrl);
        Assert.Null(blank.PreviewFilePath);
    }

    // ── 5. ProjectItem JSON persistence round-trip ───────────────────────────────

    [Fact]
    public async Task WebPreview_ProjectItem_persists_across_json_round_trip_and_project_service_reload()
    {
        var ct = TestContext.Current.CancellationToken;
        var doc = new ProjectsDocument
        {
            ActiveProjectId = "p1",
            Projects =
            [
                new Project
                {
                    Id = "p1",
                    Name = "WebApp",
                    Path = "/tmp/webapp",
                    ActiveItemId = "wp1",
                    Items =
                    [
                        new ProjectItem { Id = "t1", Kind = ProjectItemKind.Terminal, Title = "zsh" },
                        new ProjectItem { Id = "wp1", Kind = ProjectItemKind.WebPreview, Title = "localhost:5173", PreviewUrl = "http://localhost:5173/" },
                        new ProjectItem { Id = "wp2", Kind = ProjectItemKind.WebPreview, Title = "report.html", PreviewFilePath = "/tmp/webapp/report.html" },
                    ],
                },
            ],
        };

        // Verify source-generated JSON contract (NativeAOT safe).
        var json = JsonSerializer.Serialize(doc, OctopusJsonContext.FileTypeInfo<ProjectsDocument>());
        Assert.Contains("\"webPreview\"", json);
        Assert.Contains("\"previewUrl\"", json);
        Assert.Contains("\"previewFilePath\"", json);

        var deserialized = JsonSerializer.Deserialize(json, OctopusJsonContext.FileTypeInfo<ProjectsDocument>())!;
        var loadedProject = Assert.Single(deserialized.Projects);
        Assert.Equal(3, loadedProject.Items.Count);
        Assert.Equal(ProjectItemKind.WebPreview, loadedProject.Items[1].Kind);
        Assert.Equal("http://localhost:5173/", loadedProject.Items[1].PreviewUrl);
        Assert.Equal("/tmp/webapp/report.html", loadedProject.Items[2].PreviewFilePath);

        // Verify ProjectService keeps WebPreview items across restart (while dropping transient Terminal).
        var store = new InMemoryProjectStore(deserialized);
        var service = new ProjectService(store, new PathComparer(ignoreCase: false));
        await service.LoadAsync();
        Assert.Equal(2, service.Current!.Items.Count);
        Assert.All(service.Current.Items, i => Assert.Equal(ProjectItemKind.WebPreview, i.Kind));
        Assert.True(service.WasRestored("wp1"));
        Assert.True(service.WasRestored("wp2"));
        _ = ct;
    }

    // ── 6. CodeViewer HTML entry point & Platform fallback ───────────────────────

    [Fact]
    public void CodeViewerModel_exposes_html_preview_only_for_local_html_files()
    {
        var dialogs = new FakeDialogService();
        var localHtml = new CodeViewerModel(new FileViewerContext(
            new FileLocation("/tmp/app/index.html", "/tmp/app", "index.html"),
            null,
            13,
            dialogs));
        Assert.True(localHtml.ShowHtmlPreview);

        var localHtm = new CodeViewerModel(new FileViewerContext(
            new FileLocation("/tmp/app/page.HTM", "/tmp/app", "page.HTM"),
            null,
            13,
            dialogs));
        Assert.True(localHtm.ShowHtmlPreview);

        var localCs = new CodeViewerModel(new FileViewerContext(
            new FileLocation("/tmp/app/Program.cs", "/tmp/app", "Program.cs"),
            null,
            13,
            dialogs));
        Assert.False(localCs.ShowHtmlPreview);

        var remoteHtml = new CodeViewerModel(new FileViewerContext(
            new FileLocation("/tmp/cache/index.html", "/srv/app", "index.html"),
            null,
            13,
            dialogs,
            Remote: new StubRemoteFileCopy()));
        Assert.False(remoteHtml.ShowHtmlPreview);

        var factory = new UnsupportedWebViewFactory();
        Assert.False(factory.IsSupported);
        Assert.False(string.IsNullOrWhiteSpace(factory.UnavailableReason));
        Assert.Throws<NotSupportedException>(() => factory.Create(IntPtr.Zero, new WebViewOptions()));
    }

    // ── Helpers & Fakes ──────────────────────────────────────────────────────────

    private static async Task<int> SendRawHttpStatusAsync(int port, string rawPath, CancellationToken ct)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
        using var stream = tcp.GetStream();
        var req = Encoding.ASCII.GetBytes($"GET {rawPath} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(req, ct);
        await stream.FlushAsync(ct);

        using var reader = new StreamReader(stream, Encoding.ASCII);
        var statusLine = await reader.ReadLineAsync(ct);
        Assert.NotNull(statusLine);
        var parts = statusLine!.Split(' ');
        return int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
    }

    private static ItemOpener CreateItemOpener(
        IProjectService projects,
        IFileOpener fileOpener,
        IWorkspaceCommands commands)
    {
        var paths = new PathComparer(ignoreCase: false);
        var services = new SingleServiceProvider(typeof(IWorkspaceCommands), commands);
        return new ItemOpener(
            projects,
            new StubAgentCatalog(),
            new FakeAgentScanner(),
            new InMemorySettingsStore(),
            new FakePickerService(),
            new FakeDialogService(),
            new StubShellResolver(),
            paths,
            new RemoteFiles(new ProcessRunner(), new FixedAppPaths(Path.GetTempPath())),
            fileOpener: fileOpener,
            services: services);
    }

    private sealed class FakeWebViewFactory(bool isSupported) : IWebViewFactory
    {
        public bool IsSupported { get; } = isSupported;
        public string? UnavailableReason => IsSupported ? null : "Unavailable";
        public FakeWebViewInstance? LastCreated { get; private set; }

        public IWebViewInstance Create(IntPtr parentNativeHandle, WebViewOptions options)
        {
            if (!IsSupported) throw new NotSupportedException(UnavailableReason);
            LastCreated = new FakeWebViewInstance();
            return LastCreated;
        }
    }

    private sealed class FakeWebViewInstance : IWebViewInstance
    {
        public IntPtr NativeHandle => new(0x1234);
        public Uri? LastUri { get; private set; }
        public bool IsVisible { get; private set; } = true;
        public bool Disposed { get; private set; }
        public event EventHandler<WebViewNavigationStartingEventArgs>? NavigationStarting;
        public event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
        public event EventHandler<WebViewExternalLinkEventArgs>? ExternalLinkRequested;

        public void Navigate(Uri uri) => LastUri = uri;
        public void Reload() { }
        public void GoBack() { }
        public void GoForward() { }
        public void SetBounds(double x, double y, double width, double height) { }
        public void SetVisible(bool visible) => IsVisible = visible;
        public void Dispose() => Disposed = true;
        public void RaiseStarting(WebViewNavigationStartingEventArgs args) => NavigationStarting?.Invoke(this, args);
        public void RaiseCompleted(WebViewNavigationCompletedEventArgs args) => NavigationCompleted?.Invoke(this, args);
        public void RaiseExternal(WebViewExternalLinkEventArgs args) => ExternalLinkRequested?.Invoke(this, args);
    }

    private sealed class RecordingFileOpener : IFileOpener
    {
        public List<string> OpenedUrls { get; } = [];
        public void Open(string path) { }
        public void Reveal(string path) { }
        public bool OpenUrl(string url)
        {
            OpenedUrls.Add(url);
            return true;
        }
    }

    private sealed class RecordingWorkspaceCommands : IWorkspaceCommands
    {
        public List<string> SplitRightItemIds { get; } = [];
        public void SplitRight() { }
        public void MoveToNewGroup(string itemId) => SplitRightItemIds.Add(itemId);
        public void SplitItemRightIfShared(string itemId) => SplitRightItemIds.Add(itemId);
        public void CloseActiveTab() { }
        public void SelectTab(int number) { }
        public void CycleTab(int delta) { }
        public Task CloseItemAsync(string itemId) => Task.CompletedTask;
        public Task RestartItemAsync(string itemId) => Task.CompletedTask;
        public void OpenDiff(DiffTabRequest request) { }
        public void FocusActive() { }
    }

    private sealed class SingleServiceProvider(Type type, object instance) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == type ? instance : null;
    }

    private sealed class StubAgentCatalog : IAgentCatalog
    {
        public IReadOnlyList<AgentDefinition> Definitions => [];
        public event EventHandler? Changed { add { } remove { } }
        public AgentDefinition? Find(string agentId) => null;
        public void Reload() { }
    }

    private sealed class StubShellResolver : IShellResolver
    {
        public ShellInfo GetDefaultShell() => new("/bin/sh", "sh", ShellKind.Posix);
        public IReadOnlyList<ShellInfo> GetAvailableShells() => [GetDefaultShell()];
        public ShellInfo Describe(string executable) => new(executable, Path.GetFileName(executable), ShellKind.Posix);
        public IReadOnlyList<string> GetInteractiveArguments(ShellInfo shell) => [];
        public IReadOnlyList<string> GetCommandArguments(ShellInfo shell, string command) => ["-c", command];
    }

    private sealed class StubRemoteFileCopy : IRemoteFileCopy
    {
        public string RemotePath => "/srv/app/index.html";
        public Task<RemoteWriteResult> WriteAsync(byte[] bytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemoteWriteResult(RemoteWriteOutcome.Written));
    }
}
