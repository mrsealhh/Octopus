using System.Net;
using System.Text;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using Octopus.App.Files;
using Octopus.App.Files.Documents;
using Octopus.App.Voice;
using Xunit;

namespace Octopus.App.Tests;

public sealed class Phase8DocsAndVoiceTests
{
    [Fact]
    public void AwMarkdownDocumentHelpers_ParseChecklists_extracts_items_and_skips_fenced_code_blocks()
    {
        var markdown = string.Join(
            "\n",
            [
                "---",
                "title: Release Checklist",
                "tags: [release]",
                "---",
                "# Tasks",
                "- [ ] Build release binaries",
                "  * [x] Run unit tests",
                "    + [X] Verify NativeAOT",
                "1. [ ] Draft changelog",
                "2) [x] Tag release",
                "```markdown",
                "- [ ] Fake task inside backtick fence",
                "~~~",
                "- [x] Still inside backtick fence",
                "```",
                "~~~",
                "* [ ] Fake task inside tilde fence",
                "~~~",
                "\t- [ ] Tab indented task",
                "- Regular bullet",
            ]);

        var items = AwMarkdownDocumentHelpers.ParseChecklists(markdown);

        Assert.Equal(6, items.Count);

        Assert.Equal(new AwMarkdownChecklistItem(6, false, "Build release binaries", 0), items[0]);
        Assert.Equal(new AwMarkdownChecklistItem(7, true, "Run unit tests", 1), items[1]);
        Assert.Equal(new AwMarkdownChecklistItem(8, true, "Verify NativeAOT", 2), items[2]);
        Assert.Equal(new AwMarkdownChecklistItem(9, false, "Draft changelog", 0), items[3]);
        Assert.Equal(new AwMarkdownChecklistItem(10, true, "Tag release", 0), items[4]);
        Assert.Equal(new AwMarkdownChecklistItem(19, false, "Tab indented task", 2), items[5]);
    }

    [Fact]
    public void AwMarkdownDocumentHelpers_ToggleChecklistItem_preserves_crlf_lf_bullets_and_indentation()
    {
        var crlfDoc =
            "# Plan\r\n"
            + "- [ ] First item\r\n"
            + "  * [X] Second item\r\n"
            + "1. [ ] Ordered item\r\n"
            + "```\r\n"
            + "- [ ] Code fence item\r\n"
            + "```\r\n";

        var afterFirst = AwMarkdownDocumentHelpers.ToggleChecklistItem(crlfDoc, 2);
        var expectedAfterFirst =
            "# Plan\r\n"
            + "- [x] First item\r\n"
            + "  * [X] Second item\r\n"
            + "1. [ ] Ordered item\r\n"
            + "```\r\n"
            + "- [ ] Code fence item\r\n"
            + "```\r\n";
        Assert.Equal(expectedAfterFirst, afterFirst);

        var afterSecond = AwMarkdownDocumentHelpers.ToggleChecklistItem(afterFirst, 3);
        var expectedAfterSecond =
            "# Plan\r\n"
            + "- [x] First item\r\n"
            + "  * [ ] Second item\r\n"
            + "1. [ ] Ordered item\r\n"
            + "```\r\n"
            + "- [ ] Code fence item\r\n"
            + "```\r\n";
        Assert.Equal(expectedAfterSecond, afterSecond);

        var afterOrdered = AwMarkdownDocumentHelpers.ToggleChecklistItem(afterSecond, 4);
        Assert.Contains("1. [x] Ordered item\r\n", afterOrdered, StringComparison.Ordinal);

        // Toggling a line inside a fenced code block must be a no-op.
        var afterFenceAttempt = AwMarkdownDocumentHelpers.ToggleChecklistItem(afterOrdered, 6);
        Assert.Equal(afterOrdered, afterFenceAttempt);

        // LF document without trailing newline preserves exact ending.
        var lfDoc = "- [ ] Alpha\n  + [x] Beta";
        var toggledLf = AwMarkdownDocumentHelpers.ToggleChecklistItem(lfDoc, 2);
        Assert.Equal("- [ ] Alpha\n  + [ ] Beta", toggledLf);
    }

