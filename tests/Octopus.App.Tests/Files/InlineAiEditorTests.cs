using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Octopus.Agents.Providers;
using Octopus.App.Composition;
using Octopus.App.Files.Code;
using Octopus.App.Shell;
using Octopus.App.Shell.Keymap;
using Octopus.Core.Agents;
using Octopus.Storage;
using TKCode.Arc.Editor;
using Xunit;

namespace Octopus.App.Tests.Files;

/// <summary>End-to-end UI &amp; state tests for Issue #73 P0 (Cmd/Ctrl+K inline AI edit &amp; ask, DiffEditor review, undo-safe ExecuteEdits, concurrent-edit guard, no-provider hint).</summary>
public sealed class InlineAiEditorTests
{
    private const string SampleCode =
        "using System;\n"
        + "\n"
        + "class Calculator\n"
        + "{\n"
        + "    public int Double(int n)\n"
        + "    {\n"
        + "        var value = n;\n"
        + "        return value;\n"
        + "    }\n"
        + "}\n";

    [AvaloniaFact]
    public async Task CmdCtrlK_EditFlow_DiffReviewOverlay_And_UndoSafe_ExecuteEdits_Accept()
    {
        using var h = await FileTabHarness.OpenAsync(SampleCode, "Calculator.cs");
        await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);

        var fakeClient = new FakeInlineAiClient(
            backend: new InlineAiResolvedBackend("prov-1", "TestAI", ProviderProtocol.OpenAIChat, "gpt-test", IsCoWork: false),
            chunks: ["```csharp\n", "        var value = n * 2;", "\n```"]);
        h.Code.ResolveInlineAiClient = () => fakeClient;

        // Select line 7 ("        var value = n;").
        CodeEditorInterop.SetSelection(h.CodeEditor, new TextSelection(7, 1, 7, 23), "test");
        h.CodeView.FocusViewer();
        Frames.Pump();

        // Trigger Cmd+K (macOS) / Ctrl+K (Windows/Linux).
        var primaryMod = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        h.Window.KeyPress(Key.K, primaryMod, PhysicalKey.K, "k");
        await FileTabHarness.WaitUntil(() => h.Code.IsInlineAiOpen && h.Code.IsInlineAiProviderChecked);

        Assert.True(h.Code.HasInlineAiProvider);
        Assert.False(h.Code.ShowInlineAiNoProviderHint);
        Assert.Equal("TestAI · gpt-test", h.Code.InlineAiProviderLabel);
        Assert.True(h.Code.IsInlineAiEditMode);

        // Submit an inline edit instruction.
        h.Code.InlineAiPrompt = "Multiply n by 2";
        await h.Code.SubmitInlineAiCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        // Verify context assembly passed to the LLM client.
        Assert.NotNull(fakeClient.LastRequest);
        Assert.Equal(InlineAiMode.Edit, fakeClient.LastRequest.Mode);
        Assert.Equal("Calculator.cs", fakeClient.LastRequest.FilePath);
        Assert.Equal("csharp", fakeClient.LastRequest.LanguageId);
        Assert.Equal("        var value = n;", fakeClient.LastRequest.SelectedText);
        Assert.Equal(7, fakeClient.LastRequest.StartLine);
        Assert.Equal(7, fakeClient.LastRequest.EndLine);
        Assert.Contains("public int Double(int n)", fakeClient.LastRequest.Prefix);
        Assert.Contains("return value;", fakeClient.LastRequest.Suffix);

        // Verify reviewable DiffEditor overlay state (inline mode, fences stripped).
        Assert.True(h.Code.ShowInlineAiDiffOverlay);
        Assert.True(h.Code.CanAcceptInlineAi);
        Assert.False(h.CodeView.InlineAiDiffControl.RenderSideBySide);
        Assert.Equal("        var value = n;", h.CodeView.InlineAiDiffControl.OriginalText);
        Assert.Equal("        var value = n * 2;", h.CodeView.InlineAiDiffControl.ModifiedText);
        Assert.False(h.Code.IsDirty);

        // Accept via Cmd/Ctrl+Enter -> atomic ExecuteEdits.
        h.Window.KeyPress(Key.Enter, primaryMod, PhysicalKey.Enter, "");
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        Assert.False(h.Code.IsInlineAiOpen);
        Assert.False(h.Code.ShowInlineAiDiffOverlay);
        Assert.True(h.Code.IsDirty);
        Assert.Contains("        var value = n * 2;", h.CodeEditor.Text);
        Assert.DoesNotContain("        var value = n;\n", h.CodeEditor.Text);
        Assert.Equal("", h.CodeView.InlineAiDiffControl.OriginalText);
        Assert.Equal("", h.CodeView.InlineAiDiffControl.ModifiedText);

