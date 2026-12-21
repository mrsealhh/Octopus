using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Core.Common;

namespace Octopus.Acp.Tests;

public class AcpDialectsTests
{
    private readonly AcpDialectRegistry _registry = new();

    [Fact]
    public void Claude_ScheduledWakeup_UsesTimeAndReason()
    {
        using var json = JsonDocument.Parse("""
            {"toolCallId":"w","title":"ScheduleWakeup","kind":"other","rawInput":{"delaySeconds":60,"reason":"Check build"}}
            """);
        var tool = AcpProtocolParser.ParseToolCallUpdate(json.RootElement, new ClaudeAdapterDialect());
        Assert.Equal("ScheduleWakeup", tool.Kind);
        Assert.Equal("+60s · Check build", tool.Title);
    }

    [Fact]
    public void Claude_AutonomousTurn_ParsesHiddenSpawnAndRejectsMissingId()
    {
        using var json = JsonDocument.Parse("""
            {"asyncTaskId":"turn-1","name":"Claude","description":"Wakeup fired","showInTranscript":false}
            """);
        Assert.Equal("Wakeup fired", AcpAsyncTaskEvent.Parse(json.RootElement)?.Description);
        using var invalid = JsonDocument.Parse("{}");
        Assert.Null(AcpAsyncTaskEvent.Parse(invalid.RootElement));
    }

    [Fact]
    public void Claude_AutonomousTurn_SpawnCarriesTurnTaskType_AndStateUpdateDoesNot()
    {
        using var spawn = JsonDocument.Parse("""
            {"sessionUpdate":"async_task_spawned","asyncTaskId":"autonomous-turn-1","name":"Claude is working","taskType":"turn","showInTranscript":false}
            """);
        Assert.Equal("turn", AcpAsyncTaskEvent.Parse(spawn.RootElement)?.TaskType);
        using var end = JsonDocument.Parse("""
            {"sessionUpdate":"async_task_state_update","asyncTaskId":"autonomous-turn-1","state":"failed"}
            """);
        var ended = AcpAsyncTaskEvent.Parse(end.RootElement);
        Assert.Equal("failed", ended?.State);
        Assert.Null(ended?.TaskType);
    }

    [Fact]
    public void Resolves_all_known_dialects_and_falls_back_to_generic()
    {
        string[] expected =
        [
            "opencode", "antigravity", "cursor", "grok", "gemini", "copilot",
            "qwen-code", "codebuddy", "kimi", "kiro", "goose", "droid",
            "cline", "auggie", "omp", "devin", "hermes", "doubao", "claude-acp", "codex-acp"
        ];
        foreach (var id in expected)
        {
            var dialect = _registry.Resolve(id);
            Assert.Equal(id, dialect.Id);
        }
        Assert.Equal("generic", _registry.Resolve("unknown-agent").Id);
    }

    [Fact]
    public void Antigravity_keeps_real_client_info_and_blocks_interaction_auto_approve()
    {
        var agy = _registry.Resolve("antigravity");
        Assert.Null(agy.OverrideClientInfo(null));
        Assert.Null(agy.OverrideClientInfo("1.5.0"));
        Assert.Null(agy.OverrideClientInfo("1.5.1"));

        using var doc = JsonDocument.Parse("""
            {
              "toolCall": { "toolCallId": "interaction_1", "title": "Ask user" },
              "options": [{ "optionId": "proceed", "name": "Proceed", "kind": "allow_once" }]
            }
            """);
        var handling = agy.TryHandleRequest("session/request_permission", doc.RootElement, "1");
        Assert.NotNull(handling);
        Assert.True(handling!.RequireManualApproval);
    }

    [Fact]
    public void Cursor_handles_ask_question_and_create_plan_requests()
    {
        var cursor = _registry.Resolve("cursor");
        Assert.Equal("fast", cursor.FastConfigId);
        Assert.Equal("thinking", cursor.ThinkingConfigId);
        Assert.Equal("default", cursor.ChatModelIdAliases!["auto"]);
        Assert.Equal("extra-high", cursor.ChatEffortIdAliases!["xhigh"]);

        using var qDoc = JsonDocument.Parse("""
            {
              "title": "Pick framework",
              "questions": [
                {
                  "id": "fw",
                  "prompt": "Which test runner?",
                  "options": [{ "id": "xunit", "label": "xUnit" }, { "id": "nunit", "label": "NUnit" }]
                }
              ]
            }
            """);
        var qHandling = cursor.TryHandleRequest("cursor/ask_question", qDoc.RootElement, "7");
        Assert.NotNull(qHandling?.Question);
        Assert.Equal("Pick framework", qHandling!.Question!.Title);
        var reply = qHandling.BuildQuestionReply!(new Dictionary<string, IReadOnlyList<string>> { ["fw"] = ["xunit"] });
        Assert.Equal("answered", reply["outcome"]!["outcome"]!.GetValue<string>());

        using var planDoc = JsonDocument.Parse("""{ "plan": "# Plan\n1. Ship ACP" }""");
        var planHandling = cursor.TryHandleRequest("cursor/create_plan", planDoc.RootElement, "8");
        Assert.NotNull(planHandling?.ImmediateReply);
        Assert.Contains("Ship ACP", planHandling!.PlanMarkdown);
    }

    [Fact]
    public void Normalizes_shell_output_for_opencode_and_cline_and_qwen_skills()
    {
        var opencode = _registry.Resolve("opencode");
        Assert.True(opencode.AdvertiseFormElicitation);
        Assert.Contains("clear", opencode.WithheldCommands);

        var ocUpdate = new AcpToolCallUpdate
        {
            ToolCallId = "t1",
            RawInput = JsonElement.Parse("""{ "command": "dotnet test" }"""),
            RawOutput = JsonElement.Parse("""{ "output": "Passed 10", "metadata": { "exit": 0 } }"""),
        };
        opencode.NormalizeToolUpdate(ocUpdate);
        Assert.Equal("dotnet test", ocUpdate.Command);
        Assert.Equal("Passed 10", ocUpdate.Stdout);
        Assert.Equal(0, ocUpdate.ExitCode);

        var qwen = _registry.Resolve("qwen-code");
        Assert.Equal("/compress", qwen.CompactCommand);
        Assert.NotNull(qwen.TryHandleRequest("craft/drainMidTurnQueue", null, "9")?.ImmediateReply);
        var qwenUpdate = new AcpToolCallUpdate
        {
            ToolCallId = "tq",
            RawOutput = JsonElement.Parse("""{ "type": "shell_result", "output": "ok", "exitCode": 0 }"""),
        };
        qwen.NormalizeToolUpdate(qwenUpdate);
        Assert.Equal("ok", qwenUpdate.Stdout);
        Assert.Equal(0, qwenUpdate.ExitCode);

        var cline = _registry.Resolve("cline");
        var clineUpdate = new AcpToolCallUpdate
        {
            ToolCallId = "t2",
            RawOutput = JsonElement.Parse("""[{ "result": "[Command exited with code 0]\nok" }]"""),
        };
        cline.NormalizeToolUpdate(clineUpdate);
        Assert.Equal("ok", clineUpdate.Stdout);
        Assert.Equal(0, clineUpdate.ExitCode);
    }