    [Fact]
    public void AwMarkdownDocumentHelpers_ExtractFrontmatter_parses_metadata_cleanly()
    {
        var markdown =
            "---\n"
            + "# document metadata\n"
            + "title: \"Octopus Architecture\"\n"
            + "description: 'Cross-platform agent workbench'\n"
            + "author: Token\n"
            + "tags:\n"
            + "  - awaui\n"
            + "  - nativeaot\n"
            + "  - \"markdown\"\n"
            + "---\n"
            + "# Body Heading\n";

        var fm = AwMarkdownDocumentHelpers.ExtractFrontmatter(markdown);
        Assert.NotNull(fm);
        Assert.Equal("Octopus Architecture", fm!.Title);
        Assert.Equal("Cross-platform agent workbench", fm.Description);
        Assert.Equal(["awaui", "nativeaot", "markdown"], fm.Tags);
        Assert.Equal("Token", fm.Properties["author"]);
        Assert.Equal(1, fm.StartLine);
        Assert.Equal(10, fm.EndLine);

        // Inline tag array with "..." closing delimiter.
        var inlineMd = "---\r\ntitle: Quick Note\r\ntags: [docs, voice, 'stt']\r\n...\r\nBody";
        var inlineFm = AwMarkdownDocumentHelpers.ExtractFrontmatter(inlineMd);
        Assert.NotNull(inlineFm);
        Assert.Equal("Quick Note", inlineFm!.Title);
        Assert.Equal(["docs", "voice", "stt"], inlineFm.Tags);
        Assert.Equal(4, inlineFm.EndLine);

        // Document without frontmatter returns null.
        Assert.Null(AwMarkdownDocumentHelpers.ExtractFrontmatter("# Plain Markdown\n- [ ] Task"));
    }