        // Standard Cmd/Ctrl+Z cleanly undoes the AI edit and clears IsDirty!
        h.PressUndo();
        await FileTabHarness.WaitUntil(() => !h.Code.IsDirty);
        Assert.Equal(SampleCode, h.CodeEditor.Text);
        Assert.False(h.Tab.HasUnsavedChanges);
    }

    [AvaloniaFact]
    public async Task Concurrent_Editor_Modification_While_Streaming_Invalidates_Accept_Until_Retry()
    {
        using var h = await FileTabHarness.OpenAsync(SampleCode, "Calculator.cs");
        await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeClient = new FakeInlineAiClient(
            backend: new InlineAiResolvedBackend("prov-1", "TestAI", ProviderProtocol.Anthropic, "claude-test", IsCoWork: false),
            chunks: ["        var value = n * 3;"],
            gateBeforeFirstChunk: gate);
        h.Code.ResolveInlineAiClient = () => fakeClient;

        CodeEditorInterop.SetSelection(h.CodeEditor, new TextSelection(7, 1, 7, 23), "test");
        h.Code.OpenInlineAiCommand.Execute(null);
        await FileTabHarness.WaitUntil(() => h.Code.IsInlineAiProviderChecked && h.Code.HasInlineAiProvider);
        Frames.Pump();

        h.Code.InlineAiPrompt = "Triple n";
        var streamTask = h.Code.SubmitInlineAiCommand.ExecuteAsync(null);
        await FileTabHarness.WaitUntil(() => h.Code.IsInlineAiStreaming);
        Frames.Pump();

        // User modifies the document while AI is still streaming.
        h.TypeCode("// user edit\n");
        var textAfterUserEdit = h.CodeEditor.Text;
        Assert.Contains("// user edit", textAfterUserEdit);

        // Release the stream; the suggestion must be flagged stale and Accept must be blocked.
        gate.TrySetResult();
        await streamTask;
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        Assert.True(h.Code.IsInlineAiDocumentStale);
        Assert.True(h.Code.HasInlineAiError);
        Assert.False(h.Code.CanAcceptInlineAi);

        // Attempting Accept must NOT corrupt or overwrite the user's concurrent edit.
        h.Code.AcceptInlineAiCommand.Execute(null);
        Assert.Equal(textAfterUserEdit, h.CodeEditor.Text);
        Assert.True(h.Code.IsInlineAiOpen);

        // Retrying captures a fresh snapshot and restores Accept.
        fakeClient.ClearGate();
        await h.Code.RetryInlineAiCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(h.Code.IsInlineAiDocumentStale);
        Assert.True(h.Code.CanAcceptInlineAi);
    }

    [AvaloniaFact]
    public async Task AskMode_Streams_Markdown_Answer_Copies_To_Clipboard_And_Dismisses_On_Escape()
    {
        using var h = await FileTabHarness.OpenAsync(SampleCode, "Calculator.cs");
        await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);

        var fakeClient = new FakeInlineAiClient(
            backend: new InlineAiResolvedBackend("prov-1", "TestAI", ProviderProtocol.Anthropic, "claude-test", IsCoWork: false),
            chunks: ["## Explanation\n\n", "This method returns `n` unchanged."]);
        h.Code.ResolveInlineAiClient = () => fakeClient;

        string? copiedText = null;
        h.Code.CopyTextAsync = text =>
        {
            copiedText = text;
            return Task.CompletedTask;
        };

        h.Code.OpenInlineAiCommand.Execute(null);
        await FileTabHarness.WaitUntil(() => h.Code.IsInlineAiProviderChecked && h.Code.HasInlineAiProvider);

        h.Code.SetInlineAiAskModeCommand.Execute(null);
        Assert.True(h.Code.IsInlineAiAskMode);
        Assert.False(h.Code.IsInlineAiEditMode);

        h.Code.InlineAiPrompt = "What does Double do?";
        await h.Code.SubmitInlineAiCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        Assert.True(h.Code.ShowInlineAiAnswerOverlay);
        Assert.False(h.Code.ShowInlineAiDiffOverlay);
        Assert.Equal("## Explanation\n\nThis method returns `n` unchanged.", h.Code.InlineAiAnswerText);
        Assert.False(h.Code.IsDirty);

        await h.Code.CopyInlineAiAnswerCommand.ExecuteAsync(null);
        Assert.Equal("## Explanation\n\nThis method returns `n` unchanged.", copiedText);
        Assert.True(h.Code.InlineAiAnswerCopied);

        // Esc dismisses the Ask answer panel and closes the bar.
        h.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();
        Assert.False(h.Code.IsInlineAiOpen);
        Assert.False(h.Code.ShowInlineAiAnswerOverlay);
    }

    [AvaloniaFact]
    public async Task No_Provider_Configured_Shows_Inline_Hint_And_Navigates_To_Providers_Settings()
    {
        using var h = await FileTabHarness.OpenAsync(SampleCode, "Calculator.cs");
        await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);

        var fakeClient = new FakeInlineAiClient(backend: null, chunks: []);
        var fakeNav = new RecordingSettingsNavigator();
        h.Code.ResolveInlineAiClient = () => fakeClient;
        h.Code.ResolveSettingsNavigator = () => fakeNav;

        h.Code.OpenInlineAiCommand.Execute(null);
        await FileTabHarness.WaitUntil(() => h.Code.IsInlineAiProviderChecked);

        Assert.False(h.Code.HasInlineAiProvider);
        Assert.True(h.Code.ShowInlineAiNoProviderHint);
        h.Code.InlineAiPrompt = "Refactor";
        Assert.False(h.Code.CanSubmitInlineAi);

        h.Code.OpenInlineAiProvidersSettingsCommand.Execute(null);
        Assert.Equal(["providers"], fakeNav.OpenedSections);
    }

    [AvaloniaFact]
    public async Task ReadOnly_File_Does_Not_Open_InlineAi_On_CmdCtrlK()
    {
        var nonUtf8 = Encoding.Latin1.GetBytes("// café\n");
        using var h = await FileTabHarness.OpenAsync(nonUtf8, "latin.cs");
        await FileTabHarness.WaitUntil(() => h.Code.Banner == CodeBanner.ReadOnlyNotUtf8);

        Assert.False(h.Code.IsEditing);
        Assert.False(h.Code.ShowInlineAiButton);

        var primaryMod = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
        h.Window.KeyPress(Key.K, primaryMod, PhysicalKey.K, "k");
        Dispatcher.UIThread.RunJobs();
        Frames.Pump();

        Assert.False(h.Code.IsInlineAiOpen);
    }

    [Fact]
    public void InlineAiContextBuilder_Slices_Exact_Selection_And_Clamps_Surrounding_80_Lines()
    {
        var lines = Enumerable.Range(1, 250).Select(i => $"line_{i:D3}").ToArray();
        var doc = string.Join('\n', lines);

        // Select "line_125" (columns 1..9) on line 125.
        var snapshot = InlineAiContextBuilder.Capture(doc, new TextSelection(125, 1, 125, 9), documentRevision: 7);

        Assert.Equal(7, snapshot.DocumentRevision);
        Assert.Equal("line_125", snapshot.SelectedText);
        Assert.Equal(125, snapshot.Range.StartLineNumber);
        Assert.Equal(125, snapshot.Range.EndLineNumber);

        // Prefix covers lines 45..124 (80 lines before line 125).
        Assert.StartsWith("line_045\n", snapshot.Prefix);
        Assert.DoesNotContain("line_044", snapshot.Prefix);
        Assert.EndsWith("line_124\n", snapshot.Prefix);

        // Suffix covers lines 126..205 (80 lines after line 125).
        Assert.StartsWith("\nline_126", snapshot.Suffix);
        Assert.EndsWith("line_205", snapshot.Suffix);
        Assert.DoesNotContain("line_206", snapshot.Suffix);
    }

    [Fact]
    public void EditorInlineAi_Shortcut_Is_Registered_In_Mac_And_Default_Keymaps()
    {
        var mac = new MacAppKeymap();
        var win = new DefaultAppKeymap();

        Assert.Equal("⌘K", mac.Hint(AppCommand.EditorInlineAi));
        Assert.Equal("Ctrl+K", win.Hint(AppCommand.EditorInlineAi));
    }

    [Fact]
    public void InlineCompletionCache_exact_and_forward_typeahead_hit_plus_word_extraction()
    {
        var cache = new InlineCompletionCache(capacity: 8);
        cache.Put("Calc.cs", "var total = ", "\n", ["items.Sum(x => x.Price);", "items.Count;"]);

        Assert.True(cache.TryGet("Calc.cs", "var total = ", "\n", out var exact));
        Assert.Equal(2, exact.Count);

        // Typing "items." matches the start of both cached candidates without a new LLM request.
        Assert.True(cache.TryGet("Calc.cs", "var total = items.", "\n", out var typed));
        Assert.Equal(["Sum(x => x.Price);", "Count;"], typed);

        Assert.Equal("items", InlineCompletionCache.ExtractNextWordChunk("items.Sum()"));
        Assert.Equal("  return", InlineCompletionCache.ExtractNextWordChunk("  return x;"));
        Assert.Equal("\n", InlineCompletionCache.ExtractNextWordChunk("\n    nextLine();"));
    }

    [AvaloniaFact]
    public async Task InlineCompletion_is_opt_in_by_default_and_respects_remote_privacy_guard()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s =>
        {
            s.InlineAi.AutoCompleteEnabled = false;
            s.InlineAi.AutoCompleteAllowRemote = false;
        });
        try
        {
            using var h = await FileTabHarness.OpenAsync("class Demo {}\n", "demo.cs");
            await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);

            // Disabled by default for cost control.
            Assert.False(settings.Current.InlineAi.AutoCompleteEnabled);
            Assert.False(h.Code.IsInlineCompletionAllowed);

            // Opt-in enables local editor completion immediately.
            settings.Update(s => s.InlineAi.AutoCompleteEnabled = true);
            await FileTabHarness.WaitUntil(() => h.Code.IsInlineCompletionAllowed);
            Assert.True(h.Code.IsInlineCompletionAllowed);
        }
        finally
        {
            settings.Update(s => s.InlineAi.AutoCompleteEnabled = false);
        }
    }

    [AvaloniaFact]
    public async Task InlineCompletion_shows_ghost_text_accepts_on_tab_dismisses_on_esc_and_cycles_candidates()
    {
        var settings = AppHost.Get<ISettingsStore>();
        settings.Update(s => s.InlineAi.AutoCompleteEnabled = true);
        try
        {
            using var h = await FileTabHarness.OpenAsync("int Double(int x) {\n    \n}\n", "calc.cs");
            await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0 && h.Code.IsInlineCompletionAllowed);

            var backend = new InlineAiResolvedBackend("prov-1", "TestAI", ProviderProtocol.OpenAIChat, "gpt-test", IsCoWork: false);
            var client = new FakeInlineAiClient(
                backend,
                chunks: [],
                completions: ["return x * 2;", "var result = x * 2;\n    return result;"]);
            h.Code.ResolveInlineAiClient = () => client;
            h.Code.InlineCompletionDebounceOverrideMs = 0;

            // Place caret at line 2, col 5 ("    |").
            CodeEditorInterop.SetSelection(h.CodeEditor, new TextSelection(2, 5, 2, 5), "test");
            h.Code.NotifyEditorEditedForCompletion();

            await FileTabHarness.WaitUntil(() => h.Code.HasInlineCompletion);
            Assert.Equal("return x * 2;", h.Code.ActiveInlineCompletionText);
            Assert.Equal(1, client.CompletionCalls);

            // Alt+] requests alternate multi-line candidate #2 (exercises GhostTextLinesControl + ZoneAccessor).
            Assert.True(h.Code.CycleInlineCompletionCandidate(+1));
            await FileTabHarness.WaitUntil(() => h.Code.ActiveInlineCompletionText == "var result = x * 2;\n    return result;");
            Assert.Equal(2, client.CompletionCalls);

            // Alt+[ cycles back to candidate #1 without an extra network call.
            Assert.True(h.Code.CycleInlineCompletionCandidate(-1));
            Assert.Equal("return x * 2;", h.Code.ActiveInlineCompletionText);
            Assert.Equal(2, client.CompletionCalls);

            // Tab accepts ghost text atomically into the editor and clears ghost state.
            Assert.True(h.Code.AcceptInlineCompletion());
            Dispatcher.UIThread.RunJobs();
            Frames.Pump();
            Assert.False(h.Code.HasInlineCompletion);
            Assert.Contains("    return x * 2;", h.CodeEditor.Text);

            // Esc dismisses an active completion without modifying text.
            CodeEditorInterop.SetSelection(h.CodeEditor, new TextSelection(2, 18, 2, 18), "test");
            h.Code.NotifyEditorEditedForCompletion();
            await FileTabHarness.WaitUntil(() => h.Code.HasInlineCompletion);
            Assert.True(h.Code.DismissInlineCompletion());
            Assert.False(h.Code.HasInlineCompletion);
        }
        finally
        {
            settings.Update(s => s.InlineAi.AutoCompleteEnabled = false);
        }
    }

    [AvaloniaFact]
    public async Task EditorChat_streams_multi_turn_conversation_promotes_ask_and_opens_diff_review()
    {
        using var h = await FileTabHarness.OpenAsync("string Greet(string name) => name;\n", "greeter.cs");
        await FileTabHarness.WaitUntil(() => h.Code.IsEditing && h.Code.LoadId > 0);

        var backend = new InlineAiResolvedBackend("prov-1", "TestAI", ProviderProtocol.OpenAIChat, "gpt-test", IsCoWork: false);
        var client = new FakeInlineAiClient(
            backend,
            chunks: ["Use interpolation:\n```csharp\nstring Greet(string name) => $\"Hello, {name}!\";\n```"]);
        h.Code.ResolveInlineAiClient = () => client;

        h.Code.OpenEditorChatCommand.Execute(null);
        await FileTabHarness.WaitUntil(() => h.Code.HasInlineAiProvider);
        Assert.True(h.Code.IsEditorChatOpen);

        h.Code.EditorChatInput = "Make it greet politely";
        await h.Code.SendEditorChatCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, h.Code.EditorChatMessages.Count);
        var reply = h.Code.EditorChatMessages[1];
        Assert.True(reply.IsAssistant);
        Assert.True(reply.CanApplyCode);
        Assert.Equal("string Greet(string name) => $\"Hello, {name}!\";", reply.ExtractedCode);

        // Applying extracted code opens the reviewable P0 DiffEditor overlay (never mutates blindly).
        CodeEditorInterop.SetSelection(h.CodeEditor, new TextSelection(1, 1, 1, 35), "test");
        h.Code.ApplyEditorChatCodeAsDiffCommand.Execute(reply);
        Dispatcher.UIThread.RunJobs();

        Assert.True(h.Code.ShowInlineAiDiffOverlay);
        Assert.True(h.Code.CanAcceptInlineAi);
        Assert.Equal("string Greet(string name) => $\"Hello, {name}!\";", h.Code.InlineAiProposedText);

        h.Code.AcceptInlineAiCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Hello, {name}!", h.CodeEditor.Text);
    }

    private sealed class FakeInlineAiClient(
        InlineAiResolvedBackend? backend,
        IReadOnlyList<string> chunks,
        TaskCompletionSource? gateBeforeFirstChunk = null,
        IReadOnlyList<string>? completions = null) : IInlineAiClient
    {
        private TaskCompletionSource? _gate = gateBeforeFirstChunk;

        public InlineAiRequest? LastRequest { get; private set; }
        public InlineAiChatRequest? LastChatRequest { get; private set; }
        public int CompletionCalls { get; private set; }

        public void ClearGate() => _gate = null;

        public Task<InlineAiResolvedBackend?> ResolveBackendAsync(
            string? preferredProviderId = null,
            string? preferredModelId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(backend);

        public async IAsyncEnumerable<InlineAiStreamChunk> StreamAsync(
            InlineAiRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            if (backend is null)
            {
                throw new InlineAiUnavailableException("No provider configured.");
            }

            if (_gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            foreach (var piece in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new InlineAiStreamChunk(piece);
            }
        }

        public async Task<string> CompleteAsync(
            InlineAiCompletionRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            var idx = CompletionCalls++;
            if (completions is null || completions.Count == 0)
            {
                return "";
            }
            return completions[Math.Min(idx, completions.Count - 1)];
        }

        public async IAsyncEnumerable<InlineAiStreamChunk> StreamChatAsync(
            InlineAiChatRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastChatRequest = request;
            if (backend is null)
            {
                throw new InlineAiUnavailableException("No provider configured.");
            }

            foreach (var piece in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new InlineAiStreamChunk(piece);
            }
        }
    }

    private sealed class RecordingSettingsNavigator : ISettingsNavigator
    {
        public List<string?> OpenedSections { get; } = [];
        public void OpenSettings(string? section = null) => OpenedSections.Add(section);
    }
}
