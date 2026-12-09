using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;

namespace Octopus.Acp.Tests;

public class AcpPromptSuggestionsTests
{
    [Fact]
    public async Task Codex_initialize_uses_the_matching_schema_and_advertises_suggestions_on_both_versions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new CodexAdapterDialect(),
                PreferredProtocolVersion = 2,
            });

        var observed = new List<JsonElement>();
        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            var firstLine = await reader.ReadLineAsync(ct);
            using (var firstDoc = JsonDocument.Parse(firstLine!))
            {
                var init = firstDoc.RootElement.GetProperty("params");
                observed.Add(init.Clone());
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = firstDoc.RootElement.GetProperty("id").GetInt32(),
                    ["error"] = new JsonObject
                    {
                        ["code"] = -32602,
                        ["message"] = "Unsupported protocolVersion: 2",
                    },
                }.ToJsonString());
            }

            var secondLine = await reader.ReadLineAsync(ct);
            using (var secondDoc = JsonDocument.Parse(secondLine!))
            {
                var init = secondDoc.RootElement.GetProperty("params");
                observed.Add(init.Clone());
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = secondDoc.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["agentInfo"] = new JsonObject { ["name"] = "codex-acp", ["version"] = "2.13.0" },
                    },
                }.ToJsonString());
            }
        }, ct);

        var result = await runtime.InitializeAsync(ct);
        await serverTask;

        Assert.Equal(1, result.ProtocolVersion);
        Assert.Equal([2, 1], observed.Select(x => x.GetProperty("protocolVersion").GetInt32()).ToArray());
        Assert.Equal("octopus", observed[0].GetProperty("info").GetProperty("name").GetString());
        Assert.False(observed[0].TryGetProperty("clientInfo", out _));
        Assert.False(observed[0].TryGetProperty("clientCapabilities", out _));
        Assert.Equal("octopus", observed[1].GetProperty("clientInfo").GetProperty("name").GetString());
        foreach (var caps in new[] { observed[0].GetProperty("capabilities"), observed[1].GetProperty("clientCapabilities") })
        {
            Assert.False(caps.TryGetProperty("promptSuggestions", out _));
            Assert.Equal(JsonValueKind.Object, caps.GetProperty("session").GetProperty("promptSuggestions").ValueKind);
            Assert.Equal(JsonValueKind.Object, caps.GetProperty("_meta").GetProperty("jetbrains").GetProperty("air").ValueKind);
        }
    }

    [Theory]
    [InlineData("end_turn")]
    [InlineData("cancelled")]
    [InlineData("error")]
    public async Task Codex_v2_parses_session_capabilities_and_waits_for_idle_after_prompt_insertion(string stopReason)
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);
        var permission = new TaskCompletionSource<AcpPermissionRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new AcpSessionRuntime(agentToClientClient, clientToAgentClient, new AcpSessionRuntimeOptions
        {
            Dialect = new CodexAdapterDialect(),
            OnPermissionRequest = (request, _) =>
            {
                permission.TrySetResult(request);
                return Task.FromResult<string?>("deny");
            },
        });
        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        runtime.EventReceived += events.Enqueue;
        var releaseIdle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };
            async Task ReplyAsync(string method, string result)
            {
                using var request = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
                Assert.Equal(method, request.RootElement.GetProperty("method").GetString());
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = request.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = JsonNode.Parse(result),
                }.ToJsonString());
            }
            Task UpdateAsync(string sessionId, string update) => writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject { ["sessionId"] = sessionId, ["update"] = JsonNode.Parse(update) },
            }.ToJsonString());

            await ReplyAsync("initialize", """{"protocolVersion":2,"info":{"name":"codex-acp","version":"2.13.0"},"capabilities":{"session":{"prompt":{"image":{}},"mcp":{"http":{}},"additionalDirectories":{}}},"authMethods":[{"type":"agent","methodId":"api-key","name":"API key"}]}""");
            await ReplyAsync("auth/login", "{}");
            await ReplyAsync("session/new", """{"sessionId":"codex-v2"}""");
            await ReplyAsync("session/prompt", """{"messageId":"inserted"}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"state_update","state":"running"}""");
            await writer.WriteLineAsync("""
                {"jsonrpc":"2.0","id":42,"method":"session/request_permission","params":{"sessionId":"codex-v2","title":"Run git status?","description":"Read-only workspace status","subject":{"type":"tool_call","toolCall":{"toolCallId":"check-status","kind":"execute","rawInput":{"command":"git status --short"}}},"options":[{"optionId":"deny","kind":"reject_once","name":"Deny"}]}}
                """);
            using (var reply = JsonDocument.Parse((await reader.ReadLineAsync(ct))!))
            {
                Assert.Equal(42, reply.RootElement.GetProperty("id").GetInt32());
                Assert.Equal("deny", reply.RootElement.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString());
            }
            await UpdateAsync("another-session", """{"sessionUpdate":"state_update","state":"idle","stopReason":"cancelled"}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"state_update","state":"idle"}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"tool_call","kind":"execute","toolCallId":"shell","content":[{"type":"terminal","terminalId":"shell"}]}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"terminal_update","terminalId":"shell","output":{"data":"b2xk"}}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"terminal_update","terminalId":"shell","output":{"data":""}}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"Zm9v"}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"terminal_output_chunk","terminalId":"shell","data":"YmFyCg=="}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"terminal_update","terminalId":"shell","exitStatus":{"exitCode":0}}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"tool_call_update","toolCallId":"edit","kind":"edit","content":[{"type":"diff","changes":[{"operation":"modify","path":"notes.txt"}],"patch":{"format":"git_patch","text":"@@ -1 +1 @@\n-before\n+after\n"}}]}""");
            await UpdateAsync("codex-v2", """{"sessionUpdate":"agent_message_chunk","messageId":"answer","content":{"type":"text","text":"reply before idle"}}""");
            await releaseIdle.Task.WaitAsync(ct);
            var idle = stopReason == "error"
                ? """{"sessionUpdate":"state_update","state":"idle","stopReason":"error","error":{"code":-32099,"message":"Model request failed"}}"""
                : $$$"""{"sessionUpdate":"state_update","state":"idle","stopReason":"{{{stopReason}}}","usage":{"totalTokens":7}}""";
            await UpdateAsync("codex-v2", idle);
            await UpdateAsync("codex-v2", """{"sessionUpdate":"session_info_update","_meta":{"promptSuggestions":{"suggestions":[{"text":"Run the tests"}]}}}""");
        }, ct);

        try
        {
            var initialized = await runtime.InitializeAsync(ct);
            Assert.Equal(2, initialized.ProtocolVersion);
            Assert.Equal("2.13.0", initialized.AgentInfo?.Version);
            Assert.True(initialized.AgentCapabilities.PromptCapabilities.Image);
            Assert.True(initialized.AgentCapabilities.McpCapabilities.Http);
            Assert.True(initialized.AgentCapabilities.SessionCapabilities.SupportsResume);
            Assert.Equal("api-key", Assert.Single(initialized.AuthMethods).Id);
            await runtime.AuthenticateAsync("api-key", cancellationToken: ct);
            await runtime.StartSessionAsync("/tmp/codex-v2", cancellationToken: ct);
            var prompt = runtime.PromptAsync("Hello", cancellationToken: ct);
            await WaitUntilAsync(() => events.OfType<AcpTextDeltaEvent>().Any(), ct);
            Assert.False(prompt.IsCompleted);
            var request = await permission.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal("check-status", request.ToolCall.ToolCallId);
            Assert.Equal("execute", request.ToolCall.Kind);
            Assert.Equal("git status --short", request.ToolCall.RawInput?.GetProperty("command").GetString());
            Assert.Equal("Run git status?", request.ToolCall.Title);
            Assert.Equal("Read-only workspace status", request.ActionDetail);
            var shellEvents = events.OfType<AcpToolCallEvent>().Select(e => e.Update).Where(u => u.ToolCallId == "shell").ToArray();
            Assert.Equal(["old", ""], shellEvents.Where(u => u.Stdout is not null).Select(u => u.Stdout));
            Assert.Equal(["foo", "bar\n"], shellEvents.Where(u => u.StdoutDelta is not null).Select(u => u.StdoutDelta));
            Assert.Equal(0, shellEvents[^1].ExitCode);
            var edit = Assert.Single(events.OfType<AcpToolCallEvent>().Select(e => e.Update), u => u.ToolCallId == "edit");
            var diff = Assert.Single(edit.Diffs);
            Assert.Equal("notes.txt", diff.Path);
            Assert.Equal("modify", diff.Operation);
            Assert.Equal("@@ -1 +1 @@\n-before\n+after\n", diff.GitPatch);

            releaseIdle.TrySetResult();
            if (stopReason == "error")
            {
                var error = await Assert.ThrowsAsync<AcpRpcException>(() => prompt.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(-32099, error.Code);
                Assert.Equal("Model request failed", error.Message);
            }
            else
            {
                var result = await prompt.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(stopReason, result.StopReason);
                Assert.Equal(7L, result.Usage?.TotalTokens);
            }
            await WaitUntilAsync(() => events.OfType<AcpPromptSuggestionsUpdatedEvent>().Any(), ct);
            var suggestion = Assert.Single(events.OfType<AcpPromptSuggestionsUpdatedEvent>());
            Assert.Equal(["Run the tests"], suggestion.Suggestions);
            Assert.True(suggestion.AfterV2Idle);
            await serverTask;
        }
        finally
        {
            releaseIdle.TrySetResult();
        }
    }

    [Fact]
    public async Task Session_runtime_emits_prompt_suggestions_for_standard_and_codex_meta_updates_without_clobbering_on_title_only_updates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var events = new ConcurrentQueue<AcpRuntimeEvent>();
        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new CodexAdapterDialect(),
                PreferredProtocolVersion = 2,
            });
        runtime.EventReceived += events.Enqueue;

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };
            async Task SendAsync(JsonNode node) => await writer.WriteLineAsync(node.ToJsonString());

            var initLine = await reader.ReadLineAsync(ct);
            using (var initDoc = JsonDocument.Parse(initLine!))
            {
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = initDoc.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject
                    {
                        ["protocolVersion"] = 2,
                        ["agentInfo"] = new JsonObject { ["name"] = "codex-acp", ["version"] = "2.13.0" },
                    },
                });
            }

            var newLine = await reader.ReadLineAsync(ct);
            using (var newDoc = JsonDocument.Parse(newLine!))
            {
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = newDoc.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = new JsonObject { ["sessionId"] = "codex-sess-1" },
                });
            }

            async Task SendUpdateAsync(JsonObject update)
            {
                await SendAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "session/update",
                    ["params"] = new JsonObject
                    {
                        ["sessionId"] = "codex-sess-1",
                        ["update"] = update,
                    },
                });
            }

            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "prompt_suggestions_update",
                ["suggestions"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "  refactor\n\n the\t tests  " },
                        },
                    },
                    new JsonObject
                    {
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "NO_PREDICTION" },
                        },
                    },
                    new JsonObject
                    {
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "{\"text\":\"raw json\"}" },
                        },
                    },
                    new JsonObject
                    {
                        ["prompt"] = new JsonArray
                        {
                            new JsonObject { ["type"] = "text", ["text"] = "   " },
                        },
                    },
                },
            });
            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["_meta"] = new JsonObject
                {
                    ["promptSuggestions"] = new JsonObject
                    {
                        ["suggestions"] = new JsonArray
                        {
                            new JsonObject { ["text"] = "explain the bugfix" },
                        },
                    },
                },
            });
            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["title"] = "Title-only update",
            });
            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["_meta"] = new JsonObject
                {
                    ["promptSuggestions"] = new JsonObject
                    {
                        ["suggestions"] = new JsonArray(),
                    },
                },
            });
            await SendUpdateAsync(new JsonObject
            {
                ["sessionUpdate"] = "session_info_update",
                ["title"] = "Prompt suggestions drained",
            });
        }, ct);

        var started = await runtime.StartSessionAsync("/tmp/codex-prompt-suggestions", cancellationToken: ct);
        await serverTask;
        Assert.Equal("codex-sess-1", started.SessionId);

        await WaitUntilAsync(() => events.OfType<AcpTitleUpdatedEvent>().Any(evt => evt.Title == "Prompt suggestions drained"), ct);
        var promptEvents = events.OfType<AcpPromptSuggestionsUpdatedEvent>().ToArray();
        Assert.Equal(3, promptEvents.Length);
        Assert.Equal(["  refactor\n\n the\t tests  "], promptEvents[0].Suggestions);
        Assert.Equal(["explain the bugfix"], promptEvents[1].Suggestions);
        Assert.Empty(promptEvents[2].Suggestions);
        Assert.All(promptEvents, evt => Assert.Equal("codex-sess-1", evt.SessionId));
        Assert.Contains(events, evt => evt is AcpTitleUpdatedEvent { Title: "Title-only update" });
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("NO_PREDICTION", null)]
    [InlineData("no_prediction", null)]
    [InlineData("{\"text\":\"raw json\"}", null)]
    [InlineData("[\"raw json\"]", null)]
    [InlineData("  refactor\n\n the\t tests  ", "refactor the tests")]
    [InlineData(" ordinary suggestion ", "ordinary suggestion")]
    public void Normalize_prompt_suggestion_text_sanitizes_boundary_payloads(string? raw, string? expected)
    {
        Assert.Equal(expected, AcpProtocolParser.NormalizePromptSuggestionText(raw));
    }

    [Fact]
    public void Normalize_prompt_suggestion_text_enforces_length_limit_after_normalization()
    {
        var exactlyLongEnough = new string('x', 1000);
        Assert.Equal(exactlyLongEnough, AcpProtocolParser.NormalizePromptSuggestionText(exactlyLongEnough));
        Assert.Null(AcpProtocolParser.NormalizePromptSuggestionText(new string('x', 1001)));
        Assert.Null(AcpProtocolParser.NormalizePromptSuggestionText(" \n" + new string('x', 1001) + "\t"));
    }

    [Fact]
    public void Prompt_suggestion_parsers_sanitize_entries_and_preserve_explicit_clear_invariant()
    {
        using var standardDoc = JsonDocument.Parse("""
            {
              "suggestions": [
                { "prompt": [ { "type": "text", "text": " first \n suggestion " } ] },
                { "prompt": [ { "type": "text", "text": "NO_PREDICTION" } ] },
                { "prompt": [ { "type": "text", "text": "   " } ] },
                { "prompt": [ { "type": "text", "text": "second" } ] },
                { "prompt": [
                  { "type": "text", "text": "multi-block " },
                  { "type": "text", "text": "suggestion" }
                ] },
                { "prompt": [
                  { "type": "text", "text": "Read " },
                  { "type": "resource_link", "uri": "file:///tmp/context.txt", "name": "context.txt" }
                ] },
                { "prompt": [
                  { "type": "image", "data": "AA==", "mimeType": "image/png" },
                  { "type": "text", "text": "Explain this image" }
                ] },
                { "prompt": [
                  { "type": "text", "text": "multi" },
                  { "type": "text", "text": "line\ncontent" }
                ] }
              ]
            }
            """);
        Assert.True(AcpProtocolParser.TryParsePromptSuggestionsUpdate(standardDoc.RootElement, out var standard));
        Assert.Equal([" first \n suggestion ", "second", "multi-block suggestion", "multiline\ncontent"], standard);

        using var standardClearDoc = JsonDocument.Parse("""{ "suggestions": [] }""");
        Assert.True(AcpProtocolParser.TryParsePromptSuggestionsUpdate(standardClearDoc.RootElement, out var standardCleared));
        Assert.Empty(standardCleared);

        using var missingStandardDoc = JsonDocument.Parse("""{ "other": true }""");
        Assert.False(AcpProtocolParser.TryParsePromptSuggestionsUpdate(missingStandardDoc.RootElement, out _));

        using var codexMetaDoc = JsonDocument.Parse("""
            {
              "promptSuggestions": {
                "suggestions": [ { "text": " codex\nnext " } ]
              }
            }
            """);
        Assert.True(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(codexMetaDoc.RootElement, out var codexSuggestions));
        Assert.Equal(["codex next"], codexSuggestions);

        using var explicitClearDoc = JsonDocument.Parse("""
            {
              "promptSuggestions": {
                "suggestions": []
              }
            }
            """);
        Assert.True(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(explicitClearDoc.RootElement, out var cleared));
        Assert.Empty(cleared);

        using var nullClearDoc = JsonDocument.Parse("""{ "promptSuggestions": null }""");
        Assert.True(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(nullClearDoc.RootElement, out var nullCleared));
        Assert.Empty(nullCleared);

        using var unrelatedMetaDoc = JsonDocument.Parse("""
            {
              "codex": { "title": "unrelated metadata" }
            }
            """);
        Assert.False(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(unrelatedMetaDoc.RootElement, out _));
        Assert.False(AcpProtocolParser.TryExtractPromptSuggestionsFromMeta(null, out _));
    }

    [Fact]
    public void Codex_air_isOther_form_restores_none_of_the_above_exactly_once()
    {
        var missing = ParseCodexUserInputForm(isOther: true, includeNoneOfTheAbove: false);
        var question = Assert.Single(missing.Questions, q => q.Id == "environment");
        var restored = Assert.Single(question.Options, o => o.Id == "None of the above");
        Assert.Equal("None of the above", restored.Label);
        Assert.Equal("Provide a different answer in the note field.", restored.Description);
        Assert.Contains(missing.Questions, q => q.Id == "environment_note" && q.AllowFreeText);

        var alreadyPresent = ParseCodexUserInputForm(isOther: true, includeNoneOfTheAbove: true);
        var alreadyQuestion = Assert.Single(alreadyPresent.Questions, q => q.Id == "environment");
        Assert.Single(alreadyQuestion.Options, o => o.Id == "None of the above");

        var notOther = ParseCodexUserInputForm(isOther: false, includeNoneOfTheAbove: false);
        var notOtherQuestion = Assert.Single(notOther.Questions, q => q.Id == "environment");
        Assert.DoesNotContain(notOtherQuestion.Options, o => o.Id == "None of the above");

        var absentMeta = ParseCodexUserInputForm(isOther: null, includeNoneOfTheAbove: false);
        var absentMetaQuestion = Assert.Single(absentMeta.Questions, q => q.Id == "environment");
        Assert.DoesNotContain(absentMetaQuestion.Options, o => o.Id == "None of the above");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Claude_initialize_advertises_prompt_suggestions_only_when_enabled(bool enabled)
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new ClaudeAdapterDialect(),
                EnablePromptSuggestions = enabled,
                PreferredProtocolVersion = 1,
            });

        JsonElement? observedInit = null;
        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            var line = await reader.ReadLineAsync(ct);
            using var doc = JsonDocument.Parse(line!);
            observedInit = doc.RootElement.GetProperty("params").Clone();
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = doc.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = 1,
                    ["agentInfo"] = new JsonObject { ["name"] = "claude-agent-acp", ["version"] = "0.115.1" },
                },
            }.ToJsonString());
        }, ct);

        await runtime.InitializeAsync(ct);
        await serverTask;

        Assert.True(new ClaudeAdapterDialect().AdvertisePromptSuggestions);
        var caps = observedInit!.Value.GetProperty("clientCapabilities");
        if (enabled)
        {
            Assert.Equal(JsonValueKind.Object, caps.GetProperty("session").GetProperty("promptSuggestions").ValueKind);
        }
        else
        {
            Assert.False(caps.TryGetProperty("session", out var session) && session.TryGetProperty("promptSuggestions", out _));
        }
    }

    [Fact]
    public async Task Codex_disabled_prompt_suggestions_omits_capability_and_sets_env_disable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        var dialect = new CodexAdapterDialect();
        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = dialect,
                EnablePromptSuggestions = false,
                PreferredProtocolVersion = 2,
            });

        JsonElement? observedInit = null;
        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };
            var line = await reader.ReadLineAsync(ct);
            using var doc = JsonDocument.Parse(line!);
            observedInit = doc.RootElement.GetProperty("params").Clone();
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = doc.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = 2,
                    ["info"] = new JsonObject { ["name"] = "codex-acp", ["version"] = "2.13.0" },
                    ["capabilities"] = new JsonObject(),
                },
            }.ToJsonString());
        }, ct);

        await runtime.InitializeAsync(ct);
        await serverTask;

        var caps = observedInit!.Value.GetProperty("capabilities");
        Assert.False(caps.TryGetProperty("session", out var session) && session.TryGetProperty("promptSuggestions", out _));

        var disabledEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        dialect.ApplyPromptSuggestionPreference(disabledEnv, enabled: false);
        Assert.Equal("false", disabledEnv["CODEX_ACP_PROMPT_SUGGESTIONS"]);

        var explicitEnv = new Dictionary<string, string>(StringComparer.Ordinal) { ["CODEX_ACP_PROMPT_SUGGESTIONS"] = "true" };
        dialect.ApplyPromptSuggestionPreference(explicitEnv, enabled: false);
        Assert.Equal("true", explicitEnv["CODEX_ACP_PROMPT_SUGGESTIONS"]);

        var enabledEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        dialect.ApplyPromptSuggestionPreference(enabledEnv, enabled: true);
        Assert.False(enabledEnv.ContainsKey("CODEX_ACP_PROMPT_SUGGESTIONS"));
    }

    [Fact]
    public async Task Claude_v1_prompt_suggestions_marks_AfterV1PromptResponse_only_after_prompt_reply()
    {
        var ct = TestContext.Current.CancellationToken;
        using var clientToAgentServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var clientToAgentClient = new AnonymousPipeClientStream(PipeDirection.Out, clientToAgentServer.ClientSafePipeHandle);
        using var agentToClientServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var agentToClientClient = new AnonymousPipeClientStream(PipeDirection.In, agentToClientServer.ClientSafePipeHandle);

        await using var runtime = new AcpSessionRuntime(
            agentToClientClient,
            clientToAgentClient,
            new AcpSessionRuntimeOptions
            {
                Dialect = new ClaudeAdapterDialect(),
                PreferredProtocolVersion = 1,
            });

        var suggestionEvents = new ConcurrentQueue<AcpPromptSuggestionsUpdatedEvent>();
        runtime.EventReceived += evt =>
        {
            if (evt is AcpPromptSuggestionsUpdatedEvent s) suggestionEvents.Enqueue(s);
        };

        var serverTask = Task.Run(async () =>
        {
            using var reader = new StreamReader(clientToAgentServer, Encoding.UTF8);
            await using var writer = new StreamWriter(agentToClientServer, new UTF8Encoding(false)) { AutoFlush = true };

            async Task ReplyAsync(string expectedMethod, JsonNode result)
            {
                using var req = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
                Assert.Equal(expectedMethod, req.RootElement.GetProperty("method").GetString());
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = req.RootElement.GetProperty("id").GetInt32(),
                    ["result"] = result,
                }.ToJsonString());
            }

            await ReplyAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = 1,
                ["agentInfo"] = new JsonObject { ["name"] = "claude-agent-acp", ["version"] = "0.115.1" },
            });
            await ReplyAsync("session/new", new JsonObject { ["sessionId"] = "claude-sess-1" });

            using var promptReq = JsonDocument.Parse((await reader.ReadLineAsync(ct))!);
            Assert.Equal("session/prompt", promptReq.RootElement.GetProperty("method").GetString());

            // Mid-turn suggestion before session/prompt responds: AfterV1PromptResponse must be false.
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = "claude-sess-1",
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "prompt_suggestions_update",
                        ["suggestions"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["prompt"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "mid-turn suggestion" } },
                            },
                        },
                    },
                },
            }.ToJsonString());

            // Reply to session/prompt, immediately followed by post-turn suggestion (Claude Code stream order).
            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = promptReq.RootElement.GetProperty("id").GetInt32(),
                ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
            }.ToJsonString());

            await writer.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = "claude-sess-1",
                    ["update"] = new JsonObject
                    {
                        ["sessionUpdate"] = "prompt_suggestions_update",
                        ["suggestions"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["prompt"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "Run the unit tests" } },
                            },
                        },
                    },
                },
            }.ToJsonString());
        }, ct);

        await runtime.StartSessionAsync(Path.GetTempPath(), cancellationToken: ct);
        var result = await runtime.PromptAsync("add tests", cancellationToken: ct);
        Assert.Equal("end_turn", result.StopReason);
        await WaitUntilAsync(() => suggestionEvents.Count == 2, ct);
        await serverTask;

        var list = suggestionEvents.ToArray();
        Assert.Equal(["mid-turn suggestion"], list[0].Suggestions);
        Assert.False(list[0].AfterV1PromptResponse);
        Assert.False(list[0].AfterTurnSettled);

        Assert.Equal(["Run the unit tests"], list[1].Suggestions);
        Assert.True(list[1].AfterV1PromptResponse);
        Assert.True(list[1].AfterTurnSettled);
    }

    private static AcpQuestionRequest ParseCodexUserInputForm(bool? isOther, bool includeNoneOfTheAbove)
    {
        var isOtherLiteral = isOther == true ? "true" : "false";
        var isOtherJson = isOther is null ? "" : $", \"isOther\": {isOtherLiteral}";
        var noneOption = includeNoneOfTheAbove
            ? ", { \"const\": \"None of the above\", \"title\": \"None of the above\", \"description\": \"Provide a different answer in the note field.\" }"
            : "";
        using var doc = JsonDocument.Parse($$"""
            {
              "mode": "form",
              "message": "Codex needs your input to continue.",
              "requestedSchema": {
                "type": "object",
                "required": [ "environment" ],
                "properties": {
                  "environment": {
                    "type": "string",
                    "title": "Which environment?",
                    "_meta": {
                      "codex": {
                        "isSecret": false{{isOtherJson}}
                      }
                    },
                    "oneOf": [
                      { "const": "Stable", "title": "Stable" },
                      { "const": "Nightly", "title": "Nightly" }{{noneOption}}
                    ]
                  },
                  "environment_note": {
                    "type": "string",
                    "title": "Additional answer or note",
                    "_meta": {
                      "codex": {
                        "questionId": "environment",
                        "role": "user_note",
                        "isSecret": false
                      }
                    }
                  }
                }
              }
            }
            """);
        var parsed = AcpProtocolParser.ParseFormElicitation(doc.RootElement, "codex-air-elicitation");
        return Assert.IsType<AcpQuestionRequest>(parsed);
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
}