    [Fact]
    public void AwMarkdownDocumentHelpers_resolves_relative_image_uris_and_blocks_traversal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"octopus-md-img-{Guid.NewGuid():N}");
        var docsDir = Path.Combine(root, "docs");
        var docFile = Path.Combine(docsDir, "guide.md");

        var baseUri = AwMarkdownDocumentHelpers.ComputeBaseUri(docFile);
        Assert.NotNull(baseUri);
        Assert.StartsWith("file://", baseUri!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("/", baseUri!, StringComparison.Ordinal);

        // Relative image in same folder (including query/fragment and URL-encoded space).
        var localUri = AwMarkdownDocumentHelpers.ResolveLocalImageUri(docFile, "./diagram%201.png?v=2#top");
        Assert.NotNull(localUri);
        Assert.Equal(Path.GetFullPath(Path.Combine(docsDir, "diagram 1.png")), localUri!.LocalPath);

        // Relative parent folder allowed when inside workspace boundary.
        var parentUri = AwMarkdownDocumentHelpers.ResolveLocalImageUri(
            docFile,
            "../assets/pic.png",
            allowParentTraversal: true,
            rootBoundaryDirectory: root);
        Assert.NotNull(parentUri);
        Assert.Equal(Path.GetFullPath(Path.Combine(root, "assets", "pic.png")), parentUri!.LocalPath);

        // Traversal escaping workspace root boundary is rejected.
        var escapedRoot = AwMarkdownDocumentHelpers.ResolveLocalImageUri(
            docFile,
            "../../outside/secret.png",
            allowParentTraversal: true,
            rootBoundaryDirectory: root);
        Assert.Null(escapedRoot);

        // Traversal outside document folder rejected when allowParentTraversal = false.
        var blockedParent = AwMarkdownDocumentHelpers.ResolveLocalImageUri(
            docFile,
            "../assets/pic.png",
            allowParentTraversal: false);
        Assert.Null(blockedParent);

        // Remote and data URIs return null so the renderer handles them directly.
        Assert.Null(AwMarkdownDocumentHelpers.ResolveLocalImageUri(docFile, "https://example.com/logo.png"));
        Assert.Null(AwMarkdownDocumentHelpers.ResolveLocalImageUri(docFile, "data:image/png;base64,AAAA"));

        // RewriteRelativeImagePaths rewrites relative images outside fences and preserves fenced code blocks.
        var sourceMd =
            "![Local](./hero.png)\n"
            + "![Remote](https://example.com/a.png)\n"
            + "```md\n"
            + "![Code](./stay-relative.png)\n"
            + "```\n";
        var rewritten = AwMarkdownDocumentHelpers.RewriteRelativeImagePaths(sourceMd, docFile, rootBoundaryDirectory: root);
        Assert.Contains($"![Local]({new Uri(Path.GetFullPath(Path.Combine(docsDir, "hero.png"))).AbsoluteUri})", rewritten, StringComparison.Ordinal);
        Assert.Contains("![Remote](https://example.com/a.png)", rewritten, StringComparison.Ordinal);
        Assert.Contains("![Code](./stay-relative.png)", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void AwFileTabState_and_AwFileTabView_render_interactive_markdown_checklist_and_toggle_in_place()
    {
        using var session = AwTestApp.Fresh();
        using var state = new AwFileTabState(AwFileLocation.Of("/repo/docs/TODO.md", "/repo"));

        var initial =
            "# Release TODO\n"
            + "- [ ] Verify installer\n"
            + "  * [x] Run smoke tests\n"
            + "1. [ ] Publish notes\n";
        state.LoadCleanText(initial);

        Assert.True(state.HasMarkdownChecklists);
        Assert.Equal(3, state.MarkdownChecklistItems.Count);
        Assert.Equal(1, state.CompletedChecklistCount);
        Assert.False(state.HasUnsavedChanges);

        var view = new AwFileTabView { State = state };
        using var mounted = session.MountNode(view, new Size(960, 720));
        session.PumpFrames(2);

        var checklistBar = FindBySlot(mounted.Root.RootElement, "file-markdown-checklist");
        Assert.NotNull(checklistBar);
        var summaryEl = FindBySlot(checklistBar!, "file-markdown-checklist-summary");
        Assert.NotNull(summaryEl);
        Assert.Contains("1/3 completed", CollectText(summaryEl!), StringComparison.Ordinal);

        // Toggle via clicking the rendered checkbox for line 2 ("Verify installer").
        var firstItemEl = FindBySlot(checklistBar!, "file-markdown-checklist-item-2");
        Assert.NotNull(firstItemEl);
        ClickElement(mounted, firstItemEl!);
        session.PumpFrames(3);

        Assert.True(state.HasUnsavedChanges);
        Assert.Equal(2, state.CompletedChecklistCount);
        Assert.Contains("- [x] Verify installer\n", state.Text, StringComparison.Ordinal);

        var updatedSummary = FindBySlot(mounted.Root.RootElement, "file-markdown-checklist-summary");
        Assert.NotNull(updatedSummary);
        Assert.Contains("2/3 completed", CollectText(updatedSummary!), StringComparison.Ordinal);

        // Direct API toggle on ordered list item (line 4) also updates cleanly and marks dirty.
        Assert.True(state.ToggleMarkdownChecklistItem(4));
        session.PumpFrames(2);
        Assert.Equal(3, state.CompletedChecklistCount);
        Assert.Contains("1. [x] Publish notes\n", state.Text, StringComparison.Ordinal);
        Assert.True(state.HasUnsavedChanges);
    }

    [Fact]
    public async Task AwDesktopVoiceService_transcribes_OpenAi_Deepgram_Azure_and_Native_backends()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] fakeWav = [0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00];

        // 1. OpenAI Whisper / compatible /audio/transcriptions
        CapturedHttpRequest? openAiRequest = null;
        using var openAiHandler = new StubHttpMessageHandler((req, _) =>
        {
            openAiRequest = req;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"text":"  OpenAI hello world  "}"""));
        });
        using var openAiService = new AwDesktopVoiceService(openAiHandler)
        {
            Provider = AwVoiceProviderKind.OpenAi,
            OpenAiEndpoint = "https://proxy.example.test/v1",
            OpenAiApiKey = "sk-test-openai",
            OpenAiModel = "whisper-1",
            Language = "en-US",
            Hotwords = "Octopus, AwAUI",
            CaptureAudioAsync = _ => Task.FromResult(fakeWav),
        };

        var openAiChangedCount = 0;
        string? openAiReadyText = null;
        openAiService.Changed += () => openAiChangedCount++;
        openAiService.TranscriptReady += t => openAiReadyText = t;

        Assert.True(await openAiService.StartRecordingAsync(ct));
        Assert.True(openAiService.IsRecording);

        var openAiResult = await openAiService.StopAndTranscribeAsync(ct);
        Assert.True(openAiResult.Succeeded);
        Assert.Equal("OpenAI hello world", openAiResult.Transcript);
        Assert.Equal("OpenAI hello world", openAiService.LastTranscript);
        Assert.Equal("OpenAI hello world", openAiReadyText);
        Assert.False(openAiService.IsRecording);
        Assert.False(openAiService.IsTranscribing);
        Assert.Null(openAiService.LastError);
        Assert.True(openAiChangedCount >= 3);

        Assert.NotNull(openAiRequest);
        Assert.Equal("https://proxy.example.test/v1/audio/transcriptions", openAiRequest!.Uri);
        Assert.Equal("Bearer sk-test-openai", openAiRequest.Authorization);
        Assert.Contains("whisper-1", openAiRequest.BodyText, StringComparison.Ordinal);
        Assert.Contains("Octopus, AwAUI", openAiRequest.BodyText, StringComparison.Ordinal);

        // 2. Deepgram /v1/listen
        CapturedHttpRequest? deepgramRequest = null;
        using var deepgramHandler = new StubHttpMessageHandler((req, _) =>
        {
            deepgramRequest = req;
            const string json = """
                {
                  "results": {
                    "channels": [
                      {
                        "alternatives": [
                          { "transcript": "Deepgram ships fast" }
                        ]
                      }
                    ]
                  }
                }
                """;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, json));
        });
        using var deepgramService = new AwDesktopVoiceService(deepgramHandler)
        {
            Provider = AwVoiceProviderKind.Deepgram,
            DeepgramApiKey = "dg-secret-key",
            DeepgramModel = "nova-2",
            Language = "zh-CN",
            CaptureAudioAsync = _ => Task.FromResult(fakeWav),
        };

        Assert.True(await deepgramService.StartRecordingAsync(ct));
        var deepgramResult = await deepgramService.StopAndTranscribeAsync(ct);
        Assert.True(deepgramResult.Succeeded);
        Assert.Equal("Deepgram ships fast", deepgramResult.Transcript);
        Assert.NotNull(deepgramRequest);
        Assert.StartsWith("https://api.deepgram.com/v1/listen?", deepgramRequest!.Uri, StringComparison.Ordinal);
        Assert.Contains("model=nova-2", deepgramRequest.Uri, StringComparison.Ordinal);
        Assert.Contains("language=zh", deepgramRequest.Uri, StringComparison.Ordinal);
        Assert.Equal("Token dg-secret-key", deepgramRequest.Authorization);

        // 3. Azure Speech REST
        CapturedHttpRequest? azureRequest = null;
        using var azureHandler = new StubHttpMessageHandler((req, _) =>
        {
            azureRequest = req;
            const string json = """{"RecognitionStatus":"Success","DisplayText":"Azure speech works."}""";
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, json));
        });
        using var azureService = new AwDesktopVoiceService(azureHandler)
        {
            Provider = AwVoiceProviderKind.AzureSpeech,
            AzureSpeechRegion = "westus2",
            AzureSpeechKey = "azure-sub-key",
            Language = "en",
            CaptureAudioAsync = _ => Task.FromResult(fakeWav),
        };

        Assert.True(await azureService.StartRecordingAsync(ct));
        var azureResult = await azureService.StopAndTranscribeAsync(ct);
        Assert.True(azureResult.Succeeded);
        Assert.Equal("Azure speech works.", azureResult.Transcript);
        Assert.NotNull(azureRequest);
        Assert.Equal(
            "https://westus2.stt.speech.microsoft.com/speech/recognition/conversation/cognitiveservices/v1?language=en-US",
            azureRequest!.Uri);
        Assert.Equal("azure-sub-key", azureRequest.AzureSubscriptionKey);

        // 4. Native OS speech delegate
        string? receivedLocale = null;
        using var nativeService = new AwDesktopVoiceService
        {
            Provider = AwVoiceProviderKind.Native,
            Language = "zh",
            NativeRecognizer = (locale, _) =>
            {
                receivedLocale = locale;
                return Task.FromResult("  Native dictation result  ");
            },
        };

        Assert.True(await nativeService.StartRecordingAsync(ct));
        var nativeResult = await nativeService.StopAndTranscribeAsync(ct);
        Assert.True(nativeResult.Succeeded);
        Assert.Equal("Native dictation result", nativeResult.Transcript);
        Assert.Equal("zh-CN", receivedLocale);
        Assert.Equal("Native dictation result", nativeService.LastTranscript);
    }

    [Fact]
    public async Task AwDesktopVoiceService_reports_missing_config_unauthorized_and_handles_cancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        byte[] fakeWav = [1, 2, 3, 4];

        // 1. Missing OpenAI API key -> NotConfigured
        using var missingOpenAi = new AwDesktopVoiceService
        {
            Provider = AwVoiceProviderKind.OpenAi,
            OpenAiApiKey = string.Empty,
        };
        Assert.True(await missingOpenAi.StartRecordingAsync(ct));
        var missingOpenAiResult = await missingOpenAi.StopAndTranscribeAsync(ct);
        Assert.False(missingOpenAiResult.Succeeded);
        Assert.Equal(AwVoiceErrorCode.NotConfigured, missingOpenAiResult.ErrorCode);
        Assert.Equal(AwVoiceErrorCode.NotConfigured, missingOpenAi.LastErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(missingOpenAi.LastError));

        // 2. Missing Deepgram key & Azure key -> NotConfigured
        using var missingDeepgram = new AwDesktopVoiceService { Provider = AwVoiceProviderKind.Deepgram };
        var missingDgRes = await missingDeepgram.TranscribeAudioAsync(fakeWav, ct);
        Assert.Equal(AwVoiceErrorCode.NotConfigured, missingDgRes.ErrorCode);

        using var missingAzure = new AwDesktopVoiceService { Provider = AwVoiceProviderKind.AzureSpeech };
        var missingAzRes = await missingAzure.TranscribeAudioAsync(fakeWav, ct);
        Assert.Equal(AwVoiceErrorCode.NotConfigured, missingAzRes.ErrorCode);

        // 3. Missing Native delegate -> NotConfigured
        using var missingNative = new AwDesktopVoiceService { Provider = AwVoiceProviderKind.Native };
        Assert.True(await missingNative.StartRecordingAsync(ct));
        var missingNativeRes = await missingNative.StopAndTranscribeAsync(ct);
        Assert.Equal(AwVoiceErrorCode.NotConfigured, missingNativeRes.ErrorCode);

        // 4. HTTP 401 -> Unauthorized
        using var unauthorizedHandler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid API key"}}""")));
        using var unauthorizedService = new AwDesktopVoiceService(unauthorizedHandler)
        {
            Provider = AwVoiceProviderKind.OpenAi,
            OpenAiApiKey = "sk-bad",
            CaptureAudioAsync = _ => Task.FromResult(fakeWav),
        };
        Assert.True(await unauthorizedService.StartRecordingAsync(ct));
        var unauthorizedResult = await unauthorizedService.StopAndTranscribeAsync(ct);
        Assert.False(unauthorizedResult.Succeeded);
        Assert.Equal(AwVoiceErrorCode.Unauthorized, unauthorizedResult.ErrorCode);
        Assert.Equal("Invalid API key", unauthorizedResult.ErrorMessage);

        // 5. Cancel() while recording resets state cleanly.
        using var cancelWhileRecording = new AwDesktopVoiceService { Provider = AwVoiceProviderKind.Native };
        Assert.True(await cancelWhileRecording.StartRecordingAsync(ct));
        Assert.True(cancelWhileRecording.IsRecording);
        cancelWhileRecording.Cancel();
        Assert.False(cancelWhileRecording.IsRecording);
        Assert.False(cancelWhileRecording.IsTranscribing);
        Assert.Equal(AwVoiceErrorCode.Cancelled, cancelWhileRecording.LastErrorCode);

        // 6. Cancel() while StopAndTranscribeAsync is in-flight cancels cleanly.
        var startedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slowHandler = new StubHttpMessageHandler(async (_, token) =>
        {
            startedTcs.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return JsonResponse(HttpStatusCode.OK, """{"text":"never"}""");
        });
        using var cancelInFlight = new AwDesktopVoiceService(slowHandler)
        {
            Provider = AwVoiceProviderKind.OpenAi,
            OpenAiApiKey = "sk-valid",
            CaptureAudioAsync = _ => Task.FromResult(fakeWav),
        };
        Assert.True(await cancelInFlight.StartRecordingAsync(ct));
        var transcribeTask = cancelInFlight.StopAndTranscribeAsync(ct);
        await startedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(cancelInFlight.IsTranscribing);

        cancelInFlight.Cancel();
        var cancelledResult = await transcribeTask;
        Assert.False(cancelledResult.Succeeded);
        Assert.Equal(AwVoiceErrorCode.Cancelled, cancelledResult.ErrorCode);
        Assert.False(cancelInFlight.IsRecording);
        Assert.False(cancelInFlight.IsTranscribing);
    }

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        CollectTextCore(root, sb);
        return sb.ToString();
    }

    private static void CollectTextCore(Element node, StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(node.TextContent))
        {
            sb.Append(node.TextContent).Append('\n');
        }

        foreach (var child in node.Children)
        {
            CollectTextCore(child, sb);
        }
    }

    private static void ClickElement(AwMountedNodeHandle handle, Element element)
    {
        var rect = element.GetBoundingRect();
        var center = new Point(rect.X + (rect.Width * 0.5f), rect.Y + (rect.Height * 0.5f));
        var down = new RawPointerEvent(
            RawPointerEventType.Down,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.Left,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(10));
        var up = new RawPointerEvent(
            RawPointerEventType.Up,
            PointerType.Mouse,
            pointerId: 1,
            center,
            PointerButtons.Left,
            PointerButtons.None,
            KeyModifiers.None,
            TimeSpan.FromMilliseconds(20));
        handle.Window.SendPointer(in down);
        handle.Window.SendPointer(in up);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed record CapturedHttpRequest(
        string Uri,
        string? Authorization,
        string? AzureSubscriptionKey,
        string BodyText);

    private sealed class StubHttpMessageHandler(
        Func<CapturedHttpRequest, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;
            var azureKey = request.Headers.TryGetValues("Ocp-Apim-Subscription-Key", out var values)
                ? values.FirstOrDefault()
                : null;
            var captured = new CapturedHttpRequest(
                request.RequestUri?.AbsoluteUri ?? string.Empty,
                request.Headers.Authorization?.ToString(),
                azureKey,
                body);
            return await responder(captured, cancellationToken).ConfigureAwait(false);
        }
    }
}