    [Fact]
    public void Claude_dialect_parses_subagents_parent_tool_calls_workflow_tasks_plan_gate_and_background_bash()
    {
        var claude = _registry.Resolve("claude-acp");
        Assert.True(claude.ReactiveWakeups);
        Assert.True(claude.ReconnectOnCustomModelSwitch);

        var env = new Dictionary<string, string> { ["ANTHROPIC_MODEL"] = "claude-opus-5-5" };
        claude.ApplyLaunchPreferences(env, "opus", null);
        Assert.Equal("claude-opus-5-5", env["ANTHROPIC_MODEL"]);
        Assert.Equal("claude-opus-5-5", env["ANTHROPIC_DEFAULT_MODEL"]);
        claude.ApplyLaunchPreferences(env, "default", null);
        Assert.Equal("claude-opus-5-5", env["ANTHROPIC_MODEL"]);
        Assert.Equal("claude-opus-5-5", env["ANTHROPIC_DEFAULT_MODEL"]);
        claude.ApplyLaunchPreferences(env, "claude-fable-5-2", null);
        Assert.Equal("claude-fable-5-2", env["ANTHROPIC_MODEL"]);
        Assert.Equal("claude-fable-5-2", env["ANTHROPIC_DEFAULT_MODEL"]);

        // 1. SubAgent launch (Agent tool)
        using var agentDoc = JsonDocument.Parse("""
            {
              "toolCallId": "toolu_sub_1",
              "title": "Explore repository",
              "kind": "other",
              "status": "in_progress",
              "_meta": { "claudeCode": { "toolName": "Agent" } },
              "rawInput": {
                "subagent_type": "Explore",
                "description": "Scan ACP protocol files",
                "model": "haiku",
                "isolation": "worktree",
                "run_in_background": true
              }
            }
            """);
        var subLaunch = AcpProtocolParser.ParseToolCallUpdate(agentDoc.RootElement, claude);
        Assert.True(subLaunch.IsSubagentLaunch);
        Assert.Equal("Explore", subLaunch.SubagentType);
        Assert.Equal("Scan ACP protocol files", subLaunch.Description);
        Assert.Equal("haiku", subLaunch.SubagentModel);
        Assert.Equal("worktree", subLaunch.WorktreeIsolation);
        Assert.True(subLaunch.IsBackground);

        // 2. Child tool call inside the SubAgent (parentToolUseId)
        using var childDoc = JsonDocument.Parse("""
            {
              "toolCallId": "toolu_child_1",
              "title": "Grep AcpSessionRuntime",
              "kind": "search",
              "status": "completed",
              "_meta": { "claudeCode": { "toolName": "Grep", "parentToolUseId": "toolu_sub_1" } }
            }
            """);
        var child = AcpProtocolParser.ParseToolCallUpdate(childDoc.RootElement, claude);
        Assert.Equal("toolu_sub_1", child.ParentToolCallId);
        Assert.Equal("Grep", child.Name);

        // 3. TodoWrite workflow tasks
        using var todoDoc = JsonDocument.Parse("""
            {
              "toolCallId": "toolu_todo_1",
              "kind": "other",
              "status": "completed",
              "_meta": { "claudeCode": { "toolName": "TodoWrite" } },
              "rawInput": {
                "todos": [
                  { "id": "1", "content": "Inspect protocol", "status": "completed", "owner": "Explore" },
                  { "id": "2", "content": "Implement HUD", "status": "in_progress", "activeForm": "Implementing HUD", "blockedBy": ["1"] }
                ]
              }
            }
            """);
        var todo = AcpProtocolParser.ParseToolCallUpdate(todoDoc.RootElement, claude);
        Assert.Equal("todo_write", todo.WorkflowAction);
        Assert.Equal(2, todo.WorkflowTasks.Count);
        Assert.Equal("Explore", todo.WorkflowTasks[0].Owner);
        Assert.Equal(["1"], todo.WorkflowTasks[1].BlockedBy);

        // 4. ExitPlanMode interactive plan approval gate (never auto-approved)
        using var planGateDoc = JsonDocument.Parse("""
            {
              "toolCall": {
                "toolCallId": "toolu_plan_1",
                "title": "ExitPlanMode",
                "_meta": { "claudeCode": { "toolName": "ExitPlanMode" } },
                "rawInput": { "plan": "## Plan\n- Step 1\n- Step 2" }
              },
              "options": [{ "optionId": "accept_edits", "name": "Approve & Accept Edits", "kind": "allow_once" }]
            }
            """);
        var planHandling = claude.TryHandleRequest("session/request_permission", planGateDoc.RootElement, "99");
        Assert.NotNull(planHandling);
        Assert.True(planHandling!.IsPlanApproval);
        Assert.True(planHandling.RequireManualApproval);
        Assert.Contains("Step 1", planHandling.PlanMarkdown);

        // 5. Background Bash launch & task id extraction
        using var bgBashDoc = JsonDocument.Parse("""
            {
              "toolCallId": "toolu_bg_1",
              "kind": "execute",
              "status": "completed",
              "_meta": { "claudeCode": { "toolName": "Bash" } },
              "rawInput": { "command": "npm run dev -- --port 5173", "description": "Start dev server", "run_in_background": true },
              "rawOutput": { "content": "Command running in background with ID: b7a9c1" }
            }
            """);
        var bgBash = AcpProtocolParser.ParseToolCallUpdate(bgBashDoc.RootElement, claude);
        Assert.True(bgBash.IsBackground);
        Assert.Equal("b7a9c1", bgBash.BackgroundTaskId);
        Assert.Equal("Start dev server", bgBash.Description);
    }

