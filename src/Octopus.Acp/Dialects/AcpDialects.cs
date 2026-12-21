using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;

namespace Octopus.Acp.Dialects;

/// <summary>Standard ACP v1 dialect used when an agent follows the spec without special quirks.</summary>
public sealed class GenericAcpDialect : IAcpDialect
{
    public static GenericAcpDialect Instance { get; } = new();
    public string Id => "generic";
}

/// <summary>Doubao reports per-server stdio MCP startup failures and benefits from a degraded-session retry.</summary>
public sealed class DoubaoAcpDialect : IAcpDialect
{
    public string Id => "doubao";
    public bool DropFailedMcpServersOnStartup => true;
}

/// <summary>Registry mapping <c>AgentAcpDefinition.Dialect</c> names to their Orca-referenced compatibility adapters.</summary>
public sealed class AcpDialectRegistry
{
    public static AcpDialectRegistry Shared { get; } = new();
    private readonly Dictionary<string, IAcpDialect> _dialects;

    public AcpDialectRegistry()
    {
        IAcpDialect[] builtIn =
        [
            GenericAcpDialect.Instance,
            new OpenCodeAcpDialect(),
            new AntigravityAcpDialect(),
            new CursorAcpDialect(),
            new GrokAcpDialect(),
            new GeminiAcpDialect(),
            new CopilotAcpDialect(),
            new QwenCodeAcpDialect(),
            new CodeBuddyAcpDialect(),
            new KimiAcpDialect(),
            new KiroAcpDialect(),
            new GooseAcpDialect(),
            new DroidAcpDialect(),
            new ClineAcpDialect(),
            new AuggieAcpDialect(),
            new OmpAcpDialect(),
            new DevinAcpDialect(),
            new HermesAcpDialect(),
            new MiniMaxAcpDialect(),
            new DoubaoAcpDialect(),
            new ClaudeAdapterDialect(),
            new CodexAdapterDialect(),
        ];
        _dialects = builtIn.ToDictionary(d => d.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IAcpDialect Resolve(string? dialectId) =>
        !string.IsNullOrWhiteSpace(dialectId) && _dialects.TryGetValue(dialectId, out var found)
            ? found
            : GenericAcpDialect.Instance;

    public IReadOnlyCollection<string> RegisteredIds => _dialects.Keys;
}

internal static class DialectJsonHelpers
{
    public static string? Str(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    public static int? Int(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.TryGetInt32(out var n)
            ? n
            : null;

    public static JsonElement? Obj(JsonElement? el, string prop) =>
        el is { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(prop, out var v)
        && v.ValueKind == JsonValueKind.Object
            ? v
            : null;

    public static AcpQuestionRequest? ReadPermissionAsQuestion(JsonElement? parameters, string requestId, string fallbackTitle)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } obj) return null;
        if (!obj.TryGetProperty("options", out var optsEl) || optsEl.ValueKind != JsonValueKind.Array) return null;
        var options = new List<AcpQuestionOption>();
        foreach (var opt in optsEl.EnumerateArray())
        {
            var id = Str(opt, "optionId");
            var name = Str(opt, "name");
            if (!string.IsNullOrEmpty(id))
            {
                options.Add(new AcpQuestionOption { Id = id, Label = string.IsNullOrEmpty(name) ? id : name });
            }
        }
        if (options.Count == 0) return null;

        string? prompt = null;
        if (obj.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object)
        {
            if (tc.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in contentArr.EnumerateArray())
                {
                    if (Str(block, "type") == "content"
                        && Obj(block, "content") is { } inner
                        && Str(inner, "type") == "text"
                        && Str(inner, "text") is { Length: > 0 } text)
                    {
                        prompt = text;
                        break;
                    }
                }
            }
            prompt ??= Str(tc, "title");
        }

        return new AcpQuestionRequest
        {
            RequestId = requestId,
            Title = fallbackTitle,
            Questions =
            [
                new AcpQuestionItem
                {
                    Id = "choice",
                    Prompt = prompt ?? fallbackTitle,
                    Options = options,
                },
            ],
        };
    }

    public static JsonNode BuildPermissionSelectedReply(IReadOnlyDictionary<string, IReadOnlyList<string>>? answers)
    {
        var chosen = answers?.Values.FirstOrDefault()?.FirstOrDefault();
        if (string.IsNullOrEmpty(chosen))
        {
            return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
        }
        return new JsonObject
        {
            ["outcome"] = new JsonObject
            {
                ["outcome"] = "selected",
                ["optionId"] = chosen,
            },
        };
    }
}

/// <summary>OpenCode & MiMo Code (Orca <c>opencode-dialect.ts</c>).</summary>
public sealed class OpenCodeAcpDialect : IAcpDialect
{
    public string Id => "opencode";
    public bool AdvertiseFormElicitation => true;
    public bool LinksFileMentions => true;
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["clear", "reset"];
    public IReadOnlyDictionary<string, string> InteractionModes { get; } = new Dictionary<string, string>
    {
        ["default"] = "build",
        ["plan"] = "plan",
    };

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (update.RawInput is { ValueKind: JsonValueKind.Object } input)
        {
            update.Command ??= DialectJsonHelpers.Str(input, "command");
        }
        if (update.RawOutput is not { ValueKind: JsonValueKind.Object } raw) return;
        var meta = DialectJsonHelpers.Obj(raw, "metadata");
        if (update.Stdout is null)
        {
            update.Stdout = DialectJsonHelpers.Str(raw, "output") ?? DialectJsonHelpers.Str(meta, "output");
        }
        if (update.ExitCode is null)
        {
            update.ExitCode = DialectJsonHelpers.Int(meta, "exit");
        }
    }
}

/// <summary>Antigravity CLI (<c>agy acp</c>, Orca <c>antigravity-dialect.ts</c>).</summary>
public sealed partial class AntigravityAcpDialect : IAcpDialect
{
    public string Id => "antigravity";
    public AcpSkillProfile SkillProfile { get; } = new('/', [".agents/skills", ".gemini/skills", ".gemini/config/skills", ".gemini/antigravity/skills"]);
    public bool AdvertiseFormElicitation => true;
    public bool ReactiveWakeups => true;
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["logout"];

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (update.Kind == "execute" && string.IsNullOrEmpty(update.Name))
        {
            update.Name = "execute";
        }
        if (update.RawInput is { ValueKind: JsonValueKind.Object } input)
        {
            update.Command ??= DialectJsonHelpers.Str(input, "CommandLine")
                ?? DialectJsonHelpers.Str(input, "command_line")
                ?? DialectJsonHelpers.Str(input, "commandLine");
            update.WorkingDirectory ??= DialectJsonHelpers.Str(input, "Cwd")
                ?? DialectJsonHelpers.Str(input, "WorkingDirectory")
                ?? DialectJsonHelpers.Str(input, "working_dir")
                ?? DialectJsonHelpers.Str(input, "workingDir")
                ?? DialectJsonHelpers.Str(input, "cwd");
            update.Description ??= DialectJsonHelpers.Str(input, "toolSummary");
        }
        if (update.IsSubagentLaunch
            && !string.IsNullOrWhiteSpace(update.Description)
            && (string.IsNullOrWhiteSpace(update.Title)
                || string.Equals(update.Title, "Run invoke_subagent", StringComparison.OrdinalIgnoreCase)))
        {
            update.Title = update.Description;
        }
        if (update.RawOutput is { ValueKind: JsonValueKind.Object } output)
        {
            update.Stdout ??= DialectJsonHelpers.Str(output, "combinedOutput")
                ?? DialectJsonHelpers.Str(output, "combined_output")
                ?? DialectJsonHelpers.Str(output, "output");
            update.ExitCode ??= DialectJsonHelpers.Int(output, "exitCode")
                ?? DialectJsonHelpers.Int(output, "exit_code");
            if (!string.IsNullOrEmpty(update.Stdout) && update.TextOutputs.Count > 0)
            {
                var trimmedStdout = update.Stdout.Trim();
                update.TextOutputs.RemoveAll(t => string.Equals(t.Trim(), trimmedStdout, StringComparison.Ordinal));
            }
        }
    }

    public AcpDialectRequestHandling? TryHandleRequest(string method, JsonElement? parameters, string requestId)
    {
        if (method != "session/request_permission" || parameters is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }
        var tcId = DialectJsonHelpers.Str(DialectJsonHelpers.Obj(obj, "toolCall"), "toolCallId");
        // Formless servers ask via interaction_ permissions: never auto-approve even in full-access mode.
        if (tcId is not null && tcId.StartsWith("interaction_", StringComparison.Ordinal))
        {
            var question = DialectJsonHelpers.ReadPermissionAsQuestion(parameters, requestId, "Antigravity Question");
            if (question is not null)
            {
                return new AcpDialectRequestHandling
                {
                    Question = question,
                    BuildQuestionReply = DialectJsonHelpers.BuildPermissionSelectedReply,
                    RequireManualApproval = true,
                };
            }
        }
        // Surface agy.security.warning metadata and force manual approval.
        if (obj.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
        {
            foreach (var opt in opts.EnumerateArray())
            {
                var warn = DialectJsonHelpers.Obj(DialectJsonHelpers.Obj(opt, "_meta"), "agy.security.warning");
                var message = DialectJsonHelpers.Str(warn, "message") ?? DialectJsonHelpers.Str(warn, "title");
                if (!string.IsNullOrWhiteSpace(message))
                {
                    return new AcpDialectRequestHandling
                    {
                        RequireManualApproval = true,
                        ApprovalNotice = message.Length > 512 ? message[..512] : message,
                    };
                }
            }
        }
        return null;
    }

    public AcpNonJsonLineHandling? ClassifyNonJsonStdoutLine(string line)
    {
        const string signInMessage = "Antigravity CLI requires sign-in. Sign in with 'agy' in a terminal on this host.";
        var trimmed = line.Trim();
        if (AcpSignInUrlRedactor.ContainsSignInUrl(trimmed))
        {
            return new AcpNonJsonLineHandling(true, "Antigravity CLI Google sign-in URL redacted.", signInMessage);
        }
        if (trimmed.StartsWith("Open the following link to authenticate", StringComparison.OrdinalIgnoreCase))
        {
            return new AcpNonJsonLineHandling(true, "Antigravity CLI is asking for interactive sign-in.", null);
        }
        return null;
    }

    public string? FormatPromptError(AcpRpcException error)
    {
        var text = error.DataSummary() ?? error.Message;
        var match = CloudCodePrefixRegex().Match(text);
        if (!match.Success) return null;
        try
        {
            using var doc = JsonDocument.Parse(text[match.Length..]);
            var message = DialectJsonHelpers.Str(DialectJsonHelpers.Obj(doc.RootElement, "error"), "message");
            return string.IsNullOrWhiteSpace(message) ? null : AcpSignInUrlRedactor.Redact(message);
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"^Cloud Code Assist API error \(\d{3}\):\s*", RegexOptions.CultureInvariant)]
    private static partial Regex CloudCodePrefixRegex();
}

