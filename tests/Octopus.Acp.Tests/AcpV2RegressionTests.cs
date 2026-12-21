using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;

namespace Octopus.Acp.Tests;

public class AcpV2RegressionTests
{
    [Fact]
    public void V2_initialize_with_capabilities_but_without_info_uses_v2_wire_format()
    {
        using var capabilitiesOnlyDoc = JsonDocument.Parse("""
            { "protocolVersion": 2, "capabilities": { "session": { "prompt": { "image": {} } } } }
            """);
        var capabilitiesOnly = AcpProtocolParser.ParseInitialize(capabilitiesOnlyDoc.RootElement);
        Assert.True(capabilitiesOnly.UsesV2WireFormat);
        Assert.True(capabilitiesOnly.AgentCapabilities.PromptCapabilities.Image);

        using var legacyShapedDoc = JsonDocument.Parse("""
            { "protocolVersion": 2, "agentInfo": { "name": "legacy", "version": "1" } }
            """);
        Assert.False(AcpProtocolParser.ParseInitialize(legacyShapedDoc.RootElement).UsesV2WireFormat);

        using var bareDoc = JsonDocument.Parse("""{ "protocolVersion": 2 }""");
        Assert.False(AcpProtocolParser.ParseInitialize(bareDoc.RootElement).UsesV2WireFormat);
    }

    [Fact]
    public void V2_permission_request_does_not_reintroduce_oversized_raw_input()
    {
        var oversized = new string('x', 4097);
        using var oversizedDoc = JsonDocument.Parse($$"""
            {
              "sessionId": "s1",
              "subject": {
                "type": "tool_call",
                "toolCall": {
                  "toolCallId": "write-big",
                  "kind": "edit",
                  "rawInput": { "path": "big.txt", "content": {{JsonSerializer.Serialize(oversized)}} }
                }
              },
              "options": [ { "optionId": "allow", "kind": "allow_once" } ]
            }
            """);
        var oversizedRequest = AcpProtocolParser.ParsePermissionRequest(
            oversizedDoc.RootElement,
            "perm-oversized",
            new CodexAdapterDialect(),
            v2: true);
        Assert.NotNull(oversizedRequest);
        Assert.Null(oversizedRequest.ToolCall.RawInput);

        using var smallDoc = JsonDocument.Parse("""
            {
              "sessionId": "s1",
              "subject": {
                "type": "tool_call",
                "toolCall": {
                  "toolCallId": "write-small",
                  "kind": "edit",
                  "rawInput": { "path": "small.txt", "content": "small" }
                }
              },
              "options": [ { "optionId": "allow", "kind": "allow_once" } ]
            }
            """);
        var smallRequest = AcpProtocolParser.ParsePermissionRequest(
            smallDoc.RootElement,
            "perm-small",
            new CodexAdapterDialect(),
            v2: true);
        Assert.NotNull(smallRequest);
        Assert.Equal("small", smallRequest.ToolCall.RawInput?.GetProperty("content").GetString());

        using var arrayArgsDoc = JsonDocument.Parse("""
            {
              "sessionId": "s1",
              "subject": {
                "type": "tool_call",
                "toolCall": {
                  "toolCallId": "run-args",
                  "kind": "execute",
                  "args": [ "one", "two" ]
                }
              },
              "options": [ { "optionId": "allow", "kind": "allow_once" } ]
            }
            """);
        var arrayArgsRequest = AcpProtocolParser.ParsePermissionRequest(
            arrayArgsDoc.RootElement,
            "perm-array-args",
            new CodexAdapterDialect(),
            v2: true);
        Assert.NotNull(arrayArgsRequest);
        Assert.Equal(JsonValueKind.Array, arrayArgsRequest.ToolCall.RawInput?.ValueKind);
        Assert.Equal(["one", "two"], arrayArgsRequest.ToolCall.RawInput!.Value.EnumerateArray().Select(e => e.GetString()!).ToArray());

        using var oversizedArrayArgsDoc = JsonDocument.Parse($$"""
            {
              "sessionId": "s1",
              "subject": {
                "type": "tool_call",
                "toolCall": {
                  "toolCallId": "run-big-args",
                  "kind": "execute",
                  "args": [ {{JsonSerializer.Serialize(oversized)}} ]
                }
              },
              "options": [ { "optionId": "allow", "kind": "allow_once" } ]
            }
            """);
        var oversizedArrayRequest = AcpProtocolParser.ParsePermissionRequest(
            oversizedArrayArgsDoc.RootElement,
            "perm-oversized-array",
            new CodexAdapterDialect(),
            v2: true);
        Assert.NotNull(oversizedArrayRequest);
        Assert.Null(oversizedArrayRequest.ToolCall.RawInput);

        using var structuredObjectDoc = JsonDocument.Parse("""
            {
              "sessionId": "s1",
              "subject": {
                "type": "tool_call",
                "toolCall": {
                  "toolCallId": "run-argv",
                  "kind": "execute",
                  "rawInput": { "argv": [ "one", "two" ] }
                }
              },
              "options": [ { "optionId": "allow", "kind": "allow_once" } ]
            }
            """);
        var structuredObjectRequest = AcpProtocolParser.ParsePermissionRequest(
            structuredObjectDoc.RootElement,
            "perm-structured-obj",
            new CodexAdapterDialect(),
            v2: true);
        Assert.NotNull(structuredObjectRequest);
        Assert.NotNull(structuredObjectRequest.ToolCall.RawInput);
        Assert.Equal(["one", "two"], structuredObjectRequest.ToolCall.RawInput.Value.GetProperty("argv").EnumerateArray().Select(e => e.GetString()!).ToArray());

        using var structuredArrayDoc = JsonDocument.Parse("""
            {
              "sessionId": "s1",
              "subject": {
                "type": "tool_call",
                "toolCall": {
                  "toolCallId": "run-nested",
                  "kind": "execute",
                  "args": [ [ "one" ], { "flag": true } ]
                }
              },
              "options": [ { "optionId": "allow", "kind": "allow_once" } ]
            }
            """);
        var structuredArrayRequest = AcpProtocolParser.ParsePermissionRequest(
            structuredArrayDoc.RootElement,
            "perm-structured-arr",
            new CodexAdapterDialect(),
            v2: true);
        Assert.NotNull(structuredArrayRequest);
        Assert.Equal(JsonValueKind.Array, structuredArrayRequest.ToolCall.RawInput?.ValueKind);
        Assert.True(structuredArrayRequest.ToolCall.RawInput!.Value[1].GetProperty("flag").GetBoolean());

        var oversizedNumber = new string('9', 4097);
        using var oversizedNumberArrayDoc = JsonDocument.Parse($$"""
            {
              "sessionId": "s1",
              "subject": {
                "type": "tool_call",
                "toolCall": {
                  "toolCallId": "run-big-num",
                  "kind": "execute",
                  "args": [ {{oversizedNumber}} ]
                }
              },
              "options": [ { "optionId": "allow", "kind": "allow_once" } ]
            }
            """);
        var oversizedNumberArrayRequest = AcpProtocolParser.ParsePermissionRequest(
            oversizedNumberArrayDoc.RootElement,
            "perm-oversized-num",
            new CodexAdapterDialect(),
            v2: true);
        Assert.NotNull(oversizedNumberArrayRequest);
        Assert.Null(oversizedNumberArrayRequest.ToolCall.RawInput);

        using var oversizedPropNameDoc = JsonDocument.Parse($$"""
            {
              "sessionId": "s1",
              "subject": {
                "type": "tool_call",
                "toolCall": {
                  "toolCallId": "run-big-key",
                  "kind": "execute",
                  "rawInput": { {{JsonSerializer.Serialize(oversized)}}: true }
                }
              },
              "options": [ { "optionId": "allow", "kind": "allow_once" } ]
            }
            """);
        var oversizedPropNameRequest = AcpProtocolParser.ParsePermissionRequest(
            oversizedPropNameDoc.RootElement,
            "perm-oversized-key",
            new CodexAdapterDialect(),
            v2: true);
        Assert.NotNull(oversizedPropNameRequest);
        Assert.Null(oversizedPropNameRequest.ToolCall.RawInput);
    }