    [Fact]
    public void Antigravity_dialect_parses_invoke_subagent_update_steps_manage_subagents_and_run_command()
    {
        var agy = _registry.Resolve("antigravity");
        Assert.True(agy.ReactiveWakeups);

        // 1. invoke_subagent launch (async by design in Antigravity CLI)
        using var subDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_sub_1",
              "name": "invoke_subagent",
              "title": "Run invoke_subagent",
              "kind": "other",
              "status": "completed",
              "rawInput": {
                "TypeName": "self",
                "Role": "G-A Host ACP Bridge Engineer",
                "Model": "inherit",
                "Workspace": "share",
                "Prompt": "Finish host ACP bridge"
              }
            }
            """);
        var sub = AcpProtocolParser.ParseToolCallUpdate(subDoc.RootElement, agy);
        Assert.True(sub.IsSubagentLaunch);
        Assert.True(sub.SubagentRunsAsynchronously);
        Assert.True(sub.IsBackground);
        Assert.Equal("self", sub.SubagentType);
        Assert.Equal("G-A Host ACP Bridge Engineer", sub.Description);
        Assert.Equal("G-A Host ACP Bridge Engineer", sub.Title);
        Assert.Null(sub.SubagentModel);
        Assert.Equal("share", sub.WorktreeIsolation);

        // Explicit non-inherit model is preserved; inherit workspace is omitted
        using var subDoc2 = JsonDocument.Parse("""
            {
              "toolCallId": "call_sub_2",
              "name": "invoke_subagent",
              "title": "Run invoke_subagent",
              "status": "in_progress",
              "rawInput": {
                "TypeName": "research",
                "Role": "Greeter",
                "Model": "flash_lite",
                "Workspace": "inherit"
              }
            }
            """);
        var sub2 = AcpProtocolParser.ParseToolCallUpdate(subDoc2.RootElement, agy);
        Assert.True(sub2.IsSubagentLaunch);
        Assert.Equal("research", sub2.SubagentType);
        Assert.Equal("flash_lite", sub2.SubagentModel);
        Assert.Null(sub2.WorktreeIsolation);

        // 2. update_steps -> workflow tasks with "done" normalized to "completed"
        using var stepsDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_steps_1",
              "name": "update_steps",
              "title": "Run update_steps",
              "status": "completed",
              "rawInput": {
                "steps": [
                  { "status": "done", "title": "Inspect worktrees" },
                  { "status": "in_progress", "title": "Finish G-A host ACP bridge" },
                  { "status": "pending", "title": "Run full tests" }
                ]
              }
            }
            """);
        var steps = AcpProtocolParser.ParseToolCallUpdate(stepsDoc.RootElement, agy);
        Assert.Equal("todo_write", steps.WorkflowAction);
        Assert.Equal(3, steps.WorkflowTasks.Count);
        Assert.Equal("completed", steps.WorkflowTasks[0].Status);
        Assert.Equal("Inspect worktrees", steps.WorkflowTasks[0].Content);
        Assert.Equal("in_progress", steps.WorkflowTasks[1].Status);

        // 3. manage_subagents kill & kill_all
        using var killDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_kill_1",
              "name": "manage_subagents",
              "status": "completed",
              "rawInput": {
                "Action": "kill",
                "ConversationIds": ["bf1142f9-15a0-43b6-a074-b3d2e0bacaab"]
              }
            }
            """);
        var kill = AcpProtocolParser.ParseToolCallUpdate(killDoc.RootElement, agy);
        Assert.Equal("subagent_stop", kill.WorkflowAction);
        Assert.Equal(["bf1142f9-15a0-43b6-a074-b3d2e0bacaab"], kill.TargetSubagentIds);

        using var killAllDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_kill_all",
              "name": "manage_subagents",
              "status": "completed",
              "rawInput": { "Action": "kill_all" }
            }
            """);
        Assert.Equal("subagent_stop_all", AcpProtocolParser.ParseToolCallUpdate(killAllDoc.RootElement, agy).WorkflowAction);

        // 4. run_command toolSummary & IsDaemon
        using var cmdDoc = JsonDocument.Parse("""
            {
              "toolCallId": "call_cmd_1",
              "name": "run_command",
              "kind": "execute",
              "status": "in_progress",
              "rawInput": {
                "CommandLine": "dotnet watch run",
                "toolSummary": "Start dev server",
                "IsDaemon": true
              }
            }
            """);
        var cmd = AcpProtocolParser.ParseToolCallUpdate(cmdDoc.RootElement, agy);
        Assert.Equal("dotnet watch run", cmd.Command);
        Assert.Equal("Start dev server", cmd.Description);
        Assert.True(cmd.IsBackground);
    }

    [Fact]
    public void Codex_dialect_selects_api_key_auth_and_merges_codex_config_launch_preferences()
    {
        var codex = new AcpDialectRegistry().Resolve("codex-acp");
        Assert.True(codex.ReconnectOnCustomModelSwitch);
        Assert.Equal("fast-mode", codex.FastConfigId);

        var methods = new List<AcpAuthMethod>
        {
            new() { Id = "api-key", Name = "API Key" },
            new() { Id = "chat-gpt", Name = "ChatGPT" },
        };
        Assert.Null(codex.SelectAuthMethod(methods, new Dictionary<string, string>()));
        Assert.Equal("api-key", codex.SelectAuthMethod(methods, new Dictionary<string, string> { ["OPENAI_API_KEY"] = "sk-1" }));
        Assert.Equal("api-key", codex.SelectAuthMethod(methods, new Dictionary<string, string> { ["CODEX_API_KEY"] = "sk-2" }));

        var env = new Dictionary<string, string>
        {
            ["CODEX_CONFIG"] = """{"model_provider":"magpie"}""",
        };
        codex.ApplyLaunchPreferences(env, "deepseek-v4-pro", "xhigh");
        using var doc = JsonDocument.Parse(env["CODEX_CONFIG"]);
        Assert.Equal("magpie", doc.RootElement.GetProperty("model_provider").GetString());
        Assert.Equal("deepseek-v4-pro", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal("xhigh", doc.RootElement.GetProperty("model_reasoning_effort").GetString());
    }

    [Fact]
    public void Codex_dialect_normalizes_image_generation_tool_calls_and_partial_progress()
    {
        var codex = _registry.Resolve("codex-acp");

        // 1. Initial Codex image_generation call with ig_* id and prompt + size -> aspect ratio
        using var beginDoc = JsonDocument.Parse("""
            {
              "toolCallId": "ig_001",
              "title": "Generating image",
              "status": "generating",
              "_meta": { "codex": { "toolName": "image_generation" } },
              "rawInput": {
                "prompt": "Isometric cozy studio desk at sunset",
                "size": "1536x1024"
              },
              "rawOutput": {
                "progress": 0.4,
                "partial_image_b64": "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
              }
            }
            """);
        var partial = AcpProtocolParser.ParseToolCallUpdate(beginDoc.RootElement, codex);
        Assert.True(partial.IsImageGeneration);
        Assert.Equal("image", partial.Kind);
        Assert.Equal("in_progress", partial.Status);
        Assert.Equal("Isometric cozy studio desk at sunset", partial.ImagePrompt);
        Assert.Equal(0.4, partial.ImageProgress!.Value, precision: 3);
        Assert.Equal(1.5, partial.ImageAspectRatio!.Value, precision: 3);
        var partialImg = Assert.Single(partial.Images);
        Assert.False(string.IsNullOrEmpty(partialImg.Base64Data));
        Assert.Equal("image/png", partialImg.MimeType);

        // 2. Final Codex image_generation_call output with revised_prompt, result base64, and saved_path
        using var doneDoc = JsonDocument.Parse("""
            {
              "toolCallId": "ig_001",
              "status": "completed",
              "rawOutput": {
                "type": "image_generation_call",
                "revised_prompt": "Detailed isometric studio desk bathed in golden sunset light",
                "result": "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==",
                "saved_path": "/tmp/studio.png"
              }
            }
            """);
        var done = AcpProtocolParser.ParseToolCallUpdate(doneDoc.RootElement, codex);
        Assert.True(done.IsImageGeneration);
        Assert.Equal("image", done.Kind);
        Assert.Equal("completed", done.Status);
        Assert.Equal("Detailed isometric studio desk bathed in golden sunset light", done.ImagePrompt);
        Assert.NotEmpty(done.Images);
        Assert.Contains(done.Images, img => img.FilePath == "/tmp/studio.png");
        Assert.Contains(done.Images, img => !string.IsNullOrEmpty(img.Base64Data));
    }

    [Fact]
    public void Cursor_dialect_handles_generate_image_request_as_image_tool_call()
    {
        var cursor = _registry.Resolve("cursor");
        using var doc = JsonDocument.Parse("""
            {
              "id": "cur_img_1",
              "prompt": "Minimalist monochrome octopus emblem",
              "status": "completed",
              "aspectRatio": "16:9",
              "path": "/tmp/octopus.png",
              "data": "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
              "mimeType": "image/png"
            }
            """);

        var handling = cursor.TryHandleRequest("cursor/generate_image", doc.RootElement, "42");
        Assert.NotNull(handling);
        Assert.NotNull(handling!.ImmediateReply);
        Assert.NotNull(handling.ToolCallUpdate);
        var update = handling.ToolCallUpdate!;
        Assert.True(update.IsImageGeneration);
        Assert.Equal("image", update.Kind);
        Assert.Equal("cur_img_1", update.ToolCallId);
        Assert.Equal("completed", update.Status);
        Assert.Equal("Minimalist monochrome octopus emblem", update.ImagePrompt);
        Assert.Equal(16d / 9d, update.ImageAspectRatio!.Value, precision: 3);
        Assert.Contains(update.Images, img => img.FilePath == "/tmp/octopus.png" || !string.IsNullOrEmpty(img.Base64Data));
    }

    [Fact]
    public void Parser_extracts_standard_acp_image_content_blocks_and_mcp_image_generation_tools()
    {
        var generic = _registry.Resolve("generic");
        using var doc = JsonDocument.Parse("""
            {
              "toolCallId": "mcp_img_1",
              "name": "mcp__media__generate_image",
              "title": "Generate banner",
              "status": "completed",
              "rawInput": { "prompt": "Futuristic terminal banner", "aspect_ratio": "4:3" },
              "content": [
                {
                  "type": "content",
                  "content": {
                    "type": "image",
                    "data": "data:image/webp;base64,UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAAAfQ//73v/+BiOh/AAA=",
                    "uri": "file:///tmp/banner.webp"
                  }
                }
              ]
            }
            """);
        var update = AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, generic);
        Assert.True(update.IsImageGeneration);
        Assert.Equal("image", update.Kind);
        Assert.Equal("Futuristic terminal banner", update.ImagePrompt);
        Assert.Equal(4d / 3d, update.ImageAspectRatio!.Value, precision: 3);
        var image = Assert.Single(update.Images);
        Assert.Equal("image/webp", image.MimeType);
        Assert.Equal("UklGRh4AAABXRUJQVlA4TBEAAAAvAAAAAAfQ//73v/+BiOh/AAA=", image.Base64Data);
        Assert.Equal("/tmp/banner.webp", image.FilePath);
    }

    [Fact]
    public void Parser_resolves_plain_file_path_resource_link_uri_as_local_image()
    {
        var generic = _registry.Resolve("generic");
        using var doc = JsonDocument.Parse("""
            {
              "toolCallId": "view_img_1",
              "name": "view_image",
              "kind": "read",
              "status": "completed",
              "content": [
                {
                  "type": "content",
                  "content": {
                    "type": "resource_link",
                    "name": "/tmp/evidence/no-mascot.png",
                    "uri": "/tmp/evidence/no-mascot.png"
                  }
                }
              ]
            }
            """);

        var update = AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, generic);

        var image = Assert.Single(update.Images);
        Assert.Equal("/tmp/evidence/no-mascot.png", image.FilePath);
    }

    [Fact]
    public void Parser_resolves_file_backed_codex_image_resource_links_without_inline_base64()
    {
        const string path = "/tmp/evidence/no-mascot.png";
        var codex = _registry.Resolve("codex-acp");
        using var doc = JsonDocument.Parse($$"""
            {
              "toolCallId": "ig_file_1",
              "title": "Image generation",
              "kind": "other",
              "status": "completed",
              "content": [
                {
                  "type": "content",
                  "content": {
                    "type": "resource_link",
                    "name": "{{path}}",
                    "uri": "{{path}}"
                  }
                }
              ],
              "rawOutput": {
                "status": "completed",
                "revisedPrompt": "A mascot-free theme preview",
                "fileId": "file_abc123",
                "savedPath": "{{path}}"
              }
            }
            """);

        var update = AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, codex);

        Assert.True(update.IsImageGeneration);
        Assert.Equal("image", update.Kind);
        Assert.Equal("A mascot-free theme preview", update.ImagePrompt);
        var image = Assert.Single(update.Images);
        Assert.Equal(path, image.FilePath);
        Assert.Null(image.Base64Data);
    }

    [Fact]
    public void Parser_extracts_luckin_product_and_payment_images_from_mcp_result_payloads()
    {
        var generic = _registry.Resolve("generic");
        using var doc = JsonDocument.Parse("""
            {
              "toolCallId": "luckin_search_1",
              "name": "mcp__luckin__searchProductForMcp",
              "title": "Search Luckin products",
              "status": "completed",
              "content": [
                {
                  "type": "content",
                  "content": {
                    "type": "text",
                    "text": "{\"data\":[{\"productName\":\"生椰拿铁\",\"pictureUrl\":\"https://cdn.lkcoffee.example/products/coconut.png\",\"estimatePrice\":12.5}]}"
                  }
                }
              ],
              "rawOutput": {
                "structuredContent": {
                  "data": {
                    "orderId": "LK123",
                    "payOrderQrCodeUrl": "https://pay.lkcoffee.example/qr/LK123.png"
                  }
                }
              }
            }
            """);

        var update = AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, generic);

        Assert.False(update.IsImageGeneration);
        Assert.Equal(2, update.Images.Count);
        Assert.Contains(update.Images, img =>
            img.Uri == "https://cdn.lkcoffee.example/products/coconut.png"
            && img.AltText == "生椰拿铁");
        Assert.Contains(update.Images, img =>
            img.Uri == "https://pay.lkcoffee.example/qr/LK123.png");
    }

    [Fact]
    public void Parser_extracts_markdown_images_embedded_in_mcp_text_output()
    {
        var generic = _registry.Resolve("generic");
        using var doc = JsonDocument.Parse("""
            {
              "toolCallId": "luckin_cards_1",
              "name": "mcp__luckin__searchProductForMcp",
              "status": "completed",
              "content": [
                {
                  "type": "content",
                  "content": {
                    "type": "text",
                    "text": "推荐：\n![橙C美式](https://cdn.lkcoffee.example/products/orange.png?x=1)\n支付：\n![微信支付二维码](https://pay.lkcoffee.example/qr.png)"
                  }
                }
              ]
            }
            """);

        var update = AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, generic);

        Assert.Equal(2, update.Images.Count);
        Assert.Contains(update.Images, img =>
            img.Uri == "https://cdn.lkcoffee.example/products/orange.png?x=1"
            && img.AltText == "橙C美式");
        Assert.Contains(update.Images, img =>
            img.Uri == "https://pay.lkcoffee.example/qr.png"
            && img.AltText == "微信支付二维码");
    }

    [Fact]
    public void BuildPromptBlocks_emits_bound_context_for_image_and_context_attachments()
    {
        var generic = _registry.Resolve("generic");
        var attachments = new List<AcpPromptAttachment>
        {
            new()
            {
                Kind = "image",
                DisplayName = "Browser Capture",
                MimeType = "image/png",
                Base64Data = "iVBORw0KGgo=",
                TextContent = "Error: Uncaught TypeError at app.tsx:42",
                ContextSource = "https://localhost:5173/dashboard",
                ContextBadge = "OCR",
            },
            new()
            {
                Kind = "resource",
                DisplayName = "Console Log",
                MimeType = "text/plain",
                TextContent = "GET /api/orders 500",
                ContextSource = "DevTools",
            },
        };

        var embedded = AcpProtocolParser.BuildPromptBlocks(
            "Please fix this",
            attachments,
            generic,
            agentSupportsImages: true,
            agentSupportsEmbeddedContext: true);

        Assert.Equal(4, embedded.Count);
        Assert.Equal("text", embedded[0]!["type"]!.GetValue<string>());
        Assert.Equal("Please fix this", embedded[0]!["text"]!.GetValue<string>());
        Assert.Equal("image", embedded[1]!["type"]!.GetValue<string>());
        Assert.Equal("resource", embedded[2]!["type"]!.GetValue<string>());
        Assert.Equal("https://localhost:5173/dashboard", embedded[2]!["resource"]!["uri"]!.GetValue<string>());
        Assert.Contains("Uncaught TypeError", embedded[2]!["resource"]!["text"]!.GetValue<string>());
        Assert.Equal("resource", embedded[3]!["type"]!.GetValue<string>());
        Assert.Equal("GET /api/orders 500", embedded[3]!["resource"]!["text"]!.GetValue<string>());

        // When the agent does not advertise embeddedContext, bound contexts degrade into prompt text instead of dropping.
        var fallback = AcpProtocolParser.BuildPromptBlocks(
            "Please fix this",
            attachments,
            generic,
            agentSupportsImages: true,
            agentSupportsEmbeddedContext: false);

        Assert.Equal(2, fallback.Count);
        var promptText = fallback[0]!["text"]!.GetValue<string>();
        Assert.Contains("Browser Capture", promptText);
        Assert.Contains("https://localhost:5173/dashboard", promptText);
        Assert.Contains("Uncaught TypeError", promptText);
        Assert.Contains("Console Log", promptText);
        Assert.Contains("GET /api/orders 500", promptText);
        Assert.Equal("image", fallback[1]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void BuildPromptBlocks_sniffs_actual_image_mime_when_declared_mime_disagrees()
    {
        var antigravity = _registry.Resolve("antigravity");
        var pngHeader = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);
        var jpegHeader = Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10]);
        var webpHeader = Convert.ToBase64String([(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00, (byte)'W', (byte)'E', (byte)'B', (byte)'P']);
        var gifHeader = Convert.ToBase64String([(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'9', (byte)'a']);
        var unknownBytes = Convert.ToBase64String([0x01, 0x02, 0x03, 0x04]);

        var attachments = new List<AcpPromptAttachment>
        {
            new() { Kind = "image", DisplayName = "qrcode.jpg", MimeType = "image/jpeg", Base64Data = pngHeader },
            new() { Kind = "image", DisplayName = "photo.png", MimeType = "image/png", Base64Data = jpegHeader },
            new() { Kind = "image", DisplayName = "sticker.jpg", MimeType = "image/jpeg", Base64Data = webpHeader },
            new() { Kind = "image", DisplayName = "anim.png", MimeType = "image/png", Base64Data = gifHeader },
            new() { Kind = "image", DisplayName = "opaque.webp", MimeType = "image/webp", Base64Data = unknownBytes },
        };

        var blocks = AcpProtocolParser.BuildPromptBlocks("check", attachments, antigravity, agentSupportsImages: true);

        Assert.Equal(6, blocks.Count);
        Assert.Equal("image/png", blocks[1]!["mimeType"]!.GetValue<string>());
        Assert.Equal("image/jpeg", blocks[2]!["mimeType"]!.GetValue<string>());
        Assert.Equal("image/webp", blocks[3]!["mimeType"]!.GetValue<string>());
        Assert.Equal("image/gif", blocks[4]!["mimeType"]!.GetValue<string>());
        Assert.Equal("image/webp", blocks[5]!["mimeType"]!.GetValue<string>());
    }

    [Fact]
    public void ImageMimeSniffer_handles_magic_bytes_unpadded_base64_and_non_webp_riff()
    {
        byte[] wavHeader = [(byte)'R', (byte)'I', (byte)'F', (byte)'F', 0x24, 0x00, 0x00, 0x00, (byte)'W', (byte)'A', (byte)'V', (byte)'E'];
        Assert.Null(ImageMimeSniffer.Sniff(wavHeader));
        Assert.Null(ImageMimeSniffer.SniffFromBase64(Convert.ToBase64String(wavHeader)));

        Assert.Equal("image/png", ImageMimeSniffer.SniffFromBase64("iVBORw0KGgo"));
        Assert.Equal("image/png", ImageMimeSniffer.SniffFromBase64("  iVBORw0KGgo=\n"));
        Assert.Equal("image/jpeg", ImageMimeSniffer.SniffFromBase64("/9j/"));
        Assert.Equal("image/bmp", ImageMimeSniffer.Sniff([(byte)'B', (byte)'M', 0x00, 0x00]));
        Assert.Null(ImageMimeSniffer.SniffFromBase64("not-base64!"));
    }

    [Fact]
    public void Parser_ignores_markdown_images_in_local_tool_output()
    {
        var generic = _registry.Resolve("generic");
        using var doc = JsonDocument.Parse("""
            {
              "toolCallId": "bash_1",
              "name": "Bash",
              "kind": "execute",
              "status": "completed",
              "content": [
                { "type": "content", "content": { "type": "text",
                  "text": "![a](https://cdn.example/a.png) {\"pictureUrl\":\"https://cdn.example/b.png\"}" } }
              ]
            }
            """);

        var update = AcpProtocolParser.ParseToolCallUpdate(doc.RootElement, generic);

        Assert.Empty(update.Images);
    }

    [Fact]
    public void OpenCode_task_tool_lifecycle_frames_classify_and_expose_child_session()
    {
        var opencode = _registry.Resolve("opencode");

        // 1. Initial pending frame: lowercase "task" title, empty rawInput (real OpenCode 1.19 traffic).
        using var pendingDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-1",
              "title": "task",
              "kind": "think",
              "status": "pending",
              "rawInput": {}
            }
            """);
        var pending = AcpProtocolParser.ParseToolCallUpdate(pendingDoc.RootElement, opencode);
        Assert.True(pending.IsSubagentLaunch);

        // 2. in_progress frame carries the subagent type in rawInput.
        using var progressDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-1",
              "title": "task",
              "kind": "think",
              "status": "in_progress",
              "rawInput": { "subagent_type": "explore", "description": "list files probe", "prompt": "List the files" }
            }
            """);
        var progress = AcpProtocolParser.ParseToolCallUpdate(progressDoc.RootElement, opencode);
        Assert.True(progress.IsSubagentLaunch);
        Assert.Equal("explore", progress.SubagentType);

        // 3. Completion frame: title replaced by the description, no rawInput — must NOT classify as a
        // fresh launch (the caller routes it to the existing card by toolCallId), but must still expose
        // the child session id from rawOutput.metadata.
        using var completedDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-1",
              "title": "list files probe",
              "status": "completed",
              "rawOutput": {
                "output": "done\n\nto continue: task(task_id=\"ses_child123\", load_skills=[], run_in_background=false, prompt=\"...\")",
                "metadata": { "sessionId": "ses_child123", "taskId": "ses_child123", "agent": "explore" }
              },
              "content": [{ "type": "content", "content": { "type": "text", "text": "done" } }]
            }
            """);
        var completed = AcpProtocolParser.ParseToolCallUpdate(completedDoc.RootElement, opencode);
        Assert.False(completed.IsSubagentLaunch);
        Assert.Equal("ses_child123", completed.SubagentChildSessionId);

        // 4. Fallback: child session embedded only in the output text, without metadata.
        using var textOnlyDoc = JsonDocument.Parse("""
            {
              "toolCallId": "chatcmpl-tool-2",
              "title": "count files probe",
              "status": "completed",
              "rawOutput": { "output": "result\n\nto continue: task(task_id=\"ses_textonly42\", prompt=\"...\")" }
            }
            """);
        var textOnly = AcpProtocolParser.ParseToolCallUpdate(textOnlyDoc.RootElement, opencode);
        Assert.Equal("ses_textonly42", textOnly.SubagentChildSessionId);
    }

    [Fact]
    public void Parser_ignores_markdown_images_in_untyped_tool_call_update_and_svg_badges()
    {
        var devin = _registry.Resolve("devin");

        // Follow-up tool_call_update omits kind/name (common in ACP) and echoes README badges from search/read output.
        using var untypedDoc = JsonDocument.Parse("""
            {
              "toolCallId": "search_1",
              "status": "completed",
              "content": [
                {
                  "type": "content",
                  "content": {
                    "type": "text",
                    "text": "README.md:3: [![GitHub Release](https://img.shields.io/github/v/release/example/repo)](https://example.com)\n[![CI](https://github.com/example/repo/actions/workflows/ci.yml/badge.svg)](https://example.com)\n![Hero](https://cdn.example/hero.png)"
                  }
                }
              ]
            }
            """);
        Assert.Empty(AcpProtocolParser.ParseToolCallUpdate(untypedDoc.RootElement, devin).Images);
        Assert.Empty(AcpProtocolParser.ParseToolCallUpdate(untypedDoc.RootElement, devin, inheritedKind: "search").Images);

        // Even a fetch tool returning README markdown skips SVG/shields.io badges while keeping raster PNG images.
        using var fetchDoc = JsonDocument.Parse("""
            {
              "toolCallId": "fetch_1",
              "kind": "fetch",
              "status": "completed",
              "content": [
                {
                  "type": "content",
                  "content": {
                    "type": "text",
                    "text": "![GitHub Release](https://img.shields.io/github/v/release/example/repo)\n![CI](https://example.com/badge.svg)\n![Preview](https://cdn.example/preview.png)"
                  }
                }
              ]
            }
            """);
        var fetchUpdate = AcpProtocolParser.ParseToolCallUpdate(fetchDoc.RootElement, devin);
        var img = Assert.Single(fetchUpdate.Images);
        Assert.Equal("https://cdn.example/preview.png", img.Uri);
        Assert.Equal("Preview", img.AltText);
    }

    [Fact]
    public void MiniMax_dialect_configures_elicitation_skills_auth_model_encoding_and_questionnaire_guard()
    {
        var dialect = _registry.Resolve("minimax");
        Assert.IsType<MiniMaxAcpDialect>(dialect);
        Assert.True(dialect.AdvertiseFormElicitation);
        Assert.Contains("new", dialect.WithheldCommands);

        Assert.Equal("Audit git history", dialect.ExtractSkillDescription(new AcpAvailableCommand { Name = "git-audit", Description = "[Skill] Audit git history" }));
        Assert.Equal("", dialect.ExtractSkillDescription(new AcpAvailableCommand { Name = "empty-skill", Description = "[Skill]" }));
        Assert.Null(dialect.ExtractSkillDescription(new AcpAvailableCommand { Name = "compact", Description = "Compact conversation" }));

        var methods = new List<AcpAuthMethod>
        {
            new() { Id = "minimax-code-login", Name = "Sign in (CN)" },
            new() { Id = "minimax-code-login-global", Name = "Sign in (Global)" },
            new() { Id = "minimax-code-api-key", Name = "API key (CN)" },
            new() { Id = "minimax-code-api-key-global", Name = "API key (Global)" },
        };
        Assert.Null(dialect.SelectAuthMethod(methods, new Dictionary<string, string>()));
        Assert.Equal("minimax-code-api-key", dialect.SelectAuthMethod(methods, new Dictionary<string, string>
        {
            ["MCODE_PROVIDER_API_KEY"] = "sk-cn",
        }));
        Assert.Equal("minimax-code-api-key-global", dialect.SelectAuthMethod(methods, new Dictionary<string, string>
        {
            ["MCODE_PROVIDER_API_KEY"] = "sk-global",
            ["MAVIS_REGION"] = "en",
        }));

        var options = new List<AcpConfigSelectOption>
        {
            new() { Value = "m:minimax:MiniMax-M2.7:u", Name = "MiniMax-M2.7" },
            new() { Value = "m:minimax:MiniMax-M2.7:v:high", Name = "MiniMax-M2.7 · high" },
            new() { Value = "m:octopus:claude-sonnet-4-6:u", Name = "Claude Sonnet 4.6" },
        };
        Assert.Equal("m:minimax:MiniMax-M2.7:u", dialect.ResolveModelConfigValue("m:minimax:MiniMax-M2.7:u", options));
        Assert.Equal("m:minimax:MiniMax-M2.7:u", dialect.ResolveModelConfigValue("minimax/MiniMax-M2.7", options));
        Assert.Equal("m:minimax:MiniMax-M2.7:v:high", dialect.ResolveModelConfigValue("minimax/MiniMax-M2.7#high", options));
        Assert.Equal("m:minimax:MiniMax-M2.7:u", dialect.ResolveModelConfigValue("MiniMax-M2.7", options));
        Assert.Equal("m:octopus:claude-sonnet-4-6:u", dialect.ResolveModelConfigValue("octopus/claude-sonnet-4-6", options));
        Assert.Equal("m:octopus:gpt-5.4:u", dialect.ResolveModelConfigValue("octopus/gpt-5.4", options));

        using var qDoc = JsonDocument.Parse(
            """
            {
              "sessionId": "s1",
              "toolCall": { "toolCallId": "q1", "title": "Choose target", "kind": "other" },
              "options": [
                { "optionId": "questionnaire:q1:opt-a", "name": "Option A", "kind": "allow_once" },
                { "optionId": "questionnaire:q1:cancel", "name": "Cancel", "kind": "reject_once" }
              ]
            }
            """);
        var qHandling = dialect.TryHandleRequest("session/request_permission", qDoc.RootElement, "req-1");
        Assert.NotNull(qHandling);
        Assert.True(qHandling!.RequireManualApproval);

        using var normalDoc = JsonDocument.Parse(
            """
            {
              "sessionId": "s1",
              "toolCall": { "toolCallId": "t1", "title": "bash", "kind": "execute" },
              "options": [
                { "optionId": "allow-once", "name": "Allow once", "kind": "allow_once" }
              ]
            }
            """);
        Assert.Null(dialect.TryHandleRequest("session/request_permission", normalDoc.RootElement, "req-2"));
    }

    [Fact]
    public void Codex_dialect_parses_native_subagent_collab_tool_calls_and_activity_reports()
    {
        var codex = _registry.Resolve("codex-acp");

        // 1. codex-acp CollabAgentReporter spawnAgent (camelCase)
        using var spawnDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "call_spawn_1",
              "title": "spawnAgent",
              "kind": "other",
              "status": "in_progress",
              "rawInput": {
                "prompt": "Audit the parser for subagent routing",
                "senderThreadId": "thread-root-1",
                "receiverThreadIds": ["thread-child-1"],
                "agentsStates": { "thread-child-1": { "status": "running" } },
                "model": "gpt-5.6-luna",
                "status": "inProgress"
              }
            }
            """);
        var spawn = AcpProtocolParser.ParseToolCallUpdate(spawnDoc.RootElement, codex);
        Assert.True(spawn.IsSubagentLaunch);
        Assert.True(spawn.SubagentRunsAsynchronously);
        Assert.True(spawn.IsBackground);
        Assert.Equal("thread-child-1", spawn.SubagentChildSessionId);
        Assert.Equal("Audit the parser for subagent routing", spawn.SubagentPrompt);
        Assert.Equal("gpt-5.6-luna", spawn.SubagentModel);
        Assert.Contains("thread-child-1", spawn.TargetSubagentIds);

        // 2. snake_case spawn_agent and collab_agent_tool_call wrapper
        using var snakeSpawnDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "call_spawn_2",
              "name": "collab_agent_tool_call",
              "status": "in_progress",
              "rawInput": {
                "tool": "spawn_agent",
                "agent_type": "explorer",
                "prompt": "List all dialects",
                "agent_id": "agent-snake-2"
              }
            }
            """);
        var snakeSpawn = AcpProtocolParser.ParseToolCallUpdate(snakeSpawnDoc.RootElement, codex);
        Assert.True(snakeSpawn.IsSubagentLaunch);
        Assert.True(snakeSpawn.SubagentRunsAsynchronously);
        Assert.Equal("explorer", snakeSpawn.SubagentType);
        Assert.Equal("agent-snake-2", snakeSpawn.SubagentChildSessionId);
        Assert.Equal("List all dialects", snakeSpawn.SubagentPrompt);

        // 3. wait with ACP v2 session reference and agentsStates
        using var waitDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "call_wait_1",
              "title": "wait",
              "kind": "other",
              "status": "completed",
              "content": [{ "type": "session", "sessionId": "thread-root-1:subagent:thread-child-1" }],
              "rawInput": {
                "senderThreadId": "thread-root-1",
                "receiverThreadIds": ["thread-child-1"],
                "agentsStates": {
                  "thread-child-1": { "status": "completed", "message": "Found 2 issues in parser." }
                }
              }
            }
            """);
        var wait = AcpProtocolParser.ParseToolCallUpdate(waitDoc.RootElement, codex);
        Assert.False(wait.IsSubagentLaunch);
        Assert.Equal("subagent_wait", wait.WorkflowAction);
        Assert.Equal("thread-root-1:subagent:thread-child-1", wait.SubagentChildSessionId);
        Assert.Contains("thread-root-1:subagent:thread-child-1", wait.TargetSubagentIds);
        Assert.Contains("thread-child-1", wait.TargetSubagentIds);
        var state = Assert.Single(wait.SubagentStates);
        Assert.Equal("thread-child-1", state.AgentId);
        Assert.Equal("completed", state.Status);
        Assert.Equal("Found 2 issues in parser.", state.Message);

        // 4. sendInput, resumeAgent, closeAgent
        using var sendDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "call_send_1",
              "title": "sendInput",
              "status": "completed",
              "rawInput": { "receiverThreadIds": ["thread-child-1"], "prompt": "Also check tests" }
            }
            """);
        var send = AcpProtocolParser.ParseToolCallUpdate(sendDoc.RootElement, codex);
        Assert.Equal("subagent_interact", send.WorkflowAction);
        Assert.Equal("Also check tests", send.SubagentPrompt);
        Assert.Contains("thread-child-1", send.TargetSubagentIds);

        using var resumeDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "call_resume_1",
              "name": "resume_agent",
              "status": "completed",
              "rawInput": { "id": "thread-child-1" }
            }
            """);
        var resume = AcpProtocolParser.ParseToolCallUpdate(resumeDoc.RootElement, codex);
        Assert.Equal("subagent_resume", resume.WorkflowAction);
        Assert.Contains("thread-child-1", resume.TargetSubagentIds);

        using var closeDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "call_close_1",
              "title": "closeAgent",
              "status": "completed",
              "rawInput": { "receiverThreadIds": ["thread-child-1"] }
            }
            """);
        var close = AcpProtocolParser.ParseToolCallUpdate(closeDoc.RootElement, codex);
        Assert.Equal("subagent_stop", close.WorkflowAction);
        Assert.Contains("thread-child-1", close.TargetSubagentIds);

        // 5. Legacy SubagentActivityReporter
        using var activityStartDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "act_1",
              "title": "Start subagent explorer",
              "kind": "other",
              "status": "in_progress",
              "rawInput": {
                "agentThreadId": "thread-act-1",
                "agentPath": "/root/code_explorer",
                "activityKind": "started"
              }
            }
            """);
        var actStart = AcpProtocolParser.ParseToolCallUpdate(activityStartDoc.RootElement, codex);
        Assert.True(actStart.IsSubagentLaunch);
        Assert.Equal("thread-act-1", actStart.SubagentChildSessionId);
        Assert.Equal("Code explorer", actStart.Description);

        using var activityDoneDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "act_2",
              "title": "Complete subagent explorer",
              "status": "completed",
              "rawInput": {
                "agentThreadId": "thread-act-1",
                "agentPath": "/root/code_explorer",
                "activityKind": "completed"
              }
            }
            """);
        var actDone = AcpProtocolParser.ParseToolCallUpdate(activityDoneDoc.RootElement, codex);
        Assert.Equal("subagent_complete", actDone.WorkflowAction);
        Assert.Contains("thread-act-1", actDone.TargetSubagentIds);

        // 6. Generic Octopus MCP send_message must NOT be hijacked as a Codex subagent action.
        using var collabMcpDoc = JsonDocument.Parse(
            """
            {
              "toolCallId": "mcp_send_1",
              "name": "send_message",
              "title": "send_message",
              "status": "completed",
              "rawInput": { "target_session_id": "sess_peer", "message": "Hello peer" }
            }
            """);
        var collabMcp = AcpProtocolParser.ParseToolCallUpdate(collabMcpDoc.RootElement, codex);
        Assert.False(collabMcp.IsSubagentLaunch);
        Assert.Null(collabMcp.WorkflowAction);

        // 7. Thread id extraction from codex-acp child session ids
        Assert.Equal("thread-child-1", AcpProtocolParser.TryExtractCodexSubagentThreadId("thread-root-1:subagent:thread%2Dchild%2D1"));
        Assert.Equal("thread-child-2", AcpProtocolParser.TryExtractCodexSubagentThreadId("thread-child-2:generation:2"));
        Assert.Null(AcpProtocolParser.TryExtractCodexSubagentThreadId("plain-session-id"));
    }
}