/// <summary>Cursor Agent (<c>cursor-agent acp</c>, Orca <c>cursor-dialect.ts</c>).</summary>
public sealed partial class CursorAcpDialect : IAcpDialect
{
    private const string AskQuestionMethod = "cursor/ask_question";
    private const string CreatePlanMethod = "cursor/create_plan";
    private const string GenerateImageMethod = "cursor/generate_image";
    private const string UpdateTodosMethod = "cursor/update_todos";
    private const string TaskMethod = "cursor/task";
    private const string QuestionFallbackSkip = "__ask_question_skip__";

    public string Id => "cursor";
    public AcpSkillProfile SkillProfile { get; } = new('/', [".cursor/skills", ".agents/skills", ".claude/skills", ".codex/skills"]);
    public string FastConfigId => "fast";
    public string ThinkingConfigId => "thinking";
    public IReadOnlyDictionary<string, JsonNode> ExtraClientCapabilitiesMeta { get; } = new Dictionary<string, JsonNode>
    {
        ["parameterizedModelPicker"] = JsonValue.Create(true)!,
    };
    public IReadOnlyDictionary<string, string> ChatModelIdAliases { get; } = new Dictionary<string, string>
    {
        ["auto"] = "default",
    };
    public IReadOnlyDictionary<string, string> ChatEffortIdAliases { get; } = new Dictionary<string, string>
    {
        ["xhigh"] = "extra-high",
    };

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        foreach (var diff in update.Diffs)
        {
            if (diff.OldText == "-- /dev/null")
            {
                diff.OldText = null;
                diff.NewText = NewFileHeaderRegex().Replace(diff.NewText, "");
            }
        }
    }

    public string? ExtractSkillDescription(AcpAvailableCommand command)
    {
        var cleaned = SkillScopeRegex().Replace(command.Description, "");
        return cleaned == command.Description ? null : cleaned;
    }

    public AcpDialectRequestHandling? TryHandleRequest(string method, JsonElement? parameters, string requestId)
    {
        if (method == UpdateTodosMethod)
        {
            if (TryParseCursorTodos(parameters, out var entries, out var clearPlan))
            {
                return new AcpDialectRequestHandling
                {
                    ImmediateReply = new JsonObject(),
                    PlanEntries = entries,
                    ClearPlan = clearPlan,
                };
            }
            return new AcpDialectRequestHandling { ImmediateReply = new JsonObject() };
        }
        if (method == TaskMethod)
        {
            return new AcpDialectRequestHandling
            {
                ImmediateReply = new JsonObject(),
                ToolCallUpdate = ParseCursorTask(parameters, requestId),
            };
        }
        if (method == GenerateImageMethod)
        {
            var prompt = DialectJsonHelpers.Str(parameters, "prompt")
                ?? DialectJsonHelpers.Str(parameters, "description");
            var callId = DialectJsonHelpers.Str(parameters, "toolCallId")
                ?? DialectJsonHelpers.Str(parameters, "id")
                ?? $"cursor-image-{requestId}";
            var update = new AcpToolCallUpdate
            {
                ToolCallId = callId,
                Name = GenerateImageMethod,
                Title = string.IsNullOrWhiteSpace(prompt) ? "Generate image" : prompt,
                Kind = "image",
                IsImageGeneration = true,
                ImagePrompt = prompt,
                RawInput = parameters?.Clone(),
                RawOutput = parameters?.Clone(),
            };
            if (parameters is { ValueKind: JsonValueKind.Object } imgObj)
            {
                update.ImageAspectRatio = AcpProtocolParser.ExtractAspectRatio(imgObj);
                update.ImageProgress = AcpProtocolParser.ExtractProgress(imgObj);
                AcpProtocolParser.ExtractImagesFromPayload(imgObj, update.Images, prompt);
                update.Status = DialectJsonHelpers.Str(imgObj, "status")
                    ?? (update.Images.Count > 0 ? "completed" : "in_progress");
                if (DialectJsonHelpers.Str(imgObj, "error") is { Length: > 0 } err)
                {
                    update.Status = "failed";
                    update.Stderr = err;
                }
            }
            else
            {
                update.Status = "in_progress";
            }
            AcpProtocolParser.ClassifyToolSemantics(update);
            return new AcpDialectRequestHandling
            {
                ImmediateReply = new JsonObject(),
                ToolCallUpdate = update,
            };
        }
        if (method == CreatePlanMethod)
        {
            var plan = DialectJsonHelpers.Str(parameters, "plan")
                ?? DialectJsonHelpers.Str(parameters, "overview")
                ?? "The agent finished planning.";
            return new AcpDialectRequestHandling
            {
                ImmediateReply = new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "accepted" } },
                PlanMarkdown = plan,
            };
        }
        if (method == AskQuestionMethod && parameters is { ValueKind: JsonValueKind.Object } obj
            && obj.TryGetProperty("questions", out var qArr) && qArr.ValueKind == JsonValueKind.Array)
        {
            var items = new List<AcpQuestionItem>();
            foreach (var q in qArr.EnumerateArray())
            {
                var qid = DialectJsonHelpers.Str(q, "id") ?? $"q{items.Count + 1}";
                var prompt = DialectJsonHelpers.Str(q, "prompt") ?? "";
                var multi = q.TryGetProperty("allowMultiple", out var mEl) && mEl.ValueKind == JsonValueKind.True;
                var opts = new List<AcpQuestionOption>();
                if (q.TryGetProperty("options", out var oArr) && oArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in oArr.EnumerateArray())
                    {
                        var oid = DialectJsonHelpers.Str(o, "id");
                        var label = DialectJsonHelpers.Str(o, "label");
                        if (!string.IsNullOrEmpty(oid))
                        {
                            opts.Add(new AcpQuestionOption { Id = oid, Label = label ?? oid });
                        }
                    }
                }
                if (opts.Count > 0)
                {
                    items.Add(new AcpQuestionItem { Id = qid, Prompt = prompt, MultiSelect = multi, Options = opts });
                }
            }
            if (items.Count > 0)
            {
                return new AcpDialectRequestHandling
                {
                    Question = new AcpQuestionRequest
                    {
                        RequestId = requestId,
                        Title = DialectJsonHelpers.Str(obj, "title") ?? "Cursor Question",
                        Questions = items,
                    },
                    BuildQuestionReply = answers =>
                    {
                        if (answers is null)
                        {
                            return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
                        }
                        var arr = new JsonArray();
                        foreach (var (qid, selected) in answers)
                        {
                            var selArr = new JsonArray();
                            foreach (var s in selected) selArr.Add((JsonNode)JsonValue.Create(s));
                            arr.Add((JsonNode)new JsonObject { ["questionId"] = qid, ["selectedOptionIds"] = selArr });
                        }
                        return new JsonObject
                        {
                            ["outcome"] = new JsonObject { ["outcome"] = "answered", ["answers"] = arr },
                        };
                    },
                };
            }
        }
        if (method == "session/request_permission" && parameters is { ValueKind: JsonValueKind.Object } permObj
            && permObj.TryGetProperty("options", out var pOpts) && pOpts.ValueKind == JsonValueKind.Array)
        {
            var isFallbackQuestion = false;
            foreach (var opt in pOpts.EnumerateArray())
            {
                if (DialectJsonHelpers.Str(opt, "optionId") == QuestionFallbackSkip)
                {
                    isFallbackQuestion = true;
                    break;
                }
            }
            if (isFallbackQuestion && DialectJsonHelpers.ReadPermissionAsQuestion(parameters, requestId, "Cursor Question") is { } q)
            {
                return new AcpDialectRequestHandling
                {
                    Question = q,
                    BuildQuestionReply = DialectJsonHelpers.BuildPermissionSelectedReply,
                    RequireManualApproval = true,
                };
            }
        }
        return null;
    }

    public AcpRuntimeEvent? TryTranslateNotification(string method, JsonElement? parameters)
    {
        var sessionId = DialectJsonHelpers.Str(parameters, "sessionId");
        if (method == UpdateTodosMethod)
        {
            if (!TryParseCursorTodos(parameters, out var entries, out var clearPlan))
            {
                return null;
            }
            return clearPlan
                ? new AcpPlanRemovedEvent { SessionId = sessionId }
                : new AcpPlanEvent(entries ?? []) { SessionId = sessionId };
        }
        if (method == TaskMethod)
        {
            var update = ParseCursorTask(parameters, fallbackId: null);
            return update is null ? null : new AcpToolCallEvent(update) { SessionId = sessionId };
        }
        return null;
    }

    private static bool TryParseCursorTodos(
        JsonElement? parameters,
        out IReadOnlyList<AcpPlanEntry>? entries,
        out bool clearPlan)
    {
        entries = null;
        clearPlan = false;
        if (parameters is not { ValueKind: JsonValueKind.Object } obj)
        {
            return false;
        }
        if (!AcpProtocolParser.TryExtractTodoWorkflowEntries(obj, out var parsed, out var isClear, out var isReadOnly))
        {
            return false;
        }
        if (isReadOnly)
        {
            return false;
        }
        if (isClear)
        {
            clearPlan = true;
            return true;
        }
        entries = parsed;
        return parsed.Count > 0;
    }

    private static AcpToolCallUpdate? ParseCursorTask(JsonElement? parameters, string? fallbackId)
    {
        if (parameters is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }
        var meta = DialectJsonHelpers.Obj(obj, "metadata");
        var callId = DialectJsonHelpers.Str(obj, "toolCallId")
            ?? DialectJsonHelpers.Str(obj, "taskId")
            ?? DialectJsonHelpers.Str(obj, "task_id")
            ?? DialectJsonHelpers.Str(obj, "id")
            ?? (fallbackId is not null ? $"cursor-task-{fallbackId}" : null);
        if (string.IsNullOrWhiteSpace(callId))
        {
            return null;
        }
        var agentType = DialectJsonHelpers.Str(obj, "agentType")
            ?? DialectJsonHelpers.Str(obj, "subagentType")
            ?? DialectJsonHelpers.Str(obj, "subagent_type")
            ?? DialectJsonHelpers.Str(obj, "agent_type")
            ?? DialectJsonHelpers.Str(meta, "agentType")
            ?? DialectJsonHelpers.Str(meta, "subagentType")
            ?? DialectJsonHelpers.Str(meta, "agent_type")
            ?? "subagent";
        var description = DialectJsonHelpers.Str(obj, "description")
            ?? DialectJsonHelpers.Str(obj, "title")
            ?? DialectJsonHelpers.Str(obj, "summary");
        var prompt = DialectJsonHelpers.Str(obj, "prompt")
            ?? DialectJsonHelpers.Str(obj, "task")
            ?? DialectJsonHelpers.Str(obj, "input");
        var errorText = DialectJsonHelpers.Str(obj, "error");
        var rawStatus = DialectJsonHelpers.Str(obj, "status") ?? DialectJsonHelpers.Str(obj, "state");
        var status = rawStatus?.Trim().ToLowerInvariant() switch
        {
            "completed" or "done" or "finished" or "success" or "succeeded" => "completed",
            "failed" or "error" or "cancelled" or "canceled" or "aborted" => "failed",
            "pending" or "queued" => "pending",
            "running" or "in_progress" or "in-progress" or "started" or "active" => "in_progress",
            _ => !string.IsNullOrWhiteSpace(errorText) ? "failed" : "in_progress",
        };
        var output = DialectJsonHelpers.Str(obj, "output") ?? DialectJsonHelpers.Str(obj, "result");
        return new AcpToolCallUpdate
        {
            ToolCallId = callId,
            Name = TaskMethod,
            Title = !string.IsNullOrWhiteSpace(description) ? description : $"Subagent: {agentType}",
            Kind = "think",
            Status = status,
            IsSubagentLaunch = true,
            SubagentType = agentType,
            Description = description ?? prompt,
            SubagentPrompt = prompt,
            SubagentChildSessionId = DialectJsonHelpers.Str(obj, "childSessionId")
                ?? DialectJsonHelpers.Str(meta, "sessionId")
                ?? DialectJsonHelpers.Str(meta, "childSessionId"),
            Stdout = output,
            Stderr = errorText,
        };
    }

    [GeneratedRegex(@"^\+\+ b/[^\n]*\n?", RegexOptions.CultureInvariant)]
    private static partial Regex NewFileHeaderRegex();

    [GeneratedRegex(@"\s*\((?:project |user |builtin )?skill\)$", RegexOptions.CultureInvariant)]
    private static partial Regex SkillScopeRegex();
}