    [Fact]
    public async Task Cancelled_v2_prompt_swallows_late_non_acp_fault_without_unobserved_exception()
    {
        var ct = TestContext.Current.CancellationToken;
        var unobserved = new ConcurrentQueue<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            unobserved.Enqueue(e.Exception);
            e.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await using var harness = await V2RuntimeHarness.StartAsync(ct);
            using var promptCts = new CancellationTokenSource();
            var prompt = harness.Runtime.PromptAsync("cancel me", cancellationToken: promptCts.Token);
            var request = await harness.ReadRequestAsync("session/prompt", ct);
            await harness.RespondAsync(request.Id, new JsonObject { ["messageId"] = "message-1" });
            await harness.EmitUpdateAsync("""{"sessionUpdate":"state_update","state":"running"}""");

            promptCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await prompt);

            // Fault the background v2 completion through the public DrainNotifications path with a non-AcpException.
            harness.Runtime.DrainNotifications(new InvalidOperationException("non-acp-late-fault-sentinel"));
            await Task.Delay(50, ct);

            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            Assert.DoesNotContain(unobserved, ex => ex.ToString().Contains("non-acp-late-fault-sentinel", StringComparison.Ordinal));
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact]
    public async Task DrainNotifications_wakes_a_v2_prompt_waiting_for_idle_with_the_drain_error()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);
        var prompt = harness.Runtime.PromptAsync("wait for idle", cancellationToken: ct);
        var request = await harness.ReadRequestAsync("session/prompt", ct);
        await harness.RespondAsync(request.Id, new JsonObject { ["messageId"] = "message-1" });
        await Task.Delay(100, ct);

        var drainError = new InvalidOperationException("drain requested by test");
        harness.Runtime.DrainNotifications(drainError);

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await prompt.WaitAsync(TimeSpan.FromSeconds(2), ct));
        Assert.Same(drainError, thrown);
    }

    [Fact]
    public async Task Late_turn1_suggestion_during_turn2_pre_send_settlement_is_not_marked_after_v2_idle()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);

        using var firstCts = new CancellationTokenSource();
        var firstPrompt = harness.Runtime.PromptAsync("first turn", cancellationToken: firstCts.Token);
        var firstRequest = await harness.ReadRequestAsync("session/prompt", ct);
        await harness.RespondAsync(firstRequest.Id, new JsonObject { ["messageId"] = "message-1" });
        await harness.EmitUpdateAsync("""{"sessionUpdate":"state_update","state":"running"}""");
        await Task.Delay(75, ct);
        firstCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await firstPrompt);

        var secondPrompt = harness.Runtime.PromptAsync("second turn", cancellationToken: ct);
        await WaitUntilAsync(
            () => harness.Events.OfType<AcpDiagnosticEvent>().Any(e => e.Message.Contains("Waiting for previous cancelled prompt", StringComparison.Ordinal)),
            ct);

        await harness.EmitUpdatesAtomicAsync(
            """{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}""",
            """{"sessionUpdate":"prompt_suggestions_update","suggestions":[{"prompt":[{"type":"text","text":"stale turn-one suggestion"}]}]}""");

        await WaitUntilAsync(
            () => harness.Events.OfType<AcpPromptSuggestionsUpdatedEvent>().Any(e => e.Suggestions.Contains("stale turn-one suggestion")),
            ct);
        var stale = harness.Events.OfType<AcpPromptSuggestionsUpdatedEvent>().Single(e => e.Suggestions.Contains("stale turn-one suggestion"));
        Assert.False(stale.AfterV2Idle);

        var secondRequest = await harness.ReadRequestAsync("session/prompt", ct);
        await harness.RespondAsync(secondRequest.Id, new JsonObject { ["messageId"] = "message-2" });
        await harness.EmitUpdateAsync("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}""");
        var secondResult = await secondPrompt.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("end_turn", secondResult.StopReason);
    }

    [Fact]
    public async Task Codex_v2_terminal_output_preserves_split_multibyte_text_resets_snapshots_and_flushes_at_exit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);
        var cjk = Encoding.UTF8.GetBytes("你");
        var emoji = Encoding.UTF8.GetBytes("😀");

        await harness.EmitUpdateAsync($$"""{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"{{Convert.ToBase64String(cjk[..1])}}"}""");
        await harness.EmitUpdateAsync($$"""{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"{{Convert.ToBase64String(cjk[1..])}}"}""");
        await harness.EmitUpdateAsync($$"""{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"{{Convert.ToBase64String(emoji[..2])}}"}""");
        await harness.EmitUpdateAsync($$"""{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"{{Convert.ToBase64String(emoji[2..])}}"}""");

        await harness.EmitUpdateAsync($$"""{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"{{Convert.ToBase64String(cjk[..2])}}"}""");
        var resetData = Convert.ToBase64String("reset"u8.ToArray());
        await harness.EmitUpdateAsync($$"""{"sessionUpdate":"terminal_update","terminalId":"shell","output":{"data":"{{resetData}}" } }""");
        await harness.EmitUpdateAsync("""{"sessionUpdate":"terminal_update","terminalId":"shell","output":{"data":""}}""");

        await harness.EmitUpdateAsync($$"""{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"{{Convert.ToBase64String(cjk[..1])}}"}""");
        await harness.EmitUpdateAsync("""{"sessionUpdate":"terminal_update","terminalId":"shell","exitStatus":{"exitCode":0}}""");

        await WaitUntilAsync(
            () => harness.Events.OfType<AcpToolCallEvent>().Any(e => e.IsTerminalOutput && e.Update.ExitCode == 0),
            ct);
        var terminalUpdates = harness.Events.OfType<AcpToolCallEvent>()
            .Where(e => e.IsTerminalOutput && e.Update.ToolCallId == "shell")
            .Select(e => e.Update)
            .ToArray();
        Assert.Equal(["reset", ""], terminalUpdates.Where(u => u.Stdout is not null).Select(u => u.Stdout!).ToArray());
        Assert.Equal(["你", "😀", "\uFFFD"], terminalUpdates.Where(u => u.StdoutDelta is not null).Select(u => u.StdoutDelta!).ToArray());
        var exit = Assert.Single(terminalUpdates, u => u.ExitCode == 0);
        Assert.Null(exit.Stdout);
        Assert.Equal("\uFFFD", exit.StdoutDelta);
    }

    [Fact]
    public void V2_multi_file_git_patch_is_split_and_matched_to_each_change_by_normalized_path()
    {
        const string textSection = """
            diff --git a/src/text.txt b/src/text.txt
            --- a/src/text.txt
            +++ b/src/text.txt
            @@ -1 +1 @@
            -old
            +new

            """;
        const string binarySection = """
            diff --git a/assets/logo.png b/assets/logo.png
            index 1111111..2222222 100644
            Binary files a/assets/logo.png and b/assets/logo.png differ

            """;
        const string unicodeSection = """
            diff --git "a/src/\346\274\242\345\255\227 new.txt" "b/src/\346\274\242\345\255\227 new.txt"
            --- "a/src/\346\274\242\345\255\227 new.txt"
            +++ "b/src/\346\274\242\345\255\227 new.txt"
            @@ -1 +1 @@
            -before
            +after

            """;
        var patch = textSection + binarySection + unicodeSection;
        var diffs = ParseDiffs(
            """
            [
              { "operation": "modify", "path": "/repo/src/text.txt" },
              { "operation": "modify", "path": "assets/logo.png" },
              { "operation": "modify", "path": "/repo/src/漢字 new.txt" }
            ]
            """,
            patch);

        Assert.Equal(3, diffs.Count);
        Assert.Equal(textSection, diffs[0].GitPatch);
        Assert.Equal(binarySection, diffs[1].GitPatch);
        Assert.Equal(unicodeSection, diffs[2].GitPatch);
    }

    [Fact]
    public void V2_multi_file_git_patch_positional_fallback_uses_only_remaining_unmatched_sections()
    {
        const string firstSection = """
            diff --git a/actual-one.txt b/actual-one.txt
            --- a/actual-one.txt
            +++ b/actual-one.txt
            @@ -1 +1 @@
            -one
            +uno

            """;
        const string secondSection = """
            diff --git a/actual-two.txt b/actual-two.txt
            --- a/actual-two.txt
            +++ b/actual-two.txt
            @@ -1 +1 @@
            -two
            +dos

            """;
        var diffs = ParseDiffs(
            """
            [
              { "operation": "modify", "path": "fallback-one.txt" },
              { "operation": "modify", "path": "actual-two.txt" }
            ]
            """,
            firstSection + secondSection);

        Assert.Equal(firstSection, diffs[0].GitPatch);
        Assert.Equal(secondSection, diffs[1].GitPatch);
    }

    [Fact]
    public void V2_headerless_git_patch_keeps_the_existing_first_change_fallback()
    {
        const string patch = "@@ -1 +1 @@\n-before\n+after\n";
        var diffs = ParseDiffs(
            """
            [
              { "operation": "modify", "path": "notes.txt" },
              { "operation": "modify", "path": "other.txt" }
            ]
            """,
            patch);

        Assert.Equal(patch, diffs[0].GitPatch);
        Assert.Null(diffs[1].GitPatch);
    }

    [Fact]
    public void V2_multi_file_git_patch_ignores_hunk_lines_and_matches_windows_absolute_paths()
    {
        const string firstSection = """
            diff --git a/src/A.cs b/src/A.cs
            --- a/src/A.cs
            +++ b/src/A.cs
            @@ -1 +1,2 @@
             existing
            +++ b/src/B.cs

            """;
        const string secondSection = """
            diff --git a/src/B.cs b/src/B.cs
            --- a/src/B.cs
            +++ b/src/B.cs
            @@ -1 +1 @@
            -old
            +new

            """;
        var diffs = ParseDiffs(
            """
            [
              { "operation": "modify", "path": "C:\\repo\\src\\B.cs" },
              { "operation": "modify", "path": "C:\\repo\\src\\A.cs" }
            ]
            """,
            firstSection + secondSection);

        Assert.Equal(secondSection, diffs[0].GitPatch);
        Assert.Equal(firstSection, diffs[1].GitPatch);
    }

    [Fact]
    public void V2_multi_file_git_patch_prefers_longest_suffix_preserves_rename_a_dir_and_decodes_surrogate_pairs()
    {
        // 1) Longest suffix match wins so shorter "index.ts" does not steal "C:\repo\src\index.ts" from "src/index.ts".
        const string rootIndexSection = """
            diff --git a/index.ts b/index.ts
            --- a/index.ts
            +++ b/index.ts
            @@ -1 +1 @@
            -root-old
            +root-new

            """;
        const string nestedIndexSection = """
            diff --git a/src/index.ts b/src/index.ts
            --- a/src/index.ts
            +++ b/src/index.ts
            @@ -1 +1 @@
            -nested-old
            +nested-new

            """;
        var suffixDiffs = ParseDiffs(
            """
            [
              { "operation": "modify", "path": "C:\\repo\\src\\index.ts" },
              { "operation": "modify", "path": "C:\\repo\\index.ts" }
            ]
            """,
            rootIndexSection + nestedIndexSection);
        Assert.Equal(nestedIndexSection, suffixDiffs[0].GitPatch);
        Assert.Equal(rootIndexSection, suffixDiffs[1].GitPatch);

        // 2) Pure rename to literal "a/new.txt" must not strip "a/" and collide with separate "new.txt".
        const string renameSection = """
            diff --git a/old.txt b/a/new.txt
            similarity index 100%
            rename from old.txt
            rename to a/new.txt

            """;
        const string addSection = """
            diff --git a/new.txt b/new.txt
            new file mode 100644
            --- /dev/null
            +++ b/new.txt
            @@ -0,0 +1 @@
            +added

            """;
        var renameDiffs = ParseDiffs(
            """
            [
              { "operation": "add", "path": "new.txt" },
              { "operation": "move", "path": "a/new.txt" }
            ]
            """,
            renameSection + addSection);
        Assert.Equal(addSection, renameDiffs[0].GitPatch);
        Assert.Equal(renameSection, renameDiffs[1].GitPatch);

        // 3) C-quoted paths containing literal UTF-16 surrogate pairs (emoji) + escapes must decode intact.
        const string grinSection = """
            diff --git "a/😀\tname.txt" "b/😀\tname.txt"
            --- "a/😀\tname.txt"
            +++ "b/😀\tname.txt"
            @@ -1 +1 @@
            -grin-old
            +grin-new

            """;
        const string rocketSection = """
            diff --git "a/🚀\tname.txt" "b/🚀\tname.txt"
            --- "a/🚀\tname.txt"
            +++ "b/🚀\tname.txt"
            @@ -1 +1 @@
            -rocket-old
            +rocket-new

            """;
        var emojiDiffs = ParseDiffs(
            """
            [
              { "operation": "modify", "path": "🚀\tname.txt" },
              { "operation": "modify", "path": "😀\tname.txt" }
            ]
            """,
            grinSection + rocketSection);
        Assert.Equal(rocketSection, emojiDiffs[0].GitPatch);
        Assert.Equal(grinSection, emojiDiffs[1].GitPatch);
    }

    [Fact]
    public async Task Codex_v2_subagent_updates_and_child_session_events_do_not_clobber_root_session_or_end_root_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);

        const string childSessionId = "v2-session:subagent:child-thread-1";

        // Establish root session config options first.
        await harness.EmitUpdateAsync(
            """
            {
              "sessionUpdate": "config_option_update",
              "configOptions": [
                {
                  "id": "model",
                  "name": "Model",
                  "category": "model",
                  "type": "select",
                  "currentValue": "gpt-6-astra",
                  "options": [
                    { "value": "gpt-6-astra", "name": "6 Astra" },
                    { "value": "gpt-5.6-luna", "name": "5.6 Luna" }
                  ]
                }
              ]
            }
            """);
        await WaitUntilAsync(() => harness.Runtime.ConfigOptions.Count == 1, ct);

        var promptTask = harness.Runtime.PromptAsync("Delegate to subagent", cancellationToken: ct);
        var promptReq = await harness.ReadRequestAsync("session/prompt", ct);
        await harness.RespondAsync(promptReq.Id, new JsonObject { ["messageId"] = "msg-root-user" });

        // Root starts running, announces a subagent via ACP v2 subagent_update, and sends a session_message.
        await harness.EmitUpdateAsync("""{ "sessionUpdate": "state_update", "state": "running" }""");
        await harness.EmitUpdateAsync(
            $$"""
            {
              "sessionUpdate": "subagent_update",
              "sessionId": "{{childSessionId}}",
              "title": "Explorer",
              "description": "explorer",
              "capabilities": { "cancel": {} },
              "state": { "state": "running" }
            }
            """);
        await harness.EmitUpdateAsync(
            $$"""
            {
              "sessionUpdate": "session_message",
              "messageId": "call_spawn:to:child-thread-1",
              "senderSessionId": "v2-session",
              "recipientSessionId": "{{childSessionId}}",
              "content": [{ "type": "text", "text": "Inspect the parser" }]
            }
            """);

        // Child session emits its own config_option_update, text chunk, tool call, and idle state_update.
        await harness.EmitUpdateForSessionAsync(
            childSessionId,
            """
            {
              "sessionUpdate": "config_option_update",
              "configOptions": [
                {
                  "id": "model",
                  "name": "Model",
                  "category": "model",
                  "type": "select",
                  "currentValue": "gpt-5.6-luna",
                  "options": [{ "value": "gpt-5.6-luna", "name": "5.6 Luna" }]
                }
              ]
            }
            """);
        await harness.EmitUpdateForSessionAsync(
            childSessionId,
            """{ "sessionUpdate": "agent_message_chunk", "messageId": "child-msg-1", "content": { "type": "text", "text": "Child-only output" } }""");
        await harness.EmitUpdateForSessionAsync(
            childSessionId,
            """{ "sessionUpdate": "state_update", "state": "idle", "stopReason": "end_turn" }""");

        await WaitUntilAsync(
            () => harness.Events.OfType<AcpSubagentUpdatedEvent>().Any(e => e.Update.ChildSessionId == childSessionId && e.Update.State == "idle"),
            ct);

        // Child's idle state MUST NOT settle the root turn, and child's config options MUST NOT overwrite root's model.
        Assert.False(promptTask.IsCompleted);
        var rootModelOption = Assert.Single(harness.Runtime.ConfigOptions);
        Assert.Equal("gpt-6-astra", rootModelOption.CurrentValue);
        Assert.Equal(2, rootModelOption.Options.Count);

        var subEvents = harness.Events.OfType<AcpSubagentUpdatedEvent>().ToList();
        Assert.Contains(subEvents, e => e.Update.ChildSessionId == childSessionId && e.Update.Title == "Explorer" && e.Update.CanCancel == true);
        Assert.Contains(subEvents, e => e.Update.ChildSessionId == childSessionId && e.Update.State == "idle" && e.Update.StopReason == "end_turn");

        var sessionMsg = Assert.Single(harness.Events.OfType<AcpSessionMessageEvent>());
        Assert.Equal(childSessionId, sessionMsg.Message.RecipientSessionId);
        Assert.Equal("Inspect the parser", sessionMsg.Message.Text);

        var childText = Assert.Single(harness.Events.OfType<AcpTextDeltaEvent>(), e => e.SessionId == childSessionId);
        Assert.Equal("Child-only output", childText.Text);

        // Now complete the root turn.
        await harness.EmitUpdateAsync("""{ "sessionUpdate": "agent_message_chunk", "messageId": "root-msg-1", "content": { "type": "text", "text": "Parent final answer" } }""");
        await harness.EmitUpdateAsync("""{ "sessionUpdate": "state_update", "state": "idle", "stopReason": "end_turn" }""");

        var result = await promptTask;
        Assert.Equal("end_turn", result.StopReason);
    }

    private static List<AcpToolDiff> ParseDiffs(string changesJson, string patch)
    {
        var update = new JsonObject
        {
            ["toolCallId"] = "edit",
            ["kind"] = "edit",
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "diff",
                    ["changes"] = JsonNode.Parse(changesJson),
                    ["patch"] = new JsonObject
                    {
                        ["format"] = "git_patch",
                        ["text"] = patch,
                    },
                },
            },
        };
        using var doc = JsonDocument.Parse(update.ToJsonString());
        return AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, new CodexAdapterDialect()).Diffs;
    }

    [Fact]
    public async Task V2_codex_initialize_advertises_session_notices_and_parses_notice_updates()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);

        Assert.True(harness.InitializeParams.HasValue);
        var caps = harness.InitializeParams.Value.GetProperty("capabilities");
        Assert.Equal(JsonValueKind.Object, caps.GetProperty("session").GetProperty("notices").ValueKind);

        await harness.EmitUpdateAsync("""
            {
              "sessionUpdate": "notice",
              "severity": "warning",
              "title": "Configuration warning",
              "description": "Deprecated model alias in config.toml"
            }
            """);

        await WaitUntilAsync(() => harness.Events.OfType<AcpSessionNoticeEvent>().Any(), ct);
        var noticeEvt = Assert.Single(harness.Events.OfType<AcpSessionNoticeEvent>());
        Assert.Equal("warning", noticeEvt.Notice.Severity);
        Assert.Equal("Configuration warning", noticeEvt.Notice.Title);
        Assert.Equal("Deprecated model alias in config.toml", noticeEvt.Notice.Description);
        Assert.False(noticeEvt.Notice.WillRetry);
    }

    [Fact]
    public async Task V2_codex_session_info_update_surfaces_retry_and_system_errors_without_reemitting_merged_snapshots()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);

        // 1. Codex emits a retrying error via session_info_update._meta.codex.error.
        await harness.EmitUpdateAsync("""
            {
              "sessionUpdate": "session_info_update",
              "_meta": {
                "codex": {
                  "error": {
                    "message": "Reconnecting... 1/5 (stream disconnected)",
                    "codexErrorInfo": "other",
                    "additionalDetails": "upstream closed connection",
                    "turnId": "turn-1",
                    "willRetry": true
                  }
                }
              }
            }
            """);

        // 2. Subsequent merged patch (e.g. threadStatus active) carries the exact same error object — must NOT duplicate.
        await harness.EmitUpdateAsync("""
            {
              "sessionUpdate": "session_info_update",
              "_meta": {
                "codex": {
                  "error": {
                    "message": "Reconnecting... 1/5 (stream disconnected)",
                    "codexErrorInfo": "other",
                    "additionalDetails": "upstream closed connection",
                    "turnId": "turn-1",
                    "willRetry": true
                  },
                  "threadStatus": { "type": "active" }
                }
              }
            }
            """);

        // 3. Retry attempt 2 changes the message — MUST emit a new notice.
        await harness.EmitUpdateAsync("""
            {
              "sessionUpdate": "session_info_update",
              "_meta": {
                "codex": {
                  "error": {
                    "message": "Reconnecting... 2/5 (stream disconnected)",
                    "codexErrorInfo": "other",
                    "additionalDetails": "upstream closed connection",
                    "turnId": "turn-1",
                    "willRetry": true
                  },
                  "threadStatus": { "type": "systemError" }
                }
              }
            }
            """);

        await WaitUntilAsync(() => harness.Events.OfType<AcpSessionNoticeEvent>().Count() >= 3, ct);
        var notices = harness.Events.OfType<AcpSessionNoticeEvent>().Select(e => e.Notice).ToList();
        Assert.Equal(3, notices.Count);

        Assert.Equal("warning", notices[0].Severity);
        Assert.True(notices[0].WillRetry);
        Assert.Equal("Reconnecting... 1/5 (stream disconnected)", notices[0].Title);
        Assert.Equal("upstream closed connection", notices[0].Description);

        Assert.Equal("warning", notices[1].Severity);
        Assert.True(notices[1].WillRetry);
        Assert.Equal("Reconnecting... 2/5 (stream disconnected)", notices[1].Title);

        Assert.Equal("error", notices[2].Severity);
        Assert.Equal("systemError", notices[2].Code);
        Assert.Contains("system error", notices[2].Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task V2_unowned_state_update_error_emits_session_error_notice()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);

        await harness.EmitUpdateAsync("""
            {
              "sessionUpdate": "state_update",
              "state": "idle",
              "stopReason": "error",
              "error": {
                "code": -32603,
                "message": "Internal error",
                "data": { "message": "Usage limit exceeded for this workspace." }
              }
            }
            """);

        await WaitUntilAsync(() => harness.Events.OfType<AcpSessionNoticeEvent>().Any(), ct);
        var noticeEvt = Assert.Single(harness.Events.OfType<AcpSessionNoticeEvent>());
        Assert.Equal("error", noticeEvt.Notice.Severity);
        Assert.Equal("Usage limit exceeded for this workspace.", noticeEvt.Notice.Title);
    }

    [Fact]
    public async Task V2_prompt_error_enriches_internal_error_from_error_data()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);

        var promptTask = harness.Runtime.PromptAsync("hello", cancellationToken: ct);
        var request = await harness.ReadRequestAsync("session/prompt", ct);
        await harness.RespondAsync(request.Id, new JsonObject { ["messageId"] = "message-1" });
        await harness.EmitUpdateAsync("""{"sessionUpdate":"state_update","state":"running"}""");
        await harness.EmitUpdateAsync("""
            {
              "sessionUpdate": "state_update",
              "state": "idle",
              "stopReason": "error",
              "error": {
                "code": -32603,
                "message": "Internal error",
                "data": {
                  "additionalDetails": "You've hit your usage limit. Try again later.",
                  "codexErrorInfo": "usageLimitExceeded"
                }
              }
            }
            """);

        var ex = await Assert.ThrowsAsync<Octopus.Acp.Transport.AcpRpcException>(() => promptTask);
        Assert.Equal(-32603, ex.Code);
        Assert.Equal("You've hit your usage limit. Try again later.", ex.Message);
    }

    [Fact]
    public async Task V2_unowned_state_updates_and_tool_call_update_flag_are_emitted_with_metadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = await V2RuntimeHarness.StartAsync(ct);

        await harness.EmitUpdateAsync("""{"sessionUpdate":"state_update","state":"running"}""");
        await harness.EmitUpdateAsync("""{"sessionUpdate":"tool_call","toolCallId":"tc-1","kind":"read","title":"Read README","status":"in_progress"}""");
        await harness.EmitUpdateAsync("""{"sessionUpdate":"tool_call_update","toolCallId":"tc-1","status":"completed"}""");
        await harness.EmitUpdateAsync("""{"sessionUpdate":"state_update","state":"idle","stopReason":"end_turn"}""");

        await WaitUntilAsync(() => harness.Events.OfType<AcpSessionStateEvent>().Count() >= 2, ct);
        var stateEvents = harness.Events.OfType<AcpSessionStateEvent>().ToList();
        Assert.Equal("running", stateEvents[0].State);
        Assert.Null(stateEvents[0].StopReason);
        Assert.Equal("idle", stateEvents[1].State);
        Assert.Equal("end_turn", stateEvents[1].StopReason);

        var toolEvents = harness.Events.OfType<AcpToolCallEvent>().ToList();
        Assert.Equal(2, toolEvents.Count);
        Assert.False(toolEvents[0].IsToolCallUpdate);
        Assert.True(toolEvents[1].IsToolCallUpdate);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                Assert.True(condition(), "Timed out waiting for condition.");
                return;
            }
            await Task.Delay(10, ct);
        }
    }

    private sealed record V2Request(long Id, string Method);

    private sealed class V2RuntimeHarness : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _clientToAgentServer;
        private readonly AnonymousPipeClientStream _clientToAgentClient;
        private readonly AnonymousPipeServerStream _agentToClientServer;
        private readonly AnonymousPipeClientStream _agentToClientClient;
        private readonly StreamReader _reader;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly CancellationTokenSource _serverStop = new();
        private readonly Channel<V2Request> _requests = Channel.CreateUnbounded<V2Request>();
        private readonly Task _serverTask;

        private V2RuntimeHarness()
        {
            _clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
            _clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, _clientToAgentServer.ClientSafePipeHandle);
            _agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
            _agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, _agentToClientServer.ClientSafePipeHandle);
            _reader = new StreamReader(_clientToAgentServer, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            _writer = new StreamWriter(_agentToClientServer, new UTF8Encoding(false), bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
            Runtime = new AcpSessionRuntime(
                _agentToClientClient,
                _clientToAgentClient,
                new AcpSessionRuntimeOptions
                {
                    Dialect = new CodexAdapterDialect(),
                    PreferredProtocolVersion = 2,
                });
            Runtime.EventReceived += Events.Enqueue;
            _serverTask = Task.Run(ServerLoopAsync);
        }

        public AcpSessionRuntime Runtime { get; }
        public ConcurrentQueue<AcpRuntimeEvent> Events { get; } = new();
        public JsonElement? InitializeParams { get; private set; }

        public static async Task<V2RuntimeHarness> StartAsync(CancellationToken ct)
        {
            var harness = new V2RuntimeHarness();
            var initialized = await harness.Runtime.InitializeAsync(ct);
            Assert.True(initialized.UsesV2WireFormat);
            var started = await harness.Runtime.StartSessionAsync("/tmp/acp-v2-regression", cancellationToken: ct);
            Assert.Equal("v2-session", started.SessionId);
            return harness;
        }

        public async Task<V2Request> ReadRequestAsync(string method, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var request = await _requests.Reader.ReadAsync(timeout.Token);
            Assert.Equal(method, request.Method);
            return request;
        }

        public Task RespondAsync(long id, JsonNode result) => WriteJsonAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        });

        public Task EmitUpdateAsync(string updateJson) => EmitUpdatesAtomicAsync(updateJson);

        public Task EmitUpdateForSessionAsync(string sessionId, string updateJson) => WriteJsonAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
                ["sessionId"] = sessionId,
                ["update"] = JsonNode.Parse(updateJson),
            },
        });

        public async Task EmitUpdatesAtomicAsync(params string[] updates)
        {
            var lines = updates.Select(update => new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = "v2-session",
                    ["update"] = JsonNode.Parse(update),
                },
            }.ToJsonString()).ToArray();
            await _writeGate.WaitAsync();
            try
            {
                await _writer.WriteAsync(string.Concat(lines.Select(line => line + "\n")));
                await _writer.FlushAsync();
            }
            finally
            {
                _writeGate.Release();
            }
        }

        private async Task ServerLoopAsync()
        {
            try
            {
                while (!_serverStop.IsCancellationRequested)
                {
                    var line = await _reader.ReadLineAsync(_serverStop.Token);
                    if (line is null) return;
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("method", out var methodElement) || !root.TryGetProperty("id", out var idElement))
                    {
                        continue;
                    }
                    var method = methodElement.GetString();
                    var id = idElement.GetInt64();
                    if (method == "initialize")
                    {
                        if (root.TryGetProperty("params", out var initParams))
                        {
                            InitializeParams = initParams.Clone();
                        }
                        await WriteJsonAsync(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["result"] = new JsonObject
                            {
                                ["protocolVersion"] = 2,
                                ["info"] = new JsonObject { ["name"] = "codex-acp", ["version"] = "test" },
                                ["capabilities"] = new JsonObject
                                {
                                    ["session"] = new JsonObject
                                    {
                                        ["prompt"] = new JsonObject { ["image"] = new JsonObject() },
                                    },
                                },
                            },
                        });
                    }
                    else if (method == "session/new")
                    {
                        await WriteJsonAsync(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["result"] = new JsonObject { ["sessionId"] = "v2-session" },
                        });
                    }
                    else
                    {
                        _requests.Writer.TryWrite(new V2Request(id, method ?? ""));
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private async Task WriteJsonAsync(JsonObject node)
        {
            await _writeGate.WaitAsync();
            try
            {
                await _writer.WriteLineAsync(node.ToJsonString());
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync();
            _serverStop.Cancel();
            try { await _serverTask.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            _reader.Dispose();
            _writer.Dispose();
            _clientToAgentClient.Dispose();
            _clientToAgentServer.Dispose();
            _agentToClientClient.Dispose();
            _agentToClientServer.Dispose();
            _serverStop.Dispose();
            _writeGate.Dispose();
        }
    }
}