/// <summary>Grok CLI (<c>grok agent stdio</c>, Orca <c>grok-dialect.ts</c>).</summary>
public sealed class GrokAcpDialect : IAcpDialect
{
    private const string SuggestPromptMethod = "_x.ai/suggestPrompt";
    private static readonly TimeSpan SuggestPromptTimeout = TimeSpan.FromSeconds(15);

    public string Id => "grok";
    public bool SupportsPromptSuggestions => true;

    public string? SelectAuthMethod(IReadOnlyList<AcpAuthMethod> advertised, IReadOnlyDictionary<string, string> env)
    {
        if (env.TryGetValue("XAI_API_KEY", out var key) && !string.IsNullOrWhiteSpace(key)
            && advertised.Any(m => m.Id == "xai.api_key"))
        {
            return "xai.api_key";
        }
        return advertised.Any(m => m.Id == "cached_token") ? "cached_token" : null;
    }

    public AcpPromptSuggestionPullRequest BuildPromptSuggestionPullRequest(string sessionId, long generation) =>
        new(
            SuggestPromptMethod,
            new JsonObject
            {
                ["sessionId"] = sessionId,
                ["generation"] = generation,
            },
            SuggestPromptTimeout);

    public bool TryParsePromptSuggestionPullResponse(
        JsonElement response,
        long expectedGeneration,
        out IReadOnlyList<string> suggestions)
    {
        suggestions = [];
        if (response.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (response.TryGetProperty("generation", out var genEl)
            && genEl.ValueKind == JsonValueKind.Number
            && genEl.TryGetInt64(out var actualGeneration)
            && actualGeneration != expectedGeneration)
        {
            return false;
        }
        if (!response.TryGetProperty("suggestion", out var suggestionEl))
        {
            return false;
        }
        if (suggestionEl.ValueKind == JsonValueKind.String
            && AcpProtocolParser.NormalizePromptSuggestionText(suggestionEl.GetString()) is { } normalized)
        {
            suggestions = [normalized];
        }
        return true;
    }
}

/// <summary>Gemini CLI (<c>gemini --acp</c>, Orca <c>gemini-dialect.ts</c>).</summary>
public sealed partial class GeminiAcpDialect : IAcpDialect
{
    private static readonly HashSet<string> BuiltInSubagentToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "invoke_agent",
        "delegate_to_agent",
        "codebase_investigator",
        "generalist",
        "cli_help",
        "browser_agent",
    };

    public string Id => "gemini";
    public bool LinksFileMentions => true;

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        // gemini --acp omits tool `name` and `rawInput` on tool_call/tool_call_update, encoding the tool name
        // in toolCallId (`<name>__<rawCallId>` or `<name>-<epochMs>-<counter>`) and invocation description in `title`.
        if (string.IsNullOrWhiteSpace(update.Name) && !string.IsNullOrWhiteSpace(update.ToolCallId))
        {
            var extracted = ExtractToolNameFromCallId(update.ToolCallId);
            if (!string.IsNullOrEmpty(extracted))
            {
                update.Name = extracted;
                // Re-run generic semantic classification now that Name is known so any RawInput payloads
                // (e.g. write_todos.todos, tracker_create_task, invoke_agent) are parsed before title fallbacks.
                AcpProtocolParser.ClassifyToolSemantics(update);
            }
        }

        var trimmedTitle = update.Title?.Trim() ?? "";
        var toolName = update.Name;

        // 1. Subagent delegation / execution (invoke_agent, DelegateInvocation, LocalSubagentInvocation, RemoteAgentInvocation, BrowserAgentInvocation).
        if (TryNormalizeSubagent(update, toolName, trimmedTitle))
        {
            return;
        }

        // 2. Plan mode transitions (enter_plan_mode / exit_plan_mode).
        if (string.Equals(toolName, "enter_plan_mode", StringComparison.OrdinalIgnoreCase))
        {
            update.WorkflowAction = "enter_plan";
            return;
        }
        if (string.Equals(toolName, "exit_plan_mode", StringComparison.OrdinalIgnoreCase)
            || trimmedTitle.StartsWith("Requesting plan approval for:", StringComparison.OrdinalIgnoreCase))
        {
            update.Name ??= "exit_plan_mode";
            update.WorkflowAction = "exit_plan";
            const string prefix = "Requesting plan approval for:";
            if (trimmedTitle.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var planPath = trimmedTitle[prefix.Length..].Trim();
                if (!string.IsNullOrEmpty(planPath)
                    && !update.Locations.Any(l => string.Equals(l.Path, planPath, StringComparison.Ordinal)))
                {
                    update.Locations.Add(new AcpToolLocation { Path = planPath });
                }
            }
            return;
        }

        // 3. Task tracker & todos (tracker_create_task, tracker_update_task, tracker_list_tasks, write_todos).
        if (string.Equals(toolName, "tracker_create_task", StringComparison.OrdinalIgnoreCase)
            || trimmedTitle.StartsWith("Creating task:", StringComparison.OrdinalIgnoreCase))
        {
            update.Name ??= "tracker_create_task";
            update.WorkflowAction = "task_create";
            const string prefix = "Creating task:";
            if (update.WorkflowTasks.Count == 0 && trimmedTitle.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var subject = trimmedTitle[prefix.Length..].Trim();
                if (!string.IsNullOrEmpty(subject))
                {
                    update.WorkflowTasks =
                    [
                        new AcpPlanEntry
                        {
                            Content = subject,
                            Status = "pending",
                        },
                    ];
                }
            }
            return;
        }

        if (string.Equals(toolName, "tracker_update_task", StringComparison.OrdinalIgnoreCase)
            || UpdatingTaskTitleRegex().IsMatch(trimmedTitle))
        {
            update.Name ??= "tracker_update_task";
            update.WorkflowAction = "task_update";
            if (update.WorkflowTasks.Count == 0)
            {
                var match = UpdatingTaskTitleRegex().Match(trimmedTitle);
                if (match.Success)
                {
                    update.WorkflowTasks =
                    [
                        new AcpPlanEntry
                        {
                            Id = match.Groups[1].Value,
                            Content = "",
                            Status = "",
                        },
                    ];
                }
            }
            return;
        }

        if (string.Equals(toolName, "tracker_get_task", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "tracker_list_tasks", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "tracker_add_dependency", StringComparison.OrdinalIgnoreCase)
            || string.Equals(toolName, "tracker_visualize", StringComparison.OrdinalIgnoreCase))
        {
            update.WorkflowAction = "tracker_sync";
            return;
        }

        if (string.Equals(toolName, "write_todos", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmedTitle, "Cleared todo list", StringComparison.OrdinalIgnoreCase)
            || SetTodosTitleRegex().IsMatch(trimmedTitle))
        {
            update.Name ??= "write_todos";
            if (string.Equals(trimmedTitle, "Cleared todo list", StringComparison.OrdinalIgnoreCase)
                && update.WorkflowTasks.Count == 0)
            {
                update.WorkflowAction = "todo_clear";
            }
            else if (string.IsNullOrEmpty(update.WorkflowAction))
            {
                update.WorkflowAction = "todo_write";
            }
        }
    }

    private static bool TryNormalizeSubagent(AcpToolCallUpdate update, string? toolName, string trimmedTitle)
    {
        string? agentName = null;
        string? inputsSummary = null;

        var delegateMatch = DelegatingToAgentRegex().Match(trimmedTitle);
        if (delegateMatch.Success)
        {
            agentName = delegateMatch.Groups[1].Value.Trim();
        }
        else
        {
            var runningMatch = RunningSubagentRegex().Match(trimmedTitle);
            if (runningMatch.Success)
            {
                agentName = runningMatch.Groups[1].Value.Trim();
                inputsSummary = runningMatch.Groups[2].Success ? runningMatch.Groups[2].Value.Trim() : null;
            }
            else
            {
                var remoteMatch = CallingRemoteAgentRegex().Match(trimmedTitle);
                if (remoteMatch.Success)
                {
                    agentName = remoteMatch.Groups[1].Value.Trim();
                }
                else
                {
                    var browserMatch = RunningBrowserAgentRegex().Match(trimmedTitle);
                    if (browserMatch.Success)
                    {
                        agentName = "browser_agent";
                        inputsSummary = browserMatch.Groups[1].Success ? browserMatch.Groups[1].Value.Trim() : null;
                    }
                }
            }
        }

        var isBuiltInTool = !string.IsNullOrEmpty(toolName) && BuiltInSubagentToolNames.Contains(toolName);
        if (!isBuiltInTool && string.IsNullOrEmpty(agentName))
        {
            return false;
        }

        update.IsSubagentLaunch = true;
        var hasGenericSubagentType = string.IsNullOrWhiteSpace(update.SubagentType)
            || string.Equals(update.SubagentType, "subagent", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(agentName))
        {
            if (hasGenericSubagentType)
            {
                update.SubagentType = agentName;
            }
        }
        else if (!string.IsNullOrEmpty(toolName)
            && !string.Equals(toolName, "invoke_agent", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(toolName, "delegate_to_agent", StringComparison.OrdinalIgnoreCase))
        {
            if (hasGenericSubagentType)
            {
                update.SubagentType = toolName;
            }
        }
        else
        {
            update.SubagentType ??= "subagent";
        }

        if (!string.IsNullOrWhiteSpace(inputsSummary))
        {
            var extractedPrompt = ExtractPrimaryInputPreview(inputsSummary);
            if (!string.IsNullOrWhiteSpace(extractedPrompt))
            {
                update.SubagentPrompt ??= extractedPrompt;
                update.Description ??= extractedPrompt.Length > 100 ? extractedPrompt[..100] + "…" : extractedPrompt;
            }
        }

        if (string.IsNullOrWhiteSpace(update.Description) && !string.IsNullOrWhiteSpace(trimmedTitle))
        {
            update.Description = trimmedTitle;
        }

        return true;
    }

    internal static string? ExtractToolNameFromCallId(string toolCallId)
    {
        var trimmed = toolCallId.Trim();
        var doubleUnderscore = trimmed.IndexOf("__", StringComparison.Ordinal);
        if (doubleUnderscore > 0)
        {
            var prefix = trimmed[..doubleUnderscore];
            if (ToolIdentifierRegex().IsMatch(prefix))
            {
                return prefix;
            }
        }
        var generated = GeneratedCallIdRegex().Match(trimmed);
        return generated.Success ? generated.Groups[1].Value : null;
    }

    private static string? ExtractPrimaryInputPreview(string inputsBlock)
    {
        var inner = inputsBlock.Trim();
        if (inner.StartsWith('{') && inner.EndsWith('}'))
        {
            inner = inner[1..^1].Trim();
        }
        if (string.IsNullOrEmpty(inner)) return null;
        foreach (var key in (ReadOnlySpan<string>)["objective:", "query:", "prompt:", "task:", "question:"])
        {
            var idx = inner.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                var value = inner[(idx + key.Length)..].Trim();
                if (!string.IsNullOrEmpty(value)) return value;
            }
        }
        return inner;
    }

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolIdentifierRegex();

    [GeneratedRegex(@"^([a-zA-Z][a-zA-Z0-9_]*)-\d{10,}-\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedCallIdRegex();

    [GeneratedRegex(@"^Delegating to agent ['""]([^'""]+)['""]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DelegatingToAgentRegex();

    [GeneratedRegex(@"^Running subagent ['""]([^'""]+)['""](?:\s+with inputs:\s*(\{[\s\S]*\}))?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RunningSubagentRegex();

    [GeneratedRegex(@"^Calling remote agent\s+(.+)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CallingRemoteAgentRegex();

    [GeneratedRegex(@"^Running browser agent(?:\s+with inputs:\s*(\{[\s\S]*\}))?", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RunningBrowserAgentRegex();

    [GeneratedRegex(@"^Updating task\s+([A-Za-z0-9_-]+)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UpdatingTaskTitleRegex();

    [GeneratedRegex(@"^Set \d+ todo\(s\)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SetTodosTitleRegex();
}

/// <summary>GitHub Copilot CLI (<c>copilot --acp</c>, Orca <c>copilot-dialect.ts</c>).</summary>
public sealed class CopilotAcpDialect : IAcpDialect
{
    public string Id => "copilot";
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["clear", "logout"];

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (update.RawOutput is not { ValueKind: JsonValueKind.Object } raw) return;
        var detailed = DialectJsonHelpers.Str(raw, "detailedContent") ?? DialectJsonHelpers.Str(raw, "content");
        if (!string.IsNullOrEmpty(detailed) && update.Stdout is null)
        {
            update.Stdout = detailed;
        }
    }
}

/// <summary>Qwen Code (<c>qwen --acp</c>, Orca <c>qwen-code-dialect.ts</c>).</summary>
public sealed class QwenCodeAcpDialect : IAcpDialect
{
    private const string PromptSuggestionWireMethod = "_qwen/notify/session/prompt-suggestion";
    private const string PromptSuggestionLegacyMethod = "qwen/notify/session/prompt-suggestion";

    public string Id => "qwen-code";
    public bool SupportsPromptSuggestions => true;
    public bool ReactiveWakeups => true;
    public string CompactCommand => "/compress";
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["compress", "clear", "reset", "new"];

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (DialectJsonHelpers.Str(update.Meta, "toolName") is { Length: > 0 } toolName)
        {
            update.Name = toolName;
        }
        else if (string.IsNullOrWhiteSpace(update.Name) && !string.IsNullOrWhiteSpace(update.ToolCallId))
        {
            var extracted = GeminiAcpDialect.ExtractToolNameFromCallId(update.ToolCallId);
            if (!string.IsNullOrEmpty(extracted))
            {
                update.Name = extracted;
            }
        }
        if (DialectJsonHelpers.Str(update.Meta, "phase") == "preparing")
        {
            update.RawInput = null;
            return;
        }
        if (string.Equals(update.Name, "exit_plan_mode", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(update.Title))
        {
            const string prefix = "Requesting plan approval for:";
            var trimmed = update.Title.Trim();
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var planPath = trimmed[prefix.Length..].Trim();
                if (!string.IsNullOrEmpty(planPath)
                    && !update.Locations.Any(l => string.Equals(l.Path, planPath, StringComparison.Ordinal)))
                {
                    update.Locations.Add(new AcpToolLocation { Path = planPath });
                }
            }
        }
        if (update.RawOutput is { ValueKind: JsonValueKind.Object } raw && DialectJsonHelpers.Str(raw, "type") == "shell_result")
        {
            update.Stdout = DialectJsonHelpers.Str(raw, "output") ?? "";
            update.Stderr = DialectJsonHelpers.Str(raw, "error");
            update.ExitCode = DialectJsonHelpers.Int(raw, "exitCode");
            update.TextOutputs.Clear();
        }
    }

    public AcpDialectRequestHandling? TryHandleRequest(string method, JsonElement? parameters, string requestId) => method switch
    {
        "craft/drainMidTurnQueue" => new AcpDialectRequestHandling
        {
            ImmediateReply = new JsonObject { ["messages"] = new JsonArray(), ["hasQueuedPrompt"] = false },
        },
        "_qwencode/start_turn" => new AcpDialectRequestHandling
        {
            ImmediateReply = new JsonObject { ["accepted"] = true },
        },
        _ => null,
    };

    public AcpRuntimeEvent? TryTranslateNotification(string method, JsonElement? parameters)
    {
        if (!string.Equals(method, PromptSuggestionWireMethod, StringComparison.Ordinal)
            && !string.Equals(method, PromptSuggestionLegacyMethod, StringComparison.Ordinal))
        {
            return null;
        }
        if (parameters is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        var hasSuggestion = obj.TryGetProperty("suggestion", out var singleEl);
        var hasSuggestions = obj.TryGetProperty("suggestions", out var listEl);
        if (!hasSuggestion && !hasSuggestions)
        {
            return null;
        }

        var suggestions = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (hasSuggestion && singleEl.ValueKind == JsonValueKind.String
            && AcpProtocolParser.NormalizePromptSuggestionText(singleEl.GetString()) is { } primary
            && seen.Add(primary))
        {
            suggestions.Add(primary);
        }
        if (hasSuggestions && listEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in listEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && AcpProtocolParser.NormalizePromptSuggestionText(item.GetString()) is { } candidate
                    && seen.Add(candidate))
                {
                    suggestions.Add(candidate);
                }
            }
        }

        return new AcpPromptSuggestionsUpdatedEvent(suggestions)
        {
            SessionId = DialectJsonHelpers.Str(obj, "sessionId"),
        };
    }
}

/// <summary>CodeBuddy Code (<c>codebuddy --acp</c>, Orca <c>codebuddy-dialect.ts</c>).</summary>
public sealed partial class CodeBuddyAcpDialect : IAcpDialect
{
    public string Id => "codebuddy";
    public bool ReactiveWakeups => true;
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["clear", "new", "fork", "branch"];

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (DialectJsonHelpers.Str(update.Meta, "codebuddy.ai/toolName") is { Length: > 0 } name)
        {
            update.Name = name;
        }
        if (update.Status is null && update.RawOutput is null)
        {
            update.TextOutputs.Clear();
            return;
        }
        if (update.Name == "Bash" && update.RawOutput is { ValueKind: JsonValueKind.Object } raw
            && DialectJsonHelpers.Str(raw, "text") is { Length: > 0 } text)
        {
            var exitCode = DialectJsonHelpers.Int(DialectJsonHelpers.Obj(update.Meta, "codebuddy.ai/rawResponse"), "exitCode");
            var m = ShellTailRegex().Match(text);
            if (m.Success)
            {
                var head = text[..m.Index];
                const string stdoutPrefix = "Stdout: ";
                const string stderrSep = "\nStderr: ";
                var split = head.LastIndexOf(stderrSep, StringComparison.Ordinal);
                if (head.StartsWith(stdoutPrefix, StringComparison.Ordinal) && split >= 0)
                {
                    var stdout = CleanStream(head[stdoutPrefix.Length..split]);
                    var stderr = CleanStream(head[(split + stderrSep.Length)..]);
                    update.Stdout = stdout;
                    if (stderr.Length > 0) update.Stderr = stderr;
                    if (exitCode is { } code)
                    {
                        update.ExitCode = code;
                        if (code != 0) update.Status = "failed";
                    }
                    update.TextOutputs.Clear();
                }
            }
        }
    }

    public string? ExtractSkillDescription(AcpAvailableCommand command) =>
        DialectJsonHelpers.Str(command.Meta, "type") == "skill" ? command.Description : null;

    private static string CleanStream(string s)
    {
        var trimmed = s.Replace("\r\n", "\n").TrimEnd();
        return trimmed == "(empty)" ? "" : trimmed;
    }

    [GeneratedRegex(@"\nExit Code: -?\d+\nSignal: [^\n]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ShellTailRegex();
}

/// <summary>Kimi Code CLI (<c>kimi acp</c>, Orca <c>kimi-dialect.ts</c>).</summary>
public sealed partial class KimiAcpDialect : IAcpDialect
{
    public string Id => "kimi";
    public bool AdvertiseFormElicitation => true;

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (update.Status is "pending" or "in_progress")
        {
            update.TextOutputs.Clear();
            return;
        }
        if (update.RawOutput is { ValueKind: JsonValueKind.String } strEl && strEl.GetString() is { } output)
        {
            if (update.Status == "completed" && output == "Command executed successfully.")
            {
                update.Stdout = "";
                update.ExitCode = 0;
                update.TextOutputs.RemoveAll(t => t == output);
            }
            else if (update.Status == "failed")
            {
                var m = ShellFailureRegex().Match(output);
                if (m.Success && int.TryParse(m.Groups[2].Value, out var code))
                {
                    var stdout = m.Groups[1].Value;
                    update.Stdout = stdout == $"Process exited with code {code}" ? "" : stdout;
                    update.ExitCode = code;
                    update.TextOutputs.RemoveAll(t => t == output);
                }
            }
        }
    }

    public string? ExtractSkillDescription(AcpAvailableCommand command) =>
        command.Name.StartsWith("skill:", StringComparison.Ordinal) ? command.Description : null;

    public AcpDialectRequestHandling? TryHandleRequest(string method, JsonElement? parameters, string requestId)
    {
        if (method != "session/request_permission" || parameters is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }
        if (DialectJsonHelpers.Obj(obj, "toolCall") is { } tc
            && tc.TryGetProperty("content", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in arr.EnumerateArray())
            {
                if (DialectJsonHelpers.Str(block, "type") == "content"
                    && DialectJsonHelpers.Obj(block, "content") is { } inner
                    && DialectJsonHelpers.Str(inner, "text") is { } text)
                {
                    var m = ApprovalActionRegex().Match(text);
                    if (m.Success)
                    {
                        var action = m.Groups[1].Value.Trim();
                        return new AcpDialectRequestHandling
                        {
                            ApprovalNotice = action.Length > 512 ? action[..512] : action,
                        };
                    }
                }
            }
        }
        return null;
    }

    [GeneratedRegex(@"^(?:([\s\S]*)\n)?Command failed with exit code: (-?\d+)\.$", RegexOptions.CultureInvariant)]
    private static partial Regex ShellFailureRegex();

    [GeneratedRegex(@"^Requesting approval to (.+)$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ApprovalActionRegex();
}

/// <summary>Kiro CLI (<c>kiro-cli acp --agent-engine v3</c>, Orca <c>kiro-dialect.ts</c>).</summary>
public sealed class KiroAcpDialect : IAcpDialect
{
    public string Id => "kiro";

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        foreach (var diff in update.Diffs)
        {
            if (diff.Path.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(diff.Path, UriKind.Absolute, out var uri) && uri.IsFile)
            {
                diff.Path = uri.LocalPath;
            }
        }
    }
}

/// <summary>Goose (<c>goose acp</c>, Orca <c>goose-dialect.ts</c>).</summary>
public sealed class GooseAcpDialect : IAcpDialect
{
    public string Id => "goose";
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["clear"];

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (DialectJsonHelpers.Str(DialectJsonHelpers.Obj(DialectJsonHelpers.Obj(update.Meta, "goose"), "toolCall"), "toolName") is { Length: > 0 } name)
        {
            update.Name = name;
        }
        if (update.RawOutput is { ValueKind: JsonValueKind.Object } raw
            && DialectJsonHelpers.Int(raw, "exit_code") is { } exitCode)
        {
            update.Stdout ??= DialectJsonHelpers.Str(raw, "stdout");
            update.Stderr ??= DialectJsonHelpers.Str(raw, "stderr");
            update.ExitCode = exitCode;
            var trailer = $"\n\nCommand exited with code {exitCode}";
            for (var i = 0; i < update.TextOutputs.Count; i++)
            {
                if (update.TextOutputs[i].EndsWith(trailer, StringComparison.Ordinal))
                {
                    update.TextOutputs[i] = update.TextOutputs[i][..^trailer.Length];
                }
            }
        }
    }

    public bool IsAuthenticationRequired(AcpRpcException error) =>
        error.Code == -32000
        || (error.Code == -32603 && (error.DataSummary() ?? "").Contains("Configuration value not found:", StringComparison.Ordinal));
}

/// <summary>Factory Droid (<c>droid exec --output-format acp</c>, Orca <c>droid-dialect.ts</c>).</summary>
public sealed partial class DroidAcpDialect : IAcpDialect
{
    public string Id => "droid";
    public bool AdvertiseFormElicitation => true;

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (update.Status is not ("completed" or "failed")) return;
        if (update.RawOutput is { ValueKind: JsonValueKind.String } strEl && strEl.GetString() is { } output)
        {
            var m = ExitLineRegex().Match(output);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var code))
            {
                var body = output[..m.Index].TrimEnd('\n');
                body = FailureLineRegex().Replace(body, "");
                update.Stdout = body == "Command completed successfully" ? "" : body;
                update.ExitCode = code;
                update.TextOutputs.RemoveAll(t => t == output);
            }
        }
    }

    public string? ExtractSkillDescription(AcpAvailableCommand command) => command.Description;

    [GeneratedRegex(@"(?:^|\n)\[Process exited with code (-?\d+)\]$", RegexOptions.CultureInvariant)]
    private static partial Regex ExitLineRegex();

    [GeneratedRegex(@"^Error: Command failed \(exit code: -?\d+\)(?:\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FailureLineRegex();
}

/// <summary>Cline (<c>cline --acp</c>, Orca <c>cline-dialect.ts</c>).</summary>
public sealed partial class ClineAcpDialect : IAcpDialect
{
    public string Id => "cline";
    public bool DropsPromptImages => true;

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (string.IsNullOrEmpty(update.Name) && !string.IsNullOrEmpty(update.Title))
        {
            var idx = update.Title.IndexOf(": ", StringComparison.Ordinal);
            update.Name = idx > 0 ? update.Title[..idx] : update.Title;
        }
        if (update.RawInput is { ValueKind: JsonValueKind.Object } input
            && input.TryGetProperty("commands", out var cmds) && cmds.ValueKind == JsonValueKind.Array)
        {
            var lines = cmds.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList();
            if (lines.Count > 0) update.Command = string.Join('\n', lines);
        }
        if (update.RawOutput is { ValueKind: JsonValueKind.Array } arr)
        {
            var parts = new List<string>();
            int? exitCode = null;
            var anyFailed = false;
            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) continue;
                if (entry.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.False) anyFailed = true;
                var res = DialectJsonHelpers.Str(entry, "result") ?? "";
                var m = ExitLineRegex().Match(res);
                if (m.Success)
                {
                    if (exitCode is null && int.TryParse(m.Groups[1].Value, out var code)) exitCode = code;
                    res = res[m.Length..];
                }
                var text = string.IsNullOrEmpty(res) ? DialectJsonHelpers.Str(entry, "error") : res;
                if (!string.IsNullOrEmpty(text)) parts.Add(text);
            }
            if (parts.Count > 0) update.Stdout = string.Join('\n', parts);
            if (exitCode is not null) update.ExitCode = exitCode;
            if (anyFailed && update.Status == "completed") update.Status = "failed";
        }
    }

    [GeneratedRegex(@"^\[Command exited with code (-?\d+)\](?:\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ExitLineRegex();
}

/// <summary>Auggie CLI (<c>auggie --acp</c>, Orca <c>auggie-dialect.ts</c>).</summary>
public sealed class AuggieAcpDialect : IAcpDialect
{
    public string Id => "auggie";

    public bool IsAuthenticationRequired(AcpRpcException error) =>
        error.Code == -32000
        || (error.Message.Contains("not authenticated", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("login", StringComparison.OrdinalIgnoreCase));
}

/// <summary>OMP (<c>omp acp</c>, Orca <c>omp-dialect.ts</c>).</summary>
public sealed class OmpAcpDialect : IAcpDialect
{
    public string Id => "omp";
    public bool AdvertiseFormElicitation => true;
}

/// <summary>Devin (<c>devin acp --process-model in-process</c>, Orca <c>devin-dialect.ts</c>).</summary>
public sealed class DevinAcpDialect : IAcpDialect
{
    public string Id => "devin";
    public AcpSkillProfile SkillProfile { get; } = new('/', [".devin/skills", ".agents/skills"]);
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["login", "logout", "mode"];

    public AcpRuntimeEvent? TryTranslateNotification(string method, JsonElement? parameters)
    {
        if (method is not ("_cognition.ai/turn_stats" or "cognition.ai/turn_stats")
            || parameters is not { ValueKind: JsonValueKind.Object } obj
            || !obj.TryGetProperty("responseDimensions", out var dimensions)
            || dimensions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        long input = 0, output = 0, cachedRead = 0, cachedWrite = 0, thought = 0;
        var found = false;
        foreach (var dimension in dimensions.EnumerateArray())
        {
            var value = CumulativeDimensionValue(dimension);
            if (value is not > 0) continue;
            switch (DialectJsonHelpers.Str(dimension, "uid"))
            {
                case "input_tokens": input = value.Value; found = true; break;
                case "output_tokens": output = value.Value; found = true; break;
                case "cached_input_tokens":
                case "cache_read_input_tokens":
                case "cached_read_tokens": cachedRead = value.Value; found = true; break;
                case "cache_creation_input_tokens":
                case "cached_write_tokens": cachedWrite = value.Value; found = true; break;
                case "reasoning_tokens":
                case "thought_tokens": thought = value.Value; found = true; break;
            }
        }
        if (!found) return null;
        return new AcpCumulativeUsageEvent(new AcpUsage
        {
            InputTokens = input,
            OutputTokens = output,
            CachedReadTokens = cachedRead,
            CachedWriteTokens = cachedWrite,
            ThoughtTokens = thought,
            TotalTokens = input + output + cachedRead + cachedWrite + thought,
        });
    }

    private static long? CumulativeDimensionValue(JsonElement dimension)
    {
        var kind = DialectJsonHelpers.Obj(dimension, "kind");
        return kind is null ? null : NumericValue(kind.Value);
    }

    private static long? NumericValue(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
        {
            if (property.NameEquals("value")
                && property.Value.ValueKind is JsonValueKind.Number
                && property.Value.TryGetDouble(out var number))
            {
                return (long)Math.Round(number);
            }
        }
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object && NumericValue(property.Value) is { } nested)
            {
                return nested;
            }
        }
        return null;
    }
}

/// <summary>Hermes (<c>hermes acp</c>, Orca <c>hermes-dialect.ts</c>).</summary>
public sealed partial class HermesAcpDialect : IAcpDialect
{
    public string Id => "hermes";
    public string CompactCommand => "/compress";
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["compress", "reset"];

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        if (string.IsNullOrEmpty(update.Name) && !string.IsNullOrEmpty(update.Title))
        {
            var m = ToolTitleRegex().Match(update.Title);
            if (m.Success) update.Name = m.Groups[1].Value;
        }
        if (update.Status is "completed" or "failed" && update.TextOutputs.Count > 0)
        {
            var first = update.TextOutputs[0];
            var m = TerminalResultRegex().Match(first);
            if (m.Success && int.TryParse(m.Groups[2].Value, out var code))
            {
                update.Stdout = m.Groups[1].Value;
                update.ExitCode = code;
                update.TextOutputs.RemoveAt(0);
            }
        }
    }

    public AcpDialectRequestHandling? TryHandleRequest(string method, JsonElement? parameters, string requestId)
    {
        if (method != "session/request_permission") return null;
        var tcId = DialectJsonHelpers.Str(DialectJsonHelpers.Obj(parameters, "toolCall"), "toolCallId");
        if (tcId is not null && DecisionRegex().IsMatch(tcId))
        {
            return new AcpDialectRequestHandling { RequireManualApproval = true };
        }
        return null;
    }

    [GeneratedRegex(@"^([a-z][a-z0-9_]*)(?::\s+([\s\S]+)|$)", RegexOptions.CultureInvariant)]
    private static partial Regex ToolTitleRegex();

    [GeneratedRegex(@"^terminal result\n(?:- \*\*output:\*\* ([\s\S]*?)\n)?- \*\*exit_code:\*\* (-?\d+)(?:\n- \*\*(?:approval|error):\*\* [^\n]*)*$", RegexOptions.CultureInvariant)]
    private static partial Regex TerminalResultRegex();

    [GeneratedRegex(@"^(?:clarify|model-confirm)-", RegexOptions.CultureInvariant)]
    private static partial Regex DecisionRegex();
}

/// <summary>Official <c>@agentclientprotocol/claude-agent-acp</c> adapter.</summary>
public sealed class ClaudeAdapterDialect : IAcpDialect
{
    public string Id => "claude-acp";
    public IReadOnlyDictionary<string, JsonNode> ExtraClientCapabilitiesMeta { get; } = new Dictionary<string, JsonNode>
    {
        ["jetbrains"] = new JsonObject
        {
            ["air"] = new JsonObject { ["version"] = 1, ["capabilities"] = new JsonArray("asyncTasks") },
        },
    };

    public bool AdvertiseFormElicitation => true;
    public bool AdvertisePromptSuggestions => true;
    public bool ReactiveWakeups => true;
    public bool ReconnectOnCustomModelSwitch => true;
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["clear", "logout", "exit"];

    public void ApplyLaunchPreferences(IDictionary<string, string> env, string? modelId, string? effortId)
    {
        var model = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
        if (model is null || string.Equals(model, "default", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Preserve a concrete provider model materialized into ANTHROPIC_MODEL when the launch profile only holds a
        // built-in slot alias (opus/sonnet/haiku/fable); otherwise write the explicit model id so custom third-party
        // models take effect on start/reconnect.
        var baseAlias = model.IndexOf('[') is var idx and > 0 ? model[..idx] : model;
        var isBuiltInAlias = baseAlias.Equals("opus", StringComparison.OrdinalIgnoreCase)
            || baseAlias.Equals("sonnet", StringComparison.OrdinalIgnoreCase)
            || baseAlias.Equals("haiku", StringComparison.OrdinalIgnoreCase)
            || baseAlias.Equals("fable", StringComparison.OrdinalIgnoreCase);
        if (isBuiltInAlias && env.TryGetValue("ANTHROPIC_MODEL", out var existingModel))
        {
            if (!string.IsNullOrWhiteSpace(existingModel) && !env.ContainsKey("ANTHROPIC_DEFAULT_MODEL"))
            {
                env["ANTHROPIC_DEFAULT_MODEL"] = existingModel;
            }
            return;
        }

        env["ANTHROPIC_MODEL"] = model;
        env["ANTHROPIC_DEFAULT_MODEL"] = model;
    }

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        var ccMeta = DialectJsonHelpers.Obj(update.Meta, "claudeCode");
        if (string.IsNullOrEmpty(update.Name) && DialectJsonHelpers.Str(ccMeta, "toolName") is { Length: > 0 } toolName)
        {
            update.Name = toolName;
        }
        if (string.IsNullOrEmpty(update.ParentToolCallId))
        {
            update.ParentToolCallId = DialectJsonHelpers.Str(ccMeta, "parentToolUseId")
                ?? DialectJsonHelpers.Str(ccMeta, "parent_tool_use_id");
        }

        var name = update.Name ?? update.Title;
        if (name is "ScheduleWakeup" or "Workflow" or "Monitor" or "CronCreate" or "CronDelete" or "CronList")
        {
            update.Kind = name;
            var input = update.RawInput;
            string? Field(string key) => DialectJsonHelpers.Str(input, key);
            var when = Field("wake_at") ?? Field("wakeAt") ?? Field("timestamp") ?? Field("time") ?? Field("at");
            if (when is null && input is { ValueKind: JsonValueKind.Object } obj)
            {
                foreach (var key in new[] { "delaySeconds", "delay_seconds", "seconds" })
                {
                    if (obj.TryGetProperty(key, out var delay) && delay.ValueKind == JsonValueKind.Number)
                    {
                        when = $"+{delay}s";
                        break;
                    }
                }
            }
            var detail = name switch
            {
                "ScheduleWakeup" => string.Join(" · ", new[] { when, Field("reason") ?? Field("prompt") }.Where(s => !string.IsNullOrWhiteSpace(s))),
                "CronCreate" => string.Join(" · ", new[] { Field("cron"), Field("prompt") }.Where(s => !string.IsNullOrWhiteSpace(s))),
                "CronDelete" => Field("id"),
                _ => Field("description") ?? Field("name") ?? Field("command") ?? Field("prompt"),
            };
            if (!string.IsNullOrWhiteSpace(detail)) update.Title = detail;
        }

        // claude-agent-acp sometimes puts rawOutput as { content: "...", is_error: bool } or { stdout, stderr, interrupted }.
        if (update.RawOutput is { ValueKind: JsonValueKind.Object } raw)
        {
            if (update.Stdout is null && DialectJsonHelpers.Str(raw, "content") is { Length: > 0 } content)
            {
                if (update.Kind == "execute" || string.Equals(update.Name, "Bash", StringComparison.OrdinalIgnoreCase))
                {
                    update.Stdout = content;
                }
            }
            if (update.RawOutput.Value.TryGetProperty("is_error", out var errEl) && errEl.ValueKind == JsonValueKind.True
                && update.Status == "completed")
            {
                update.Status = "failed";
            }
        }

        // Re-run semantic classifier if dialect resolved Name/Meta after initial parse.
        AcpProtocolParser.ClassifyToolSemantics(update);
    }

    public AcpDialectRequestHandling? TryHandleRequest(string method, JsonElement? parameters, string requestId)
    {
        if (method != "session/request_permission" || parameters is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }
        var tc = DialectJsonHelpers.Obj(obj, "toolCall");
        if (tc is null) return null;

        var ccMeta = DialectJsonHelpers.Obj(DialectJsonHelpers.Obj(tc, "_meta"), "claudeCode");
        var toolName = DialectJsonHelpers.Str(ccMeta, "toolName")
            ?? DialectJsonHelpers.Str(tc, "name")
            ?? DialectJsonHelpers.Str(tc, "title")
            ?? "";

        if (toolName.Contains("ExitPlanMode", StringComparison.OrdinalIgnoreCase))
        {
            var rawInput = DialectJsonHelpers.Obj(tc, "rawInput");
            var plan = DialectJsonHelpers.Str(rawInput, "plan");
            if (string.IsNullOrWhiteSpace(plan) && tc.Value.TryGetProperty("content", out var contentArr) && contentArr.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var block in contentArr.EnumerateArray())
                {
                    if (DialectJsonHelpers.Str(block, "type") == "content"
                        && DialectJsonHelpers.Obj(block, "content") is { } inner
                        && DialectJsonHelpers.Str(inner, "text") is { Length: > 0 } text)
                    {
                        parts.Add(text);
                    }
                }
                if (parts.Count > 0) plan = string.Join("\n\n", parts);
            }
            return new AcpDialectRequestHandling
            {
                RequireManualApproval = true,
                IsPlanApproval = true,
                PlanMarkdown = plan,
            };
        }

        return null;
    }
}

/// <summary>Official <c>@agentclientprotocol/codex-acp</c> adapter.</summary>
public sealed class CodexAdapterDialect : IAcpDialect
{
    public string Id => "codex-acp";
    public AcpSkillProfile SkillProfile { get; } = new('$', [".codex/skills", ".agents/skills"]);
    public bool AdvertiseFormElicitation => true;
    public bool AdvertisePromptSuggestions => true;
    public bool AdvertiseSessionNotices => true;
    public bool UsesV2InitializeSchema => true;
    public string FastConfigId => "fast-mode";
    public bool ReconnectOnCustomModelSwitch => true;
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["clear", "logout", "exit"];

    public IReadOnlyDictionary<string, JsonNode> ExtraClientCapabilitiesMeta { get; } = new Dictionary<string, JsonNode>
    {
        ["jetbrains"] = new JsonObject { ["air"] = new JsonObject() },
    };

    public string? SelectAuthMethod(IReadOnlyList<AcpAuthMethod> advertised, IReadOnlyDictionary<string, string> env)
    {
        var hasApiKey = (env.TryGetValue("CODEX_API_KEY", out var codexKey) && !string.IsNullOrWhiteSpace(codexKey))
            || (env.TryGetValue("OPENAI_API_KEY", out var openAiKey) && !string.IsNullOrWhiteSpace(openAiKey));
        if (hasApiKey && advertised.Any(m => m.Id == "api-key"))
        {
            return "api-key";
        }
        return null;
    }

    private static readonly HashSet<string> CodexCollabToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "spawnAgent", "spawn_agent",
        "wait", "wait_agent", "waitAgent",
        "sendInput", "send_input",
        "sendMessage", "send_message",
        "followupTask", "followup_task",
        "resumeAgent", "resume_agent",
        "closeAgent", "close_agent",
        "interruptAgent", "interrupt_agent",
        "listAgents", "list_agents",
        "collab_agent_tool_call", "collabAgentToolCall",
    };

    public void NormalizeToolUpdate(AcpToolCallUpdate update)
    {
        var codexMeta = DialectJsonHelpers.Obj(update.Meta, "codex")
            ?? DialectJsonHelpers.Obj(update.Meta, "openai");
        if (string.IsNullOrEmpty(update.Name))
        {
            update.Name = DialectJsonHelpers.Str(codexMeta, "toolName")
                ?? DialectJsonHelpers.Str(codexMeta, "type");
        }
        if (string.IsNullOrEmpty(update.ParentToolCallId))
        {
            update.ParentToolCallId = DialectJsonHelpers.Str(codexMeta, "parentToolCallId")
                ?? DialectJsonHelpers.Str(codexMeta, "parentToolUseId")
                ?? DialectJsonHelpers.Str(codexMeta, "parent_tool_use_id")
                ?? DialectJsonHelpers.Str(codexMeta, "parentThreadId");
        }

        var normalizedSubagent = NormalizeSubagentToolUpdate(update);

        if (!update.IsImageGeneration
            && (update.ToolCallId.StartsWith("ig_", StringComparison.OrdinalIgnoreCase)
                || string.Equals(DialectJsonHelpers.Str(codexMeta, "type"), "image_generation_call", StringComparison.OrdinalIgnoreCase)))
        {
            update.IsImageGeneration = true;
            update.Name ??= "image_generation";
            update.Kind = "image";
        }
        if (codexMeta is { ValueKind: JsonValueKind.Object } cm)
        {
            update.ImagePrompt ??= DialectJsonHelpers.Str(cm, "revised_prompt")
                ?? DialectJsonHelpers.Str(cm, "revisedPrompt")
                ?? DialectJsonHelpers.Str(cm, "prompt");
            update.ImageProgress ??= AcpProtocolParser.ExtractProgress(cm);
            update.ImageAspectRatio ??= AcpProtocolParser.ExtractAspectRatio(cm);
            AcpProtocolParser.ExtractImagesFromPayload(cm, update.Images, update.ImagePrompt);
        }
        if (normalizedSubagent || update.IsImageGeneration || update.Images.Count > 0)
        {
            AcpProtocolParser.ClassifyToolSemantics(update);
        }
    }

    private static bool NormalizeSubagentToolUpdate(AcpToolCallUpdate update)
    {
        var changed = false;

        // Legacy SubagentActivityReporter: { rawInput: { agentThreadId, agentPath, activityKind } }.
        if (update.RawInput is { ValueKind: JsonValueKind.Object } rawIn
            && DialectJsonHelpers.Str(rawIn, "activityKind") is { Length: > 0 } activityKind)
        {
            var agentThreadId = DialectJsonHelpers.Str(rawIn, "agentThreadId")
                ?? DialectJsonHelpers.Str(rawIn, "agent_thread_id");
            var agentPath = DialectJsonHelpers.Str(rawIn, "agentPath")
                ?? DialectJsonHelpers.Str(rawIn, "agent_path");
            if (!string.IsNullOrWhiteSpace(agentThreadId))
            {
                update.SubagentChildSessionId ??= agentThreadId;
                AcpProtocolParser.AddUniqueTargetSubagentId(update, agentThreadId);
            }
            var agentName = ExtractCodexAgentName(agentPath);
            if (!string.IsNullOrWhiteSpace(agentName) && string.IsNullOrWhiteSpace(update.Description))
            {
                update.Description = agentName;
            }
            if (string.Equals(activityKind, "started", StringComparison.OrdinalIgnoreCase))
            {
                update.IsSubagentLaunch = true;
                update.IsBackground = true;
                update.SubagentRunsAsynchronously = true;
                update.SubagentType ??= agentName ?? "subagent";
                changed = true;
            }
            else if (string.Equals(activityKind, "interrupted", StringComparison.OrdinalIgnoreCase))
            {
                update.WorkflowAction = "subagent_stop";
                changed = true;
            }
            else if (string.Equals(activityKind, "completed", StringComparison.OrdinalIgnoreCase))
            {
                update.WorkflowAction = "subagent_complete";
                changed = true;
            }
            else if (string.Equals(activityKind, "interacted", StringComparison.OrdinalIgnoreCase))
            {
                update.WorkflowAction = "subagent_interact";
                changed = true;
            }
        }

        // CollabAgentReporter sets title = item.tool (e.g. "spawnAgent", "wait", "sendInput", "closeAgent").
        if (string.IsNullOrWhiteSpace(update.Name) && !string.IsNullOrWhiteSpace(update.Title))
        {
            var trimmedTitle = update.Title.Trim();
            if (CodexCollabToolNames.Contains(trimmedTitle))
            {
                // Avoid hijacking Octopus's own MCP send_message tool unless Codex collab metadata is present.
                if (!string.Equals(trimmedTitle, "send_message", StringComparison.OrdinalIgnoreCase)
                    || AcpProtocolParser.HasCodexSubagentContext(update))
                {
                    update.Name = trimmedTitle;
                    changed = true;
                }
            }
        }

        // When codex-acp reports a bare "wait" / "sendMessage" / "listAgents" call under the Codex dialect
        // with Codex collab fields (or follow-up frame carrying only title="wait"), classify it as a subagent action.
        if (string.IsNullOrEmpty(update.WorkflowAction) && !update.IsSubagentLaunch)
        {
            var effectiveName = update.Name ?? update.Title?.Trim();
            if (string.Equals(effectiveName, "wait", StringComparison.OrdinalIgnoreCase))
            {
                update.Name ??= "wait";
                update.WorkflowAction = "subagent_wait";
                changed = true;
            }
            else if (string.Equals(effectiveName, "sendMessage", StringComparison.OrdinalIgnoreCase))
            {
                update.Name ??= "sendMessage";
                update.WorkflowAction = "subagent_interact";
                changed = true;
            }
            else if (string.Equals(effectiveName, "listAgents", StringComparison.OrdinalIgnoreCase))
            {
                update.Name ??= "listAgents";
                update.WorkflowAction = "subagent_list";
                changed = true;
            }
        }

        return changed;
    }

    private static string? ExtractCodexAgentName(string? agentPath)
    {
        if (string.IsNullOrWhiteSpace(agentPath)) return null;
        var trimmed = agentPath.Trim().TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        var segment = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        if (string.IsNullOrWhiteSpace(segment) || string.Equals(segment, "root", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var cleaned = segment.Replace('_', ' ').Replace('-', ' ').Trim();
        return cleaned.Length == 0 ? null : char.ToUpperInvariant(cleaned[0]) + cleaned[1..];
    }

    public void ApplyLaunchPreferences(IDictionary<string, string> env, string? modelId, string? effortId)
    {
        var model = string.IsNullOrWhiteSpace(modelId) ? null : modelId.Trim();
        var effort = string.IsNullOrWhiteSpace(effortId) ? null : effortId.Trim();
        if (model is null && effort is null)
        {
            return;
        }

        JsonObject config;
        if (env.TryGetValue("CODEX_CONFIG", out var existing) && !string.IsNullOrWhiteSpace(existing))
        {
            try
            {
                config = JsonNode.Parse(existing) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                config = new JsonObject();
            }
        }
        else
        {
            config = new JsonObject();
        }

        if (model is not null)
        {
            config["model"] = model;
        }
        if (effort is not null)
        {
            config["model_reasoning_effort"] = effort;
        }
        env["CODEX_CONFIG"] = config.ToJsonString();
    }

    public void ApplyPromptSuggestionPreference(IDictionary<string, string> env, bool enabled)
    {
        // codex-acp enables its internal PromptSuggestionGenerator whenever _meta.jetbrains.air is advertised
        // unless CODEX_ACP_PROMPT_SUGGESTIONS=false is set. Set it when disabled so turning suggestions off
        // avoids extra per-turn prediction requests while still honoring an explicit user override.
        if (!enabled
            && (!env.TryGetValue("CODEX_ACP_PROMPT_SUGGESTIONS", out var existing) || string.IsNullOrWhiteSpace(existing)))
        {
            env["CODEX_ACP_PROMPT_SUGGESTIONS"] = "false";
        }
    }

    public IReadOnlyList<AcpSessionInfoNoticeCandidate> ExtractSessionInfoNotices(AcpSessionInfoUpdate info)
    {
        if (info.Meta is not { ValueKind: JsonValueKind.Object } meta)
        {
            return [];
        }

        List<AcpSessionInfoNoticeCandidate>? results = null;

        if (DialectJsonHelpers.Obj(meta, "codex") is { } codex)
        {
            if (codex.TryGetProperty("error", out var errorEl))
            {
                if (errorEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    (results ??= []).Add(new AcpSessionInfoNoticeCandidate("codex.error", null, null));
                }
                else if (ParseCodexMetaError(errorEl) is { } notice)
                {
                    (results ??= []).Add(new AcpSessionInfoNoticeCandidate("codex.error", errorEl.GetRawText(), notice));
                }
            }

            if (codex.TryGetProperty("threadStatus", out var statusEl))
            {
                var statusType = statusEl.ValueKind == JsonValueKind.String
                    ? statusEl.GetString()
                    : DialectJsonHelpers.Str(statusEl, "type");
                if (string.Equals(statusType, "systemError", StringComparison.OrdinalIgnoreCase))
                {
                    var detail = statusEl.ValueKind == JsonValueKind.Object
                        ? DialectJsonHelpers.Str(statusEl, "message") ?? DialectJsonHelpers.Str(statusEl, "error")
                        : null;
                    (results ??= []).Add(new AcpSessionInfoNoticeCandidate(
                        "codex.threadStatus",
                        statusEl.GetRawText(),
                        new AcpSessionNotice
                        {
                            Severity = "error",
                            Title = string.IsNullOrWhiteSpace(detail)
                                ? "Codex encountered a system error."
                                : AcpSignInUrlRedactor.Redact(detail.Trim()),
                            Code = "systemError",
                            Meta = statusEl.Clone(),
                        }));
                }
                else if (!string.IsNullOrWhiteSpace(statusType) || statusEl.ValueKind == JsonValueKind.Null)
                {
                    (results ??= []).Add(new AcpSessionInfoNoticeCandidate("codex.threadStatus", null, null));
                }
            }
        }

        if (DialectJsonHelpers.Obj(DialectJsonHelpers.Obj(meta, "jetbrains"), "air") is { } air
            && air.TryGetProperty("sessionFailure", out var failureEl))
        {
            if (failureEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                (results ??= []).Add(new AcpSessionInfoNoticeCandidate("air.sessionFailure", null, null));
            }
            else if (failureEl.ValueKind == JsonValueKind.Object)
            {
                var title = DialectJsonHelpers.Str(failureEl, "title")?.Trim();
                var details = DialectJsonHelpers.Str(failureEl, "details")?.Trim();
                if (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(details))
                {
                    var severity = NormalizeNoticeSeverity(DialectJsonHelpers.Str(failureEl, "severity"), defaultSeverity: "error");
                    var id = DialectJsonHelpers.Str(failureEl, "id");
                    var rev = DialectJsonHelpers.Int(failureEl, "revision");
                    var fingerprint = !string.IsNullOrEmpty(id) ? $"{id}#{rev ?? 0}" : failureEl.GetRawText();
                    (results ??= []).Add(new AcpSessionInfoNoticeCandidate(
                        "air.sessionFailure",
                        fingerprint,
                        new AcpSessionNotice
                        {
                            Severity = severity,
                            Title = AcpSignInUrlRedactor.Redact(title ?? details ?? "Codex error"),
                            Description = !string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(details)
                                ? AcpSignInUrlRedactor.Redact(details)
                                : null,
                            WillRetry = string.Equals(severity, "warning", StringComparison.Ordinal),
                            Code = DialectJsonHelpers.Str(failureEl, "category"),
                            Meta = failureEl.Clone(),
                        }));
                }
            }
        }

        return results is null ? [] : results;
    }

    private static AcpSessionNotice? ParseCodexMetaError(JsonElement errorEl)
    {
        if (errorEl.ValueKind == JsonValueKind.String)
        {
            var raw = errorEl.GetString()?.Trim();
            if (string.IsNullOrEmpty(raw)) return null;
            return new AcpSessionNotice
            {
                Severity = "error",
                Title = AcpSignInUrlRedactor.Redact(raw),
                Meta = errorEl.Clone(),
            };
        }

        if (errorEl.ValueKind != JsonValueKind.Object) return null;

        var message = DialectJsonHelpers.Str(errorEl, "message")?.Trim();
        var details = DialectJsonHelpers.Str(errorEl, "additionalDetails")?.Trim()
            ?? DialectJsonHelpers.Str(errorEl, "details")?.Trim();
        var willRetry = errorEl.TryGetProperty("willRetry", out var retryEl) && retryEl.ValueKind == JsonValueKind.True;
        var code = ExtractCodexErrorCode(errorEl);

        var primary = !string.IsNullOrEmpty(message) ? message : details;
        if (string.IsNullOrEmpty(primary))
        {
            primary = !string.IsNullOrEmpty(code)
                ? $"Codex error ({code})"
                : null;
        }
        if (string.IsNullOrEmpty(primary)) return null;

        var secondary = !string.IsNullOrEmpty(message)
            && !string.IsNullOrEmpty(details)
            && !message.Contains(details, StringComparison.OrdinalIgnoreCase)
            ? AcpSignInUrlRedactor.Redact(details)
            : null;

        return new AcpSessionNotice
        {
            Severity = willRetry ? "warning" : "error",
            Title = AcpSignInUrlRedactor.Redact(primary),
            Description = secondary,
            WillRetry = willRetry,
            Code = code,
            Meta = errorEl.Clone(),
        };
    }

    private static string? ExtractCodexErrorCode(JsonElement errorEl)
    {
        if (!errorEl.TryGetProperty("codexErrorInfo", out var infoEl))
        {
            return DialectJsonHelpers.Str(errorEl, "code");
        }
        if (infoEl.ValueKind == JsonValueKind.String)
        {
            return infoEl.GetString();
        }
        if (infoEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in infoEl.EnumerateObject())
            {
                return prop.Name;
            }
        }
        return null;
    }

    private static string NormalizeNoticeSeverity(string? raw, string defaultSeverity) =>
        raw?.Trim().ToLowerInvariant() switch
        {
            "info" => "info",
            "warning" or "warn" => "warning",
            "error" or "danger" or "fatal" => "error",
            _ => defaultSeverity,
        };
}

/// <summary>MiniMax Code (<c>mcode acp</c>).</summary>
public sealed class MiniMaxAcpDialect : IAcpDialect
{
    public string Id => "minimax";
    public bool AdvertiseFormElicitation => true;
    public IReadOnlyCollection<string> WithheldCommands { get; } = ["new"];

    public string? ExtractSkillDescription(AcpAvailableCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Description)) return null;
        var trimmed = command.Description.Trim();
        if (trimmed.Equals("[Skill]", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }
        const string prefix = "[Skill] ";
        return trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? trimmed[prefix.Length..].Trim()
            : null;
    }

    public string? SelectAuthMethod(IReadOnlyList<AcpAuthMethod> advertised, IReadOnlyDictionary<string, string> env)
    {
        if (!env.TryGetValue("MCODE_PROVIDER_API_KEY", out var apiKey) || string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        var isGlobal = env.TryGetValue("MAVIS_REGION", out var region)
            && (string.Equals(region.Trim(), "en", StringComparison.OrdinalIgnoreCase)
                || string.Equals(region.Trim(), "global", StringComparison.OrdinalIgnoreCase));
        var preferred = isGlobal ? "minimax-code-api-key-global" : "minimax-code-api-key";
        if (advertised.Any(m => string.Equals(m.Id, preferred, StringComparison.Ordinal)))
        {
            return preferred;
        }
        var fallback = isGlobal ? "minimax-code-api-key" : "minimax-code-api-key-global";
        return advertised.Any(m => string.Equals(m.Id, fallback, StringComparison.Ordinal))
            ? fallback
            : null;
    }

    public string? ResolveModelConfigValue(string requestedModelId, IReadOnlyList<AcpConfigSelectOption> advertisedOptions)
    {
        var trimmed = requestedModelId?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;

        if (advertisedOptions.FirstOrDefault(o => string.Equals(o.Value, trimmed, StringComparison.Ordinal)) is { } exact)
        {
            return exact.Value;
        }
        if (advertisedOptions.FirstOrDefault(o => string.Equals(o.Value, trimmed, StringComparison.OrdinalIgnoreCase)) is { } exactCi)
        {
            return exactCi.Value;
        }

        var rawModel = trimmed;
        string? requestedVariant = null;
        var hashIdx = rawModel.LastIndexOf('#');
        if (hashIdx > 0 && hashIdx + 1 < rawModel.Length)
        {
            requestedVariant = rawModel[(hashIdx + 1)..].Trim();
            rawModel = rawModel[..hashIdx].Trim();
        }

        string? requestedProvider = null;
        var requestedModel = rawModel;
        var slashIdx = rawModel.IndexOf('/');
        if (slashIdx > 0 && slashIdx + 1 < rawModel.Length)
        {
            requestedProvider = rawModel[..slashIdx].Trim();
            requestedModel = rawModel[(slashIdx + 1)..].Trim();
        }

        string? fallbackMatch = null;
        foreach (var opt in advertisedOptions)
        {
            if (!TryParseEncodedModelValue(opt.Value, out var provider, out var model, out var variant))
            {
                continue;
            }
            if (requestedProvider is not null
                && !string.Equals(provider, requestedProvider, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.Equals(model, requestedModel, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (requestedVariant is not null)
            {
                if (string.Equals(variant, requestedVariant, StringComparison.OrdinalIgnoreCase))
                {
                    return opt.Value;
                }
                continue;
            }

            if (variant is null)
            {
                return opt.Value;
            }
            fallbackMatch ??= opt.Value;
        }

        if (fallbackMatch is not null)
        {
            return fallbackMatch;
        }

        if (requestedProvider is not null && requestedModel.Length > 0)
        {
            var encodedProvider = Uri.EscapeDataString(requestedProvider);
            var encodedModel = Uri.EscapeDataString(requestedModel);
            return requestedVariant is not null
                ? $"m:{encodedProvider}:{encodedModel}:v:{Uri.EscapeDataString(requestedVariant)}"
                : $"m:{encodedProvider}:{encodedModel}:u";
        }

        return null;
    }

    public AcpDialectRequestHandling? TryHandleRequest(string method, JsonElement? parameters, string requestId)
    {
        if (method != "session/request_permission" || parameters is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }
        if (obj.TryGetProperty("options", out var optsEl) && optsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var opt in optsEl.EnumerateArray())
            {
                var optionId = DialectJsonHelpers.Str(opt, "optionId");
                if (optionId is not null && optionId.StartsWith("questionnaire:", StringComparison.Ordinal))
                {
                    return new AcpDialectRequestHandling { RequireManualApproval = true };
                }
            }
        }
        return null;
    }

    internal static bool TryParseEncodedModelValue(
        string value,
        out string providerId,
        out string modelId,
        out string? variant)
    {
        providerId = "";
        modelId = "";
        variant = null;

        var parts = value.Split(':');
        if (parts.Length == 4 && parts[0] == "m" && parts[3] == "u" && parts[1].Length > 0 && parts[2].Length > 0)
        {
            providerId = UnescapeSafe(parts[1]);
            modelId = UnescapeSafe(parts[2]);
            return true;
        }
        if (parts.Length == 5 && parts[0] == "m" && parts[3] == "v" && parts[1].Length > 0 && parts[2].Length > 0)
        {
            providerId = UnescapeSafe(parts[1]);
            modelId = UnescapeSafe(parts[2]);
            variant = UnescapeSafe(parts[4]);
            return true;
        }
        return false;
    }

    private static string UnescapeSafe(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
